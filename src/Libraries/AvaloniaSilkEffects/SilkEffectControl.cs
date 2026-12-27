using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaSilkEffects.Engine;
using Silk.NET.OpenGL;
using System.Diagnostics;

namespace AvaloniaSilkEffects;

public sealed class EffectInitializationFailedEventArgs(string message, Exception? exception = null) : EventArgs
{
    public string Message { get; } = message;
    public Exception? Exception { get; } = exception;
}

/// <summary>
/// Hosts an <see cref="IEffectScene"/> rendered with OpenGL through Avalonia's <see cref="OpenGlControlBase"/>.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Avalonia OpenGlControlBase lifetime is framework-managed; GPU device is released in OnOpenGlDeinit/OnOpenGlLost.")]
public class SilkEffectControl : OpenGlControlBase
{
    public static readonly StyledProperty<IEffectScene?> SceneProperty =
        AvaloniaProperty.Register<SilkEffectControl, IEffectScene?>(nameof(Scene));

    public static readonly StyledProperty<IBackdropPass?> BackdropPassProperty =
        AvaloniaProperty.Register<SilkEffectControl, IBackdropPass?>(nameof(BackdropPass));

    public static readonly StyledProperty<bool> IsPausedProperty =
        AvaloniaProperty.Register<SilkEffectControl, bool>(nameof(IsPaused));

    public static readonly StyledProperty<EffectRenderMode> RenderModeProperty =
        AvaloniaProperty.Register<SilkEffectControl, EffectRenderMode>(nameof(RenderMode), EffectRenderMode.Continuous);

    public static readonly StyledProperty<int> TargetFrameRateProperty =
        AvaloniaProperty.Register<SilkEffectControl, int>(nameof(TargetFrameRate), 0, coerce: (_, value) => Math.Clamp(value, 0, 240));

    public static readonly StyledProperty<Color> ClearColorProperty =
        AvaloniaProperty.Register<SilkEffectControl, Color>(nameof(ClearColor), Colors.Transparent);

    /// <summary>
    /// Extra content scale on top of the window's DPI scaling. A host that cancels an
    /// ancestor's scale transform (so the GL surface keeps native resolution) sets this
    /// to the cancelled factor; scenes then lay out against a correspondingly smaller
    /// logical viewport and render it at full resolution.
    /// </summary>
    public static readonly AttachedProperty<double> ContentScaleProperty =
        AvaloniaProperty.RegisterAttached<SilkEffectControl, Visual, double>(
            "ContentScale", 1d, inherits: true);

    public static readonly DirectProperty<SilkEffectControl, string?> LastErrorProperty =
        AvaloniaProperty.RegisterDirect<SilkEffectControl, string?>(nameof(LastError), control => control.LastError);

    private readonly EffectFrameClock _clock = new();
    private readonly EffectFramePacer _pacer = new();
    private readonly Stopwatch _renderStopwatch = Stopwatch.StartNew();
    private IDisposable? _nextFrameRequest;
    private GL? _gl;
    private EffectDevice? _device;
    private IEffectScene? _activeScene;
    private IBackdropPass? _activeBackdrop;
    private PixelSize _lastPixelSize;
    private double _lastRenderScaling;
    private TimeSpan _lastPresentationTimestamp;
    private ulong _submittedFrames;
    private string? _lastError;
    private readonly List<Visual> _visibilityAncestors = [];
    private IActivatableLifetime? _activatableLifetime;
    private bool _isLifetimeBackgrounded;
    private bool _isAttached;
    private bool _renderFailed;

    private static bool _isApplicationBackgrounded;
    public static event Action? ApplicationBackgroundedChanged;

    public static bool IsApplicationBackgrounded => _isApplicationBackgrounded;

    public static void SetApplicationBackgrounded(bool backgrounded)
    {
        if (_isApplicationBackgrounded == backgrounded)
            return;

        _isApplicationBackgrounded = backgrounded;
        ApplicationBackgroundedChanged?.Invoke();
    }

    /// <summary>Include on-demand requests and seeks in the frame budget. By default,
    /// explicit redraws remain immediate and only the continuous loop is paced.</summary>
    public bool PaceExplicitRedraws { get; set; }

    /// <summary>Opt into checking driver errors after each submitted frame.</summary>
    public bool CheckGlErrors { get; set; }
    public int GlErrorCount { get; private set; }

    // Includes ancestor visibility, native window state, and mobile background lifecycle.
    // IsVisible alone stays true on children when hidden to tray or backgrounded on mobile.
    protected bool IsRenderingActive { get; private set; }
    public bool IsEffectivelyRendering => IsRenderingActive;
    public event EventHandler? RenderingActivityChanged;

    public IEffectScene? Scene
    {
        get => GetValue(SceneProperty);
        set => SetValue(SceneProperty, value);
    }

    public IBackdropPass? BackdropPass
    {
        get => GetValue(BackdropPassProperty);
        set => SetValue(BackdropPassProperty, value);
    }

    public bool IsPaused
    {
        get => GetValue(IsPausedProperty);
        set => SetValue(IsPausedProperty, value);
    }

    public EffectRenderMode RenderMode
    {
        get => GetValue(RenderModeProperty);
        set => SetValue(RenderModeProperty, value);
    }

    public int TargetFrameRate
    {
        get => GetValue(TargetFrameRateProperty);
        set => SetValue(TargetFrameRateProperty, value);
    }

    public Color ClearColor
    {
        get => GetValue(ClearColorProperty);
        set => SetValue(ClearColorProperty, value);
    }

    public static double GetContentScale(Visual visual) => visual.GetValue(ContentScaleProperty);

    public static void SetContentScale(Visual visual, double value) => visual.SetValue(ContentScaleProperty, value);

    public double ContentScale
    {
        get
        {
            var value = GetValue(ContentScaleProperty);
            return double.IsFinite(value) && value > 0 ? value : 1;
        }
    }

    /// <summary>The control's size in the scene's logical units (bounds divided by <see cref="ContentScale"/>).</summary>
    protected Size LogicalSize => Bounds.Size / ContentScale;

    public string? LastError
    {
        get => _lastError;
        private set => SetAndRaise(LastErrorProperty, ref _lastError, value);
    }

    private readonly object _statisticsGate = new();
    private EffectFrameStatistics _frameStatistics;
    public EffectFrameStatistics FrameStatistics
    {
        get { lock (_statisticsGate) return _frameStatistics; }
        private set { lock (_statisticsGate) _frameStatistics = value; }
    }
    public EffectPerformanceHistory Performance { get; } = new();
    public EffectCpuWorkMeter SceneBuildPerformance { get; } = new();

    public event EventHandler<EffectInitializationFailedEventArgs>? InitializationFailed;

    public SilkEffectControl()
    {
        // The GL surface is sized to this control by OpenGlControlBase. Keep the
        // Avalonia composition visual clipped to the same arranged bounds.
        ClipToBounds = true;
    }

    public void Seek(TimeSpan elapsed)
    {
        _clock.Seek(elapsed);
        RenderOnce();
    }

    public void RenderOnce()
    {
        if (!IsRenderingActive) return;
        if (!PaceExplicitRedraws)
            RequestNextFrameRendering();
        else if (_nextFrameRequest is null)
            ScheduleNextFrameRequest();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
            UpdateRenderingActivity();
        if (change.Property == IsPausedProperty)
            _clock.SetPaused(IsPaused);
        if (change.Property == TargetFrameRateProperty || change.Property == IsPausedProperty ||
            change.Property == RenderModeProperty || change.Property == SceneProperty)
        {
            CancelNextFrameRequest();
            _pacer.Reset();
        }
        if (change.Property == SceneProperty)
            Performance.Reset();
        if (change.Property == SceneProperty || change.Property == IsPausedProperty)
            _lastPresentationTimestamp = default;
        if (change.Property == SceneProperty || change.Property == BackdropPassProperty ||
            change.Property == IsPausedProperty ||
            change.Property == RenderModeProperty || change.Property == ClearColorProperty ||
            change.Property == TargetFrameRateProperty || change.Property == ContentScaleProperty)
            RenderOnce();
    }

    protected override void OnOpenGlInit(GlInterface avaloniaGl)
    {
        // Delay allocation until there is a visible scene and a current context.
        _renderFailed = false;
        _submittedFrames = 0;
        FrameStatistics = default;
        GlErrorCount = 0;
    }

    protected override void OnOpenGlRender(GlInterface avaloniaGl, int framebuffer)
    {
        CancelNextFrameRequest();
        if (_renderFailed) return;
        try
        {
            if (!IsRenderingActive)
            {
                // Visibility notifications do not make the GL context current.
                ReleaseDevice();
                return;
            }

            RenderFrame(avaloniaGl, framebuffer);
        }
        catch (Exception exception)
        {
            // Shader compilation, FBO allocation and driver entry point loading can
            // all fail on the first draw. Wait for a fresh context before retrying.
            _renderFailed = true;
            ReleaseDevice();
            SetError($"OpenGL rendering failed: {exception.Message}", exception);
        }
    }

    private void RenderFrame(GlInterface avaloniaGl, int framebuffer)
    {
        var prepareStarted = Stopwatch.GetTimestamp();
        var prepareAllocated = GC.GetAllocatedBytesForCurrentThread();
        if (_device is null)
        {
            if (Scene is null) return;
            _gl = GL.GetApi(avaloniaGl.GetProcAddress);
            _device = new EffectDevice(_gl);
            SetError(null);
        }

        SwapSceneIfNeeded();
        SwapBackdropIfNeeded();
        if (_activeScene is null)
            return;

        var dpiScaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var pixelSize = new PixelSize(
            Math.Max(1, (int)(Bounds.Width * dpiScaling)),
            Math.Max(1, (int)(Bounds.Height * dpiScaling)));
        // Scenes derive their logical viewport as pixels / scaling.
        var scaling = dpiScaling * ContentScale;
        if (pixelSize != _lastPixelSize || Math.Abs(scaling - _lastRenderScaling) > 0.001)
        {
            _lastPixelSize = pixelSize;
            _lastRenderScaling = scaling;
            _activeBackdrop?.Resize(pixelSize, scaling);
            _activeScene.Resize(pixelSize, scaling);
        }

        var presentationTimestamp = _renderStopwatch.Elapsed;
        // BeginDraw has already acquired a compositor surface. It may be a different
        // surface from the last callback, so skipping here can present stale contents.
        // Always draw this frame; apply the cap to the next request instead.
        _pacer.ShouldPresent(presentationTimestamp, TargetFrameRate);

        var (elapsed, delta, frameNumber) = _clock.Step();
        var frame = new EffectFrame(elapsed, delta, pixelSize, scaling, frameNumber);
        var prepareMilliseconds = Stopwatch.GetElapsedTime(prepareStarted).TotalMilliseconds;
        var prepareBytes = GC.GetAllocatedBytesForCurrentThread() - prepareAllocated;
        var interval = _lastPresentationTimestamp == default || IsPaused
            ? 0 : (presentationTimestamp - _lastPresentationTimestamp).TotalMilliseconds;
        _device.Render(_activeScene, frame, framebuffer, EffectColor.FromAvalonia(ClearColor),
            prepareMilliseconds, prepareBytes, _activeBackdrop);
        if (CheckGlErrors && _gl!.GetError() != GLEnum.NoError)
            GlErrorCount++;
        _submittedFrames++;
        _lastPresentationTimestamp = presentationTimestamp;
        var fps = interval > 0 ? 1000d / interval : 0;
        var metrics = _device.FrameMetrics;
        FrameStatistics = new EffectFrameStatistics(
            fps, metrics.Timings.CpuMilliseconds, _submittedFrames, 0,
            metrics.DrawCalls, metrics.Flushes, metrics.UploadedBytes, pixelSize,
            metrics.PostProcessingEnabled, _device.OpenGlVersion, _device.Renderer,
            metrics.ResidentTextures, metrics.ResidentTextureBytes)
        {
            MultisampleCount = metrics.MultisampleCount,
            Timings = metrics.Timings,
            GpuResources = metrics.GpuResources,
            CreatedTextures = metrics.CreatedTextures,
            ReleasedTextures = metrics.ReleasedTextures,
        };

        Performance.Record(metrics.Timings, interval);

        if (IsRenderingActive && !IsPaused && RenderMode == EffectRenderMode.Continuous)
            ScheduleNextFrameRequest();
    }

    private void ScheduleNextFrameRequest()
    {
        var delay = _pacer.GetNextFrameDelay(_renderStopwatch.Elapsed, TargetFrameRate);
        if (delay == TimeSpan.Zero)
        {
            RequestNextFrameRendering();
            return;
        }

        if (PaceExplicitRedraws)
            delay = TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds));
        _nextFrameRequest = DispatcherTimer.RunOnce(() =>
        {
            _nextFrameRequest = null;
            // A timer can fire early. Recheck the deadline before acquiring a surface.
            if (PaceExplicitRedraws || _device is not null && !IsPaused && RenderMode == EffectRenderMode.Continuous)
                RenderOnce();
        }, delay, DispatcherPriority.Render);
    }

    private void CancelNextFrameRequest()
    {
        _nextFrameRequest?.Dispose();
        _nextFrameRequest = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = true;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _visibilityAncestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
        }
        AttachActivatableLifetime();
        ApplicationBackgroundedChanged += OnApplicationBackgroundedChanged;
        UpdateRenderingActivity();
        base.OnAttachedToVisualTree(e);
    }

    private void AttachActivatableLifetime()
    {
        DetachActivatableLifetime();
        if (!(OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsBrowser()))
            return;

        _activatableLifetime = Application.Current?.TryGetFeature<IActivatableLifetime>();
        if (_activatableLifetime is not null)
        {
            _activatableLifetime.Activated += OnLifetimeActivated;
            _activatableLifetime.Deactivated += OnLifetimeDeactivated;
        }
    }

    private void DetachActivatableLifetime()
    {
        if (_activatableLifetime is not null)
        {
            _activatableLifetime.Activated -= OnLifetimeActivated;
            _activatableLifetime.Deactivated -= OnLifetimeDeactivated;
            _activatableLifetime = null;
        }
        _isLifetimeBackgrounded = false;
    }

    private void OnLifetimeActivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind != ActivationKind.Background)
            return;
        _isLifetimeBackgrounded = false;
        UpdateRenderingActivity();
    }

    private void OnLifetimeDeactivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind != ActivationKind.Background)
            return;
        _isLifetimeBackgrounded = true;
        UpdateRenderingActivity();
    }

    private void OnApplicationBackgroundedChanged() => UpdateRenderingActivity();

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
            UpdateRenderingActivity();
    }

    private void UpdateRenderingActivity()
    {
        var active = _isAttached && IsVisible && !_isLifetimeBackgrounded && !_isApplicationBackgrounded;
        foreach (var ancestor in _visibilityAncestors)
            active &= ancestor.IsVisible && ancestor is not Window { WindowState: WindowState.Minimized };
        if (active == IsRenderingActive)
            return;

        IsRenderingActive = active;
        _lastPresentationTimestamp = default;
        CancelNextFrameRequest();
        _pacer.Reset();
        // Keep the playback clock advancing while hidden. IsPaused remains
        // caller-owned, so showing a paused scene does not resume playback.
        OnRenderingActivityChanged();
        RenderingActivityChanged?.Invoke(this, EventArgs.Empty);
        if (active || (_device is not null && !OperatingSystem.IsIOS()))
            RequestNextFrameRendering();
    }

    protected virtual void OnRenderingActivityChanged() { }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        ApplicationBackgroundedChanged -= OnApplicationBackgroundedChanged;
        DetachActivatableLifetime();
        foreach (var ancestor in _visibilityAncestors)
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _visibilityAncestors.Clear();
        UpdateRenderingActivity();
        CancelNextFrameRequest();
        _pacer.Reset();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnOpenGlDeinit(GlInterface avaloniaGl)
    {
        CancelNextFrameRequest();
        ReleaseDevice();
        _pacer.Reset();
    }

    private void ReleaseDevice()
    {
        var scene = _activeScene;
        var backdrop = _activeBackdrop;
        var device = _device;
        var gl = _gl;
        _activeScene = null;
        _activeBackdrop = null;
        _device = null;
        _gl = null;
        _lastPixelSize = default;
        _lastRenderScaling = 0;
        try { scene?.DisposeGpuResources(); }
        finally
        {
            try { backdrop?.DisposeGpuResources(); }
            finally
            {
                try { device?.Dispose(); }
                finally { gl?.Dispose(); }
            }
        }
    }

    protected override void OnOpenGlLost()
    {
        CancelNextFrameRequest();
        _device?.Abandon();
        _gl?.Dispose();
        _lastPixelSize = default;
        _lastRenderScaling = 0;
        _lastPresentationTimestamp = default;
        FrameStatistics = default;
        _activeScene = null;
        _activeBackdrop = null;
        _device = null;
        _gl = null;
        _pacer.Reset();
        // No GL calls are legal here. Request a new draw even for paused playback.
        RenderOnce();
    }

    private void SwapSceneIfNeeded()
    {
        if (ReferenceEquals(_activeScene, Scene))
            return;
        _activeScene?.DisposeGpuResources();
        _activeScene = Scene;
        _lastPixelSize = default;
        if (_activeScene is not null)
            _activeScene.Initialize(_device!);
    }

    private void SwapBackdropIfNeeded()
    {
        if (ReferenceEquals(_activeBackdrop, BackdropPass))
            return;
        _activeBackdrop?.DisposeGpuResources();
        _activeBackdrop = BackdropPass;
        _lastPixelSize = default;
        if (_activeBackdrop is not null)
            _activeBackdrop.Initialize(_device!);
    }

    private void SetError(string? message, Exception? exception = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            LastError = message;
            if (message is not null)
                InitializationFailed?.Invoke(this, new EffectInitializationFailedEventArgs(message, exception));
        });
    }
}
