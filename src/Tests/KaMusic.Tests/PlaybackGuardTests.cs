using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Playback;

namespace KaMusic.Tests;

public sealed class PlaybackGuardTests
{
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    private readonly PlaybackGuard _guard;

    public PlaybackGuardTests() => _guard = new PlaybackGuard(() => _now);

    [Theory]
    [InlineData(PlaybackTriggerSource.SystemMediaControl)]
    [InlineData(PlaybackTriggerSource.AudioFocusResume)]
    [InlineData(PlaybackTriggerSource.AutoAdvance)]
    [InlineData(PlaybackTriggerSource.External)]
    public void DisconnectBlocksIndirectStartsUntilCooldownExpires(PlaybackTriggerSource source)
    {
        Assert.True(_guard.CanStartPlayback(source));
        _guard.OnRouteDisconnected();
        Assert.Equal(PlaybackPauseReason.RouteDisconnect, _guard.LastPauseReason);
        Assert.False(_guard.CanStartPlayback(source));
        _now = _now.AddMilliseconds(1499);
        Assert.False(_guard.CanStartPlayback(source));
        _now = _now.AddMilliseconds(1);
        Assert.True(_guard.CanStartPlayback(source));
    }

    [Fact]
    public void OnlyAnActualUserStartClearsTheWindowEarly()
    {
        _guard.OnRouteDisconnected();
        Assert.True(_guard.CanStartPlayback(PlaybackTriggerSource.User));
        Assert.False(_guard.CanStartPlayback(PlaybackTriggerSource.SystemMediaControl));
        _guard.OnPlaybackStarted(PlaybackTriggerSource.User);
        Assert.Equal(PlaybackPauseReason.None, _guard.LastPauseReason);
        Assert.Equal(PlaybackTriggerSource.User, _guard.LastStartSource);
        Assert.True(_guard.CanStartPlayback(PlaybackTriggerSource.SystemMediaControl));
    }

    [Fact]
    public void AnotherDisconnectRestartsTheConfiguredWindowEvenIfPauseReasonChanges()
    {
        var guard = new PlaybackGuard(() => _now, TimeSpan.FromSeconds(3));
        guard.OnRouteDisconnected();
        _now = _now.AddSeconds(2);
        guard.OnRouteDisconnected();
        guard.OnUserPaused();
        _now = _now.AddSeconds(2);
        Assert.False(guard.CanStartPlayback(PlaybackTriggerSource.External));
        _now = _now.AddSeconds(1);
        Assert.True(guard.CanStartPlayback(PlaybackTriggerSource.External));
    }

    [Fact]
    public void TransientLossDuringPlaybackResumesOnlyOnce()
    {
        _guard.OnPlaybackStarted(PlaybackTriggerSource.AutoAdvance);
        _guard.OnAudioFocusLost(isTransient: true, wasPlaying: true);
        Assert.Equal(PlaybackPauseReason.AudioFocusTransient, _guard.LastPauseReason);
        Assert.True(_guard.ShouldResumeOnFocusGain);
        Assert.True(_guard.ConsumeResumeOnAudioFocusGain());
        Assert.False(_guard.ShouldResumeOnFocusGain);
        Assert.False(_guard.ConsumeResumeOnAudioFocusGain());
    }

    [Fact]
    public void ConcurrentGainCallbacksCannotBothResume()
    {
        _guard.OnAudioFocusLost(isTransient: true, wasPlaying: true);
        var resumes = 0;
        Parallel.For(0, 32, _ =>
        {
            if (_guard.ConsumeResumeOnAudioFocusGain())
                Interlocked.Increment(ref resumes);
        });
        Assert.Equal(1, resumes);
    }

    [Fact]
    public void StalePlayingFlagCannotOverrideUserPause()
    {
        _guard.OnUserPaused();
        _guard.OnAudioFocusLost(isTransient: true, wasPlaying: true);
        Assert.False(_guard.ShouldResumeOnFocusGain);
        Assert.False(_guard.ConsumeResumeOnAudioFocusGain());
    }

    [Theory]
    [InlineData(PlaybackPauseReason.User)]
    [InlineData(PlaybackPauseReason.RouteDisconnect)]
    public void TransientLossWhilePausedPreservesReason(PlaybackPauseReason reason)
    {
        if (reason == PlaybackPauseReason.User)
            _guard.OnUserPaused();
        else
            _guard.OnRouteDisconnected();

        _guard.OnAudioFocusLost(isTransient: true, wasPlaying: false);
        Assert.Equal(reason, _guard.LastPauseReason);
        Assert.False(_guard.ConsumeResumeOnAudioFocusGain());
    }

    [Theory]
    [InlineData(PlaybackPauseReason.User)]
    [InlineData(PlaybackPauseReason.RouteDisconnect)]
    [InlineData(PlaybackPauseReason.SystemStop)]
    [InlineData(PlaybackPauseReason.AudioFocusLoss)]
    public void LaterPauseCancelsPendingResumeEvenAfterCooldown(PlaybackPauseReason reason)
    {
        _guard.OnAudioFocusLost(isTransient: true, wasPlaying: true);
        Assert.True(_guard.ShouldResumeOnFocusGain);
        switch (reason)
        {
            case PlaybackPauseReason.User: _guard.OnUserPaused(); break;
            case PlaybackPauseReason.RouteDisconnect: _guard.OnRouteDisconnected(); break;
            case PlaybackPauseReason.SystemStop: _guard.OnStopped(); break;
            case PlaybackPauseReason.AudioFocusLoss: _guard.OnAudioFocusLost(false, false); break;
        }
        Assert.Equal(reason, _guard.LastPauseReason);
        Assert.False(_guard.ShouldResumeOnFocusGain);
        _now = _now.AddSeconds(2);
        Assert.False(_guard.ConsumeResumeOnAudioFocusGain());
    }

    [Fact]
    public void TransientLossCannotArmResumeInsideWindowAfterAnotherFocusEvent()
    {
        _guard.OnRouteDisconnected();
        _guard.OnAudioFocusLost(isTransient: false, wasPlaying: true);
        _guard.OnAudioFocusLost(isTransient: true, wasPlaying: true);
        Assert.False(_guard.ShouldResumeOnFocusGain);
        _now = _now.AddSeconds(2);
        Assert.False(_guard.ConsumeResumeOnAudioFocusGain());
    }

    [Fact]
    public void PermanentLossDuringPlaybackNeverResumes()
    {
        _guard.OnAudioFocusLost(isTransient: false, wasPlaying: true);
        Assert.Equal(PlaybackPauseReason.AudioFocusLoss, _guard.LastPauseReason);
        Assert.False(_guard.ConsumeResumeOnAudioFocusGain());
    }

    [Fact]
    public void NewStartSupersedesPendingResume()
    {
        _guard.OnAudioFocusLost(isTransient: true, wasPlaying: true);
        _guard.OnPlaybackStarted(PlaybackTriggerSource.SystemMediaControl);
        Assert.Equal(PlaybackTriggerSource.SystemMediaControl, _guard.LastStartSource);
        Assert.Equal(PlaybackPauseReason.None, _guard.LastPauseReason);
        Assert.False(_guard.ConsumeResumeOnAudioFocusGain());
    }
}
