using Avalonia.Data.Converters;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Charts;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Controls.Extended;

// AppCore replaces these immutable snapshots on refresh. Convert once per snapshot, never per render.
public static class HistoryChartAdapter
{
    public static IValueConverter Heatmap { get; } =
        new FuncValueConverter<IReadOnlyList<HistoryDailyHeatmapEntry>, VelaHeatmapEntry[]>(
            days => days?.Select(day => new VelaHeatmapEntry(day.Day, day.Value)).ToArray() ?? []);

    public static IValueConverter Hours { get; } =
        new FuncValueConverter<IReadOnlyList<HistoryChartPoint>, VelaBarDatum[]>(
            points => points?.Select(point => new VelaBarDatum(point.Label, point.Value)).ToArray() ?? []);

    public static IValueConverter DeltaTone { get; } =
        new FuncValueConverter<HistoryDeltaTone, VelaBadgeTone>(tone => tone switch
        {
            HistoryDeltaTone.Success => VelaBadgeTone.Success,
            HistoryDeltaTone.Accent => VelaBadgeTone.Accent,
            HistoryDeltaTone.Warning => VelaBadgeTone.Warning,
            _ => VelaBadgeTone.Neutral
        });
}
