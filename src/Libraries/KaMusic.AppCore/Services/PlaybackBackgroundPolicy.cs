using System;

namespace KugouAvaloniaPlayer.Services;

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
/// Resolves playback timer cadence and UI/visualizer work from foreground, screen, floating-lyric,
/// and seamless-transition state.
/// </summary>
public static class PlaybackBackgroundPolicy
{
    public static readonly TimeSpan ForegroundInterval = TimeSpan.FromMilliseconds(16);
    public static readonly TimeSpan BackgroundWordLyricInterval = TimeSpan.FromMilliseconds(33);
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
        bool needsTransitionSampling)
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
        var interval = BackgroundIdleInterval;

        if (floatingLyricVisible)
        {
            interval = isCurrentLyricWordLevel
                ? BackgroundWordLyricInterval
                : BackgroundLineLyricInterval;
        }

        if (needsTransitionSampling && BackgroundTransitionSamplingInterval < interval)
            interval = BackgroundTransitionSamplingInterval;
        else if (needsTransitionPreload && BackgroundTransitionPreloadInterval < interval)
            interval = BackgroundTransitionPreloadInterval;

        return new PlaybackTickPolicy(
            interval,
            SuppressUiPositionUpdates: true,
            SuppressVisualizer: true,
            SyncLyrics: floatingLyricVisible);
    }
}
