using System;
using Avalonia;
using Avalonia.Controls;
using KugouAvaloniaPlayer.Models;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     主窗口默认尺寸、最小尺寸与窗口状态持久化的纯计算辅助类。
/// </summary>
public static class MainWindowLayoutHelper
{
    public const double DefaultWidth = 1160d;
    public const double DefaultHeight = 760d;
    public const double DefaultScreenMargin = 48d;
    private const double MinUiScale = 1.0d;
    private const double MaxUiScale = 2.0d;
    private const double SizeChangeEpsilon = 0.5d;

    public static bool IsValidSize(double width, double height)
    {
        return double.IsFinite(width)
               && double.IsFinite(height)
               && width > 0d
               && height > 0d;
    }

    public static Size ResolveMinimumSize(
        double uiScale,
        double baseMinWidth,
        double baseMinHeight,
        Size? workingAreaLogicalSize)
    {
        var effectiveScale = NormalizeUiScale(uiScale);
        var minWidth = Math.Max(1d, double.IsFinite(baseMinWidth) && baseMinWidth > 0d ? baseMinWidth : 800d);
        var minHeight = Math.Max(1d, double.IsFinite(baseMinHeight) && baseMinHeight > 0d ? baseMinHeight : 600d);

        var maxWidth = double.PositiveInfinity;
        var maxHeight = double.PositiveInfinity;
        if (workingAreaLogicalSize is { } workArea && IsValidSize(workArea.Width, workArea.Height))
        {
            maxWidth = workArea.Width;
            maxHeight = workArea.Height;
        }

        // 放大后的最小尺寸不能超过屏幕工作区，否则小屏上窗口会放不下。
        return new Size(
            Math.Max(minWidth, Math.Min(minWidth * effectiveScale, maxWidth)),
            Math.Max(minHeight, Math.Min(minHeight * effectiveScale, maxHeight)));
    }

    public static Size ResolveDefaultSize(
        double uiScale,
        double baseMinWidth,
        double baseMinHeight,
        Size? workingAreaLogicalSize)
    {
        var effectiveScale = NormalizeUiScale(uiScale);
        var desiredWidth = Math.Round(DefaultWidth * effectiveScale);
        var desiredHeight = Math.Round(DefaultHeight * effectiveScale);
        var minSize = ResolveMinimumSize(effectiveScale, baseMinWidth, baseMinHeight, workingAreaLogicalSize);

        if (workingAreaLogicalSize is not { } workArea || !IsValidSize(workArea.Width, workArea.Height))
        {
            return new Size(
                Math.Max(desiredWidth, minSize.Width),
                Math.Max(desiredHeight, minSize.Height));
        }

        var maxWidth = Math.Max(minSize.Width, workArea.Width - DefaultScreenMargin);
        var maxHeight = Math.Max(minSize.Height, workArea.Height - DefaultScreenMargin);

        // 超出可用工作区时优先按比例收缩，避免单边截断导致窗口变扁或变瘦。
        var fitRatio = Math.Min(1d, Math.Min(maxWidth / desiredWidth, maxHeight / desiredHeight));
        var fittedWidth = Math.Round(desiredWidth * fitRatio);
        var fittedHeight = Math.Round(desiredHeight * fitRatio);

        return new Size(
            Math.Clamp(fittedWidth, minSize.Width, maxWidth),
            Math.Clamp(fittedHeight, minSize.Height, maxHeight));
    }

    public static bool TryStoreBounds(
        MainWindowStateSettings settings,
        PixelPoint position,
        Size size,
        double minWidth,
        double minHeight)
    {
        if (!IsValidSize(size.Width, size.Height))
            return false;

        settings.Width = Math.Max(size.Width, minWidth);
        settings.Height = Math.Max(size.Height, minHeight);
        settings.X = position.X;
        settings.Y = position.Y;
        settings.HasValue = true;
        return true;
    }

    /// <summary>
    ///     按当前窗口状态更新持久化模型，并返回相比已保存值是否产生了实质变化。
    ///     <paramref name="allowTransientStates" /> 为 <see langword="false" /> 时（用于防抖自动保存），
    ///     跳过最小化/全屏等瞬态状态，避免误覆盖 Maximized 状态或保存全屏尺寸。
    /// </summary>
    public static bool TryUpdateSavedState(
        MainWindowStateSettings settings,
        WindowState windowState,
        PixelPoint position,
        Size clientSize,
        PixelPoint? lastNormalPosition,
        Size? lastNormalSize,
        double minWidth,
        double minHeight,
        bool allowTransientStates)
    {
        SavedMainWindowState targetState;
        PixelPoint targetPosition;
        Size targetSize;

        if (windowState == WindowState.Normal)
        {
            targetState = SavedMainWindowState.Normal;
            targetPosition = position;
            targetSize = clientSize;
        }
        else if (windowState == WindowState.Maximized)
        {
            if (!allowTransientStates && (lastNormalPosition is null || lastNormalSize is null))
                return false;

            targetState = SavedMainWindowState.Maximized;
            targetPosition = lastNormalPosition ?? position;
            targetSize = lastNormalSize ?? clientSize;
        }
        else
        {
            if (!allowTransientStates)
                return false;

            targetState = SavedMainWindowState.Normal;
            targetPosition = lastNormalPosition ?? position;
            targetSize = lastNormalSize ?? clientSize;
        }

        if (!IsValidSize(targetSize.Width, targetSize.Height))
            return false;

        var clampedWidth = Math.Max(targetSize.Width, minWidth);
        var clampedHeight = Math.Max(targetSize.Height, minHeight);

        var changed = !settings.HasValue
                      || settings.State != targetState
                      || settings.X != targetPosition.X
                      || settings.Y != targetPosition.Y
                      || Math.Abs(settings.Width - clampedWidth) >= SizeChangeEpsilon
                      || Math.Abs(settings.Height - clampedHeight) >= SizeChangeEpsilon;

        if (!changed)
            return false;

        settings.State = targetState;
        settings.Width = clampedWidth;
        settings.Height = clampedHeight;
        settings.X = targetPosition.X;
        settings.Y = targetPosition.Y;
        settings.HasValue = true;
        return true;
    }

    private static double NormalizeUiScale(double uiScale)
    {
        return double.IsFinite(uiScale) && uiScale > 0d
            ? Math.Clamp(uiScale, MinUiScale, MaxUiScale)
            : MinUiScale;
    }
}
