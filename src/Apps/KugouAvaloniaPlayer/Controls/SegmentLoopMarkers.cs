using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace KugouAvaloniaPlayer.Controls;

// Separate from the moving thumb: redraw only when a marker or the duration changes.
public sealed class SegmentLoopMarkers : Control
{
    public static readonly StyledProperty<double?> StartProperty =
        AvaloniaProperty.Register<SegmentLoopMarkers, double?>(nameof(Start));
    public static readonly StyledProperty<double?> EndProperty =
        AvaloniaProperty.Register<SegmentLoopMarkers, double?>(nameof(End));
    public static readonly StyledProperty<double> DurationProperty =
        AvaloniaProperty.Register<SegmentLoopMarkers, double>(nameof(Duration));
    public static readonly StyledProperty<IBrush> BrushProperty =
        AvaloniaProperty.Register<SegmentLoopMarkers, IBrush>(nameof(Brush), Brushes.DodgerBlue);

    static SegmentLoopMarkers() => AffectsRender<SegmentLoopMarkers>(StartProperty, EndProperty, DurationProperty, BrushProperty);

    public double? Start { get => GetValue(StartProperty); set => SetValue(StartProperty, value); }
    public double? End { get => GetValue(EndProperty); set => SetValue(EndProperty, value); }
    public double Duration { get => GetValue(DurationProperty); set => SetValue(DurationProperty, value); }
    public IBrush Brush { get => GetValue(BrushProperty); set => SetValue(BrushProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Start is not double start || Duration <= 0 || Bounds.Width < 3)
            return;

        var y = Bounds.Height / 2;
        double X(double seconds) => Math.Clamp(seconds / Duration * Bounds.Width, 1, Bounds.Width - 1);
        var a = X(start);
        context.FillRectangle(Brush, new Rect(a - 1, y - 7, 2, 14));
        if (End is double end)
        {
            var b = X(end);
            context.FillRectangle(Brush, new Rect(b - 1, y - 7, 2, 14));
            if (b > a)
                context.FillRectangle(Brush, new Rect(a, y + 5, b - a, 2));
        }
    }
}
