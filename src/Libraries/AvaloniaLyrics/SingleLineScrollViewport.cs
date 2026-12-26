using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace AvaloniaLyrics;

internal sealed class SingleLineScrollViewport : Decorator
{
    private const double VerticalClipSlack = 8d;

    public static readonly StyledProperty<bool> IsScrollEnabledProperty =
        AvaloniaProperty.Register<SingleLineScrollViewport, bool>(nameof(IsScrollEnabled));

    private readonly TranslateTransform _childTransform = new();
    private double _viewportWidth;
    private double _contentWidth;
    private double _scrollOffset;
    private bool _metricsDirty;
    private (int LeftPx, int RightPx, int WidthPx) _lastMaskKey;
    private (int WidthPx, int HeightPx) _lastClipKey;

    static SingleLineScrollViewport()
    {
        AffectsMeasure<SingleLineScrollViewport>(IsScrollEnabledProperty);
        AffectsArrange<SingleLineScrollViewport>(IsScrollEnabledProperty);
    }

    public event Action? MetricsChanged;

    public bool IsScrollEnabled
    {
        get => GetValue(IsScrollEnabledProperty);
        set => SetValue(IsScrollEnabledProperty, value);
    }

    public double ViewportWidth => _viewportWidth;

    public double ContentWidth => _contentWidth;

    public double OverflowWidth => LyricHorizontalScrollCalculator.CalculateOverflow(_contentWidth, _viewportWidth);

    public double ScrollOffset => _scrollOffset;

    public void MarkMetricsDirty()
    {
        _metricsDirty = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ChildProperty)
        {
            if (change.OldValue is Control oldChild && ReferenceEquals(oldChild.RenderTransform, _childTransform))
                oldChild.RenderTransform = null;

            if (IsScrollEnabled && change.NewValue is Control newChild)
                newChild.RenderTransform = _childTransform;

            return;
        }

        if (change.Property == IsScrollEnabledProperty)
        {
            if (IsScrollEnabled)
            {
                if (Child != null)
                    Child.RenderTransform = _childTransform;
            }
            else
            {
                ResetScrollVisualState();
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!IsScrollEnabled || Child == null)
            return base.MeasureOverride(availableSize);

        Child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        var childDesired = Child.DesiredSize;
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : childDesired.Width;
        return new Size(width, childDesired.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!IsScrollEnabled || Child == null)
        {
            ClearOverflowClipAndMask();
            return base.ArrangeOverride(finalSize);
        }

        if (!ReferenceEquals(Child.RenderTransform, _childTransform))
            Child.RenderTransform = _childTransform;

        var contentWidth = Child.DesiredSize.Width;
        var arrangeWidth = Math.Max(finalSize.Width, contentWidth);
        Child.Arrange(new Rect(0d, 0d, arrangeWidth, finalSize.Height));

        var previousViewport = _viewportWidth;
        var previousContent = _contentWidth;
        _viewportWidth = finalSize.Width;
        _contentWidth = contentWidth;

        UpdateHorizontalClip(finalSize);

        if (OverflowWidth <= 0d)
        {
            _scrollOffset = 0d;
            _childTransform.X = 0d;
            ClearEdgeFadeMask();
        }
        else if (_scrollOffset > OverflowWidth)
        {
            ApplyScroll(OverflowWidth);
        }

        var notifyMetrics = _metricsDirty ||
                            Math.Abs(previousViewport - _viewportWidth) > 0.25d ||
                            Math.Abs(previousContent - _contentWidth) > 0.25d;
        _metricsDirty = false;
        if (notifyMetrics)
            MetricsChanged?.Invoke();

        return finalSize;
    }

    public void ApplyScroll(double scrollOffset)
    {
        if (!IsScrollEnabled)
            return;

        if (Child != null && !ReferenceEquals(Child.RenderTransform, _childTransform))
            Child.RenderTransform = _childTransform;

        var overflow = OverflowWidth;
        if (overflow <= 0d)
        {
            _scrollOffset = 0d;
            _childTransform.X = 0d;
            ClearEdgeFadeMask();
            return;
        }

        var clamped = Math.Clamp(double.IsFinite(scrollOffset) ? scrollOffset : 0d, 0d, overflow);
        _scrollOffset = clamped;
        _childTransform.X = -clamped;

        var (leftFade, rightFade) = LyricHorizontalScrollCalculator.CalculateEdgeFadeWidths(
            clamped,
            _contentWidth,
            _viewportWidth);
        var leftPx = (int)Math.Round(leftFade);
        var rightPx = (int)Math.Round(rightFade);
        var widthPx = (int)Math.Round(_viewportWidth);

        if (widthPx <= 0 || (leftPx <= 0 && rightPx <= 0))
        {
            ClearEdgeFadeMask();
            return;
        }

        var maskKey = (leftPx, rightPx, widthPx);
        if (maskKey == _lastMaskKey && OpacityMask != null)
            return;

        _lastMaskKey = maskKey;
        OpacityMask = CreateEdgeFadeBrush(leftPx, rightPx, widthPx);
    }

    private void ResetScrollVisualState()
    {
        _viewportWidth = 0d;
        _contentWidth = 0d;
        _scrollOffset = 0d;
        _childTransform.X = 0d;
        if (Child != null && ReferenceEquals(Child.RenderTransform, _childTransform))
            Child.RenderTransform = null;

        ClearOverflowClipAndMask();
    }

    private void ClearOverflowClipAndMask()
    {
        if (Clip != null)
            Clip = null;
        _lastClipKey = default;
        ClearEdgeFadeMask();
    }

    private void ClearEdgeFadeMask()
    {
        if (OpacityMask != null)
            OpacityMask = null;
        _lastMaskKey = default;
    }

    private void UpdateHorizontalClip(Size finalSize)
    {
        if (OverflowWidth <= 0d)
        {
            if (Clip != null)
                Clip = null;
            _lastClipKey = default;
            return;
        }

        var widthPx = (int)Math.Ceiling(finalSize.Width);
        var heightPx = (int)Math.Ceiling(finalSize.Height);
        var clipKey = (widthPx, heightPx);
        if (clipKey == _lastClipKey && Clip != null)
            return;

        _lastClipKey = clipKey;
        Clip = new RectangleGeometry(new Rect(
            0d,
            -VerticalClipSlack,
            Math.Max(0d, finalSize.Width),
            Math.Max(0d, finalSize.Height) + VerticalClipSlack * 2d));
    }

    private static ImmutableLinearGradientBrush CreateEdgeFadeBrush(int leftPx, int rightPx, int widthPx)
    {
        var leftRatio = Math.Clamp(leftPx / (double)widthPx, 0d, 0.45d);
        var rightRatio = Math.Clamp(rightPx / (double)widthPx, 0d, 0.45d);
        var opaque = Colors.White;
        var transparent = Color.FromArgb(0, 255, 255, 255);

        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0d, 0.5d, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1d, 0.5d, RelativeUnit.Relative)
        };

        if (leftRatio > 0d)
        {
            brush.GradientStops.Add(new GradientStop(transparent, 0d));
            brush.GradientStops.Add(new GradientStop(opaque, leftRatio));
        }
        else
        {
            brush.GradientStops.Add(new GradientStop(opaque, 0d));
        }

        if (rightRatio > 0d)
        {
            brush.GradientStops.Add(new GradientStop(opaque, 1d - rightRatio));
            brush.GradientStops.Add(new GradientStop(transparent, 1d));
        }
        else
        {
            brush.GradientStops.Add(new GradientStop(opaque, 1d));
        }

        return new ImmutableLinearGradientBrush(brush);
    }
}
