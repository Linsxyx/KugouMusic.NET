using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia;
using Vela.Avalonia.Tokens;

namespace KaMusic.Mobile.Controls.Extended;

/// <summary>
/// Compact, edge-to-edge activity heatmap preview for the mobile profile footprint card.
/// Draws directly with DrawingContext and follows live VelaTheme accent & Light/Dark changes.
/// </summary>
public sealed class MiniListeningHeatmap : Control
{
    public static readonly StyledProperty<IReadOnlyList<HistoryDailyHeatmapEntry>?> EntriesProperty =
        AvaloniaProperty.Register<MiniListeningHeatmap, IReadOnlyList<HistoryDailyHeatmapEntry>?>(nameof(Entries));

    public static readonly StyledProperty<double> CellGapProperty =
        AvaloniaProperty.Register<MiniListeningHeatmap, double>(nameof(CellGap), 3.5);

    private const int Rows = 7;
    private const double TargetCell = 11.0;

    private readonly Dictionary<DateTime, int> _lookup = new();
    private readonly SolidColorBrush[] _levels = new SolidColorBrush[5];
    private int _maxCount = 1;
    private bool _lookupDirty = true;
    private bool _paletteDirty = true;

    public IReadOnlyList<HistoryDailyHeatmapEntry>? Entries
    {
        get => GetValue(EntriesProperty);
        set => SetValue(EntriesProperty, value);
    }

    public double CellGap
    {
        get => GetValue(CellGapProperty);
        set => SetValue(CellGapProperty, Math.Clamp(value, 2.0, 6.0));
    }

    static MiniListeningHeatmap()
    {
        AffectsMeasure<MiniListeningHeatmap>(CellGapProperty);
        AffectsRender<MiniListeningHeatmap>(EntriesProperty, CellGapProperty);
        EntriesProperty.Changed.AddClassHandler<MiniListeningHeatmap>((control, _) => control._lookupDirty = true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _paletteDirty = true;
        ActualThemeVariantChanged += OnThemeOrAccentChanged;
        VelaTheme.AccentChanged += OnAccentChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeOrAccentChanged;
        VelaTheme.AccentChanged -= OnAccentChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeOrAccentChanged(object? sender, EventArgs e)
    {
        _paletteDirty = true;
        InvalidateVisual();
    }

    private void OnAccentChanged(object? sender, VelaAccent e)
    {
        _paletteDirty = true;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var gap = CellGap;
        var width = double.IsFinite(availableSize.Width) && availableSize.Width > 0 ? availableSize.Width : 300;
        var (_, cell) = ComputeGrid(width, gap);
        var height = Rows * cell + (Rows - 1) * gap;
        return new Size(width, height);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 8 || height <= 8)
            return;

        EnsureLookup();
        EnsurePalette();

        var gap = CellGap;
        var (weeks, cell) = ComputeGrid(width, gap);
        var maxCellByHeight = (height - (Rows - 1) * gap) / Rows;
        cell = Math.Min(cell, Math.Max(6.0, maxCellByHeight));
        var step = cell + gap;

        var totalW = weeks * cell + (weeks - 1) * gap;
        var totalH = Rows * cell + (Rows - 1) * gap;
        var originX = Math.Max(0, (width - totalW) * 0.5);
        var originY = Math.Max(0, (height - totalH) * 0.5);
        var radius = Math.Clamp(cell * 0.30, 2.0, 4.0);

        var today = DateTime.Today;
        var mondayOffset = ((int)today.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        var start = today.AddDays(-mondayOffset - (weeks - 1) * 7);
        var invMax = 4.0 / _maxCount;

        for (var col = 0; col < weeks; col++)
        {
            var x = originX + col * step;
            for (var row = 0; row < Rows; row++)
            {
                var day = start.AddDays(col * 7 + row);
                if (day > today)
                    continue;

                _lookup.TryGetValue(day, out var count);
                var level = count <= 0 ? 0 : Math.Clamp((int)Math.Ceiling(count * invMax), 1, 4);
                var rect = new Rect(x, originY + row * step, cell, cell);
                context.DrawRectangle(_levels[level], null, new RoundedRect(rect, radius));
            }
        }
    }

    private static (int Weeks, double Cell) ComputeGrid(double width, double gap)
    {
        var weeks = Math.Clamp((int)Math.Floor((width + gap) / (TargetCell + gap)), 10, 24);
        var cell = Math.Clamp((width - (weeks - 1) * gap) / weeks, 8.0, 14.0);
        return (weeks, cell);
    }

    private void EnsureLookup()
    {
        if (!_lookupDirty)
            return;

        _lookupDirty = false;
        _lookup.Clear();
        _maxCount = 1;
        if (Entries is null)
            return;

        foreach (var entry in Entries)
        {
            var day = entry.Day.Date;
            _lookup[day] = entry.Value;
            if (entry.Value > _maxCount)
                _maxCount = entry.Value;
        }
    }

    private void EnsurePalette()
    {
        if (!_paletteDirty)
            return;

        _paletteDirty = false;
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        var accent = ResolveAccentColor(isDark);
        var empty = isDark ? Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x16, 0x0F, 0x17, 0x2A);

        _levels[0] = new SolidColorBrush(empty);
        _levels[1] = new SolidColorBrush(accent, isDark ? 0.30 : 0.24);
        _levels[2] = new SolidColorBrush(accent, isDark ? 0.54 : 0.48);
        _levels[3] = new SolidColorBrush(accent, isDark ? 0.78 : 0.74);
        _levels[4] = new SolidColorBrush(accent, 1.0);
    }

    private Color ResolveAccentColor(bool isDark)
    {
        if (this.TryFindResource("VelaAccentBrush", ActualThemeVariant, out var res) && res is ISolidColorBrush brush)
            return brush.Color;
        return VelaAccentPalettes.Get(VelaAccent.Violet, isDark).Accent;
    }
}
