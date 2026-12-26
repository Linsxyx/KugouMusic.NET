using System;

namespace KugouAvaloniaPlayer.Services.DesktopLyric;

public static class DesktopLyricWindowLayoutHelper
{
    public const double HorizontalMinWindowWidth = 760d;
    public const double HorizontalMaxWindowWidth = 1440d;
    public const double HorizontalScreenWidthRatio = 0.80d;
    public const double HorizontalScreenMargin = 24d;

    public static double CalculateHorizontalWindowWidth(double workingAreaLogicalWidth)
    {
        if (!double.IsFinite(workingAreaLogicalWidth) || workingAreaLogicalWidth <= 0d)
            return HorizontalMinWindowWidth;

        var maxFit = Math.Max(1d, workingAreaLogicalWidth - HorizontalScreenMargin);
        var preferred = Math.Clamp(
            Math.Round(workingAreaLogicalWidth * HorizontalScreenWidthRatio),
            HorizontalMinWindowWidth,
            HorizontalMaxWindowWidth);
        return Math.Min(preferred, maxFit);
    }
}
