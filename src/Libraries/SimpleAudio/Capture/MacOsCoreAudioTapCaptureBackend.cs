using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SimpleAudio.Capture;

/// <summary>
/// macOS 14.2+ 原生系统内录后端，基于 CoreAudio Process Tap API（CATapDescription +
/// AudioHardwareCreateProcessTap + AudioHardwareCreateAggregateDevice），无需安装虚拟声卡。
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class MacOsCoreAudioTapCaptureBackend : IAudioCaptureBackend
{
    public const string BackendIdentifier = "CoreAudioTap";
    public const int SystemTapDeviceId = -100;

    private const string CoreAudioLib = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";

    private const uint AudioFormatFlagIsFloat = 1u << 0;
    private const uint AudioFormatFlagIsNonInterleaved = 1u << 5;

    private const uint PropertyStreamFormat = 0x73666D74; // 'sfmt'
    private const uint ScopeInput = 0x696E7074;           // 'inpt'
    private const uint ElementMain = 0;

    public string Name => BackendIdentifier;

    public static bool IsSupported =>
        OperatingSystem.IsMacOS() && OperatingSystem.IsMacOSVersionAtLeast(14, 2);

    public IReadOnlyList<AudioCaptureDevice> GetDevices()
    {
        if (!IsSupported)
        {
            return [];
        }

        return
        [
            new AudioCaptureDevice(
                SystemTapDeviceId,
                "macOS 系统音频内录 (CoreAudio Process Tap)",
                "CoreAudioProcessTap",
                IsLoopback: true,
                IsDefault: true,
                IsEnabled: true,
                BackendName: BackendIdentifier)
        ];
    }

    public Task<AudioCaptureResult> CaptureAsync(
        TimeSpan duration,
        AudioCaptureOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!IsSupported)
        {
            throw new PlatformNotSupportedException("CoreAudio Process Tap 需要 macOS 14.2 及以上版本。");
        }

        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "采集时长必须大于 0。");
        }

        return Task.Run(() => CaptureCore(duration, options, cancellationToken), cancellationToken);
    }

    private AudioCaptureResult CaptureCore(
        TimeSpan duration,
        AudioCaptureOptions options,
        CancellationToken cancellationToken)
    {
        // 确保 CoreAudio 与 Foundation 框架已加载到进程，使 CATapDescription 类在 ObjC 运行时可见
        NativeLibrary.TryLoad("/System/Library/Frameworks/Foundation.framework/Foundation", out _);
        NativeLibrary.TryLoad(CoreAudioLib, out _);

        var selAlloc = sel_registerName("alloc");
        var selRelease = sel_registerName("release");
        var selArray = sel_registerName("array");
        var selStringWithUtf8 = sel_registerName("stringWithUTF8String:");
        var selNumberWithBool = sel_registerName("numberWithBool:");
        var selDict = sel_registerName("dictionary");
        var selSetObjectForKey = sel_registerName("setObject:forKey:");
        var selArrayWithObject = sel_registerName("arrayWithObject:");

        var clsNsArray = objc_getClass("NSArray");
        var clsNsString = objc_getClass("NSString");
        var clsNsNumber = objc_getClass("NSNumber");
        var clsNsMutableDict = objc_getClass("NSMutableDictionary");
        var clsTapDesc = objc_getClass("CATapDescription");

        if (clsTapDesc == IntPtr.Zero)
        {
            throw new PlatformNotSupportedException("当前 macOS 运行时未找到 CATapDescription 类。");
        }

        IntPtr MakeNsString(string value)
        {
            var utf8 = Marshal.StringToCoTaskMemUTF8(value);
            try
            {
                return objc_msgSend_IntPtr(clsNsString, selStringWithUtf8, utf8);
            }
            finally
            {
                Marshal.FreeCoTaskMem(utf8);
            }
        }

        IntPtr MakeNsBool(bool value) =>
            objc_msgSend_BoolRetIntPtr(clsNsNumber, selNumberWithBool, value ? (byte)1 : (byte)0);

        IntPtr tapDesc = IntPtr.Zero;
        uint tapId = 0;
        uint aggregateDeviceId = 0;
        IntPtr ioProcId = IntPtr.Zero;
        var ioProcStarted = false;

        try
        {
            var emptyExclusions = objc_msgSend(clsNsArray, selArray);
            var tapDescAlloc = objc_msgSend(clsTapDesc, selAlloc);
            tapDesc = objc_msgSend_IntPtr(
                tapDescAlloc,
                sel_registerName("initStereoGlobalTapButExcludeProcesses:"),
                emptyExclusions);

            if (tapDesc == IntPtr.Zero)
            {
                throw new InvalidOperationException("创建 CATapDescription 失败。");
            }

            // CATapUnmuted = 0，确保采集时系统正常外放声音
            objc_msgSend_Void_NInt(tapDesc, sel_registerName("setMuteBehavior:"), 0);
            objc_msgSend_Void_Bool(tapDesc, sel_registerName("setPrivate:"), 1);

            var tapUuidObj = objc_msgSend(tapDesc, sel_registerName("UUID"));
            var tapUuidNsStr = objc_msgSend(tapUuidObj, sel_registerName("UUIDString"));

            var status = AudioHardwareCreateProcessTap(tapDesc, out tapId);
            if (status != 0)
            {
                throw new InvalidOperationException(
                    $"AudioHardwareCreateProcessTap 失败（OSStatus={status}）。" +
                    "请检查 macOS“系统设置 -> 隐私与安全性 -> 录屏与系统录音（仅系统录音）”权限是否已授予当前终端/进程。");
            }

            // 构建 Aggregate Device 配置字典
            var tapEntry = objc_msgSend(clsNsMutableDict, selDict);
            objc_msgSend_Void_2IntPtr(tapEntry, selSetObjectForKey, tapUuidNsStr, MakeNsString("uid"));
            objc_msgSend_Void_2IntPtr(tapEntry, selSetObjectForKey, MakeNsBool(true), MakeNsString("drift"));

            var tapList = objc_msgSend_IntPtr(clsNsArray, selArrayWithObject, tapEntry);

            var aggDict = objc_msgSend(clsNsMutableDict, selDict);
            objc_msgSend_Void_2IntPtr(aggDict, selSetObjectForKey, MakeNsString("SimpleAudioTapAggregate"), MakeNsString("name"));
            objc_msgSend_Void_2IntPtr(aggDict, selSetObjectForKey, MakeNsString(Guid.NewGuid().ToString("D")), MakeNsString("uid"));
            objc_msgSend_Void_2IntPtr(aggDict, selSetObjectForKey, MakeNsBool(true), MakeNsString("private"));
            objc_msgSend_Void_2IntPtr(aggDict, selSetObjectForKey, MakeNsBool(false), MakeNsString("stacked"));
            objc_msgSend_Void_2IntPtr(aggDict, selSetObjectForKey, MakeNsBool(true), MakeNsString("tapautostart"));
            objc_msgSend_Void_2IntPtr(aggDict, selSetObjectForKey, tapList, MakeNsString("taps"));

            status = AudioHardwareCreateAggregateDevice(aggDict, out aggregateDeviceId);
            if (status != 0)
            {
                throw new InvalidOperationException($"AudioHardwareCreateAggregateDevice 失败（OSStatus={status}）。");
            }

            // 查询聚合设备的实际输入流格式
            var propAddr = new AudioObjectPropertyAddress
            {
                Selector = PropertyStreamFormat,
                Scope = ScopeInput,
                Element = ElementMain
            };
            var asbdSize = (uint)Marshal.SizeOf<AudioStreamBasicDescription>();
            status = AudioObjectGetPropertyData(
                aggregateDeviceId,
                ref propAddr,
                0,
                IntPtr.Zero,
                ref asbdSize,
                out var asbd);
            if (status != 0)
            {
                throw new InvalidOperationException($"读取 CoreAudio Tap 流格式失败（OSStatus={status}）。");
            }

            var sourceSampleRate = asbd.SampleRate > 0 ? (int)Math.Round(asbd.SampleRate) : 48000;
            var sourceChannels = asbd.ChannelsPerFrame > 0 ? (int)asbd.ChannelsPerFrame : 2;
            var isFloat = (asbd.FormatFlags & AudioFormatFlagIsFloat) != 0;
            var isNonInterleaved = (asbd.FormatFlags & AudioFormatFlagIsNonInterleaved) != 0;

            var targetBytes = (int)Math.Ceiling(
                duration.TotalSeconds * options.TargetSampleRate * options.TargetChannels * sizeof(short));
            targetBytes -= targetBytes % (options.TargetChannels * sizeof(short));
            if (targetBytes <= 0)
            {
                targetBytes = options.TargetChannels * sizeof(short);
            }

            var sync = new Lock();
            var resampler = new PcmResampler(
                sourceSampleRate,
                sourceChannels,
                options.TargetSampleRate,
                options.TargetChannels);
            var completed = new ManualResetEventSlim(false);
            var stopRequested = 0;

            AudioDeviceIOProc ioProc = (_, _, inInputData, _, _, _, _) =>
            {
                if (Volatile.Read(ref stopRequested) != 0 || inInputData == IntPtr.Zero)
                {
                    return 0;
                }

                unsafe
                {
                    var bufferCount = *(uint*)inInputData;
                    if (bufferCount == 0)
                    {
                        return 0;
                    }

                    // 64 位 macOS 上 AudioBufferList 的 mBuffers 起始偏移为 8 字节
                    var buffers = (AudioBuffer*)((byte*)inInputData + 8);

                    lock (sync)
                    {
                        if (isFloat)
                        {
                            if (isNonInterleaved || bufferCount > 1)
                            {
                                var chCount = (int)Math.Min(bufferCount, 16);
                                var ptrs = stackalloc float*[chCount];
                                var frameCount = int.MaxValue;
                                for (var i = 0; i < chCount; i++)
                                {
                                    ptrs[i] = (float*)buffers[i].Data;
                                    var frames = (int)(buffers[i].DataByteSize / sizeof(float));
                                    if (frames < frameCount)
                                    {
                                        frameCount = frames;
                                    }
                                }

                                if (frameCount > 0 && frameCount < int.MaxValue)
                                {
                                    resampler.WritePlanarFloat(ptrs, chCount, frameCount);
                                }
                            }
                            else if (buffers[0].Data != IntPtr.Zero && buffers[0].DataByteSize > 0)
                            {
                                var floatCount = (int)(buffers[0].DataByteSize / sizeof(float));
                                resampler.WriteInterleavedFloat(new ReadOnlySpan<float>((void*)buffers[0].Data, floatCount));
                            }
                        }
                        else if (asbd.BitsPerChannel == 16 && buffers[0].Data != IntPtr.Zero && buffers[0].DataByteSize > 0)
                        {
                            resampler.WriteInterleavedInt16Bytes(
                                new ReadOnlySpan<byte>((void*)buffers[0].Data, (int)buffers[0].DataByteSize));
                        }

                        if (resampler.OutputByteCount >= targetBytes)
                        {
                            completed.Set();
                        }
                    }
                }

                return 0;
            };

            status = AudioDeviceCreateIOProcID(aggregateDeviceId, ioProc, IntPtr.Zero, out ioProcId);
            if (status != 0)
            {
                throw new InvalidOperationException($"AudioDeviceCreateIOProcID 失败（OSStatus={status}）。");
            }

            status = AudioDeviceStart(aggregateDeviceId, ioProcId);
            if (status != 0)
            {
                throw new InvalidOperationException($"AudioDeviceStart 失败（OSStatus={status}）。");
            }

            ioProcStarted = true;

            var maxWait = duration + TimeSpan.FromMilliseconds(500);
            try
            {
                completed.Wait(maxWait, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref stopRequested, 1);
                throw;
            }

            Volatile.Write(ref stopRequested, 1);
            _ = AudioDeviceStop(aggregateDeviceId, ioProcId);
            ioProcStarted = false;
            GC.KeepAlive(ioProc);

            byte[] pcmBytes;
            float peak;
            float rms;
            lock (sync)
            {
                if (options.FillSilenceWhenIdle)
                {
                    resampler.PadSilenceToByteCount(targetBytes);
                }

                pcmBytes = resampler.ToArray(targetBytes);
                peak = resampler.PeakAmplitude;
                rms = resampler.RmsAmplitude;
            }

            var actualDuration = TimeSpan.FromSeconds(
                (double)pcmBytes.Length / (options.TargetSampleRate * options.TargetChannels * sizeof(short)));

            return new AudioCaptureResult(
                pcmBytes,
                options.TargetSampleRate,
                options.TargetChannels,
                AudioMatchPcmFormat.BitsPerSample,
                actualDuration,
                peak,
                rms,
                sourceSampleRate,
                sourceChannels,
                BackendIdentifier,
                "macOS 系统音频内录 (CoreAudio Process Tap)");
        }
        finally
        {
            if (ioProcStarted && aggregateDeviceId != 0 && ioProcId != IntPtr.Zero)
            {
                _ = AudioDeviceStop(aggregateDeviceId, ioProcId);
            }

            if (aggregateDeviceId != 0 && ioProcId != IntPtr.Zero)
            {
                _ = AudioDeviceDestroyIOProcID(aggregateDeviceId, ioProcId);
            }

            if (aggregateDeviceId != 0)
            {
                _ = AudioHardwareDestroyAggregateDevice(aggregateDeviceId);
            }

            if (tapId != 0)
            {
                _ = AudioHardwareDestroyProcessTap(tapId);
            }

            if (tapDesc != IntPtr.Zero)
            {
                objc_msgSend_Void(tapDesc, selRelease);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AudioDeviceIOProc(
        uint inDevice,
        IntPtr inNow,
        IntPtr inInputData,
        IntPtr inInputTime,
        IntPtr outOutputData,
        IntPtr inOutputTime,
        IntPtr inClientData);

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioObjectPropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioBuffer
    {
        public uint NumberChannels;
        public uint DataByteSize;
        public IntPtr Data;
    }

    [DllImport(CoreAudioLib)]
    private static extern int AudioHardwareCreateProcessTap(IntPtr inDescription, out uint outTapId);

    [DllImport(CoreAudioLib)]
    private static extern int AudioHardwareDestroyProcessTap(uint inTapId);

    [DllImport(CoreAudioLib)]
    private static extern int AudioHardwareCreateAggregateDevice(IntPtr inDescription, out uint outDeviceId);

    [DllImport(CoreAudioLib)]
    private static extern int AudioHardwareDestroyAggregateDevice(uint inDeviceId);

    [DllImport(CoreAudioLib)]
    private static extern int AudioObjectGetPropertyData(
        uint inObjectId,
        ref AudioObjectPropertyAddress inAddress,
        uint inQualifierDataSize,
        IntPtr inQualifierData,
        ref uint ioDataSize,
        out AudioStreamBasicDescription outData);

    [DllImport(CoreAudioLib)]
    private static extern int AudioDeviceCreateIOProcID(
        uint inDevice,
        AudioDeviceIOProc inProc,
        IntPtr inClientData,
        out IntPtr outIoProcId);

    [DllImport(CoreAudioLib)]
    private static extern int AudioDeviceDestroyIOProcID(uint inDevice, IntPtr inIoProcId);

    [DllImport(CoreAudioLib)]
    private static extern int AudioDeviceStart(uint inDevice, IntPtr inProcId);

    [DllImport(CoreAudioLib)]
    private static extern int AudioDeviceStop(uint inDevice, IntPtr inProcId);

    [LibraryImport(ObjCLib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr objc_getClass(string name);

    [LibraryImport(ObjCLib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr sel_registerName(string name);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_Void(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_BoolRetIntPtr(IntPtr receiver, IntPtr selector, byte arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_Void_NInt(IntPtr receiver, IntPtr selector, nint arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_Void_Bool(IntPtr receiver, IntPtr selector, byte arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_Void_2IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);
}
