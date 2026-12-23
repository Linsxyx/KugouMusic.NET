using System.Runtime.InteropServices;
using Xunit;

namespace SimpleAudio.Tests;

[Collection("BASS")]
public sealed class AsioOutputTests : IDisposable
{
    public AsioOutputTests() => SimpleAudioPlayer.Initialize(0);

    [Fact]
    public void AsioOutputDevice_KeyCombinesNameAndDriverPath()
    {
        var device = new AsioOutputDevice(2, "Focusrite USB ASIO", @"C:\Drivers\focusrite.dll");
        Assert.Equal(@"Focusrite USB ASIO|C:\Drivers\focusrite.dll", device.Key);
    }

    [Fact]
    public void UnsupportedPlatform_AsioApisFailGracefullyWithoutNativeErrors()
    {
        var expectedSupported = OperatingSystem.IsWindows() &&
                                RuntimeInformation.ProcessArchitecture == Architecture.X64;
        Assert.Equal(expectedSupported, SimpleAudioPlayer.IsAsioSupported);

        if (expectedSupported)
            return;

        Assert.Null(SimpleAudioPlayer.ActiveAsioDeviceKey);

        var devices = SimpleAudioPlayer.GetAsioOutputDevices(out var devicesError);
        Assert.Empty(devices);
        Assert.False(string.IsNullOrWhiteSpace(devicesError));

        Assert.True(SimpleAudioPlayer.SetAsioOutputDevice(null, out var disableError));
        Assert.Null(disableError);

        Assert.False(SimpleAudioPlayer.SetAsioOutputDevice("Fake|fake.dll", out var enableError));
        Assert.False(string.IsNullOrWhiteSpace(enableError));

        Assert.False(SimpleAudioPlayer.OpenAsioControlPanel(out var panelError));
        Assert.False(string.IsNullOrWhiteSpace(panelError));

        Assert.Null(SimpleAudioPlayer.ActiveAsioDeviceKey);
    }

    [Fact]
    public void DualTrackAudioPlayer_TracksActiveNormalizationGain()
    {
        using var player = new DualTrackAudioPlayer();
        var wave = SilentWave();
        Assert.True(player.Load(wave, wave.Length, "norm.wav", normalizationGain: 0.72f), player.LastErrorDetail);
        Assert.Equal(0.72f, player.ActiveNormalizationGain, precision: 3);

        player.SetActiveNormalizationGain(0.85f);
        Assert.Equal(0.85f, player.ActiveNormalizationGain, precision: 3);

        player.Stop();
        Assert.Equal(1.0f, player.ActiveNormalizationGain, precision: 3);
    }

    private static MemoryStream SilentWave()
    {
        const int sampleRate = 44100;
        const int bytes = sampleRate * 2 * sizeof(float);
        var header = WaveHeaderBuilder.CreateFloatWaveHeader(sampleRate, AudioChannelLayout.Stereo, bytes);
        var wave = new byte[header.Length + bytes];
        header.CopyTo(wave, 0);
        return new MemoryStream(wave, writable: false);
    }

    public void Dispose()
    {
        SimpleAudioPlayer.Free();
    }
}
