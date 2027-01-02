using System.Globalization;

namespace KaMusic.Core.Playback;

public enum SleepTimerMode
{
    Off,
    Countdown,
    AfterCurrentTrack,
    CountdownThenFinishTrack
}

public sealed record SleepTimerSnapshot(
    SleepTimerMode Mode,
    TimeSpan Remaining,
    bool FadeOutEnabled,
    bool IsFadingOut,
    DateTimeOffset? EndsAtUtc)
{
    public static SleepTimerSnapshot Off { get; } = new(SleepTimerMode.Off, TimeSpan.Zero, true, false, null);

    public bool IsActive => Mode != SleepTimerMode.Off;

    public string FormatBadge() => Mode switch
    {
        SleepTimerMode.Off => string.Empty,
        SleepTimerMode.AfterCurrentTrack => "播完当前曲",
        SleepTimerMode.CountdownThenFinishTrack when Remaining <= TimeSpan.Zero => "播完当前曲",
        _ => FormatRemaining(Remaining)
    };

    private static string FormatRemaining(TimeSpan remaining)
    {
        var totalSeconds = (int)Math.Max(0, Math.Ceiling(remaining.TotalSeconds));
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:D2}:{seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:D2}:{seconds:D2}");
    }
}

/// <summary>
///     跨桌面 / 移动 / CLI 共享的平台无关睡眠定时服务：支持定长倒计时、播完当前曲停止与尾声平滑淡出（不污染持久化用户音量）。
/// </summary>
public sealed class SleepTimerService : IDisposable
{
    public static readonly TimeSpan DefaultFadeDuration = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(250);

    private readonly Lock _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action<float> _setFadeGain;
    private readonly Action _pausePlayback;
    private readonly Action<Action>? _dispatch;
    private readonly Func<double> _getRemainingTrackSeconds;
    private readonly Timer? _timer;
    private readonly Func<bool> _stopAtTrackCompletionDelegate;
    private readonly Func<bool> _suppressCrossfadeDelegate;

    private PlaybackEngine? _boundEngine;
    private SleepTimerMode _mode = SleepTimerMode.Off;
    private DateTimeOffset? _endsAtUtc;
    private bool _fadeOutEnabled = true;
    private bool _isFadingOut;
    private bool _countdownReachedWhileWaitingTrackEnd;
    private int _disposed;

    public SleepTimerService(
        PlaybackEngine engine,
        Action<Action>? dispatch = null,
        Func<DateTimeOffset>? utcNow = null)
        : this(
            setFadeGain: engine.SetFadeGain,
            pausePlayback: () => engine.Pause(PlaybackPauseReason.SleepTimer),
            getRemainingTrackSeconds: () =>
            {
                var dur = engine.Player.GetDuration().TotalSeconds;
                var pos = engine.Player.GetPosition().TotalSeconds;
                return dur > 0 ? Math.Max(0, dur - pos) : double.PositiveInfinity;
            },
            dispatch: dispatch,
            utcNow: utcNow,
            enableBackgroundTimer: utcNow is null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _boundEngine = engine;
        engine.ShouldPauseInsteadOfAutoAdvance = _stopAtTrackCompletionDelegate;
        engine.ShouldSuppressAutoCrossfade = _suppressCrossfadeDelegate;
        engine.VolumeChanged += OnUserVolumeChanged;
        engine.TrackStarted += OnTrackStarted;
    }

    internal SleepTimerService(
        Action<float> setFadeGain,
        Action pausePlayback,
        Func<double>? getRemainingTrackSeconds = null,
        Action<Action>? dispatch = null,
        Func<DateTimeOffset>? utcNow = null,
        bool enableBackgroundTimer = true)
    {
        _setFadeGain = setFadeGain ?? throw new ArgumentNullException(nameof(setFadeGain));
        _pausePlayback = pausePlayback ?? throw new ArgumentNullException(nameof(pausePlayback));
        _getRemainingTrackSeconds = getRemainingTrackSeconds ?? (() => double.PositiveInfinity);
        _dispatch = dispatch;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _stopAtTrackCompletionDelegate = ShouldStopAtTrackCompletion;
        _suppressCrossfadeDelegate = ShouldSuppressCrossfade;
        if (enableBackgroundTimer)
            _timer = new Timer(_ => EvaluateTick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action<SleepTimerSnapshot>? StateChanged;
    public event Action<SleepTimerMode>? Triggered;

    public SleepTimerSnapshot GetSnapshot()
    {
        lock (_gate)
            return BuildSnapshotLocked(_utcNow());
    }

    public void StartCountdown(TimeSpan duration, bool finishCurrentTrack = false, bool? fadeOut = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (duration <= TimeSpan.Zero)
        {
            if (finishCurrentTrack)
                StartAfterCurrentTrack(fadeOut);
            else
                Cancel();
            return;
        }

        SleepTimerSnapshot snapshot;
        lock (_gate)
        {
            if (fadeOut.HasValue)
                _fadeOutEnabled = fadeOut.Value;

            _mode = finishCurrentTrack ? SleepTimerMode.CountdownThenFinishTrack : SleepTimerMode.Countdown;
            _endsAtUtc = _utcNow() + duration;
            _isFadingOut = false;
            _countdownReachedWhileWaitingTrackEnd = false;
            _setFadeGain(1.0f);
            _timer?.Change(TickInterval, TickInterval);
            snapshot = BuildSnapshotLocked(_utcNow());
        }

        RaiseStateChanged(snapshot);
    }

    public void StartAfterCurrentTrack(bool? fadeOut = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        SleepTimerSnapshot snapshot;
        lock (_gate)
        {
            if (fadeOut.HasValue)
                _fadeOutEnabled = fadeOut.Value;

            _mode = SleepTimerMode.AfterCurrentTrack;
            _endsAtUtc = null;
            _isFadingOut = false;
            _countdownReachedWhileWaitingTrackEnd = false;
            _setFadeGain(1.0f);
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            snapshot = BuildSnapshotLocked(_utcNow());
        }

        RaiseStateChanged(snapshot);
    }

    public void SetFadeOutEnabled(bool enabled)
    {
        SleepTimerSnapshot snapshot;
        lock (_gate)
        {
            if (_fadeOutEnabled == enabled)
                return;

            _fadeOutEnabled = enabled;
            if (!enabled && _isFadingOut)
            {
                _isFadingOut = false;
                _setFadeGain(1.0f);
            }

            snapshot = BuildSnapshotLocked(_utcNow());
        }

        RaiseStateChanged(snapshot);
    }

    public void Cancel()
    {
        SleepTimerSnapshot? snapshot = null;
        lock (_gate)
        {
            if (_mode == SleepTimerMode.Off && !_isFadingOut)
                return;

            ResetLocked();
            snapshot = BuildSnapshotLocked(_utcNow());
        }

        _setFadeGain(1.0f);
        RaiseStateChanged(snapshot);
    }

    /// <summary>
    ///     由 PlaybackEngine 在曲目自然结束时询问：若处于「播完当前曲停止」或已到点等待曲末状态，则消费定时并阻止自动切歌。
    /// </summary>
    public bool ShouldStopAtTrackCompletion()
    {
        SleepTimerMode triggeredMode;
        SleepTimerSnapshot snapshot;
        lock (_gate)
        {
            if (_mode == SleepTimerMode.AfterCurrentTrack)
            {
                triggeredMode = _mode;
                ResetLocked();
                snapshot = BuildSnapshotLocked(_utcNow());
            }
            else if (_mode == SleepTimerMode.CountdownThenFinishTrack &&
                     (_countdownReachedWhileWaitingTrackEnd || (_endsAtUtc.HasValue && _utcNow() >= _endsAtUtc.Value)))
            {
                triggeredMode = _mode;
                ResetLocked();
                snapshot = BuildSnapshotLocked(_utcNow());
            }
            else
            {
                return false;
            }
        }

        _setFadeGain(1.0f);
        RaiseStateChanged(snapshot);
        RaiseTriggered(triggeredMode);
        return true;
    }

    /// <summary>
    ///     当睡眠定时将在本曲结束时暂停，或在剩余 25 秒内到点时，抑制智能无缝过渡以免提前预混下一首。
    /// </summary>
    public bool ShouldSuppressCrossfade()
    {
        lock (_gate)
        {
            if (_mode == SleepTimerMode.Off)
                return false;
            if (_mode == SleepTimerMode.AfterCurrentTrack)
                return true;
            if (_mode == SleepTimerMode.CountdownThenFinishTrack)
                return _countdownReachedWhileWaitingTrackEnd ||
                       (_endsAtUtc.HasValue && (_endsAtUtc.Value - _utcNow()) <= TimeSpan.FromSeconds(25));
            return _endsAtUtc.HasValue && (_endsAtUtc.Value - _utcNow()) <= TimeSpan.FromSeconds(25);
        }
    }

    internal void EvaluateTick()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        SleepTimerSnapshot? stateUpdate = null;
        SleepTimerMode? triggeredMode = null;
        float? fadeGainToApply = null;
        var shouldPauseNow = false;

        lock (_gate)
        {
            if (_mode is not (SleepTimerMode.Countdown or SleepTimerMode.CountdownThenFinishTrack) || !_endsAtUtc.HasValue)
                return;

            var now = _utcNow();
            var remaining = _endsAtUtc.Value - now;

            if (remaining <= TimeSpan.Zero)
            {
                if (_mode == SleepTimerMode.CountdownThenFinishTrack)
                {
                    if (!_countdownReachedWhileWaitingTrackEnd)
                    {
                        _countdownReachedWhileWaitingTrackEnd = true;
                        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                        stateUpdate = BuildSnapshotLocked(now);
                    }

                    // If nothing is actively playing or track already ended, pause immediately.
                    if (_getRemainingTrackSeconds() <= 0.1)
                    {
                        triggeredMode = _mode;
                        ResetLocked();
                        fadeGainToApply = 1.0f;
                        shouldPauseNow = true;
                        stateUpdate = BuildSnapshotLocked(now);
                    }
                }
                else
                {
                    triggeredMode = _mode;
                    ResetLocked();
                    fadeGainToApply = 1.0f;
                    shouldPauseNow = true;
                    stateUpdate = BuildSnapshotLocked(now);
                }
            }
            else if (_mode == SleepTimerMode.Countdown && _fadeOutEnabled && remaining <= DefaultFadeDuration)
            {
                var ratio = (float)Math.Clamp(remaining.TotalSeconds / DefaultFadeDuration.TotalSeconds, 0.02, 1.0);
                _isFadingOut = true;
                fadeGainToApply = ratio;
                stateUpdate = BuildSnapshotLocked(now);
            }
            else
            {
                stateUpdate = BuildSnapshotLocked(now);
            }
        }

        if (shouldPauseNow)
        {
            RunDispatched(() =>
            {
                _pausePlayback();
                _setFadeGain(1.0f);
            });
        }
        else if (fadeGainToApply.HasValue)
        {
            _setFadeGain(fadeGainToApply.Value);
        }

        if (stateUpdate != null)
            RaiseStateChanged(stateUpdate);

        if (triggeredMode.HasValue)
            RaiseTriggered(triggeredMode.Value);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_boundEngine != null)
        {
            if (ReferenceEquals(_boundEngine.ShouldPauseInsteadOfAutoAdvance, _stopAtTrackCompletionDelegate))
                _boundEngine.ShouldPauseInsteadOfAutoAdvance = null;
            if (ReferenceEquals(_boundEngine.ShouldSuppressAutoCrossfade, _suppressCrossfadeDelegate))
                _boundEngine.ShouldSuppressAutoCrossfade = null;
            _boundEngine.VolumeChanged -= OnUserVolumeChanged;
            _boundEngine.TrackStarted -= OnTrackStarted;
            _boundEngine = null;
        }

        _timer?.Dispose();
        _setFadeGain(1.0f);
    }

    private void OnUserVolumeChanged(float _)
    {
        lock (_gate)
        {
            if (_isFadingOut)
                _isFadingOut = false;
        }
    }

    private void OnTrackStarted(PlaybackQueueEntry _)
    {
        lock (_gate)
        {
            if (!_isFadingOut)
                return;

            _isFadingOut = false;
        }

        _setFadeGain(1.0f);
    }

    private void ResetLocked()
    {
        _mode = SleepTimerMode.Off;
        _endsAtUtc = null;
        _isFadingOut = false;
        _countdownReachedWhileWaitingTrackEnd = false;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private SleepTimerSnapshot BuildSnapshotLocked(DateTimeOffset now)
    {
        var remaining = _endsAtUtc.HasValue
            ? (_endsAtUtc.Value > now ? _endsAtUtc.Value - now : TimeSpan.Zero)
            : TimeSpan.Zero;
        return new SleepTimerSnapshot(_mode, remaining, _fadeOutEnabled, _isFadingOut, _endsAtUtc);
    }

    private void RunDispatched(Action action)
    {
        if (_dispatch != null)
            _dispatch(action);
        else
            action();
    }

    private void RaiseStateChanged(SleepTimerSnapshot snapshot)
    {
        var handler = StateChanged;
        if (handler != null)
            RunDispatched(() => handler(snapshot));
    }

    private void RaiseTriggered(SleepTimerMode mode)
    {
        var handler = Triggered;
        if (handler != null)
            RunDispatched(() => handler(mode));
    }
}
