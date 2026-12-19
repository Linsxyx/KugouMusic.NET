using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Vela.Avalonia;
using Vela.Avalonia.Tokens;

namespace KaMusic.Mobile.Controls.Extended;

/// <summary>
/// Lightweight 10-band graphic EQ preview combining vertical luminous bars and a smooth curve
/// driven directly by EqSettingsViewModel.Gains (-15..+15 dB).
/// </summary>
public sealed class MiniEqVisualizer : Control
{
    public static readonly StyledProperty<IReadOnlyList<float>?> GainsProperty =
        AvaloniaProperty.Register<MiniEqVisualizer, IReadOnlyList<float>?>(nameof(Gains));

    public static readonly StyledProperty<bool> IsEqActiveProperty =
        AvaloniaProperty.Register<MiniEqVisualizer, bool>(nameof(IsEqActive));

    public static readonly StyledProperty<bool> IsSpatialActiveProperty =
        AvaloniaProperty.Register<MiniEqVisualizer, bool>(nameof(IsSpatialActive));

    public static readonly StyledProperty<int> RevisionProperty =
        AvaloniaProperty.Register<MiniEqVisualizer, int>(nameof(Revision));

    private const int BandCount = 10;
    private const double MinDb = -15.0;
    private const double MaxDb = 15.0;

    private bool _paletteDirty = true;
    private Color _accentStart = Color.Parse("#FF7747FF");
    private Color _accentEnd = Color.Parse("#FF18C5AE");
    private IBrush _trackBrush = Brushes.Transparent;
    private Pen _baselinePen = new(Brushes.Gray, 1);

    public IReadOnlyList<float>? Gains
    {
        get => GetValue(GainsProperty);
        set => SetValue(GainsProperty, value);
    }

    public bool IsEqActive
    {
        get => GetValue(IsEqActiveProperty);
        set => SetValue(IsEqActiveProperty, value);
    }

    public bool IsSpatialActive
    {
        get => GetValue(IsSpatialActiveProperty);
        set => SetValue(IsSpatialActiveProperty, value);
    }

    public int Revision
    {
        get => GetValue(RevisionProperty);
        set => SetValue(RevisionProperty, value);
    }

    static MiniEqVisualizer()
    {
        AffectsRender<MiniEqVisualizer>(GainsProperty, IsEqActiveProperty, IsSpatialActiveProperty, RevisionProperty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _paletteDirty = true;
        ActualThemeVariantChanged += OnThemeChanged;
        VelaTheme.AccentChanged += OnAccentChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        VelaTheme.AccentChanged -= OnAccentChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _paletteDirty = true;
        InvalidateVisual();
    }

    private void OnAccentChanged(object? sender, VelaAccent e)
    {
        _paletteDirty = true;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 16 || h <= 16)
            return;

        EnsurePalette();

        const double padX = 4;
        const double padY = 5;
        var innerW = w - padX * 2;
        var innerH = h - padY * 2;
        var baselineY = padY + innerH * 0.52;

        // Subtle 0 dB center reference line
        context.DrawLine(_baselinePen, new Point(padX, baselineY), new Point(w - padX, baselineY));

        var step = innerW / (BandCount - 1);
        var barW = Math.Clamp(step * 0.42, 3.5, 5.5);
        var barRadius = barW * 0.5;
        var gains = Gains;
        var active = IsEqActive;
        var spatial = IsSpatialActive;
        var hasCustomShape = active && gains is { Count: >= BandCount };

        var points = new Point[BandCount];
        var peakIndex = 0;
        var peakNorm = -1.0;

        for (var i = 0; i < BandCount; i++)
        {
            var x = padX + i * step;
            var gain = gains is not null && i < gains.Count ? Math.Clamp(gains[i], MinDb, MaxDb) : 0.0;
            var norm = hasCustomShape
                ? Math.Clamp((gain - MinDb) / (MaxDb - MinDb), 0.10, 0.96)
                : 0.48 + 0.07 * Math.Sin(i * 0.85 + 0.4);

            var topY = padY + innerH * (1.0 - norm);
            points[i] = new Point(x, topY);
            if (norm > peakNorm)
            {
                peakNorm = norm;
                peakIndex = i;
            }

            // Subtle vertical track slot behind each band
            var slotRect = new Rect(x - barW * 0.5, padY, barW, innerH);
            context.DrawRectangle(_trackBrush, null, new RoundedRect(slotRect, barRadius));

            // Gradient-interpolated bar from bottom to band top
            var t = i / (double)(BandCount - 1);
            var barColor = LerpColor(_accentStart, _accentEnd, t);
            var alpha = hasCustomShape ? 0.82 : (spatial ? 0.56 : 0.42);
            var barHeight = Math.Max(barW, padY + innerH - topY);
            var barRect = new Rect(x - barW * 0.5, padY + innerH - barHeight, barW, barHeight);
            var barBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb((byte)(alpha * 255), barColor.R, barColor.G, barColor.B), 0),
                    new GradientStop(Color.FromArgb((byte)(alpha * 95), barColor.R, barColor.G, barColor.B), 1)
                ]
            };
            context.DrawRectangle(barBrush, null, new RoundedRect(barRect, barRadius));
        }

        // Smooth cubic Bezier response curve connecting the 10 band tips
        var curve = BuildSmoothCurve(points);
        var strokeGradient = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(_accentStart, 0),
                new GradientStop(_accentEnd, 1)
            ]
        };

        var glowAlpha = hasCustomShape || spatial ? (byte)70 : (byte)36;
        var glowBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(glowAlpha, _accentStart.R, _accentStart.G, _accentStart.B), 0),
                new GradientStop(Color.FromArgb(glowAlpha, _accentEnd.R, _accentEnd.G, _accentEnd.B), 1)
            ]
        };
        context.DrawGeometry(null, new Pen(glowBrush, 4.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), curve);

        var lineOpacity = hasCustomShape || spatial ? 0.95 : 0.62;
        using (context.PushOpacity(lineOpacity))
            context.DrawGeometry(null, new Pen(strokeGradient, 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), curve);

        if (hasCustomShape || spatial)
        {
            var pt = points[peakIndex];
            var dotColor = LerpColor(_accentStart, _accentEnd, peakIndex / (double)(BandCount - 1));
            context.DrawEllipse(new SolidColorBrush(dotColor, 0.28), null, pt, 5.2, 5.2);
            context.DrawEllipse(new SolidColorBrush(dotColor), null, pt, 2.5, 2.5);
        }
    }

    private static StreamGeometry BuildSmoothCurve(Point[] points)
    {
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();
        ctx.BeginFigure(points[0], false);
        for (var i = 0; i < points.Length - 1; i++)
        {
            var p0 = i > 0 ? points[i - 1] : points[i];
            var p1 = points[i];
            var p2 = points[i + 1];
            var p3 = i + 2 < points.Length ? points[i + 2] : p2;

            var c1 = new Point(p1.X + (p2.X - p0.X) / 6.0, p1.Y + (p2.Y - p0.Y) / 6.0);
            var c2 = new Point(p2.X - (p3.X - p1.X) / 6.0, p2.Y - (p3.Y - p1.Y) / 6.0);
            ctx.CubicBezierTo(c1, c2, p2);
        }
        ctx.EndFigure(false);
        return geometry;
    }

    private void EnsurePalette()
    {
        if (!_paletteDirty)
            return;

        _paletteDirty = false;
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        _accentStart = this.TryFindResource("VelaAccentBrush", ActualThemeVariant, out var res) && res is ISolidColorBrush b
            ? b.Color
            : VelaAccentPalettes.Get(VelaAccent.Violet, isDark).Accent;
        _accentEnd = isDark ? Color.Parse("#FF48E5C8") : Color.Parse("#FF10B49F");
        _trackBrush = new SolidColorBrush(isDark ? Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x12, 0x0F, 0x17, 0x2A));
        _baselinePen = new Pen(new SolidColorBrush(isDark ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1C, 0x0F, 0x17, 0x2A)), 1);
    }

    private static Color LerpColor(Color a, Color b, double t) => Color.FromArgb(
        (byte)(a.A + (b.A - a.A) * t),
        (byte)(a.R + (b.R - a.R) * t),
        (byte)(a.G + (b.G - a.G) * t),
        (byte)(a.B + (b.B - a.B) * t));
}
