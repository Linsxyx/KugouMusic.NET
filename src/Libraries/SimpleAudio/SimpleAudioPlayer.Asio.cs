using System.Runtime.Versioning;
using ManagedBass;

namespace SimpleAudio;

public partial class SimpleAudioPlayer
{
    private static readonly Dictionary<string, AsioOutput> AsioOutputs = [];
    private static AsioOutput? _selectedAsioOutput;

    [SupportedOSPlatformGuard("windows")]
    public static bool IsAsioSupported => AsioOutput.IsSupported;

    public static string? ActiveAsioDeviceKey
    {
        get
        {
            if (!IsAsioSupported)
                return null;

            lock (BassDeviceGate)
                return _selectedAsioOutput?.Device.Key;
        }
    }

    public static IReadOnlyList<AsioOutputDevice> GetAsioOutputDevices(out string? error)
    {
        if (!IsAsioSupported)
        {
            error = "ASIO 输出需要 Windows x64 版播放器。";
            return [];
        }

        lock (BassDeviceGate)
            return AsioOutput.GetDevices(out error);
    }

    public static bool SetAsioOutputDevice(string? deviceKey, out string? error)
    {
        if (!OperatingSystem.IsWindows() || !IsAsioSupported)
        {
            if (deviceKey == null)
            {
                error = null;
                return true;
            }

            error = "ASIO 输出需要 Windows x64 版播放器。";
            return false;
        }

        return SetAsioOutputDeviceWindows(deviceKey, out error);
    }

    [SupportedOSPlatform("windows")]
    private static bool SetAsioOutputDeviceWindows(string? deviceKey, out string? error)
    {
        lock (BassDeviceGate)
        {
            error = null;
            var previous = _selectedAsioOutput;
            if (previous?.Device.Key == deviceKey)
                return true;

            AsioOutput? output = null;
            if (deviceKey != null && !AsioOutputs.TryGetValue(deviceKey, out output))
            {
                var device = AsioOutput.GetDevices(out error).FirstOrDefault(candidate => candidate.Key == deviceKey);
                if (device == null)
                {
                    error ??= "所选 ASIO 驱动不可用。";
                    return false;
                }

                var previousBassDevice = Bass.CurrentDevice;
                try
                {
                    if (!TryInitializeOutputDevice(0, out _))
                    {
                        error = $"初始化 BASS 解码设备失败（{Bass.LastError}）。";
                        return false;
                    }

                    output = AsioOutput.Open(device, out error);
                }
                finally
                {
                    if (previousBassDevice >= 0)
                        Bass.CurrentDevice = previousBassDevice;
                }

                if (output == null)
                    return false;

                AsioOutputs.Add(deviceKey, output);
            }

            // The old device keeps rendering until the existing decks release their sources.
            _selectedAsioOutput = output;
            if (previous != null)
                ReleaseUnusedAsioOutput(previous);

            return true;
        }
    }

    public static bool OpenAsioControlPanel(out string? error)
    {
        if (!OperatingSystem.IsWindows() || !IsAsioSupported)
        {
            error = "ASIO 输出需要 Windows x64 版播放器。";
            return false;
        }

        return OpenAsioControlPanelWindows(out error);
    }

    [SupportedOSPlatform("windows")]
    private static bool OpenAsioControlPanelWindows(out string? error)
    {
        AsioOutput output;
        lock (BassDeviceGate)
        {
            if (_selectedAsioOutput == null)
            {
                error = "请先启用 ASIO 输出。";
                return false;
            }

            output = _selectedAsioOutput;
            if (output.IsControlPanelOpen)
            {
                error = "ASIO 驱动控制面板已打开。";
                return false;
            }

            output.IsControlPanelOpen = true;
        }

        try
        {
            return output.OpenControlPanel(out error);
        }
        finally
        {
            lock (BassDeviceGate)
            {
                output.IsControlPanelOpen = false;
                ReleaseUnusedAsioOutput(output);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ReleaseUnusedAsioOutput(AsioOutput output)
    {
        if (output == _selectedAsioOutput || output.SourceCount != 0 || output.IsControlPanelOpen)
            return;

        AsioOutputs.Remove(output.Device.Key);
        output.Close();
    }

    private static void ReleaseAllAsioOutputsLocked()
    {
        if (!OperatingSystem.IsWindows() || !IsAsioSupported)
            return;

        _selectedAsioOutput = null;
        if (AsioOutputs.Count == 0)
            return;

        foreach (var output in AsioOutputs.Values.ToArray())
        {
            AsioOutputs.Remove(output.Device.Key);
            try
            {
                output.Close();
            }
            catch
            {
                // Best-effort shutdown; process exit will release any remaining native handles.
            }
        }
    }

    private PlaybackState GetPlaybackState()
    {
        var playback = _state.Playback;
        if (playback == null)
            return PlaybackState.Stopped;

        return playback.AsioOutput != null && OperatingSystem.IsWindows()
            ? AsioOutput.GetState(playback.Channel)
            : Bass.ChannelIsActive(playback.Channel);
    }

    private static bool SetStreamPosition(StreamPlayback playback, long position)
    {
        return playback.AsioOutput != null && OperatingSystem.IsWindows()
            ? AsioOutput.SetPosition(playback.Channel, position)
            : Bass.ChannelSetPosition(playback.Channel, position);
    }

    private static long GetStreamPosition(StreamPlayback playback)
    {
        return playback.AsioOutput != null && OperatingSystem.IsWindows()
            ? AsioOutput.GetPosition(playback.Channel)
            : Bass.ChannelGetPosition(playback.Channel);
    }
}
