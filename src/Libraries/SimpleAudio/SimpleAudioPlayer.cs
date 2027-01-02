using System.Runtime.InteropServices;
using ManagedBass;
using ManagedBass.Fx;
using ManagedBass.Loud;

namespace SimpleAudio;

public partial class SimpleAudioPlayer
{
    private const int NetworkBufferLengthMilliseconds = 15000;
    private const int NetworkPreBufferPercentage = 15;
    private const int NetworkReadTimeoutMilliseconds = 45000;
    private const float DefaultHighShelfCenterHz = 4800f;
    private const float DefaultLowPassCutoffHz = 18000f;
    internal const float LiveHouseChorusMix = 0.07f;
    internal const float LiveHouseEchoMix = 0.24f;
    internal const float LiveHouseReverbAmount = 0.34f;
    internal const float LiveHouseReverbTimeMs = 3000f;
    internal const float LiveHouseStereoWidth = 0.22f;
    private const float LiveHouseSaturation = 0.12f;
    private static readonly float[] EQFreqs = [32f, 63f, 125f, 250f, 500f, 1000f, 2000f, 4000f, 8000f, 16000f];
    private static readonly Lock BassDeviceGate = new();
    private static bool UsesSystemAudioRoute => OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();
    private static bool _bassDeviceConfigurationApplied;
    private static int _actualSystemDefaultDeviceId = Bass.DefaultDevice;
    private static int _preferredOutputDeviceId = Bass.DefaultDevice;

    private readonly DSPProcedure _outputLimiterProc;
    private readonly DSPProcedure _stereoDspProc;
    private readonly PlayerRuntimeState _state = new();
    private int _activeStopCount;
    private volatile string _activeStopStage = "Idle";

    public string ActiveStopStage => _activeStopStage;

    private int ChorusHandle
    {
        get => _state.ChorusHandle;
        set => _state.ChorusHandle = value;
    }

    private float ChorusMix
    {
        get => _state.ChorusMix;
        set => _state.ChorusMix = value;
    }

    private float[] CurrentEq
    {
        get => _state.CurrentEQ;
        set => _state.CurrentEQ = value;
    }

    private int EchoHandle
    {
        get => _state.EchoHandle;
        set => _state.EchoHandle = value;
    }

    private float EchoMix
    {
        get => _state.EchoMix;
        set => _state.EchoMix = value;
    }

    private SyncProcedure? EndSyncProc
    {
        get => _state.EndSyncProc;
        set => _state.EndSyncProc = value;
    }

    private SyncProcedure? DeviceFailSyncProc
    {
        get => _state.DeviceFailSyncProc;
        set => _state.DeviceFailSyncProc = value;
    }

    private int EndSyncHandle
    {
        get => _state.EndSyncHandle;
        set => _state.EndSyncHandle = value;
    }

    private int DeviceFailSyncHandle
    {
        get => _state.DeviceFailSyncHandle;
        set => _state.DeviceFailSyncHandle = value;
    }

    private int HighShelfHandle
    {
        get => _state.HighShelfHandle;
        set => _state.HighShelfHandle = value;
    }

    private int LowPassHandle
    {
        get => _state.LowPassHandle;
        set => _state.LowPassHandle = value;
    }

    private int LimiterDspHandle
    {
        get => _state.LimiterDspHandle;
        set => _state.LimiterDspHandle = value;
    }

    private int PeakEqHandle
    {
        get => _state.PeakEqHandle;
        set => _state.PeakEqHandle = value;
    }

    private float PlaybackSpeed
    {
        get => _state.PlaybackSpeed;
        set => _state.PlaybackSpeed = value;
    }

    private float TransitionGain
    {
        get => _state.TransitionGain;
        set => _state.TransitionGain = value;
    }

    public float FadeGain => _state.FadeGain;

    public bool PauseOnOutputDeviceDisconnect
    {
        get => _state.PauseOnOutputDeviceDisconnect;
        set => _state.PauseOnOutputDeviceDisconnect = value;
    }

    private float TransitionToneDepth
    {
        get => _state.TransitionToneDepth;
        set => _state.TransitionToneDepth = value;
    }

    private int ReverbHandle
    {
        get => _state.ReverbHandle;
        set => _state.ReverbHandle = value;
    }

    private float ReverbAmount
    {
        get => _state.ReverbAmount;
        set => _state.ReverbAmount = value;
    }

    private float ReverbTimeMs
    {
        get => _state.ReverbTimeMs;
        set => _state.ReverbTimeMs = value;
    }

    private int StereoDspHandle
    {
        get => _state.StereoDspHandle;
        set => _state.StereoDspHandle = value;
    }

    private float StereoWidth
    {
        get => _state.StereoWidth;
        set => _state.StereoWidth = value;
    }

    private int Stream
    {
        get => _state.Stream;
        set => _state.Stream = value;
    }

    private int SourceStream
    {
        get => _state.SourceStream;
        set => _state.SourceStream = value;
    }

    private IDisposable? StreamSourceOwner
    {
        get => _state.StreamSourceOwner;
        set => _state.StreamSourceOwner = value;
    }

    private bool SurroundEnabled
    {
        get => _state.SurroundEnabled;
        set => _state.SurroundEnabled = value;
    }

    private float UserVolume
    {
        get => _state.UserVolume;
        set => _state.UserVolume = value;
    }

    private float VolumeNormalizationGain
    {
        get => _state.VolumeNormalizationGain;
        set => _state.VolumeNormalizationGain = value;
    }

    static SimpleAudioPlayer()
    {
        if (!OperatingSystem.IsIOS()) return;

        foreach (var assembly in new[] { typeof(Bass).Assembly, typeof(BassFx).Assembly, typeof(BassLoud).Assembly })
        {
            try
            {
                NativeLibrary.SetDllImportResolver(assembly, static (name, _, _) =>
                    name is "bass" or "bass_fx" or "bassloud"
                        ? NativeLibrary.Load(IosFrameworkPath(name)) : IntPtr.Zero);
            }
            catch (InvalidOperationException)
            {
                // A host may already own the assembly's single resolver.
            }
        }
    }

    private static string IosFrameworkPath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Frameworks", $"{name}.framework", name);

    public SimpleAudioPlayer()
    {
        _outputLimiterProc = OutputLimiterDSP;
        _stereoDspProc = StereoEnhancerDSP;
    }

    public event Action? PlaybackEnded;
    public event Action? OutputDeviceDisconnectedPaused;

    public static void Initialize(int preferredDeviceId = Bass.DefaultDevice)
    {
        lock (BassDeviceGate)
        {
            if (OperatingSystem.IsIOS())
            {
                // BASS_IOS_SESSION_DISABLE: the host manages AVAudioSession and interruptions.
                Bass.Configure(Configuration.IOSSession, 0x10);
            }
            ConfigureBassDeviceEnumeration();
            if (UsesSystemAudioRoute)
                preferredDeviceId = Bass.DefaultDevice;
            _preferredOutputDeviceId = preferredDeviceId;

            if (!TryInitializeOutputDevice(preferredDeviceId, out _))
            {
                _preferredOutputDeviceId = Bass.DefaultDevice;
                TryInitializeOutputDevice(Bass.DefaultDevice, out _);
            }

            TryLoadBassPlugin("bassflac");
            TryLoadBassPlugin("bassdsd");
            TryLoadBassPlugin("basswebm");
            TryLoadBassPlugin("bassape");
            var usesSystemAacDecoder = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ||
                                       OperatingSystem.IsMacOS() ||
                                       (OperatingSystem.IsWindows() &&
                                        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture ==
                                        System.Runtime.InteropServices.Architecture.Arm64);
            if (!usesSystemAacDecoder)
            {
                TryLoadBassPlugin("bass_aac");
            }

            try
            {
                _ = BassFx.Version;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BASS_FX Load Error] {ex.Message}");
            }

            try
            {
                _ = BassLoud.Version;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BASS_LOUD Load Error] {ex.Message}");
            }

            Bass.Configure(Configuration.NetBufferLength, NetworkBufferLengthMilliseconds);
            Bass.Configure(Configuration.NetPreBuffer, NetworkPreBufferPercentage);
            Bass.Configure(Configuration.NetReadTimeOut, NetworkReadTimeoutMilliseconds);
        }
    }

    public static IReadOnlyList<AudioOutputDevice> GetOutputDevices()
    {
        if (UsesSystemAudioRoute)
            return [AudioOutputDevice.SystemDefault];

        lock (BassDeviceGate)
        {
            ConfigureBassDeviceEnumeration();

            var devices = new List<AudioOutputDevice> { AudioOutputDevice.SystemDefault };
            for (var deviceId = 1; Bass.GetDeviceInfo(deviceId, out var info); deviceId++)
            {
                if (!info.IsEnabled || info.IsLoopback || IsBassDefaultDeviceEntry(deviceId, info))
                {
                    continue;
                }

                devices.Add(new AudioOutputDevice(
                    deviceId,
                    string.IsNullOrWhiteSpace(info.Name) ? $"输出设备 {deviceId}" : info.Name,
                    info.Driver,
                    false));
            }

            return devices;
        }
    }

    public static bool IsOutputDeviceAvailable(int deviceId)
    {
        if (deviceId == Bass.DefaultDevice)
        {
            return true;
        }

        if (UsesSystemAudioRoute)
            return false;

        lock (BassDeviceGate)
        {
            ConfigureBassDeviceEnumeration();
            return Bass.GetDeviceInfo(deviceId, out var info) &&
                   info.IsEnabled &&
                   !info.IsLoopback &&
                   !IsBassDefaultDeviceEntry(deviceId, info);
        }
    }

    public bool IsPlaying => GetPlaybackState() == PlaybackState.Playing;

    public bool IsPaused => GetPlaybackState() == PlaybackState.Paused;

    public bool IsStopped => GetPlaybackState() == PlaybackState.Stopped;

    public bool IsStalled =>
        GetPlaybackState() == PlaybackState.Stalled ||
        (SourceStream != 0 && SourceStream != Stream && Bass.ChannelIsActive(SourceStream) == PlaybackState.Stalled);

    public AudioChannelMode ChannelMode => _state.ChannelMode;

    public int SourceChannelCount => _state.SourceChannelCount;

    public int OutputChannelCount => _state.OutputChannelCount;

    public string SourceChannelLayoutName => _state.SourceChannelLayoutName;

    public string OutputChannelLayoutName => _state.OutputChannelLayoutName;

    public static int GetCurrentOutputDeviceSpeakerCount()
    {
        lock (BassDeviceGate)
        {
            if (IsAsioSupported && _selectedAsioOutput != null)
            {
                return AsioOutput.OutputChannels;
            }

            if (Bass.GetInfo(out var info) && info.SpeakerCount > 0)
            {
                return info.SpeakerCount;
            }

            return 2;
        }
    }

    internal static bool TryInitializeOutputDevice(int requestedDeviceId, out int actualDeviceId)
    {
        if (UsesSystemAudioRoute)
        {
            // The OS selects the route. Reuse it across loads and worker threads.
            if (!Bass.GetInfo(out _) && !Bass.Init(-1, 44100, DeviceInitFlags.Default, IntPtr.Zero)
                && Bass.LastError != Errors.Already)
            {
                Console.WriteLine($"[BASS Init Error] system output, error={Bass.LastError}");
                actualDeviceId = Bass.DefaultDevice;
                return false;
            }

            actualDeviceId = Bass.CurrentDevice;
            return actualDeviceId != Bass.DefaultDevice;
        }

        actualDeviceId = requestedDeviceId;
        var deviceId = ResolveOutputDeviceId(requestedDeviceId);

        if (deviceId != Bass.DefaultDevice &&
            (!Bass.GetDeviceInfo(deviceId, out var info) || !info.IsEnabled || info.IsLoopback))
        {
            Console.WriteLine($"[BASS Device Error] output device {requestedDeviceId} is not available");
            return false;
        }

        var isInitialized = deviceId != Bass.DefaultDevice &&
                            Bass.GetDeviceInfo(deviceId, out var deviceInfo) &&
                            deviceInfo.IsInitialized;
        if (!isInitialized)
        {
            if (!Bass.Init(deviceId, 44100, DeviceInitFlags.Default, IntPtr.Zero))
            {
                Console.WriteLine($"[BASS Init Error] device={requestedDeviceId}, error={Bass.LastError}");
                return false;
            }
        }
        else
        {
            Bass.CurrentDevice = deviceId;
        }

        actualDeviceId = Bass.CurrentDevice;
        if (requestedDeviceId == Bass.DefaultDevice)
        {
            _actualSystemDefaultDeviceId = actualDeviceId;
        }

        return actualDeviceId != Bass.DefaultDevice;
    }

    private static void ConfigureBassDeviceEnumeration()
    {
        if (UsesSystemAudioRoute || _bassDeviceConfigurationApplied)
        {
            return;
        }

        // Windows/macOS/Linux 均启用 Default 虚拟设备，使播放流自动跟随系统默认输出切换（如蓝牙耳机插拔/重连）。
        Bass.Configure(Configuration.IncludeDefaultDevice, true);
        if (OperatingSystem.IsWindows())
        {
            Bass.Configure(Configuration.UnicodeDeviceInformation, true);
        }

        _bassDeviceConfigurationApplied = true;
    }

    private static bool IsBassDefaultDeviceEntry(int deviceId, DeviceInfo info)
    {
        return deviceId == 1 &&
               info.IsDefault &&
               string.Equals(info.Name, "Default", StringComparison.OrdinalIgnoreCase);
    }

    private static int ResolveOutputDeviceId(int requestedDeviceId)
    {
        if (requestedDeviceId != Bass.DefaultDevice)
        {
            return requestedDeviceId;
        }

        var defaultEntryDeviceId = FindBassDefaultDeviceEntry();
        if (defaultEntryDeviceId > 0)
        {
            return defaultEntryDeviceId;
        }

        return _actualSystemDefaultDeviceId > 0 ? _actualSystemDefaultDeviceId : Bass.DefaultDevice;
    }

    private static int FindBassDefaultDeviceEntry()
    {
        for (var deviceId = 1; Bass.GetDeviceInfo(deviceId, out var info); deviceId++)
        {
            if (IsBassDefaultDeviceEntry(deviceId, info))
            {
                return deviceId;
            }
        }

        return Bass.DefaultDevice;
    }

    private static void TryLoadBassPlugin(string baseName)
    {
        var pluginName = GetBassPluginName(baseName);
        try
        {
            if (Bass.PluginLoad(pluginName) == 0 && Bass.LastError != Errors.Already)
                Console.WriteLine($"[BASS] Optional plugin {pluginName} unavailable: {Bass.LastError}");
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or
                                   EntryPointNotFoundException or FileLoadException or FileNotFoundException)
        {
            Console.WriteLine($"[BASS] Optional plugin {pluginName} unavailable: {ex.Message}");
        }
    }
}
