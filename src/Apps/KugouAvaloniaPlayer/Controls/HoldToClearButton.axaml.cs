using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Vela.Avalonia.Motion;

namespace KugouAvaloniaPlayer.Controls;

/// <summary>History deletion requires a continuous pointer or keyboard hold.</summary>
public partial class HoldToClearButton : UserControl
{
    private const double HoldSeconds = 1.1;
    private readonly SpringChannel _progress = new(0, VelaMotionTokens.Springs.Smooth);
    private readonly SpringChannel _scale = new(1, VelaMotionTokens.Springs.Snappy);
    private readonly ScaleTransform _transform = new();
    private readonly SpringRunner _runner;
    private long _started;
    private Key? _key;
    private IPointer? _pointer;
    private bool _confirmed;

    public HoldToClearButton()
    {
        InitializeComponent();
        Shell.RenderTransformOrigin = RelativePoint.Center;
        Shell.RenderTransform = _transform;
        ContentGrid.SizeChanged += (_, _) => UpdateFill();
        _runner = new SpringRunner(this, Tick);
    }

    public string Label { get; set; } = string.Empty;
    public event EventHandler? Confirmed;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateLabel();
        UpdateFill();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Cancel();
        _runner.Stop();
        _scale.Jump(1);
        _progress.Jump(_confirmed ? 1 : 0);
        UpdateFill();
        base.OnDetachedFromVisualTree(e);
    }

    public void Reset()
    {
        _confirmed = false;
        UpdateLabel();
        if (VelaMotion.IsReducedMotionEffective(this))
        {
            _progress.Jump(0);
            _scale.Jump(1);
            UpdateFill();
            return;
        }
        _progress.SetTarget(0);
        _runner.Wake();
    }

    private void UpdateLabel()
    {
        IdleLabel.Text = FillLabel.Text = _confirmed ? "已清空" : Label;
        var icon = _confirmed ? "VelaIconCheck" : "VelaIconTrash";
        if (this.TryFindResource(icon, ActualThemeVariant, out var resource))
            IdleIcon.Data = FillIcon.Data = resource as Geometry;
    }

    private bool IsHolding => _pointer != null || _key != null;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (IsHolding || _confirmed || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        Focus();
        _pointer = e.Pointer;
        e.Pointer.Capture(this);
        BeginHold();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer == _pointer && !new Rect(Bounds.Size).Inflate(24).Contains(e.GetPosition(this)))
            Cancel();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer == _pointer)
        {
            Cancel();
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer == _pointer)
            Cancel();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Enter or Key.Space))
            return;

        if (!IsHolding && !_confirmed)
        {
            _key = e.Key;
            BeginHold();
        }
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Key == _key)
        {
            Cancel();
            e.Handled = true;
        }
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        Cancel();
    }

    private void BeginHold()
    {
        _started = Stopwatch.GetTimestamp();
        if (!VelaMotion.IsReducedMotionEffective(this))
            _scale.SetTarget(0.972);
        _runner.Wake();
    }

    private void Cancel()
    {
        if (!IsHolding)
            return;

        var pointer = _pointer;
        _pointer = null;
        _key = null;
        if (pointer?.Captured == this)
            pointer.Capture(null);
        _scale.SetTarget(1);
        _progress.SetTarget(0);
        _runner.Wake();
    }

    private bool Tick(double elapsed)
    {
        if (!IsEffectivelyEnabled)
            Cancel();

        var active = _scale.Step(elapsed);
        if (IsHolding)
        {
            _progress.Jump(Math.Min(1, Stopwatch.GetElapsedTime(_started).TotalSeconds / HoldSeconds));
            if (_progress.Value >= 1)
            {
                Cancel();
                _confirmed = true;
                _progress.Jump(1);
                UpdateLabel();
                Confirmed?.Invoke(this, EventArgs.Empty);
            }
            active = true;
        }
        else
        {
            active |= _progress.Step(elapsed);
        }

        UpdateFill();
        return active;
    }

    private void UpdateFill()
    {
        _transform.ScaleX = _transform.ScaleY = _scale.Value;
        var width = ContentGrid.Bounds.Width;
        var height = ContentGrid.Bounds.Height;
        FillClip.Width = width * Math.Clamp(_progress.Value, 0, 1);
        FillClip.Height = height;
        Fill.Width = width;
        Fill.Height = height;
    }
}
