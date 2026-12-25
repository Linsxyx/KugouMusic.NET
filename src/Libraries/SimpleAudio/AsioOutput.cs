using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ManagedBass;

namespace SimpleAudio;

public sealed record AsioOutputDevice(int DeviceId, string Name, string DriverPath)
{
    public string Key => $"{Name}|{DriverPath}";
}

internal sealed class AsioOutput(AsioOutputDevice device, int mixer)
{
    private const int HostOnDedicatedThread = 1;
    private const int UseDriverBuffer = -1;
    private const int MixerPositionHistory = 0x2000;
    private const int MixerNonstop = 0x20000;
    private const int SourceBuffer = 0x2000;
    private const int SourcePause = 0x20000;
    private const int SourceDownmix = 0x400000;
    private const ChannelAttribute MixerLatency = (ChannelAttribute)0x15000;
    internal const int OutputChannels = 2;
    private static bool _unicodeDeviceInfo;

    [SupportedOSPlatformGuard("windows")]
    public static bool IsSupported =>
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    public AsioOutputDevice Device { get; } = device;
    public int SourceCount { get; private set; }
    public bool IsControlPanelOpen { get; set; }

    public static IReadOnlyList<AsioOutputDevice> GetDevices(out string? error)
    {
        error = null;
        if (!IsSupported)
        {
            error = "ASIO 输出需要 Windows x64 版播放器。";
            return [];
        }

        return GetDevicesWindows(out error);
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<AsioOutputDevice> GetDevicesWindows(out string? error)
    {
        error = null;
        try
        {
            _unicodeDeviceInfo |= AsioNative.SetUnicode(true);
            var devices = new List<AsioOutputDevice>();
            for (var id = 0; AsioNative.GetDeviceInfo(id, out var info); id++)
            {
                devices.Add(new AsioOutputDevice(
                    id,
                    ReadDeviceString(info.Name) ?? $"ASIO 设备 {id + 1}",
                    ReadDeviceString(info.Driver) ?? string.Empty));
            }

            return devices;
        }
        catch (Exception ex) when (IsNativeLoadError(ex))
        {
            error = "无法加载 ASIO 组件，请检查播放器目录中的 x64 bassasio.dll。";
            return [];
        }
    }

    private static string? ReadDeviceString(IntPtr value) => _unicodeDeviceInfo
        ? Marshal.PtrToStringUni(value)
        : Marshal.PtrToStringAnsi(value);

    [SupportedOSPlatform("windows")]
    public static AsioOutput? Open(AsioOutputDevice device, out string? error)
    {
        var initialized = false;
        var mixer = 0;
        var opened = false;
        try
        {
            initialized = AsioNative.Init(device.DeviceId, HostOnDedicatedThread);
            if (!initialized)
            {
                error = GetDriverError("初始化");
                return null;
            }

            var rate = (int)AsioNative.GetRate();
            if (rate <= 0)
            {
                error = GetDriverError("读取采样率");
                return null;
            }

            mixer = MixerNative.Create(rate, OutputChannels, (int)(BassFlags.Decode | BassFlags.Float) |
                MixerPositionHistory | MixerNonstop);
            if (mixer == 0)
            {
                error = $"创建 ASIO 混音流失败（BASS {Bass.LastError}）。";
                return null;
            }

            if (!AsioNative.ChannelEnableBass(false, 0, mixer, true) || !AsioNative.Start(UseDriverBuffer, 1))
            {
                error = GetDriverError("启动立体声输出");
                return null;
            }

            Bass.ChannelSetAttribute(mixer, MixerLatency, Math.Max(AsioNative.GetLatency(false), 0) / (float)rate);
            opened = true;
            error = null;
            return new AsioOutput(device, mixer);
        }
        catch (Exception ex) when (IsNativeLoadError(ex))
        {
            error = "ASIO 组件加载失败，请检查播放器目录中的 x64 bassasio.dll 和 bassmix.dll。";
            return null;
        }
        finally
        {
            if (!opened && initialized)
            {
                if (AsioNative.SetDevice(device.DeviceId))
                    AsioNative.Free();
            }

            if (!opened && mixer != 0)
                Bass.StreamFree(mixer);
        }
    }

    [SupportedOSPlatform("windows")]
    public bool AddSource(int stream, SyncProcedure endSync, IntPtr syncUser)
    {
        if (!MixerNative.AddSource(mixer, stream, SourceBuffer | SourcePause | SourceDownmix) ||
            MixerNative.SetSync(stream, SyncFlags.End | SyncFlags.Thread, 0, endSync, syncUser) == 0)
            return false;

        SourceCount++;
        return true;
    }

    public void ReleaseSource() => SourceCount--;

    [SupportedOSPlatform("windows")]
    public void Close()
    {
        if (AsioNative.SetDevice(Device.DeviceId))
            AsioNative.Free();
        Bass.StreamFree(mixer);
    }

    [SupportedOSPlatform("windows")]
    public bool Play(int stream, out string? error)
    {
        if (!AsioNative.SetDevice(Device.DeviceId) ||
            (!AsioNative.IsStarted() && !AsioNative.Start(UseDriverBuffer, 1)))
        {
            error = GetDriverError("恢复输出");
            return false;
        }

        if (MixerNative.SetFlags(stream, 0, SourcePause) == -1)
        {
            error = $"ASIO 音轨启动失败（BASS {Bass.LastError}）。";
            return false;
        }

        error = null;
        return true;
    }

    [SupportedOSPlatform("windows")]
    public bool OpenControlPanel(out string? error)
    {
        if (!AsioNative.SetDevice(Device.DeviceId) || !AsioNative.ControlPanel())
        {
            error = GetDriverError("打开控制面板");
            return false;
        }

        error = null;
        return true;
    }

    [SupportedOSPlatform("windows")]
    public static PlaybackState GetState(int stream)
    {
        var state = MixerNative.IsActive(stream);
        return state < 0 ? PlaybackState.Stopped : (PlaybackState)state;
    }

    [SupportedOSPlatform("windows")]
    public static void Pause(int stream) => _ = MixerNative.SetFlags(stream, SourcePause, SourcePause);

    [SupportedOSPlatform("windows")]
    public static long GetPosition(int stream) => MixerNative.GetPosition(stream, 0);

    [SupportedOSPlatform("windows")]
    public static bool SetPosition(int stream, long position) => MixerNative.SetPosition(stream, position, 0);

    [SupportedOSPlatform("windows")]
    public static unsafe int GetData(int stream, float[] buffer, int length)
    {
        // Reading from the decoding stream itself would consume samples needed by ASIO.
        fixed (float* data = buffer)
            return MixerNative.GetData(stream, (IntPtr)data, length);
    }

    private static bool IsNativeLoadError(Exception ex) =>
        ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException;

    [SupportedOSPlatform("windows")]
    private static string GetDriverError(string operation) =>
        $"ASIO {operation}失败（BASSASIO 错误 {AsioNative.GetLastError()}）。";

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeDeviceInfo
    {
        public IntPtr Name;
        public IntPtr Driver;
    }

    [SupportedOSPlatform("windows")]
    private static class AsioNative
    {
        private const string Library = "bassasio";

        [DllImport(Library, EntryPoint = "BASS_ASIO_SetUnicode", ExactSpelling = true)]
        public static extern bool SetUnicode(bool unicode);

        [DllImport(Library, EntryPoint = "BASS_ASIO_GetDeviceInfo", ExactSpelling = true)]
        public static extern bool GetDeviceInfo(int device, out NativeDeviceInfo info);

        [DllImport(Library, EntryPoint = "BASS_ASIO_Init", ExactSpelling = true)]
        public static extern bool Init(int device, int flags);

        [DllImport(Library, EntryPoint = "BASS_ASIO_SetDevice", ExactSpelling = true)]
        public static extern bool SetDevice(int device);

        [DllImport(Library, EntryPoint = "BASS_ASIO_Free", ExactSpelling = true)]
        public static extern bool Free();

        [DllImport(Library, EntryPoint = "BASS_ASIO_GetRate", ExactSpelling = true)]
        public static extern double GetRate();

        [DllImport(Library, EntryPoint = "BASS_ASIO_ChannelEnableBASS", ExactSpelling = true)]
        public static extern bool ChannelEnableBass(bool input, int channel, int stream, bool join);

        [DllImport(Library, EntryPoint = "BASS_ASIO_Start", ExactSpelling = true)]
        public static extern bool Start(int bufferLength, int threads);

        [DllImport(Library, EntryPoint = "BASS_ASIO_IsStarted", ExactSpelling = true)]
        public static extern bool IsStarted();

        [DllImport(Library, EntryPoint = "BASS_ASIO_GetLatency", ExactSpelling = true)]
        public static extern int GetLatency(bool input);

        [DllImport(Library, EntryPoint = "BASS_ASIO_ControlPanel", ExactSpelling = true)]
        public static extern bool ControlPanel();

        [DllImport(Library, EntryPoint = "BASS_ASIO_ErrorGetCode", ExactSpelling = true)]
        public static extern int GetLastError();
    }

    [SupportedOSPlatform("windows")]
    private static class MixerNative
    {
        private const string Library = "bassmix";

        [DllImport(Library, EntryPoint = "BASS_Mixer_StreamCreate", ExactSpelling = true)]
        public static extern int Create(int frequency, int channels, int flags);

        [DllImport(Library, EntryPoint = "BASS_Mixer_StreamAddChannel", ExactSpelling = true)]
        public static extern bool AddSource(int mixer, int stream, int flags);

        [DllImport(Library, EntryPoint = "BASS_Mixer_ChannelSetSync", ExactSpelling = true)]
        public static extern int SetSync(int stream, SyncFlags type, long parameter, SyncProcedure callback, IntPtr user);

        [DllImport(Library, EntryPoint = "BASS_Mixer_ChannelIsActive", ExactSpelling = true)]
        public static extern int IsActive(int stream);

        [DllImport(Library, EntryPoint = "BASS_Mixer_ChannelFlags", ExactSpelling = true)]
        public static extern int SetFlags(int stream, int flags, int mask);

        [DllImport(Library, EntryPoint = "BASS_Mixer_ChannelGetPosition", ExactSpelling = true)]
        public static extern long GetPosition(int stream, int mode);

        [DllImport(Library, EntryPoint = "BASS_Mixer_ChannelSetPosition", ExactSpelling = true)]
        public static extern bool SetPosition(int stream, long position, int mode);

        [DllImport(Library, EntryPoint = "BASS_Mixer_ChannelGetData", ExactSpelling = true)]
        public static extern int GetData(int stream, IntPtr buffer, int length);
    }
}
