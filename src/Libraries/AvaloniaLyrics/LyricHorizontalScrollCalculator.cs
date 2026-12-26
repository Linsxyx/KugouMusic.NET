using System;

namespace AvaloniaLyrics;

public static class LyricHorizontalScrollCalculator
{
    public const double OverflowEpsilon = 0.5d;
    public const double WordFollowAnchorRatio = 0.45d;
    public const double StartHoldRatio = 0.20d;
    public const double EndHoldRatio = 0.15d;
    public const double MaxStartHoldMs = 1200d;
    public const double MaxEndHoldMs = 1000d;
    public const double MaxRegularLineDurationMs = 10000d;
    public const double MinFallbackScrollSpeedPxPerSec = 55d;
    public const double DefaultEdgeFadeWidth = 28d;
    public const double MaxEdgeFadeViewportRatio = 0.25d;

    public static double CalculateOverflow(double contentWidth, double viewportWidth)
    {
        if (!double.IsFinite(contentWidth) || !double.IsFinite(viewportWidth) || viewportWidth <= 0d)
            return 0d;

        var overflow = contentWidth - viewportWidth;
        return overflow > OverflowEpsilon ? overflow : 0d;
    }

    public static double CalculateWordFollowOffset(double cursorX, double contentWidth, double viewportWidth)
    {
        var overflow = CalculateOverflow(contentWidth, viewportWidth);
        if (overflow <= 0d || !double.IsFinite(cursorX))
            return 0d;

        var anchor = viewportWidth * WordFollowAnchorRatio;
        return Math.Clamp(cursorX - anchor, 0d, overflow);
    }

    public static double CalculateTimedLineOffset(
        TimeSpan position,
        TimeSpan lineStart,
        TimeSpan lineDuration,
        double contentWidth,
        double viewportWidth)
    {
        var overflow = CalculateOverflow(contentWidth, viewportWidth);
        if (overflow <= 0d || lineDuration <= TimeSpan.Zero)
            return 0d;

        var durationMs = lineDuration.TotalMilliseconds;
        if (!double.IsFinite(durationMs) || durationMs <= 0d)
            return 0d;

        // Cap abnormally long interlude durations (common in LRC where duration spans to the next sung line)
        // so scrolling finishes within a natural reading window instead of crawling for tens of seconds.
        var maxEffectiveDurationMs = Math.Max(
            MaxRegularLineDurationMs,
            overflow / MinFallbackScrollSpeedPxPerSec * 1000d + MaxStartHoldMs + MaxEndHoldMs);
        var effectiveDurationMs = Math.Min(durationMs, maxEffectiveDurationMs);

        var startHoldMs = Math.Min(effectiveDurationMs * StartHoldRatio, MaxStartHoldMs);
        var endHoldMs = Math.Min(effectiveDurationMs * EndHoldRatio, MaxEndHoldMs);
        var scrollSpanMs = effectiveDurationMs - startHoldMs - endHoldMs;
        var elapsedMs = (position - lineStart).TotalMilliseconds;

        if (elapsedMs <= startHoldMs)
            return 0d;

        if (scrollSpanMs <= 0d || elapsedMs >= effectiveDurationMs - endHoldMs)
            return overflow;

        var t = Math.Clamp((elapsedMs - startHoldMs) / scrollSpanMs, 0d, 1d);
        var eased = t * t * (3d - 2d * t);
        return overflow * eased;
    }

    public static (double LeftFade, double RightFade) CalculateEdgeFadeWidths(
        double scrollOffset,
        double contentWidth,
        double viewportWidth,
        double maxFadeWidth = DefaultEdgeFadeWidth)
    {
        var overflow = CalculateOverflow(contentWidth, viewportWidth);
        if (overflow <= 0d || !double.IsFinite(maxFadeWidth) || maxFadeWidth <= 0d)
            return (0d, 0d);

        var clampedOffset = Math.Clamp(double.IsFinite(scrollOffset) ? scrollOffset : 0d, 0d, overflow);
        var cap = Math.Min(maxFadeWidth, viewportWidth * MaxEdgeFadeViewportRatio);
        if (cap <= 0d)
            return (0d, 0d);

        return (Math.Clamp(clampedOffset, 0d, cap), Math.Clamp(overflow - clampedOffset, 0d, cap));
    }
}
