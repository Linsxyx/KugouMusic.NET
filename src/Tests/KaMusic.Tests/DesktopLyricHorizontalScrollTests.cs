using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaLyrics;
using KugouAvaloniaPlayer.Services.DesktopLyric;

namespace KaMusic.Tests;

public sealed class DesktopLyricHorizontalScrollTests
{
    [Theory]
    [InlineData(600, 576)]
    [InlineData(800, 760)]
    [InlineData(853, 760)]
    [InlineData(1280, 1024)]
    [InlineData(1440, 1152)]
    [InlineData(1920, 1440)]
    [InlineData(2560, 1440)]
    [InlineData(3840, 1440)]
    [InlineData(0, 760)]
    [InlineData(-100, 760)]
    public void DesktopLyricWindowLayoutHelper_CalculatesAdaptiveHorizontalWidth(double workWidth, double expected)
    {
        Assert.Equal(expected, DesktopLyricWindowLayoutHelper.CalculateHorizontalWindowWidth(workWidth));
    }

    [Fact]
    public void DesktopLyricWindowLayoutHelper_HandlesNonFiniteWidth()
    {
        Assert.Equal(
            DesktopLyricWindowLayoutHelper.HorizontalMinWindowWidth,
            DesktopLyricWindowLayoutHelper.CalculateHorizontalWindowWidth(double.NaN));
        Assert.Equal(
            DesktopLyricWindowLayoutHelper.HorizontalMinWindowWidth,
            DesktopLyricWindowLayoutHelper.CalculateHorizontalWindowWidth(double.PositiveInfinity));
    }

    [Fact]
    public void WordFollowOffset_TracksMidlineAndClampsToOverflow()
    {
        Assert.Equal(0d, LyricHorizontalScrollCalculator.CalculateWordFollowOffset(300d, 900d, 1000d));
        Assert.Equal(0d, LyricHorizontalScrollCalculator.CalculateWordFollowOffset(450d, 1400d, 1000d));
        Assert.Equal(200d, LyricHorizontalScrollCalculator.CalculateWordFollowOffset(650d, 1400d, 1000d), precision: 6);
        Assert.Equal(400d, LyricHorizontalScrollCalculator.CalculateWordFollowOffset(1350d, 1400d, 1000d), precision: 6);
        Assert.Equal(0d, LyricHorizontalScrollCalculator.CalculateWordFollowOffset(double.NaN, 1400d, 1000d));
    }

    [Fact]
    public void TimedLineOffset_HoldsStartEasesMiddleAndHoldsEnd()
    {
        var start = TimeSpan.FromMilliseconds(1000);
        var duration = TimeSpan.FromMilliseconds(4000);

        Assert.Equal(0d, LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            TimeSpan.FromMilliseconds(1000), start, duration, 1400d, 1000d));
        Assert.Equal(0d, LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            TimeSpan.FromMilliseconds(1800), start, duration, 1400d, 1000d));

        var quarter = LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            TimeSpan.FromMilliseconds(2450), start, duration, 1400d, 1000d);
        Assert.InRange(quarter, 1d, 199d);

        var mid = LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            TimeSpan.FromMilliseconds(3100), start, duration, 1400d, 1000d);
        Assert.Equal(200d, mid, precision: 6);

        Assert.Equal(400d, LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            TimeSpan.FromMilliseconds(4400), start, duration, 1400d, 1000d), precision: 6);
        Assert.Equal(400d, LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            TimeSpan.FromMilliseconds(5500), start, duration, 1400d, 1000d), precision: 6);
        Assert.Equal(0d, LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            TimeSpan.FromMilliseconds(5500), start, TimeSpan.Zero, 1400d, 1000d));
    }

    [Fact]
    public void TimedLineOffset_CapsLongInterludeDuration()
    {
        var start = TimeSpan.FromSeconds(10);
        var interludeDuration = TimeSpan.FromSeconds(30);

        var atFiveSeconds = LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            TimeSpan.FromSeconds(15), start, interludeDuration, 1300d, 1000d);
        var atTenSeconds = LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            TimeSpan.FromSeconds(20), start, interludeDuration, 1300d, 1000d);

        Assert.True(atFiveSeconds > 100d, $"Expected meaningful scroll progress at +5s, got {atFiveSeconds}");
        Assert.Equal(300d, atTenSeconds, precision: 6);
    }

    [Fact]
    public void EdgeFadeWidths_RampsSmoothlyAndRespectsNarrowViewport()
    {
        Assert.Equal((0d, 0d), LyricHorizontalScrollCalculator.CalculateEdgeFadeWidths(0d, 900d, 1000d));
        Assert.Equal((0d, 28d), LyricHorizontalScrollCalculator.CalculateEdgeFadeWidths(0d, 1400d, 1000d));
        Assert.Equal((12d, 28d), LyricHorizontalScrollCalculator.CalculateEdgeFadeWidths(12d, 1400d, 1000d));
        Assert.Equal((28d, 28d), LyricHorizontalScrollCalculator.CalculateEdgeFadeWidths(200d, 1400d, 1000d));
        Assert.Equal((28d, 10d), LyricHorizontalScrollCalculator.CalculateEdgeFadeWidths(390d, 1400d, 1000d));
        Assert.Equal((28d, 0d), LyricHorizontalScrollCalculator.CalculateEdgeFadeWidths(400d, 1400d, 1000d));
        Assert.Equal((20d, 20d), LyricHorizontalScrollCalculator.CalculateEdgeFadeWidths(60d, 200d, 80d));
    }

    [Fact]
    public void LyricLineControl_OverflowMode_DefaultsToWrapAndTogglesSingleLineMode()
    {
        var control = new LyricLineControl
        {
            Line = new LyricLine
            {
                Text = "这是一句普通歌词",
                Translation = "This is a translation",
                Start = TimeSpan.Zero,
                Duration = TimeSpan.FromSeconds(4)
            }
        };

        Assert.Equal(LyricLineOverflowMode.Wrap, control.OverflowMode);
        Assert.Equal(TextWrapping.Wrap, control.PrimaryTextWrapping);
        Assert.True(control.PrimaryWordAllowWrapping);

        control.OverflowMode = LyricLineOverflowMode.ScrollSingleLine;
        Assert.Equal(TextWrapping.NoWrap, control.PrimaryTextWrapping);
        Assert.False(control.PrimaryWordAllowWrapping);

        control.OverflowMode = LyricLineOverflowMode.Wrap;
        Assert.Equal(TextWrapping.Wrap, control.PrimaryTextWrapping);
        Assert.True(control.PrimaryWordAllowWrapping);
    }

    [Fact]
    public void LyricLineControl_EvaluatePositionClockActive_SupportsOverflowScrollingWithoutWordVisuals()
    {
        Assert.False(LyricLineControl.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: false,
            isActiveLine: true,
            wordVisualCount: 0,
            hasTopLevel: true,
            hostWindowState: WindowState.Normal,
            hasScrollableOverflow: false));

        Assert.True(LyricLineControl.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: false,
            isActiveLine: true,
            wordVisualCount: 0,
            hasTopLevel: true,
            hostWindowState: WindowState.Normal,
            hasScrollableOverflow: true));

        Assert.False(LyricLineControl.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: false,
            isActiveLine: false,
            wordVisualCount: 0,
            hasTopLevel: true,
            hostWindowState: WindowState.Normal,
            hasScrollableOverflow: true));

        Assert.False(LyricLineControl.EvaluatePositionClockActive(
            isPositionClockRunning: false,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: false,
            isActiveLine: true,
            wordVisualCount: 0,
            hasTopLevel: true,
            hostWindowState: WindowState.Normal,
            hasScrollableOverflow: true));

        Assert.False(LyricLineControl.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: true,
            isActiveLine: true,
            wordVisualCount: 0,
            hasTopLevel: true,
            hostWindowState: WindowState.Normal,
            hasScrollableOverflow: true));

        Assert.False(LyricLineControl.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: false,
            isActiveLine: true,
            wordVisualCount: 0,
            hasTopLevel: true,
            hostWindowState: WindowState.Minimized,
            hasScrollableOverflow: true));
    }

    [Fact]
    public void SingleLineScrollViewport_ClipsTranslatesAndCachesEdgeFadeMask()
    {
        var child = new Border { Width = 1400d, Height = 40d };
        var viewport = new SingleLineScrollViewport
        {
            Child = child,
            IsScrollEnabled = true
        };

        var metricsNotifications = 0;
        viewport.MetricsChanged += () => metricsNotifications++;

        viewport.Measure(new Size(1000d, 100d));
        Assert.Equal(1000d, viewport.DesiredSize.Width);
        Assert.Equal(40d, viewport.DesiredSize.Height);

        viewport.Arrange(new Rect(0d, 0d, 1000d, 40d));
        Assert.Equal(1, metricsNotifications);
        Assert.Equal(1000d, viewport.ViewportWidth);
        Assert.Equal(1400d, viewport.ContentWidth);
        Assert.Equal(400d, viewport.OverflowWidth);
        Assert.NotNull(viewport.Clip);

        viewport.ApplyScroll(0d);
        Assert.Equal(0d, viewport.ScrollOffset);
        var startMask = viewport.OpacityMask;
        Assert.NotNull(startMask);

        viewport.ApplyScroll(200d);
        Assert.Equal(200d, viewport.ScrollOffset);
        var transform = Assert.IsType<TranslateTransform>(child.RenderTransform);
        Assert.Equal(-200d, transform.X);
        var midMask1 = viewport.OpacityMask;
        Assert.NotNull(midMask1);
        Assert.NotSame(startMask, midMask1);

        // Steady-state middle scrolling keeps both fades at 28px and reuses the mask instance.
        viewport.ApplyScroll(220d);
        Assert.Equal(-220d, transform.X);
        Assert.Same(midMask1, viewport.OpacityMask);

        // Widening viewport past content clears overflow clip and mask cleanly.
        viewport.Measure(new Size(1500d, 100d));
        viewport.Arrange(new Rect(0d, 0d, 1500d, 40d));
        Assert.Equal(0d, viewport.OverflowWidth);
        Assert.Equal(0d, viewport.ScrollOffset);
        Assert.Equal(0d, transform.X);
        Assert.Null(viewport.Clip);
        Assert.Null(viewport.OpacityMask);

        viewport.IsScrollEnabled = false;
        Assert.Null(child.RenderTransform);
    }
}
