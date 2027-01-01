using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Avalonia.Motion;
using Vela.Avalonia.Tokens;

namespace KugouAvaloniaPlayer.Controls;

/// <summary>
/// Fixed-footprint overlay panel that keeps a constant layout slot (e.g. 32x32) in its parent container
/// while anchoring its morphing child to the bottom-center so it expands freely upward without shifting siblings.
/// </summary>
public sealed class BottomAnchorOverlayPanel : Panel
{
    public static readonly StyledProperty<double> SlotSizeProperty =
        AvaloniaProperty.Register<BottomAnchorOverlayPanel, double>(nameof(SlotSize), 32.0);

    public static readonly StyledProperty<double> BottomOutsetProperty =
        AvaloniaProperty.Register<BottomAnchorOverlayPanel, double>(nameof(BottomOutset), 0.0);

    public double SlotSize
    {
        get => GetValue(SlotSizeProperty);
        set => SetValue(SlotSizeProperty, value);
    }

    public double BottomOutset
    {
        get => GetValue(BottomOutsetProperty);
        set => SetValue(BottomOutsetProperty, value);
    }

    static BottomAnchorOverlayPanel()
    {
        AffectsMeasure<BottomAnchorOverlayPanel>(SlotSizeProperty);
        AffectsArrange<BottomAnchorOverlayPanel>(BottomOutsetProperty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);
        foreach (var child in Children)
            child.Measure(unconstrained);

        var slot = Math.Max(0.0, SlotSize);
        return new Size(slot, slot);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var outset = BottomOutset;
        foreach (var child in Children)
        {
            var desired = child.DesiredSize;
            var x = (finalSize.Width - desired.Width) * 0.5;
            var y = finalSize.Height + outset - desired.Height;
            child.Arrange(new Rect(x, y, desired.Width, desired.Height));
        }

        return finalSize;
    }
}

/// <summary>
/// Vela-aligned morphing volume button that expands smoothly upward out of its compact button slot
/// into an elevated Liquid Glass capsule containing a vertical elastic slider and stationary mute button.
/// </summary>
public partial class VolumeMorphButton : UserControl
{
    private const double CollapsedCornerRadius = 12.0;
    private const double ExpandedBottomOutset = 6.0;
    private const double ThumbSize = 14.0;
    private const double ThumbHalf = ThumbSize * 0.5;
    private const double DefaultRailHeight = 110.0;
    private const double OverscrollLimitPx = 18.0;
    private static readonly TimeSpan CollapseGraceDelay = TimeSpan.FromMilliseconds(190);

    public static readonly StyledProperty<double> VolumeProperty =
        AvaloniaProperty.Register<VolumeMorphButton, double>(
            nameof(Volume),
            1.0,
            defaultBindingMode: BindingMode.TwoWay,
            coerce: static (_, v) => double.IsNaN(v) ? 0.0 : Math.Clamp(v, 0.0, 1.0));

    public static readonly StyledProperty<bool> IsMutedProperty =
        AvaloniaProperty.Register<VolumeMorphButton, bool>(nameof(IsMuted), false);

    public static readonly StyledProperty<bool> IsOpenProperty =
        AvaloniaProperty.Register<VolumeMorphButton, bool>(
            nameof(IsOpen),
            false,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> TriggerSizeProperty =
        AvaloniaProperty.Register<VolumeMorphButton, double>(nameof(TriggerSize), 32.0);

    public static readonly StyledProperty<double> ExpandedWidthProperty =
        AvaloniaProperty.Register<VolumeMorphButton, double>(nameof(ExpandedWidth), 46.0);

    public static readonly StyledProperty<double> ExpandedHeightProperty =
        AvaloniaProperty.Register<VolumeMorphButton, double>(nameof(ExpandedHeight), 204.0);

    public static readonly StyledProperty<double> ExpandedBlurRadiusProperty =
        AvaloniaProperty.Register<VolumeMorphButton, double>(nameof(ExpandedBlurRadius), 16.0);

    public static readonly StyledProperty<VelaSurfaceMaterial> SurfaceMaterialProperty =
        AvaloniaProperty.Register<VolumeMorphButton, VelaSurfaceMaterial>(
            nameof(SurfaceMaterial),
            VelaSurfaceMaterial.LiquidGlass);

    public static readonly StyledProperty<ICommand?> ToggleMuteCommandProperty =
        AvaloniaProperty.Register<VolumeMorphButton, ICommand?>(nameof(ToggleMuteCommand));

    public double Volume
    {
        get => GetValue(VolumeProperty);
        set => SetValue(VolumeProperty, value);
    }

    public bool IsMuted
    {
        get => GetValue(IsMutedProperty);
        set => SetValue(IsMutedProperty, value);
    }

    public bool IsOpen
    {
        get => GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public double TriggerSize
    {
        get => GetValue(TriggerSizeProperty);
        set => SetValue(TriggerSizeProperty, value);
    }

    public double ExpandedWidth
    {
        get => GetValue(ExpandedWidthProperty);
        set => SetValue(ExpandedWidthProperty, value);
    }

    public double ExpandedHeight
    {
        get => GetValue(ExpandedHeightProperty);
        set => SetValue(ExpandedHeightProperty, value);
    }

    public double ExpandedBlurRadius
    {
        get => GetValue(ExpandedBlurRadiusProperty);
        set => SetValue(ExpandedBlurRadiusProperty, value);
    }

    public VelaSurfaceMaterial SurfaceMaterial
    {
        get => GetValue(SurfaceMaterialProperty);
        set => SetValue(SurfaceMaterialProperty, value);
    }

    public ICommand? ToggleMuteCommand
    {
        get => GetValue(ToggleMuteCommandProperty);
        set => SetValue(ToggleMuteCommandProperty, value);
    }

    public event EventHandler? MuteToggled;

    private readonly SpringRunner _runner;
    private readonly SpringChannel _morphW = new(32.0, VelaMotionTokens.Springs.Snappy);
    private readonly SpringChannel _morphH = new(32.0, VelaMotionTokens.Springs.Snappy);
    private readonly SpringChannel _morphRadius = new(CollapsedCornerRadius, VelaMotionTokens.Springs.Snappy);
    private readonly SpringChannel _reveal = new(0.0, VelaMotionTokens.Springs.Snappy);

    private readonly SpringChannel _sliderPos = new(1.0, VelaMotionTokens.Springs.Snappy);
    private readonly SpringChannel _sliderOver = new(0.0, VelaMotionTokens.Springs.SnapBack);
    private readonly SpringChannel _sliderEmphasis = new(0.0, VelaMotionTokens.Springs.Snappy);
    private readonly SpringChannel _iconScale = new(1.0, VelaMotionTokens.Springs.Snappy);

    private readonly TranslateTransform _expandedRevealTranslate = new(0.0, 0.0);
    private readonly ScaleTransform _trackHoverScale = new(1.0, 1.0);
    private readonly ScaleTransform _elasticScale = new(1.0, 1.0);
    private readonly ScaleTransform _thumbScale = new(0.92, 0.92);
    private readonly TranslateTransform _thumbTranslate = new(0.0, 0.0);
    private readonly ScaleTransform _iconScaleTransform = new(1.0, 1.0);

    private DispatcherTimer? _collapseTimer;
    private TopLevel? _hookedTopLevel;
    private bool _isDraggingSlider;
    private bool _isSliderPointerOver;
    private bool _lastGlassActive;
    private VelaSurfaceMaterial? _appliedMaterial;
    private bool _lastElasticTopOrigin;

    static VolumeMorphButton()
    {
        VolumeProperty.Changed.AddClassHandler<VolumeMorphButton>((c, _) => c.OnVolumeChanged());
        IsMutedProperty.Changed.AddClassHandler<VolumeMorphButton>((c, _) => c.SyncMuteIcon());
        IsOpenProperty.Changed.AddClassHandler<VolumeMorphButton>((c, e) => c.OnIsOpenChanged(e.NewValue is true));
        TriggerSizeProperty.Changed.AddClassHandler<VolumeMorphButton>((c, _) => c.SyncTriggerSize());
        ExpandedWidthProperty.Changed.AddClassHandler<VolumeMorphButton>((c, _) => c.UpdateMorphTargets(animate: c.IsOpen));
        ExpandedHeightProperty.Changed.AddClassHandler<VolumeMorphButton>((c, _) => c.UpdateMorphTargets(animate: c.IsOpen));
        ExpandedBlurRadiusProperty.Changed.AddClassHandler<VolumeMorphButton>((c, _) => c.SyncSurfaceMaterial(c._lastGlassActive, force: true));
        SurfaceMaterialProperty.Changed.AddClassHandler<VolumeMorphButton>((c, _) => c.SyncSurfaceMaterial(c._lastGlassActive, force: true));
    }

    public VolumeMorphButton()
    {
        InitializeComponent();

        _runner = new SpringRunner(this, OnTick);

        ExpandedRegion.RenderTransform = _expandedRevealTranslate;

        SliderTrack.RenderTransformOrigin = RelativePoint.Center;
        SliderTrack.RenderTransform = _trackHoverScale;

        TrackHost.RenderTransformOrigin = new RelativePoint(0.5, 1.0, RelativeUnit.Relative);
        TrackHost.RenderTransform = _elasticScale;

        SliderThumb.RenderTransformOrigin = RelativePoint.Center;
        SliderThumb.RenderTransform = new TransformGroup { Children = { _thumbScale, _thumbTranslate } };

        IconPanel.RenderTransformOrigin = RelativePoint.Center;
        IconPanel.RenderTransform = _iconScaleTransform;

        SliderHitArea.SizeChanged += (_, _) => ApplySliderVisual();

        SyncTriggerSize();
        SyncMuteIcon();
        SyncPercentText();
        _sliderPos.Jump(Math.Clamp(Volume, 0.0, 1.0));
        UpdateMorphTargets(animate: false);
        ApplySliderVisual();
    }

    public void Open()
    {
        CancelCollapseTimer();
        SetCurrentValue(IsOpenProperty, true);
    }

    public void Close()
    {
        CancelCollapseTimer();
        SetCurrentValue(IsOpenProperty, false);
    }

    public void Collapse(bool immediate = false)
    {
        CancelCollapseTimer();
        _isDraggingSlider = false;
        _isSliderPointerOver = false;
        _sliderEmphasis.SetTarget(0.0);
        _sliderOver.SetTarget(0.0);

        if (IsOpen)
            SetCurrentValue(IsOpenProperty, false);

        if (immediate)
            UpdateMorphTargets(animate: false);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (IsOpen)
            AttachOutsideClickHook();

        _sliderPos.Jump(Math.Clamp(Volume, 0.0, 1.0));
        SyncPercentText();
        SyncMuteIcon();
        UpdateMorphTargets(animate: false);
        ApplySliderVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        CancelCollapseTimer();
        DetachOutsideClickHook();
        _isDraggingSlider = false;
        _isSliderPointerOver = false;
        _runner.Stop();
        SetGlassActive(false);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        switch (e.Key)
        {
            case Key.Escape when IsOpen:
                Close();
                e.Handled = true;
                break;
            case Key.Up:
                AdjustVolume(0.05);
                Open();
                e.Handled = true;
                break;
            case Key.PageUp:
                AdjustVolume(0.10);
                Open();
                e.Handled = true;
                break;
            case Key.Down:
                AdjustVolume(-0.05);
                Open();
                e.Handled = true;
                break;
            case Key.PageDown:
                AdjustVolume(-0.10);
                Open();
                e.Handled = true;
                break;
            case Key.Enter:
            case Key.Space:
            case Key.M:
                InvokeMuteToggle();
                e.Handled = true;
                break;
        }
    }

    private void SyncTriggerSize()
    {
        var size = Math.Max(24.0, TriggerSize);
        Width = size;
        Height = size;
        AnchorPanel.SlotSize = size;
        MuteButton.Width = size;
        MuteButton.Height = size;
        UpdateMorphTargets(animate: false);
    }

    private void SyncMuteIcon()
    {
        var muted = IsMuted;
        VolumeOnIcon.IsVisible = !muted;
        VolumeOffIcon.IsVisible = muted;
    }

    private void SyncPercentText()
    {
        var pct = (int)Math.Round(Math.Clamp(Volume, 0.0, 1.0) * 100.0);
        PercentText.Text = $"{pct}%";
    }

    private void OnVolumeChanged()
    {
        var clamped = Math.Clamp(Volume, 0.0, 1.0);
        SyncPercentText();

        if (_isDraggingSlider)
            return;

        if (!IsOpen || VelaMotion.IsReducedMotionEffective(this) || TopLevel.GetTopLevel(this) is null)
        {
            _sliderPos.Jump(clamped);
            ApplySliderVisual();
        }
        else
        {
            _sliderPos.SetTarget(clamped, VelaMotionTokens.Springs.Snappy);
            _runner.Wake();
        }
    }

    private void OnIsOpenChanged(bool open)
    {
        if (open)
        {
            CancelCollapseTimer();
            AttachOutsideClickHook();
            _sliderPos.Jump(Math.Clamp(Volume, 0.0, 1.0));
            ApplySliderVisual();
        }
        else
        {
            DetachOutsideClickHook();
            _isSliderPointerOver = false;
            _sliderEmphasis.SetTarget(0.0, VelaMotionTokens.Springs.Snappy);
            _sliderOver.SetTarget(0.0, VelaMotionTokens.Springs.SnapBack);
        }

        UpdateMorphTargets(animate: true);
    }

    private void UpdateMorphTargets(bool animate)
    {
        var triggerSize = Math.Max(24.0, TriggerSize);
        var targetW = IsOpen ? Math.Max(triggerSize, ExpandedWidth) : triggerSize;
        var targetH = IsOpen ? Math.Max(triggerSize, ExpandedHeight) : triggerSize;
        var targetR = IsOpen ? Math.Min(targetW, targetH) * 0.5 : CollapsedCornerRadius;
        var targetReveal = IsOpen ? 1.0 : 0.0;

        if (!animate || VelaMotion.IsReducedMotionEffective(this) || TopLevel.GetTopLevel(this) is null)
        {
            _morphW.Jump(targetW);
            _morphH.Jump(targetH);
            _morphRadius.Jump(targetR);
            _reveal.Jump(targetReveal);
            ApplyMorphVisual();
        }
        else
        {
            _morphW.SetTarget(targetW, VelaMotionTokens.Springs.Snappy);
            _morphH.SetTarget(targetH, VelaMotionTokens.Springs.Snappy);
            _morphRadius.SetTarget(targetR, VelaMotionTokens.Springs.Snappy);
            _reveal.SetTarget(targetReveal, VelaMotionTokens.Springs.Snappy);
            _runner.Wake();
        }
    }

    private bool OnTick(double dt)
    {
        var active = _morphW.Step(dt);
        active |= _morphH.Step(dt);
        active |= _morphRadius.Step(dt);
        active |= _reveal.Step(dt);
        active |= _sliderPos.Step(dt);
        active |= _sliderOver.Step(dt);
        active |= _sliderEmphasis.Step(dt);
        active |= _iconScale.Step(dt);

        ApplyMorphVisual();
        ApplySliderVisual();

        var iconScale = Math.Clamp(_iconScale.Value, 0.7, 1.25);
        _iconScaleTransform.ScaleX = iconScale;
        _iconScaleTransform.ScaleY = iconScale;

        return active;
    }

    private void ApplyMorphVisual()
    {
        var w = Math.Max(24.0, _morphW.Value);
        var h = Math.Max(24.0, _morphH.Value);
        var r = Math.Clamp(_morphRadius.Value, 6.0, Math.Min(w, h) * 0.5);
        var rev = Math.Clamp(_reveal.Value, 0.0, 1.0);
        var corner = new CornerRadius(r);

        ShellRoot.Width = w;
        ShellRoot.Height = h;
        ForegroundClip.CornerRadius = corner;

        var bottomOutset = ExpandedBottomOutset * rev;
        AnchorPanel.BottomOutset = bottomOutset;
        MuteButton.Margin = new Thickness(0, 0, 0, bottomOutset);
        MuteButton.CornerRadius = new CornerRadius(CollapsedCornerRadius + (TriggerSize * 0.5 - CollapsedCornerRadius) * rev);

        var glassActive = rev > 0.006 || IsOpen;
        SetGlassActive(glassActive);
        if (glassActive)
        {
            GlassSurface.CornerRadius = corner;
            GlassCardSurface.CornerRadius = corner;
            SolidSurface.CornerRadius = corner;
            HairlineBorder.CornerRadius = corner;
            GlassHost.Opacity = Math.Clamp(rev * 1.35, 0.0, 1.0);
        }

        var contentOpacity = Math.Clamp((rev - 0.14) / 0.62, 0.0, 1.0);
        ExpandedRegion.Opacity = contentOpacity;
        ExpandedRegion.IsVisible = contentOpacity > 0.01 || IsOpen;
        ExpandedRegion.IsHitTestVisible = IsOpen && contentOpacity > 0.35;
        _expandedRevealTranslate.Y = (1.0 - contentOpacity) * 8.0;
    }

    private void SetGlassActive(bool active)
    {
        SyncSurfaceMaterial(active, force: false);
    }

    private void SyncSurfaceMaterial(bool active, bool force)
    {
        var material = SurfaceMaterial;
        if (!force && _lastGlassActive == active && _appliedMaterial == material)
            return;

        _lastGlassActive = active;
        _appliedMaterial = material;

        if (!active)
        {
            GlassHost.IsVisible = false;
            GlassHost.Opacity = 0.0;
            GlassSurface.BlurRadius = 0.0;
            GlassSurface.IsVisible = false;
            GlassCardSurface.BlurBackground = false;
            GlassCardSurface.IsVisible = false;
            SolidSurface.IsVisible = false;
            HairlineBorder.IsVisible = false;
            return;
        }

        GlassHost.IsVisible = true;
        var blurRadius = Math.Max(0.0, ExpandedBlurRadius);

        switch (material)
        {
            case VelaSurfaceMaterial.LiquidGlass:
                GlassSurface.Classes.Set("frosted", false);
                GlassSurface.IsVisible = true;
                GlassSurface.BlurRadius = blurRadius;
                GlassCardSurface.BlurBackground = false;
                GlassCardSurface.IsVisible = false;
                SolidSurface.IsVisible = false;
                HairlineBorder.IsVisible = true;
                break;

            case VelaSurfaceMaterial.Frosted:
                GlassSurface.Classes.Set("frosted", true);
                GlassSurface.IsVisible = true;
                GlassSurface.BlurRadius = blurRadius;
                GlassCardSurface.BlurBackground = false;
                GlassCardSurface.IsVisible = false;
                SolidSurface.IsVisible = false;
                HairlineBorder.IsVisible = false;
                break;

            case VelaSurfaceMaterial.GlassCard:
                GlassSurface.BlurRadius = 0.0;
                GlassSurface.IsVisible = false;
                GlassCardSurface.IsVisible = true;
                GlassCardSurface.BlurBackground = true;
                SolidSurface.IsVisible = false;
                HairlineBorder.IsVisible = false;
                break;

            default:
                GlassSurface.BlurRadius = 0.0;
                GlassSurface.IsVisible = false;
                GlassCardSurface.BlurBackground = false;
                GlassCardSurface.IsVisible = false;
                SolidSurface.IsVisible = true;
                HairlineBorder.IsVisible = false;
                break;
        }
    }

    private void ApplySliderVisual()
    {
        var railHeight = GetRailHeight();
        var pos = Math.Clamp(_sliderPos.Value, 0.0, 1.0);
        var emphasis = Math.Clamp(_sliderEmphasis.Value, 0.0, 1.0);
        var over = _sliderOver.Value;

        SliderFill.Height = Math.Clamp(pos * railHeight, 0.0, railHeight);

        var trackScaleX = 1.0 + 0.28 * emphasis;
        _trackHoverScale.ScaleX = trackScaleX;
        _trackHoverScale.ScaleY = 1.0;

        var stretch = Math.Abs(over);
        if (stretch > 0.01)
        {
            var topOrigin = over < 0.0;
            if (topOrigin != _lastElasticTopOrigin)
            {
                _lastElasticTopOrigin = topOrigin;
                TrackHost.RenderTransformOrigin = topOrigin
                    ? new RelativePoint(0.5, 0.0, RelativeUnit.Relative)
                    : new RelativePoint(0.5, 1.0, RelativeUnit.Relative);
            }

            var scaleY = 1.0 + stretch / 140.0;
            _elasticScale.ScaleY = scaleY;
            _elasticScale.ScaleX = 1.0 / Math.Sqrt(scaleY);
        }
        else
        {
            _elasticScale.ScaleX = 1.0;
            _elasticScale.ScaleY = 1.0;
        }

        var thumbY = (1.0 - pos) * railHeight - over * 0.22;
        _thumbTranslate.Y = thumbY;

        var thumbScale = 0.92 + 0.24 * emphasis;
        _thumbScale.ScaleX = thumbScale;
        _thumbScale.ScaleY = thumbScale;
    }

    private double GetRailHeight()
    {
        var h = SliderHitArea.Bounds.Height;
        return h > ThumbSize + 8.0 ? h - ThumbSize : DefaultRailHeight;
    }

    private void UpdateVolumeFromPointer(Point pointerInHitArea, bool animatePosition)
    {
        var railHeight = GetRailHeight();
        var yInRail = pointerInHitArea.Y - ThumbHalf;
        var rawRatio = 1.0 - yInRail / railHeight;

        double over = 0.0;
        if (rawRatio > 1.0)
        {
            var excessPx = (rawRatio - 1.0) * railHeight;
            over = OverscrollLimitPx * Math.Tanh(excessPx / 48.0);
        }
        else if (rawRatio < 0.0)
        {
            var excessPx = -rawRatio * railHeight;
            over = -OverscrollLimitPx * Math.Tanh(excessPx / 48.0);
        }

        var clamped = Math.Clamp(rawRatio, 0.0, 1.0);
        if (animatePosition && !VelaMotion.IsReducedMotionEffective(this) && TopLevel.GetTopLevel(this) is not null)
        {
            _sliderPos.SetTarget(clamped, VelaMotionTokens.Springs.Snappy);
            _sliderOver.Jump(over);
            _runner.Wake();
        }
        else
        {
            _sliderPos.Jump(clamped);
            _sliderOver.Jump(over);
            ApplySliderVisual();
        }

        if (Math.Abs(Volume - clamped) > 1e-4)
            SetCurrentValue(VolumeProperty, clamped);
    }

    private void AdjustVolume(double delta)
    {
        var next = Math.Clamp(Volume + delta, 0.0, 1.0);
        if (Math.Abs(Volume - next) > 1e-4)
            SetCurrentValue(VolumeProperty, next);
    }

    private void InvokeMuteToggle()
    {
        if (!VelaMotion.IsReducedMotionEffective(this) && TopLevel.GetTopLevel(this) is not null)
        {
            _iconScale.SetTarget(1.0, VelaMotionTokens.Springs.Snappy, initialVelocity: -3.4);
            _runner.Wake();
        }

        if (ToggleMuteCommand?.CanExecute(null) == true)
            ToggleMuteCommand.Execute(null);

        MuteToggled?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleCollapse()
    {
        if (_isDraggingSlider || !IsOpen)
            return;

        _collapseTimer ??= CreateCollapseTimer();
        _collapseTimer.Stop();
        _collapseTimer.Start();
    }

    private DispatcherTimer CreateCollapseTimer()
    {
        var timer = new DispatcherTimer { Interval = CollapseGraceDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_isDraggingSlider && !ShellRoot.IsPointerOver)
                SetCurrentValue(IsOpenProperty, false);
        };
        return timer;
    }

    private void CancelCollapseTimer()
    {
        _collapseTimer?.Stop();
    }

    private void AttachOutsideClickHook()
    {
        DetachOutsideClickHook();
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
            return;

        _hookedTopLevel = topLevel;
        _hookedTopLevel.AddHandler(PointerPressedEvent, OnTopLevelPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void DetachOutsideClickHook()
    {
        if (_hookedTopLevel is null)
            return;

        _hookedTopLevel.RemoveHandler(PointerPressedEvent, OnTopLevelPointerPressed);
        _hookedTopLevel = null;
    }

    private void OnTopLevelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsOpen || _isDraggingSlider)
            return;

        if (e.Source is Visual visual && this.IsVisualAncestorOf(visual))
            return;

        Close();
    }

    private void ShellRoot_OnPointerEntered(object? sender, PointerEventArgs e)
    {
        Open();
    }

    private void ShellRoot_OnPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingSlider)
            ScheduleCollapse();
    }

    private void ShellRoot_OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Math.Abs(e.Delta.Y) < 1e-6)
            return;

        var step = _isSliderPointerOver ? 0.02 : 0.05;
        AdjustVolume(step * e.Delta.Y);
        Open();
        e.Handled = true;
    }

    private void MuteButton_OnClick(object? sender, RoutedEventArgs e)
    {
        InvokeMuteToggle();
        e.Handled = true;
    }

    private void SliderHitArea_OnPointerEntered(object? sender, PointerEventArgs e)
    {
        _isSliderPointerOver = true;
        if (!_isDraggingSlider)
        {
            _sliderEmphasis.SetTarget(0.55, VelaMotionTokens.Springs.Snappy);
            _runner.Wake();
        }
    }

    private void SliderHitArea_OnPointerExited(object? sender, PointerEventArgs e)
    {
        _isSliderPointerOver = false;
        if (!_isDraggingSlider)
        {
            _sliderEmphasis.SetTarget(0.0, VelaMotionTokens.Springs.Snappy);
            _runner.Wake();
        }
    }

    private void SliderHitArea_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(SliderHitArea).Properties.IsLeftButtonPressed)
            return;

        CancelCollapseTimer();
        _isDraggingSlider = true;
        e.Pointer.Capture(SliderHitArea);

        _sliderEmphasis.SetTarget(1.0, VelaMotionTokens.Springs.Snappy);
        _runner.Wake();

        UpdateVolumeFromPointer(e.GetPosition(SliderHitArea), animatePosition: true);
        e.Handled = true;
    }

    private void SliderHitArea_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingSlider)
            return;

        UpdateVolumeFromPointer(e.GetPosition(SliderHitArea), animatePosition: false);
        e.Handled = true;
    }

    private void SliderHitArea_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingSlider)
            return;

        EndSliderDrag(e.Pointer, e.GetPosition(ShellRoot));
        e.Handled = true;
    }

    private void SliderHitArea_OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDraggingSlider)
            return;

        EndSliderDrag(e.Pointer, pointerInShell: null);
    }

    private void EndSliderDrag(IPointer pointer, Point? pointerInShell)
    {
        _isDraggingSlider = false;
        if (ReferenceEquals(pointer.Captured, SliderHitArea))
            pointer.Capture(null);

        _sliderOver.SetTarget(0.0, VelaMotionTokens.Springs.SnapBack);
        _sliderEmphasis.SetTarget(_isSliderPointerOver ? 0.55 : 0.0, VelaMotionTokens.Springs.Snappy);
        _runner.Wake();

        var insideShell = pointerInShell.HasValue
            ? new Rect(ShellRoot.Bounds.Size).Contains(pointerInShell.Value)
            : ShellRoot.IsPointerOver;

        if (!insideShell)
            ScheduleCollapse();
    }
}
