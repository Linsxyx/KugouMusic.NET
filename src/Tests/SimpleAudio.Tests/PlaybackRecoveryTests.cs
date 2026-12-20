using System.Runtime.CompilerServices;
using ManagedBass;
using Xunit;

namespace SimpleAudio.Tests;

[Collection("BASS")]
public sealed class PlaybackRecoveryTests : IDisposable
{
    public PlaybackRecoveryTests() => SimpleAudioPlayer.Initialize(0);

    [Theory]
    [InlineData(1.0, 1.7, 1f)]
    [InlineData(4.3, 5.0, 1f)]
    [InlineData(0.0, 1.2, 1.5f)]
    public async Task SegmentLoopsWithoutEndingAndCanBeCleared(double start, double end, float speed)
    {
        using var player = new SimpleAudioPlayer();
        var wave = SilentWave();
        var ended = 0;
        player.PlaybackEnded += () => Interlocked.Increment(ref ended);
        Assert.True(player.Load(wave, wave.Length, "loop.wav", useUnbuffered: true));
        player.SetPlaybackSpeed(speed);
        Assert.False(player.SetSegmentLoop(TimeSpan.FromSeconds(end), TimeSpan.FromSeconds(start)));
        Assert.True(player.Play());
        Assert.True(SpinWait.SpinUntil(() => player.GetPosition().TotalSeconds > 0.1, TimeSpan.FromSeconds(2)));
        Assert.True(player.SetSegmentLoop(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end)));
        player.SetPosition(TimeSpan.FromSeconds(start));

        var wraps = 0;
        var last = start;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (wraps < 2 && watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(20);
            var position = player.GetPosition().TotalSeconds;
            if (last - position > 0.25)
                wraps++;
            last = position;
            Assert.InRange(position, start - 0.1, end + 0.1);
        }
        Assert.Equal(2, wraps);
        Assert.Equal(0, ended);
        player.ClearSegmentLoop();
        player.SetPosition(player.GetPosition());
        Assert.False(player.HasSegmentLoop);
        Assert.True(SpinWait.SpinUntil(() => player.GetPosition().TotalSeconds > end || ended == 1,
            TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task NaturalEnd_BlocksRecoveryUntilSeekOrReload()
    {
        using var player = new SimpleAudioPlayer();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackEnded += () => ended.TrySetResult();
        var wave = SilentWave();
        // The immediate seek must not race BASS filling a download buffer.
        Assert.True(player.Load(wave, wave.Length, "silence.wav", useUnbuffered: true), player.LastErrorDetail);
        player.SetPosition(0.95);
        Assert.InRange(player.GetPosition().TotalSeconds, 4.74, 4.76);
        Assert.True(player.Play(), player.LastErrorDetail);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(player.TryRecoverPlayback(resumePlayback: true));
        Assert.False(player.TryRecoverActivePlayback());
        Assert.True(player.IsStopped);
        player.SetPosition(TimeSpan.Zero);
        Assert.True(player.TryRecoverPlayback(resumePlayback: true));
        Assert.True(SpinWait.SpinUntil(() => player.IsPlaying, TimeSpan.FromSeconds(2)));

        player.Stop();
        Assert.False(player.TryRecoverPlayback());
        var next = SilentWave();
        Assert.True(player.Load(next, next.Length, "next.wav"), player.LastErrorDetail);
        Assert.True(player.Play());
        Assert.True(player.TryRecoverActivePlayback());
    }

    [Fact]
    public void InterruptedStream_CanRecoverAutomatically_ButPauseRequiresExplicitResume()
    {
        using var player = new SimpleAudioPlayer();
        var wave = SilentWave();
        Assert.True(player.Load(wave, wave.Length, "silence.wav"), player.LastErrorDetail);
        Assert.False(player.TryRecoverActivePlayback());
        Assert.True(player.Play());
        Assert.True(Bass.ChannelStop(GetStream(player)));
        Assert.True(player.IsStopped);
        Assert.True(player.TryRecoverActivePlayback());
        Assert.True(SpinWait.SpinUntil(() => player.IsPlaying, TimeSpan.FromSeconds(2)));

        player.Pause();
        Assert.False(player.TryRecoverActivePlayback());
        Assert.True(player.TryRecoverPlayback(resumePlayback: false));
        Assert.True(player.IsPaused);
        Assert.True(player.TryRecoverPlayback(resumePlayback: true));
        Assert.True(SpinWait.SpinUntil(() => player.IsPlaying, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Crossfade_RecoveryAndResumeLeaveFinishedOutgoingDeckStopped()
    {
        using var player = new DualTrackAudioPlayer();
        var first = SilentWave();
        var second = SilentWave();
        Assert.True(player.Load(first, first.Length, "first.wav", useUnbuffered: true));
        var outgoing = ActiveDeck(player);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        outgoing.PlaybackEnded += () => ended.TrySetResult();
        var activeEnded = false;
        player.PlaybackEnded += () => activeEnded = true;
        Assert.True(player.Play());
        Assert.True(player.PrepareNext(second, second.Length, "second.wav"));
        Assert.True(player.StartCrossfade(TransitionProfile.Default));
        outgoing.SetPosition(0.95);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(activeEnded);
        Assert.True(player.IsCrossfading);
        Assert.True(player.TryRecoverPlayback());
        Assert.True(outgoing.IsStopped);
        player.Pause();
        Assert.True(player.Play());
        Assert.True(outgoing.IsStopped);
        Assert.True(SpinWait.SpinUntil(() => player.IsPlaying, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void SilentHandoffWithUnknownIntroPreservesSpatialEffects()
    {
        using var player = new DualTrackAudioPlayer();
        var first = SilentWave();
        var second = SilentWave();
        player.SetSurround(true);
        Assert.True(player.Load(first, first.Length, "first.wav"));
        var outgoing = ActiveDeck(player);
        Assert.True(player.Play());
        Assert.True(player.PrepareNext(second, second.Length, "second.wav"));
        Assert.True(player.StartCrossfade(TransitionProfile.Default with
        {
            IsSilentHandoff = true, ProtectedEntryPositionSec = 0, SustainedIntroRms = null,
            IncomingReverbAmount = 0, StereoWidth = 0
        }));

        var incoming = ActiveDeck(player);
        Assert.Equal(0f, TransitionGain(outgoing));
        Assert.Equal(SimpleAudioPlayer.LiveHouseReverbAmount, ReverbAmount(incoming));
        Assert.Equal(SimpleAudioPlayer.LiveHouseStereoWidth, StereoWidth(incoming));
        Assert.InRange(TransitionGain(incoming), 0f, 0.99f);
        Assert.True(SpinWait.SpinUntil(() => TransitionGain(incoming) == 1f, TimeSpan.FromSeconds(2)));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_TransitionGain")]
    private static extern float TransitionGain(SimpleAudioPlayer player);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ReverbAmount")]
    private static extern float ReverbAmount(SimpleAudioPlayer player);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_StereoWidth")]
    private static extern float StereoWidth(SimpleAudioPlayer player);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Stream")]
    private static extern int GetStream(SimpleAudioPlayer player);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeDeck")]
    private static extern ref SimpleAudioPlayer ActiveDeck(DualTrackAudioPlayer player);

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
