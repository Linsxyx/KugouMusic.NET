using Avalonia;
using Avalonia.Controls;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;

namespace KaMusic.Tests;

public sealed class MainWindowLayoutHelperTests
{
    private const double BaseMinWidth = 800d;
    private const double BaseMinHeight = 600d;

    [Fact]
    public void ResolveDefaultSize_UsesExactDefaultOnStandardScreens()
    {
        // macOS 1710x1112 工作区（扣菜单栏和 Dock）与 13" MBA 默认工作区都应保持 1160x760。
        Assert.Equal(
            new Size(1160, 760),
            MainWindowLayoutHelper.ResolveDefaultSize(1.0, BaseMinWidth, BaseMinHeight, new Size(1710, 991)));
        Assert.Equal(
            new Size(1160, 760),
            MainWindowLayoutHelper.ResolveDefaultSize(1.0, BaseMinWidth, BaseMinHeight, new Size(1470, 840)));
        Assert.Equal(
            new Size(1160, 760),
            MainWindowLayoutHelper.ResolveDefaultSize(1.0, BaseMinWidth, BaseMinHeight, new Size(1536, 816)));
        Assert.Equal(
            new Size(1160, 760),
            MainWindowLayoutHelper.ResolveDefaultSize(1.0, BaseMinWidth, BaseMinHeight, null));
    }

    [Fact]
    public void ResolveDefaultSize_ScalesWithUiScaleOnLargeDisplays()
    {
        // 2K 屏自动缩放 1.30x 与 4K 屏自动缩放 2.0x 时，默认尺寸按相同比例放大。
        Assert.Equal(
            new Size(1508, 988),
            MainWindowLayoutHelper.ResolveDefaultSize(1.30, BaseMinWidth, BaseMinHeight, new Size(2560, 1392)));
        Assert.Equal(
            new Size(2320, 1520),
            MainWindowLayoutHelper.ResolveDefaultSize(2.0, BaseMinWidth, BaseMinHeight, new Size(3840, 2112)));
    }

    [Fact]
    public void ResolveDefaultSize_ShrinksProportionallyInsideCompactWorkArea()
    {
        // Windows 1080p @ 150% 工作区 1280x672：优先等比收缩并保留四周边距，不压成超扁条。
        var compact = MainWindowLayoutHelper.ResolveDefaultSize(1.0, BaseMinWidth, BaseMinHeight, new Size(1280, 672));
        Assert.Equal(new Size(952, 624), compact);
        Assert.InRange(compact.Width / compact.Height, 1.50, 1.55);

        // 1024x600 极紧凑工作区：高度贴合 MinHeight 600，宽度同步等比收敛且不低于 MinWidth。
        var tiny = MainWindowLayoutHelper.ResolveDefaultSize(1.0, BaseMinWidth, BaseMinHeight, new Size(1024, 600));
        Assert.Equal(new Size(916, 600), tiny);
    }

    [Fact]
    public void ResolveDefaultSize_ClampsToWorkAreaWhenManualUiScaleExceedsScreen()
    {
        // 1470x840 工作区手动设 200% 缩放：最小尺寸与默认尺寸都不得撑破工作区。
        var size = MainWindowLayoutHelper.ResolveDefaultSize(2.0, BaseMinWidth, BaseMinHeight, new Size(1470, 840));
        Assert.Equal(new Size(1470, 840), size);
    }

    [Fact]
    public void ResolveDefaultSize_HandlesInvalidInputsGracefully()
    {
        Assert.Equal(
            new Size(1160, 760),
            MainWindowLayoutHelper.ResolveDefaultSize(double.NaN, BaseMinWidth, BaseMinHeight, new Size(-100, 0)));
        Assert.Equal(
            new Size(800, 600),
            MainWindowLayoutHelper.ResolveDefaultSize(1.0, BaseMinWidth, BaseMinHeight, new Size(700, 500)));
    }

    [Fact]
    public void TryUpdateSavedState_DetectsChangesAndSkipsNoOpWrites()
    {
        var settings = new MainWindowStateSettings();

        var firstSave = MainWindowLayoutHelper.TryUpdateSavedState(
            settings,
            WindowState.Normal,
            new PixelPoint(200, 120),
            new Size(1180, 770),
            lastNormalPosition: null,
            lastNormalSize: null,
            BaseMinWidth,
            BaseMinHeight,
            allowTransientStates: false);

        Assert.True(firstSave);
        Assert.True(settings.HasValue);
        Assert.Equal(SavedMainWindowState.Normal, settings.State);
        Assert.Equal(200, settings.X);
        Assert.Equal(120, settings.Y);
        Assert.Equal(1180, settings.Width);
        Assert.Equal(770, settings.Height);

        // 相同坐标与微小抖动（< 0.5 DIP）不重复触发写盘。
        var jitterSave = MainWindowLayoutHelper.TryUpdateSavedState(
            settings,
            WindowState.Normal,
            new PixelPoint(200, 120),
            new Size(1180.2, 769.8),
            lastNormalPosition: null,
            lastNormalSize: null,
            BaseMinWidth,
            BaseMinHeight,
            allowTransientStates: false);

        Assert.False(jitterSave);
    }

    [Fact]
    public void TryUpdateSavedState_PreservesNormalBoundsWhenMaximizedAndSkipsTransientStatesInDebounce()
    {
        var settings = new MainWindowStateSettings
        {
            HasValue = true,
            State = SavedMainWindowState.Normal,
            X = 180,
            Y = 100,
            Width = 1160,
            Height = 760
        };

        var maximizedSaved = MainWindowLayoutHelper.TryUpdateSavedState(
            settings,
            WindowState.Maximized,
            new PixelPoint(0, 0),
            new Size(1710, 991),
            new PixelPoint(180, 100),
            new Size(1160, 760),
            BaseMinWidth,
            BaseMinHeight,
            allowTransientStates: false);

        Assert.True(maximizedSaved);
        Assert.Equal(SavedMainWindowState.Maximized, settings.State);
        Assert.Equal(1160, settings.Width);
        Assert.Equal(760, settings.Height);

        // 自动防抖阶段最小化或全屏不应覆写 Maximized 状态。
        Assert.False(MainWindowLayoutHelper.TryUpdateSavedState(
            settings,
            WindowState.Minimized,
            new PixelPoint(0, 0),
            new Size(1160, 760),
            new PixelPoint(180, 100),
            new Size(1160, 760),
            BaseMinWidth,
            BaseMinHeight,
            allowTransientStates: false));
        Assert.False(MainWindowLayoutHelper.TryUpdateSavedState(
            settings,
            WindowState.FullScreen,
            new PixelPoint(0, 0),
            new Size(1710, 1112),
            new PixelPoint(180, 100),
            new Size(1160, 760),
            BaseMinWidth,
            BaseMinHeight,
            allowTransientStates: false));
        Assert.Equal(SavedMainWindowState.Maximized, settings.State);
    }

    [Fact]
    public void TryUpdateSavedState_MaximizedWithoutNormalBoundsIsSkippedDuringDebounceButAllowedOnClose()
    {
        var settings = new MainWindowStateSettings();

        Assert.False(MainWindowLayoutHelper.TryUpdateSavedState(
            settings,
            WindowState.Maximized,
            new PixelPoint(0, 0),
            new Size(1710, 991),
            lastNormalPosition: null,
            lastNormalSize: null,
            BaseMinWidth,
            BaseMinHeight,
            allowTransientStates: false));
        Assert.False(settings.HasValue);

        Assert.True(MainWindowLayoutHelper.TryUpdateSavedState(
            settings,
            WindowState.Maximized,
            new PixelPoint(0, 0),
            new Size(1710, 991),
            lastNormalPosition: null,
            lastNormalSize: null,
            BaseMinWidth,
            BaseMinHeight,
            allowTransientStates: true));
        Assert.True(settings.HasValue);
        Assert.Equal(SavedMainWindowState.Maximized, settings.State);
    }
}
