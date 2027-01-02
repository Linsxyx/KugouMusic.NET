using KaMusic.Cli.Models;
using SimpleAudio;

namespace KaMusic.Cli.Tests;

public sealed class TerminalAudioSettingsTests
{
    [Fact]
    public void PlaybackSpeed_CyclesStepsAndPersists()
    {
        using var test = new TerminalTestContext();
        Assert.Equal(1.0f, test.Playback.PlaybackSpeed);

        test.Playback.CyclePlaybackSpeed(1);
        Assert.Equal(1.15f, test.Playback.PlaybackSpeed);
        Assert.Equal(1.15f, test.Settings.PlaybackSpeed);

        test.Playback.CyclePlaybackSpeed(-1);
        Assert.Equal(1.0f, test.Playback.PlaybackSpeed);

        test.Playback.CyclePlaybackSpeed(-1);
        Assert.Equal(0.85f, test.Playback.PlaybackSpeed);
    }

    [Fact]
    public void VolumeNormalization_TogglesAndShowsRgBadgeInSnapshot()
    {
        using var test = new TerminalTestContext();
        Assert.False(test.Playback.EnableVolumeNormalization);
        Assert.DoesNotContain("RG", test.Playback.GetSnapshot().AudioInfoText, StringComparison.Ordinal);

        test.Playback.ToggleVolumeNormalization();
        Assert.True(test.Playback.EnableVolumeNormalization);
        Assert.True(test.Settings.EnableVolumeNormalization);
        Assert.Contains("RG", test.Playback.GetSnapshot().AudioInfoText, StringComparison.Ordinal);
    }

    [Fact]
    public void EqPreset_CyclesCurves_AndManualBandEditSwitchesToCustom()
    {
        using var test = new TerminalTestContext();
        Assert.Equal(TerminalEqualizerPresets.FlatName, test.Playback.EqPreset);

        test.Playback.CycleEqPreset(1);
        Assert.Equal("流行", test.Playback.EqPreset);
        Assert.Equal(TerminalEqualizerPresets.GetGains("流行"), test.Playback.EqGains);

        test.Playback.SetEqBand(0, 1.0f);
        Assert.Equal(TerminalEqualizerPresets.CustomName, test.Playback.EqPreset);
        Assert.Equal(-1.0f, test.Playback.EqGains[0]);

        test.Playback.CycleEqPreset(1);
        Assert.Equal(TerminalEqualizerPresets.FlatName, test.Playback.EqPreset);
        Assert.All(test.Playback.EqGains, gain => Assert.Equal(0f, gain));
    }

    [Fact]
    public void OutputDevice_CyclesAvailableDevices_AndFallsBackWhenSwitchFails()
    {
        using var test = new TerminalTestContext();
        AudioOutputDevice[] devices =
        [
            AudioOutputDevice.SystemDefault,
            new AudioOutputDevice(2, "USB DAC", "coreaudio", false),
            new AudioOutputDevice(3, "Broken Sink", "coreaudio", false)
        ];

        var switchedIds = new List<int>();
        test.Playback.OutputDeviceEnumeratorForTest = () => devices;
        test.Playback.SetOutputDeviceOverrideForTest = id =>
        {
            switchedIds.Add(id);
            return id != 3;
        };

        Assert.True(test.Playback.CycleOutputDevice(1));
        Assert.Equal(2, test.Playback.OutputDeviceId);
        Assert.Equal("USB DAC", test.Playback.GetCurrentOutputDeviceName());

        Assert.False(test.Playback.CycleOutputDevice(1));
        Assert.Equal(AudioOutputDevice.SystemDefault.DeviceId, test.Playback.OutputDeviceId);
        Assert.Equal(AudioOutputDevice.SystemDefault.Name, test.Playback.GetCurrentOutputDeviceName());
        Assert.Equal([2, 3, AudioOutputDevice.SystemDefault.DeviceId], switchedIds);
    }
}
