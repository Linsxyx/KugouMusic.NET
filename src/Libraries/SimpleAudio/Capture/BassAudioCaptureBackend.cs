using System.Runtime.InteropServices;
using ManagedBass;

namespace SimpleAudio.Capture;

/// <summary>
/// 基于 ManagedBass 的跨平台音频采集后端：
/// - Windows：通过 BASS 内置 WASAPI Loopback（IsLoopback）直接内录系统音频；
/// - Linux：使用 ALSA 录音设备；系统内录要求 Monitor 源已通过 ALSA 暴露给 BASS；
/// - 全平台：支持麦克风或虚拟声卡（如 macOS BlackHole）采集。
/// </summary>
public sealed class BassAudioCaptureBackend : IAudioCaptureBackend
{
    public const string BackendIdentifier = "BASS";
    private static readonly Lock RecordGate = new();

    public string Name => BackendIdentifier;

    public IReadOnlyList<AudioCaptureDevice> GetDevices()
    {
        lock (RecordGate)
        {
            var devices = new List<AudioCaptureDevice>();
            for (var deviceId = 0; Bass.RecordGetDeviceInfo(deviceId, out var info); deviceId++)
            {
                var name = string.IsNullOrWhiteSpace(info.Name) ? $"录音设备 {deviceId}" : info.Name;
                var isLoopback = IsLoopbackDevice(info);
                devices.Add(new AudioCaptureDevice(
                    deviceId,
                    name,
                    info.Driver,
                    isLoopback,
                    info.IsDefault,
                    info.IsEnabled,
                    BackendIdentifier));
            }

            return devices;
        }
    }

    public Task<AudioCaptureResult> CaptureAsync(
        TimeSpan duration,
        AudioCaptureOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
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
        lock (RecordGate)
        {
            var selectedDevice = ResolveCaptureDevice(options);

            // 确保当前进程内前一次录音会话已释放
            _ = Bass.RecordFree();

            if (!Bass.RecordInit(selectedDevice.DeviceId))
            {
                throw new InvalidOperationException(
                    $"无法初始化 BASS 录音设备 [{selectedDevice.DeviceId}] {selectedDevice.Name}，错误码：{Bass.LastError}");
            }

            using var completed = new ManualResetEventSlim(false);
            var recordHandle = 0;
            RecordProcedure? recordProc = null;
            var stopRequested = 0;
            try
            {
                var targetBytes = (int)Math.Ceiling(
                    duration.TotalSeconds * options.TargetSampleRate * options.TargetChannels * sizeof(short));
                targetBytes -= targetBytes % (options.TargetChannels * sizeof(short));
                if (targetBytes <= 0)
                {
                    targetBytes = options.TargetChannels * sizeof(short);
                }

                var sync = new Lock();
                PcmResampler? resampler = null;
                var sourceSampleRate = 0;
                var sourceChannels = 0;
                var isFloatStream = true;

                // 保持委托引用存活，防止回调期间被 GC 回收
                recordProc = (handle, buffer, length, _) =>
                {
                    if (Volatile.Read(ref stopRequested) != 0)
                    {
                        return false;
                    }

                    if (buffer == IntPtr.Zero || length <= 0)
                    {
                        return true;
                    }

                    lock (sync)
                    {
                        if (resampler == null)
                        {
                            return true;
                        }

                        unsafe
                        {
                            if (isFloatStream)
                            {
                                var floatCount = length / sizeof(float);
                                var span = new ReadOnlySpan<float>((void*)buffer, floatCount);
                                resampler.WriteInterleavedFloat(span);
                            }
                            else
                            {
                                var span = new ReadOnlySpan<byte>((void*)buffer, length);
                                resampler.WriteInterleavedInt16Bytes(span);
                            }
                        }

                        if (resampler.OutputByteCount >= targetBytes)
                        {
                            completed.Set();
                            return false;
                        }
                    }

                    return true;
                };

                // 先以暂停状态打开，避免在拿到真实采样率/声道数前进入回调
                // Linux 的 RecordGetInfo 不提供采样率/声道数，传 0 会导致 SampleFormat。
                // 使用明确的采集格式，再由 PcmResampler 转换为识曲所需的目标格式。
                var startFreq = 44100;
                var startChannels = 2;
                if (Bass.RecordGetInfo(out var recInfo))
                {
                    if (recInfo.Frequency > 0)
                    {
                        startFreq = recInfo.Frequency;
                    }

                    if (recInfo.Channels > 0)
                    {
                        startChannels = recInfo.Channels;
                    }
                }

                isFloatStream = true;
                recordHandle = Bass.RecordStart(
                    startFreq,
                    startChannels,
                    BassFlags.Float | BassFlags.RecordPause,
                    20,
                    recordProc,
                    IntPtr.Zero);

                if (recordHandle == 0)
                {
                    isFloatStream = false;
                    recordHandle = Bass.RecordStart(
                        startFreq,
                        startChannels,
                        BassFlags.RecordPause,
                        20,
                        recordProc,
                        IntPtr.Zero);
                }

                if (recordHandle == 0)
                {
                    throw new InvalidOperationException(
                        $"启动 BASS 录音失败（设备 [{selectedDevice.DeviceId}] {selectedDevice.Name}），错误码：{Bass.LastError}");
                }

                if (Bass.ChannelGetInfo(recordHandle, out var channelInfo))
                {
                    sourceSampleRate = channelInfo.Frequency > 0 ? channelInfo.Frequency : startFreq;
                    sourceChannels = channelInfo.Channels > 0 ? channelInfo.Channels : startChannels;
                    isFloatStream = channelInfo.Flags.HasFlag(BassFlags.Float);
                }
                else
                {
                    sourceSampleRate = startFreq;
                    sourceChannels = startChannels;
                }

                lock (sync)
                {
                    resampler = new PcmResampler(
                        sourceSampleRate,
                        sourceChannels,
                        options.TargetSampleRate,
                        options.TargetChannels);
                }

                if (!Bass.ChannelPlay(recordHandle, false))
                {
                    throw new InvalidOperationException(
                        $"恢复 BASS 录音通道失败，错误码：{Bass.LastError}");
                }

                // WASAPI Loopback 在静音时可能不触发回调，因此设置合理的墙钟等待上限
                var maxWait = duration + TimeSpan.FromMilliseconds(400);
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
                Bass.ChannelStop(recordHandle);
                recordHandle = 0;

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
                    selectedDevice.Name);
            }
            finally
            {
                Volatile.Write(ref stopRequested, 1);
                if (recordHandle != 0)
                {
                    Bass.ChannelStop(recordHandle);
                }

                Bass.RecordFree();
                // 覆盖正常、取消与异常路径，确保非托管回调委托在 ChannelStop/RecordFree 完成后才可回收。
                GC.KeepAlive(recordProc);
            }
        }
    }

    private AudioCaptureDevice ResolveCaptureDevice(AudioCaptureOptions options)
    {
        var devices = GetDevices();
        if (options.PreferredDeviceId is int preferredId)
        {
            var matched = devices.FirstOrDefault(d => d.DeviceId == preferredId);
            if (matched is not null)
            {
                return matched;
            }

            throw new InvalidOperationException($"未找到 ID 为 {preferredId} 的 BASS 录音设备。");
        }

        if (options.PreferLoopback)
        {
            var defaultOutputDriver = TryGetDefaultOutputDriver();
            var enabledLoopbacks = devices.Where(d => d.IsEnabled && d.IsLoopback).ToList();

            if (!string.IsNullOrWhiteSpace(defaultOutputDriver))
            {
                var matchingDriver = enabledLoopbacks.FirstOrDefault(d =>
                    string.Equals(d.Driver, defaultOutputDriver, StringComparison.OrdinalIgnoreCase));
                if (matchingDriver is not null)
                {
                    return matchingDriver;
                }
            }

            var defaultLoopback = enabledLoopbacks.FirstOrDefault(d => d.IsDefault)
                                  ?? enabledLoopbacks.FirstOrDefault();
            if (defaultLoopback is not null)
            {
                return defaultLoopback;
            }

            throw new PlatformNotSupportedException(
                "当前系统未通过 BASS 暴露可用的系统内录（Loopback / Monitor）设备。" +
                (OperatingSystem.IsMacOS()
                    ? " macOS 上请使用 CoreAudio Process Tap 后端或安装虚拟声卡（如 BlackHole）。"
                    : OperatingSystem.IsLinux()
                        ? " Linux 的 BASS 后端使用 ALSA，无法保证枚举出 PulseAudio / PipeWire Monitor。" +
                          " 请安装 parec（Arch Linux：libpulse）以启用 PulseAudio / PipeWire 系统内录后端。"
                    : string.Empty));
        }

        var defaultInput = devices.FirstOrDefault(d => d.IsEnabled && !d.IsLoopback && d.IsDefault)
                           ?? devices.FirstOrDefault(d => d.IsEnabled && !d.IsLoopback);
        if (defaultInput is not null)
        {
            return defaultInput;
        }

        throw new InvalidOperationException("未找到可用的 BASS 录音输入设备。");
    }

    internal static string? TryGetDefaultOutputDriver()
    {
        for (var i = 1; Bass.GetDeviceInfo(i, out var info); i++)
        {
            // Default 虚拟设备与真实默认输出都带默认标记，但虚拟设备没有 Driver。
            // 必须继续枚举真实输出，才能匹配它对应的 Loopback 录音设备。
            if (info.IsEnabled && info.IsDefault && !info.IsLoopback &&
                !string.IsNullOrWhiteSpace(info.Driver))
            {
                return info.Driver;
            }
        }

        return null;
    }

    private static bool IsLoopbackDevice(DeviceInfo info)
    {
        if (info.IsLoopback)
        {
            return true;
        }

        var name = info.Name ?? string.Empty;
        var driver = info.Driver ?? string.Empty;

        // Linux PulseAudio / PipeWire 的内录源通常表现为 "Monitor of ..." 或 "*.monitor"
        if (OperatingSystem.IsLinux())
        {
            if (name.Contains("Monitor of", StringComparison.OrdinalIgnoreCase) ||
                driver.EndsWith(".monitor", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // macOS 若安装了虚拟内录声卡（BlackHole / Loopback / Soundflower）也视为内录源
        if (OperatingSystem.IsMacOS())
        {
            if (name.Contains("BlackHole", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Soundflower", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
