namespace KaMusic.Core.Playback;

public enum PlaybackTriggerSource
{
    User,
    SystemMediaControl,
    External,
    AutoAdvance,
    AudioFocusResume
}

public enum PlaybackPauseReason
{
    None,
    User,
    AudioFocusLoss,
    AudioFocusTransient,
    RouteDisconnect,
    SystemStop,
    SleepTimer
}

/// <summary>
///     播放启动/暂停与耳机断开防误触发守卫（纯时间抽象，支持确定性并发单测）。
/// </summary>
public sealed class PlaybackGuard
{
    private readonly Lock _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _routeDisconnectCooldown;
    private DateTimeOffset _routeDisconnectGuardUntil;
    private PlaybackPauseReason _lastPauseReason;
    private PlaybackTriggerSource _lastStartSource;
    private bool _shouldResumeOnFocusGain;

    public PlaybackGuard(Func<DateTimeOffset>? utcNow = null, TimeSpan? routeDisconnectCooldown = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _routeDisconnectCooldown = routeDisconnectCooldown ?? TimeSpan.FromMilliseconds(1500);
        ArgumentOutOfRangeException.ThrowIfLessThan(_routeDisconnectCooldown, TimeSpan.Zero, nameof(routeDisconnectCooldown));
    }

    public PlaybackPauseReason LastPauseReason { get { lock (_gate) return _lastPauseReason; } }
    public PlaybackTriggerSource LastStartSource { get { lock (_gate) return _lastStartSource; } }
    public bool ShouldResumeOnFocusGain { get { lock (_gate) return _shouldResumeOnFocusGain; } }

    private bool RouteCooldownExpired => _utcNow() >= _routeDisconnectGuardUntil;

    public bool CanStartPlayback(PlaybackTriggerSource source)
    {
        lock (_gate)
            return source == PlaybackTriggerSource.User || RouteCooldownExpired;
    }

    public void OnPlaybackStarted(PlaybackTriggerSource source)
    {
        lock (_gate)
        {
            _lastStartSource = source;
            _lastPauseReason = PlaybackPauseReason.None;
            _shouldResumeOnFocusGain = false;
            if (source == PlaybackTriggerSource.User)
                _routeDisconnectGuardUntil = default;
        }
    }

    public void OnUserPaused() => Pause(PlaybackPauseReason.User);
    public void OnStopped() => Pause(PlaybackPauseReason.SystemStop);
    public void OnRouteDisconnected() => Pause(PlaybackPauseReason.RouteDisconnect);

    private void Pause(PlaybackPauseReason reason)
    {
        lock (_gate)
        {
            _lastPauseReason = reason;
            _shouldResumeOnFocusGain = false;
            if (reason == PlaybackPauseReason.RouteDisconnect)
                _routeDisconnectGuardUntil = _utcNow() + _routeDisconnectCooldown;
        }
    }

    public void OnAudioFocusLost(bool isTransient, bool wasPlaying)
    {
        if (!isTransient)
        {
            Pause(PlaybackPauseReason.AudioFocusLoss);
            return;
        }

        lock (_gate)
        {
            var alreadyPaused = _lastPauseReason is PlaybackPauseReason.User or PlaybackPauseReason.RouteDisconnect;
            _shouldResumeOnFocusGain = wasPlaying && !alreadyPaused && RouteCooldownExpired;
            if (wasPlaying || !alreadyPaused)
                _lastPauseReason = PlaybackPauseReason.AudioFocusTransient;
        }
    }

    public bool ConsumeResumeOnAudioFocusGain()
    {
        lock (_gate)
        {
            var resume = _shouldResumeOnFocusGain && _lastPauseReason == PlaybackPauseReason.AudioFocusTransient &&
                         RouteCooldownExpired;
            _shouldResumeOnFocusGain = false;
            return resume;
        }
    }
}
