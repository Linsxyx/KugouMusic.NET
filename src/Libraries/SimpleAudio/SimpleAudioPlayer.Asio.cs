using ManagedBass;

namespace SimpleAudio;

public partial class SimpleAudioPlayer
{
    private static readonly Dictionary<string, AsioOutput> AsioOutputs = [];
    private static AsioOutput? _selectedAsioOutput;

    public static bool IsAsioSupported => AsioOutput.IsSupported;

    public static string? ActiveAsioDeviceKey
    {
        get
        {
            lock (BassDeviceGate)
                return _selectedAsioOutput?.Device.Key;
        }
    }

    public static IReadOnlyList<AsioOutputDevice> GetAsioOutputDevices(out string? error)
    {
        lock (BassDeviceGate)
            return AsioOutput.GetDevices(out error);
    }

    public static bool SetAsioOutputDevice(string? deviceKey, out string? error)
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

    private static void ReleaseUnusedAsioOutput(AsioOutput output)
    {
        if (output == _selectedAsioOutput || output.SourceCount != 0 || output.IsControlPanelOpen)
            return;

        AsioOutputs.Remove(output.Device.Key);
        output.Close();
    }

    private PlaybackState GetPlaybackState()
    {
        var stream = Stream;
        if (stream == 0)
            return PlaybackState.Stopped;

        return _state.AsioOutput != null
            ? AsioOutput.GetState(stream)
            : Bass.ChannelIsActive(stream);
    }

    private void SetStreamPosition(int stream, long position)
    {
        if (_state.AsioOutput != null)
            AsioOutput.SetPosition(stream, position);
        else
            Bass.ChannelSetPosition(stream, position);
    }
}
