namespace KaMusic.Core.Playback;

public enum MemoryTrimSeverity
{
    UiHidden,
    Moderate,
    Critical
}

public readonly record struct PlaybackTickPolicy(
    TimeSpan Interval,
    bool SuppressUiPositionUpdates,
    bool SuppressVisualizer,
    bool SyncLyrics);

/// <summary>
///     根据前后台状态、亮屏、悬浮歌词与无缝过渡窗口计算播放心跳周期与降载策略。
/// </summary>
public static class PlaybackBackgroundPolicy
{
    public static readonly TimeSpan ForegroundInterval = TimeSpan.FromMilliseconds(16);
    public static readonly TimeSpan BackgroundWordLyricInterval = TimeSpan.FromMilliseconds(33);
    public static readonly TimeSpan BackgroundProgressInterval = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan BackgroundTransitionSamplingInterval = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan BackgroundLineLyricInterval = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan BackgroundTransitionPreloadInterval = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan BackgroundIdleInterval = TimeSpan.FromMilliseconds(500);

    public static PlaybackTickPolicy Resolve(
        bool isAppInBackground,
        bool isScreenInteractive,
        bool hasFloatingLyricOverlay,
        bool isCurrentLyricWordLevel,
        bool needsTransitionPreload,
        bool needsTransitionSampling,
        bool hasBackgroundLineLyricConsumer = false,
        bool hasVisiblePlaybackProgress = false,
        bool hasBackgroundInterpolatedLyricConsumer = false)
    {
        if (!isAppInBackground && isScreenInteractive)
        {
            return new PlaybackTickPolicy(
                ForegroundInterval,
                SuppressUiPositionUpdates: false,
                SuppressVisualizer: false,
                SyncLyrics: true);
        }

        var floatingLyricVisible = isScreenInteractive && hasFloatingLyricOverlay;
        var lineLyricConsumerVisible = isScreenInteractive && hasBackgroundLineLyricConsumer;
        var interpolatedLyricVisible = isScreenInteractive && hasBackgroundInterpolatedLyricConsumer;
        var progressVisible = isScreenInteractive && hasVisiblePlaybackProgress;
        var interval = BackgroundIdleInterval;

        if (floatingLyricVisible)
        {
            interval = isCurrentLyricWordLevel
                ? BackgroundWordLyricInterval
                : BackgroundLineLyricInterval;
        }

        if (interpolatedLyricVisible && BackgroundLineLyricInterval < interval)
            interval = BackgroundLineLyricInterval;

        if (progressVisible && BackgroundProgressInterval < interval)
            interval = BackgroundProgressInterval;

        if (needsTransitionSampling && BackgroundTransitionSamplingInterval < interval)
            interval = BackgroundTransitionSamplingInterval;
        else if (needsTransitionPreload && BackgroundTransitionPreloadInterval < interval)
            interval = BackgroundTransitionPreloadInterval;

        return new PlaybackTickPolicy(
            interval,
            SuppressUiPositionUpdates: !progressVisible,
            SuppressVisualizer: true,
            SyncLyrics: floatingLyricVisible || lineLyricConsumerVisible || interpolatedLyricVisible);
    }
}
