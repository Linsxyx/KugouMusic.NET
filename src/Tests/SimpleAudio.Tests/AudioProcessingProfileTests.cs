using System.Runtime.CompilerServices;
using ManagedBass;
using Xunit;

namespace SimpleAudio.Tests;

[Collection("BASS")]
public sealed class AudioProcessingProfileTests : IDisposable
{
    public AudioProcessingProfileTests() => SimpleAudioPlayer.Initialize(0);

    [Fact]
    public void Profile_WithHelpers_ClampValuesAndKeepEqImmutable()
    {
        var rawEq = new float[] { 6f, 4f, 2f, 0f, -1f, -2f, 1f, 3f, 5f, 7f };
        var profile = AudioProcessingProfile.Default
            .WithEq(rawEq)
            .WithSurround(true)
            .WithPlaybackSpeed(9.0f)
            .WithVolume(2.5f)
            .WithVolumeNormalization(true)
            .WithChannelMode(AudioChannelMode.HeadphoneSpatial);

        // Mutating the caller's array must not mutate the immutable profile.
        rawEq[0] = -99f;

        Assert.Equal(6f, profile.EqGains[0]);
        Assert.True(profile.SurroundEnabled);
        Assert.Equal(SimpleAudioPlayer.LiveHouseStereoWidth, profile.StereoWidth);
        Assert.Equal(SimpleAudioPlayer.LiveHouseReverbAmount, profile.ReverbAmount);
        Assert.Equal(SimpleAudioPlayer.LiveHouseReverbTimeMs, profile.ReverbTimeMs);
        Assert.Equal(SimpleAudioPlayer.LiveHouseChorusMix, profile.ChorusMix);
        Assert.Equal(SimpleAudioPlayer.LiveHouseEchoMix, profile.EchoMix);
        Assert.Equal(AudioProcessingProfile.MaxPlaybackSpeed, profile.PlaybackSpeed);
        Assert.Equal(1.0f, profile.Volume);
        Assert.True(profile.VolumeNormalizationEnabled);
        Assert.Equal(AudioChannelMode.HeadphoneSpatial, profile.ChannelMode);

        // Clearing all spatial parameters turns SurroundEnabled off.
        var cleared = profile.WithSpatial(stereoWidth: 0f, reverbAmount: 0f, chorusMix: 0f, echoMix: 0f);
        Assert.False(cleared.SurroundEnabled);
        Assert.False(cleared.HasAnySpatialEffect);

        // Invalid EQ array length is ignored.
        var unchanged = cleared.WithEq([1f, 2f]);
        Assert.Equal(cleared.EqGains, unchanged.EqGains);
    }

    [Fact]
    public void DualTrack_ApplyProcessingProfile_PropagatesToBothDecksAndPreservesOnLoad()
    {
        using var player = new DualTrackAudioPlayer();
        var eq = new float[] { 3f, 2f, 1f, 0f, 0f, 0f, 1f, 2f, 3f, 4f };
        var profile = AudioProcessingProfile.Default
            .WithEq(eq)
            .WithSurround(true)
            .WithPlaybackSpeed(1.25f)
            .WithVolume(0.6f)
            .WithVolumeNormalization(true)
            .WithChannelMode(AudioChannelMode.ForceStereo);

        player.ApplyProcessingProfile(profile);

        Assert.Equal(profile, player.ProcessingProfile);
        Assert.Equal(AudioChannelMode.ForceStereo, player.ChannelMode);
        Assert.Equal(1.25f, player.GetPlaybackSpeed());

        var wave = SilentWave();
        Assert.True(player.Load(wave, wave.Length, "profile.wav"), player.LastErrorDetail);

        var active = ActiveDeck(player);
        var standby = StandbyDeck(player);
        Assert.Equal(0.6f, UserVolume(active));
        Assert.Equal(0.6f, UserVolume(standby));
        Assert.Equal(SimpleAudioPlayer.LiveHouseChorusMix, ChorusMix(active));
        Assert.Equal(SimpleAudioPlayer.LiveHouseEchoMix, EchoMix(active));
        Assert.Equal(AudioChannelMode.ForceStereo, active.ChannelMode);
        Assert.Equal(AudioChannelMode.ForceStereo, standby.ChannelMode);
    }

    [Fact]
    public void DualTrack_SetVolumeAndEqDuringCrossfade_SyncsAllDecksWithoutAbortingCrossfade()
    {
        using var player = new DualTrackAudioPlayer();
        var first = SilentWave();
        var second = SilentWave();
        Assert.True(player.Load(first, first.Length, "first.wav"));
        var outgoing = ActiveDeck(player);
        Assert.True(player.Play());
        Assert.True(player.PrepareNext(second, second.Length, "second.wav"));
        Assert.True(player.StartCrossfade(TransitionProfile.Default));

        var incoming = ActiveDeck(player);
        Assert.True(player.IsCrossfading);
        Assert.NotSame(outgoing, incoming);

        var customEq = new float[] { 2f, 1f, 0f, 0f, 0f, 0f, 0f, 1f, 2f, 3f };
        player.SetVolume(0.45f);
        player.SetEQ(customEq);

        Assert.True(player.IsCrossfading);
        Assert.Equal(0.45f, UserVolume(incoming));
        Assert.Equal(0.45f, UserVolume(outgoing));
        Assert.Equal(3f, CurrentEq(incoming)[9]);
        Assert.Equal(3f, CurrentEq(outgoing)[9]);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeDeck")]
    private static extern ref SimpleAudioPlayer ActiveDeck(DualTrackAudioPlayer player);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_standbyDeck")]
    private static extern ref SimpleAudioPlayer StandbyDeck(DualTrackAudioPlayer player);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_UserVolume")]
    private static extern float UserVolume(SimpleAudioPlayer player);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ChorusMix")]
    private static extern float ChorusMix(SimpleAudioPlayer player);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_EchoMix")]
    private static extern float EchoMix(SimpleAudioPlayer player);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_CurrentEq")]
    private static extern float[] CurrentEq(SimpleAudioPlayer player);

    private static MemoryStream SilentWave()
    {
        const int sampleRate = 44100;
        const int bytes = sampleRate * 2 * sizeof(float) * 5;
        var header = WaveHeaderBuilder.CreateFloatWaveHeader(sampleRate, AudioChannelLayout.Stereo, bytes);
        var wave = new byte[header.Length + bytes];
        header.CopyTo(wave, 0);
        return new MemoryStream(wave, writable: false);
    }

    public void Dispose()
    {
        SimpleAudioPlayer.Free();
        if (Bass.GetDeviceInfo(0, out var info) && info.IsInitialized)
        {
            Bass.CurrentDevice = 0;
            Bass.Free();
        }
    }
}
