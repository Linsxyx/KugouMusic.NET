using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Data.Converters;
using Vela.Avalonia.Charts;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Views;

public partial class HistoryView : UserControl
{
    public static readonly IValueConverter ChartConverter = new HistoryChartConverter();

    public static readonly IValueConverter AsDayHeaderConverter =
        new FuncValueConverter<object?, HistoryDayHeaderItem?>(static value => value as HistoryDayHeaderItem);

    public static readonly IValueConverter AsSongRowConverter =
        new FuncValueConverter<object?, HistorySongRowItem?>(static value => value as HistorySongRowItem);

    private sealed class HistoryChartConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
        {
            HistoryDeltaTone.Accent => VelaBadgeTone.Accent,
            HistoryDeltaTone.Success => VelaBadgeTone.Success,
            HistoryDeltaTone.Warning => VelaBadgeTone.Warning,
            HistoryDeltaTone.Neutral => VelaBadgeTone.Neutral,
            IReadOnlyList<HistoryDailyHeatmapEntry> days =>
                days.Select(static day => new VelaHeatmapEntry(day.Day, day.Value)).ToArray(),
            IReadOnlyList<HistoryChartPoint> points =>
                points.Select(static point => new VelaBarDatum(point.Label, point.Value)).ToArray(),
            _ => AvaloniaProperty.UnsetValue
        };

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            AvaloniaProperty.UnsetValue;
    }

    private const double CompactLayoutThreshold = 700;
    private bool? _isCompactLayout;

    public HistoryView()
    {
        InitializeComponent();
        SizeChanged += OnViewSizeChanged;
    }

    private HistoryViewModel? ViewModel => DataContext as HistoryViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyResponsiveLayout(Bounds.Width);
        ViewModel?.Activate();
    }

    private void OnViewSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(e.NewSize.Width);
    }

    /// <summary>窄窗下自动把统计页 4 列指标卡切为 2×2，并把双栏卡片堆叠成单列避免文字被过度截断。</summary>
    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0)
            return;

        var isCompact = width < CompactLayoutThreshold;
        if (_isCompactLayout == isCompact)
            return;

        _isCompactLayout = isCompact;
        MetricsGrid.Columns = isCompact ? 2 : 4;

        ApplyPairGrid(RanksGrid, TopSongsCard, TopArtistsCard, isCompact, GridLength.Star, GridLength.Star);
        ApplyPairGrid(LowerChartsGrid, HourlyChartCard, TopAlbumsCard, isCompact, new GridLength(13, GridUnitType.Star),
            new GridLength(11, GridUnitType.Star));
    }

    private static void ApplyPairGrid(
        Grid grid,
        Control first,
        Control second,
        bool stacked,
        GridLength firstWidth,
        GridLength secondWidth)
    {
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        if (stacked)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetColumn(first, 0);
            Grid.SetRow(first, 0);
            Grid.SetColumn(second, 0);
            Grid.SetRow(second, 1);
        }
        else
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(firstWidth));
            grid.ColumnDefinitions.Add(new ColumnDefinition(secondWidth));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetColumn(first, 0);
            Grid.SetRow(first, 0);
            Grid.SetColumn(second, 1);
            Grid.SetRow(second, 0);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ViewModel?.Deactivate();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            ViewModel?.Activate();
    }

    private async void ClearRangeHold_OnConfirmed(object? sender, EventArgs e)
    {
        try
        {
            if (ViewModel is { } vm)
                await vm.ClearCurrentRangeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "清空当前时间范围的听歌历史失败");
        }
        finally
        {
            FinishClear(sender);
        }
    }

    private async void ClearAllHold_OnConfirmed(object? sender, EventArgs e)
    {
        try
        {
            if (ViewModel is { } vm)
                await vm.ClearAllAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "清空全部听歌历史失败");
        }
        finally
        {
            FinishClear(sender);
        }
    }

    /// <summary>清空完成后复位长按按钮并收起弹层。</summary>
    private void FinishClear(object? sender)
    {
        if (sender is HoldToClearButton hold)
            hold.Reset();
        ClearButton.Flyout?.Hide();
    }
}
