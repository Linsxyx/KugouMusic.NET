namespace KaMusic.Core.Playback;

public enum WatchdogDecision
{
    None,
    TriggerRecovery,
    PauseStopped
}

/// <summary>
///     纯无 UI 播放停滞与意外停止看门狗状态机（可注入单调时钟，支持毫秒级确定性单测）。
/// </summary>
public sealed class PlaybackWatchdog(
    Func<long>? tickCount64 = null,
    long stallThresholdMs = PlaybackWatchdog.DefaultStallThresholdMs,
    long stoppedThresholdMs = PlaybackWatchdog.DefaultStoppedThresholdMs,
    int maxRecoveryAttempts = PlaybackWatchdog.DefaultMaxRecoveryAttempts)
{
    public const long DefaultStallThresholdMs = 6000;
    public const long DefaultStoppedThresholdMs = 1500;
    public const int DefaultMaxRecoveryAttempts = 2;

    private readonly Func<long> _tickCount64 = tickCount64 ?? (() => Environment.TickCount64);
    private int _version;

    public double LastPositionSeconds { get; set; } = -1;
    public long StalledSinceTick { get; set; }
    public long StoppedSinceTick { get; set; }
    public int RecoveryAttempts { get; set; }
    public int Version => Volatile.Read(ref _version);

    public void Reset()
    {
        Interlocked.Increment(ref _version);
        LastPositionSeconds = -1;
        StalledSinceTick = 0;
        StoppedSinceTick = 0;
        RecoveryAttempts = 0;
    }

    public void ClearStoppedMarker() => StoppedSinceTick = 0;

    public WatchdogDecision EvaluateStoppedWhilePlaying(bool isPlayingAudio, bool isSuppressed)
    {
        if (!isPlayingAudio || isSuppressed)
            return WatchdogDecision.None;

        var now = _tickCount64();
        if (StoppedSinceTick == 0)
        {
            StoppedSinceTick = now;
            return WatchdogDecision.None;
        }

        if (now - StoppedSinceTick < stoppedThresholdMs)
            return WatchdogDecision.None;

        StoppedSinceTick = now;
        if (RecoveryAttempts < maxRecoveryAttempts)
        {
            RecoveryAttempts++;
            return WatchdogDecision.TriggerRecovery;
        }

        return WatchdogDecision.PauseStopped;
    }

    public WatchdogDecision EvaluateProgressStall(
        double positionSeconds,
        bool isPlayingAudio,
        bool isPlayerPaused,
        bool isSuppressed)
    {
        if (isSuppressed)
            return WatchdogDecision.None;

        if (!isPlayingAudio || isPlayerPaused)
        {
            StalledSinceTick = 0;
            LastPositionSeconds = positionSeconds;
            return WatchdogDecision.None;
        }

        if (LastPositionSeconds < 0 || Math.Abs(positionSeconds - LastPositionSeconds) >= 0.005)
        {
            LastPositionSeconds = positionSeconds;
            StalledSinceTick = 0;
            RecoveryAttempts = 0;
            return WatchdogDecision.None;
        }

        var now = _tickCount64();
        if (StalledSinceTick == 0)
        {
            StalledSinceTick = now;
            return WatchdogDecision.None;
        }

        if (now - StalledSinceTick < stallThresholdMs || RecoveryAttempts >= maxRecoveryAttempts)
            return WatchdogDecision.None;

        StalledSinceTick = now;
        RecoveryAttempts++;
        return WatchdogDecision.TriggerRecovery;
    }
}
