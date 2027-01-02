using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using AvaloniaLyrics;
using AvaloniaSilkEffects;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views.NowPlayingThemes;

namespace KugouAvaloniaPlayer.Controls;

// A direct Avalonia interpretation of Folia's Pendolo clockwork lyric visualizer.
public sealed class PendoloVisualizerControl : Control
{
    public AvaloniaSilkEffects.EffectCpuWorkMeter DrawingPerformance { get; } = new();

    /// <summary>Zero follows the compositor, preserving desktop playback.</summary>
    public int MaxFrameRate { get; set; }

    private const double ArcAngleRadians = 100d * Math.PI / 180d;
    private const double LineSettleDistance = 5e-4;
    private const double LineSettleVelocity = 1e-3;
    private const int MaxBrushCacheEntries = 128;
    private const int MaxPenCacheEntries = 128;
    private const int MaxGearGeometryCacheEntries = 16;
    private const int MaxHairspringGeometryCacheEntries = 8;
    private const int MaxDialGeometryCacheEntries = 8;
    private static readonly TimeSpan ManualAnchorTimeout = TimeSpan.FromSeconds(3);
    private static Cursor? _lyricHandCursor;
    private static readonly double[] WatchFaceRingMultipliers = [0.3, 0.6, 0.85, 1.15, 1.4];
    private static readonly IImmutableBrush WatchFaceGlassBrush = new RadialGradientBrush
    {
        Center = new RelativePoint(0.36, 0.32, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.3, 0.25, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.7, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.7, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.Parse("#78375055"), 0),
            new GradientStop(Color.Parse("#4A2E454D"), 0.58),
            new GradientStop(Color.Parse("#12263742"), 1)
        ]
    }.ToImmutable();

    public static readonly StyledProperty<Color> LyricColorProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, Color>(nameof(LyricColor), Colors.White);

    public Color LyricColor
    {
        get => GetValue(LyricColorProperty);
        set => SetValue(LyricColorProperty, value);
    }

    public static readonly StyledProperty<Color> TranslationColorProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, Color>(nameof(TranslationColor), Colors.White);

    public Color TranslationColor
    {
        get => GetValue(TranslationColorProperty);
        set => SetValue(TranslationColorProperty, value);
    }

    public static readonly StyledProperty<PlayerViewModel?> PlayerProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, PlayerViewModel?>(nameof(Player));

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, bool>(nameof(IsActive));

    public static readonly StyledProperty<bool> ShowTranslationProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, bool>(nameof(ShowTranslation), true);

    public static readonly StyledProperty<bool> ShowRomanizationProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, bool>(nameof(ShowRomanization));

    public static readonly StyledProperty<FontFamily> LyricFontFamilyProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, FontFamily>(
            nameof(LyricFontFamily),
            FontFamily.Default);

    public static readonly StyledProperty<Color> BackgroundColorProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, Color>(
            nameof(BackgroundColor),
            Color.Parse("#243248"));

    public static readonly StyledProperty<Color> PrimaryColorProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, Color>(
            nameof(PrimaryColor),
            Color.Parse("#D6E1DE"));

    public static readonly StyledProperty<Color> AccentColorProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, Color>(
            nameof(AccentColor),
            Color.Parse("#9BC8BE"));

    public static readonly StyledProperty<Color> SecondaryColorProperty =
        AvaloniaProperty.Register<PendoloVisualizerControl, Color>(
            nameof(SecondaryColor),
            Color.Parse("#8797A1"));

    public static readonly StyledProperty<bool> ParallaxEnabledProperty =
        MouseParallax3D.ParallaxEnabledProperty.AddOwner<PendoloVisualizerControl>();

    public static readonly StyledProperty<double> ParallaxMaxTiltProperty =
        MouseParallax3D.ParallaxMaxTiltProperty.AddOwner<PendoloVisualizerControl>();

    public static readonly StyledProperty<double> ParallaxResponseProperty =
        MouseParallax3D.ParallaxResponseProperty.AddOwner<PendoloVisualizerControl>();

    public static readonly StyledProperty<double> ParallaxOriginXProperty =
        MouseParallax3D.ParallaxOriginXProperty.AddOwner<PendoloVisualizerControl>();

    public static readonly StyledProperty<double> ParallaxOriginYProperty =
        MouseParallax3D.ParallaxOriginYProperty.AddOwner<PendoloVisualizerControl>();

    private readonly EffectFramePacer _animationPacer = new();
    private bool _frameQueued;
    private bool _needsFrame = true;
    private bool _attached;
    private bool _renderingActive;
    private IActivatableLifetime? _activatableLifetime;
    private bool _isLifetimeBackgrounded;
    private PlayerViewModel? _subscribedPlayer;
    private readonly List<Visual> _visibilityAncestors = [];
    private bool _hasFrameTimestamp;
    private TimeSpan _lastFrameTimestamp;
    private double _displayLineIndex = -1;
    private double _lineVelocity;
    private double _clockSeconds;
    private AudioEnergyTracker _energyTracker = new(0.15f);
    private readonly List<LyricHitTarget> _lyricHitTargets = [];
    private int? _manualAnchorIndex;
    private int? _pendingSeekIndex;
    private double _wheelAccumulator;
    private int _wheelDirection;
    private DateTimeOffset _manualAnchorExpiresAt;
    private MouseParallax3D? _parallax;
    private readonly PendoloTextCache _textCache = new();
    private readonly PendoloGearCache _gearCache = new();
    private readonly Dictionary<uint, ImmutableSolidColorBrush> _brushCache = [];
    private readonly Dictionary<(uint Color, double Thickness), ImmutablePen> _penCache = [];
    private readonly Dictionary<(double Radius, int Teeth, double Depth), StreamGeometry> _gearGeometryCache = [];
    private readonly Dictionary<(double StartRadius, double EndRadius, double Coils), StreamGeometry> _hairspringGeometryCache = [];
    private readonly Dictionary<double, DialTickGeometries> _dialGeometryCache = [];

    internal int CachedBrushCount => _brushCache.Count;
    internal int CachedPenCount => _penCache.Count;
    internal int CachedGearGeometryCount => _gearGeometryCache.Count;
    internal int CachedDialGeometryCount => _dialGeometryCache.Count;

    static PendoloVisualizerControl()
    {
        AffectsRender<PendoloVisualizerControl>(
            LyricColorProperty,
            TranslationColorProperty,
            PlayerProperty,
            ShowTranslationProperty,
            ShowRomanizationProperty,
            LyricFontFamilyProperty,
            BackgroundColorProperty,
            PrimaryColorProperty,
            AccentColorProperty,
            SecondaryColorProperty);

        ParallaxEnabledProperty.Changed.AddClassHandler<PendoloVisualizerControl>(
            OnParallaxPropertyChanged);
        ParallaxMaxTiltProperty.Changed.AddClassHandler<PendoloVisualizerControl>(
            OnParallaxPropertyChanged);
        ParallaxResponseProperty.Changed.AddClassHandler<PendoloVisualizerControl>(
            OnParallaxPropertyChanged);
        ParallaxOriginXProperty.Changed.AddClassHandler<PendoloVisualizerControl>(
            OnParallaxPropertyChanged);
        ParallaxOriginYProperty.Changed.AddClassHandler<PendoloVisualizerControl>(
            OnParallaxPropertyChanged);
    }

    public PlayerViewModel? Player
    {
        get => GetValue(PlayerProperty);
        set => SetValue(PlayerProperty, value);
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public bool ShowTranslation
    {
        get => GetValue(ShowTranslationProperty);
        set => SetValue(ShowTranslationProperty, value);
    }

    public bool ShowRomanization
    {
        get => GetValue(ShowRomanizationProperty);
        set => SetValue(ShowRomanizationProperty, value);
    }

    public FontFamily LyricFontFamily
    {
        get => GetValue(LyricFontFamilyProperty);
        set => SetValue(LyricFontFamilyProperty, value);
    }

    public Color BackgroundColor
    {
        get => GetValue(BackgroundColorProperty);
        set => SetValue(BackgroundColorProperty, value);
    }

    public Color PrimaryColor
    {
        get => GetValue(PrimaryColorProperty);
        set => SetValue(PrimaryColorProperty, value);
    }

    public Color AccentColor
    {
        get => GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public Color SecondaryColor
    {
        get => GetValue(SecondaryColorProperty);
        set => SetValue(SecondaryColorProperty, value);
    }

    public bool ParallaxEnabled
    {
        get => GetValue(ParallaxEnabledProperty);
        set => SetValue(ParallaxEnabledProperty, value);
    }

    public double ParallaxMaxTilt
    {
        get => GetValue(ParallaxMaxTiltProperty);
        set => SetValue(ParallaxMaxTiltProperty, value);
    }

    public double ParallaxResponse
    {
        get => GetValue(ParallaxResponseProperty);
        set => SetValue(ParallaxResponseProperty, value);
    }

    public double ParallaxOriginX
    {
        get => GetValue(ParallaxOriginXProperty);
        set => SetValue(ParallaxOriginXProperty, value);
    }

    public double ParallaxOriginY
    {
        get => GetValue(ParallaxOriginYProperty);
        set => SetValue(ParallaxOriginYProperty, value);
    }

    private static void OnParallaxPropertyChanged(
        PendoloVisualizerControl control,
        AvaloniaPropertyChangedEventArgs e)
    {
        control.ApplyParallax();
    }

    private void ApplyParallax()
    {
        _parallax ??= new MouseParallax3D(this);
        _parallax.Configure(ParallaxEnabled, ParallaxMaxTilt, ParallaxResponse, ParallaxOriginX, ParallaxOriginY);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _visibilityAncestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
        }
        AttachActivatableLifetime();
        SilkEffectControl.ApplicationBackgroundedChanged += OnApplicationBackgroundedChanged;
        AttachPlayer(Player);
        UpdateRenderingActivity();
        _parallax ??= new MouseParallax3D(this);
        _parallax.Attach();
        ApplyParallax();
        RequestNextFrame();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _renderingActive = false;
        SilkEffectControl.ApplicationBackgroundedChanged -= OnApplicationBackgroundedChanged;
        DetachActivatableLifetime();
        AttachPlayer(null);
        foreach (var ancestor in _visibilityAncestors) ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _visibilityAncestors.Clear();
        _frameQueued = false;
        _animationPacer.Reset();
        _hasFrameTimestamp = false;
        _parallax?.Detach();
        _textCache.Clear();
        _gearCache.Clear();
        _brushCache.Clear();
        _penCache.Clear();
        _gearGeometryCache.Clear();
        _hairspringGeometryCache.Clear();
        _dialGeometryCache.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PlayerProperty)
        {
            AttachPlayer(_attached ? Player : null);
            _textCache.Clear();
            RequestUpdate();
        }
        if (change.Property == IsVisibleProperty)
            UpdateRenderingActivity();
        if (change.Property == BoundsProperty &&
            Bounds is { Width: > 0, Height: > 0 })
        {
            _hasFrameTimestamp = false;
            InvalidateVisual();
            RequestUpdate();
        }
        else if (change.Property == IsActiveProperty && change.NewValue is true)
        {
            _hasFrameTimestamp = false;
            RequestUpdate();
        }
    }

    private void AttachPlayer(PlayerViewModel? player)
    {
        if (ReferenceEquals(_subscribedPlayer, player)) return;
        if (_subscribedPlayer is { } previous)
        {
            previous.PropertyChanged -= OnPlayerPropertyChanged;
            previous.RenderLyricLines.CollectionChanged -= OnLyricLinesChanged;
            previous.VisualizerUpdated -= OnVisualizerUpdated;
        }
        _subscribedPlayer = player;
        if (player is not null)
        {
            player.PropertyChanged += OnPlayerPropertyChanged;
            player.RenderLyricLines.CollectionChanged += OnLyricLinesChanged;
            player.VisualizerUpdated += OnVisualizerUpdated;
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.IsPlayingAudio) or nameof(PlayerViewModel.CurrentLyricIndex) or
            nameof(PlayerViewModel.CurrentPositionSeconds) or nameof(PlayerViewModel.EffectiveLyricOffsetMs)) RequestUpdate();
    }

    private void OnLyricLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _textCache.Clear();
        _lyricHitTargets.Clear();
        RequestUpdate();
    }

    private void OnVisualizerUpdated()
    {
        // A paused audio service can repeatedly publish the same zero-energy snapshot.
        if (Math.Abs(_energyTracker.Current - ResolveAudioEnergy(Player)) >= 1e-5)
            RequestUpdate();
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
        if (e.Kind != ActivationKind.Background) return;
        _isLifetimeBackgrounded = false;
        UpdateRenderingActivity();
    }

    private void OnLifetimeDeactivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind != ActivationKind.Background) return;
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
        var active = _attached && IsVisible && !_isLifetimeBackgrounded && !SilkEffectControl.IsApplicationBackgrounded;
        foreach (var ancestor in _visibilityAncestors)
            active &= ancestor.IsVisible && ancestor is not Window { WindowState: WindowState.Minimized };
        if (active == _renderingActive) return;
        _renderingActive = active;
        _hasFrameTimestamp = false;
        if (active) RequestUpdate();
    }

    private void RequestUpdate()
    {
        _needsFrame = true;
        RequestNextFrame();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var player = Player;
        var lines = player?.RenderLyricLines;
        if (!IsActive || player == null || lines == null || lines.Count == 0 ||
            Math.Abs(e.Delta.Y) < 0.01)
            return;

        var direction = Math.Sign(e.Delta.Y);
        if (_wheelDirection != 0 && direction != _wheelDirection)
            _wheelAccumulator = 0;

        _wheelDirection = direction;
        _wheelAccumulator += e.Delta.Y;
        var steps = Math.Clamp((int)Math.Truncate(_wheelAccumulator), -5, 5);
        if (steps != 0)
        {
            var baseIndex = _manualAnchorIndex ??
                            Math.Clamp(
                                player.CurrentLyricIndex >= 0
                                    ? player.CurrentLyricIndex
                                    : (int)Math.Round(_displayLineIndex),
                                0,
                                lines.Count - 1);
            // Avalonia reports a positive Y delta for wheel-up, which selects
            // the previous lyric; wheel-down selects the next lyric.
            _manualAnchorIndex = Math.Clamp(baseIndex - steps, 0, lines.Count - 1);
            _wheelAccumulator = 0;
        }

        _manualAnchorExpiresAt = DateTimeOffset.UtcNow + ManualAnchorTimeout;
        RequestUpdate();
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsActive || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var player = Player;
        var pointerPosition = e.GetPosition(this);
        if (player == null || !TryGetLyricHitTarget(pointerPosition, out var target))
            return;

        _manualAnchorIndex = target.Index;
        _pendingSeekIndex = target.Index;
        _wheelAccumulator = 0;
        _wheelDirection = 0;
        SeekTo(player, target.Position);
        RequestUpdate();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Cursor = TryGetLyricHitTarget(e.GetPosition(this), out _)
            ? (_lyricHandCursor ??= new Cursor(StandardCursorType.Hand))
            : Cursor.Default;
    }

    public override void Render(DrawingContext context)
    {
        using var timing = DrawingPerformance.Measure();
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 1 || height <= 1)
            return;

        var player = Player;
        if (player == null)
            return;

        var minDimension = Math.Min(width, height);
        var center = new Point(0, height * 0.5);
        var baseRadius = minDimension * 0.42;
        var lyricRadius = baseRadius + minDimension * 0.06;
        var gearRotation = -_displayLineIndex * Math.PI * 2d / 36d;

        _textCache.BeginFrame();
        DrawClockwork(context, center, baseRadius, lyricRadius, gearRotation, _energyTracker.Current);
        DrawLyrics(context, player, center, lyricRadius, width, height);
        _textCache.EndFrame();
    }

    private void RequestNextFrame()
    {
        if (_frameQueued || !ShouldAnimate())
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
            return;

        _frameQueued = true;
        topLevel.RequestAnimationFrame(OnAnimationFrame);
    }

    private bool ShouldAnimate()
    {
        var target = _manualAnchorIndex ?? Math.Max(-1, Player?.CurrentLyricIndex ?? -1);
        return IsActive && _renderingActive && Player is not null &&
               Bounds.Width > 0 && Bounds.Height > 0 &&
               (Player.IsPlayingAudio || _needsFrame || _manualAnchorIndex.HasValue ||
                Math.Abs(target - _displayLineIndex) >= LineSettleDistance || Math.Abs(_lineVelocity) >= LineSettleVelocity ||
                Math.Abs(_energyTracker.Current - ResolveAudioEnergy(Player)) >= 1e-5);
    }

    private void OnAnimationFrame(TimeSpan timestamp)
    {
        _frameQueued = false;
        if (!ShouldAnimate())
        {
            _hasFrameTimestamp = false;
            return;
        }

        if (!_animationPacer.ShouldPresent(timestamp, MaxFrameRate))
        {
            RequestNextFrame();
            return;
        }

        var deltaSeconds = _hasFrameTimestamp
            ? Math.Clamp((timestamp - _lastFrameTimestamp).TotalSeconds, 1d / 240d, 0.05d)
            : 1d / 60d;
        _hasFrameTimestamp = true;
        _lastFrameTimestamp = timestamp;

        _needsFrame = false;
        if (Player?.IsPlayingAudio == true)
            _clockSeconds += deltaSeconds;

        var playerLineIndex = Math.Max(-1, Player?.CurrentLyricIndex ?? -1);
        if (_pendingSeekIndex == playerLineIndex)
        {
            _pendingSeekIndex = null;
            _manualAnchorIndex = null;
        }
        else if (_manualAnchorIndex.HasValue &&
                 _pendingSeekIndex == null &&
                 DateTimeOffset.UtcNow >= _manualAnchorExpiresAt)
        {
            _manualAnchorIndex = null;
            _wheelAccumulator = 0;
            _wheelDirection = 0;
        }

        var targetLineIndex = _manualAnchorIndex ?? playerLineIndex;
        if (_displayLineIndex < -0.5 && targetLineIndex >= 0)
        {
            _displayLineIndex = targetLineIndex;
            _lineVelocity = 0;
        }
        else
        {
            // Folia's default Pendolo tuning: stiffness 360, damping 20, mass 0.8.
            var displacement = targetLineIndex - _displayLineIndex;
            _lineVelocity += displacement * 450d * deltaSeconds;
            _lineVelocity *= Math.Exp(-25d * deltaSeconds);
            _displayLineIndex += _lineVelocity * deltaSeconds;
        }

        var targetEnergy = (float)ResolveAudioEnergy(Player);
        _energyTracker.Update(targetEnergy, (float)deltaSeconds, 10f, 4f);
        if (Math.Abs(targetLineIndex - _displayLineIndex) < LineSettleDistance && Math.Abs(_lineVelocity) < LineSettleVelocity)
        {
            _displayLineIndex = targetLineIndex;
            _lineVelocity = 0;
        }
        if (Math.Abs(_energyTracker.Current - targetEnergy) < 1e-5) _energyTracker.Reset(targetEnergy);

        InvalidateVisual();
        RequestNextFrame();
        if (!_frameQueued) _hasFrameTimestamp = false;
    }

    private void DrawClockwork(
        DrawingContext context,
        Point center,
        double baseRadius,
        double lyricRadius,
        double gearRotation,
        double energy)
    {
        var primary10 = WithAlpha(PrimaryColor, 15);
        var primary15 = WithAlpha(PrimaryColor, 23);
        var primary25 = WithAlpha(PrimaryColor, 38);
        var gearPrimary = WithAlpha(PrimaryColor, 64);
        var gearPrimarySubtle = WithAlpha(PrimaryColor, 49);
        var gearAccent = WithAlpha(AccentColor, 89);
        var gearAccentStrong = WithAlpha(AccentColor, 110);

        var dialGeometries = GetDialTickGeometries(baseRadius);
        DrawWatchFace(context, center, baseRadius, gearRotation, primary10, primary15, gearAccent, dialGeometries);
        DrawGear(context, center, baseRadius + 8, 36, 10, gearRotation, gearAccentStrong, 2.2, true);
        DrawSpokedWheel(context, center, baseRadius * 0.2, baseRadius * 0.85, 6, gearRotation, gearPrimary, 1.8);

        DrawCircle(context, center, baseRadius * 0.88, primary25, 0.8);
        DrawCircle(context, center, baseRadius * 0.92, primary25, 0.8);

        using (context.PushTransform(Matrix.CreateRotation(gearRotation) * Matrix.CreateTranslation(center.X, center.Y)))
        {
            context.DrawGeometry(null, GetPen(primary10, 0.7), dialGeometries.InnerEvenTicks);
            context.DrawGeometry(null, GetPen(WithAlpha(PrimaryColor, 11), 0.7), dialGeometries.InnerOddTicks);
        }

        for (var index = 0; index < 12; index++)
        {
            var angle = gearRotation + index * Math.PI * 2 / 12;
            var rivet = PolarPoint(center, baseRadius * 0.96, angle);
            DrawCircle(context, rivet, 2.2, primary25, 0.8);
        }

        DrawGear(context, center, baseRadius * 0.22, 12, 6, -gearRotation * 2.5, gearAccentStrong, 2.1);
        DrawJewel(context, center);

        var orbitRadius = baseRadius * 0.52;
        var planetRadius = baseRadius * 0.16;
        for (var index = 0; index < 3; index++)
        {
            var orbitAngle = gearRotation * 0.4 + index * Math.PI * 2 / 3;
            var planetCenter = PolarPoint(center, orbitRadius, orbitAngle);
            DrawGear(
                context,
                planetCenter,
                planetRadius,
                14,
                5,
                -gearRotation * 3 + index * 0.5,
                WithAlpha(PrimaryColor, 37),
                1.7);
            DrawJewel(context, planetCenter);
        }

        var balanceCenter = new Point(center.X + baseRadius * 0.2, center.Y - baseRadius * 0.75);
        var balanceRadius = baseRadius * 0.28;
        var balancePhase = _clockSeconds * (2.8 + energy * 3.5);

        var balanceGearAngle = _clockSeconds * (Math.PI * 2 / 60d);
        var balanceOscillation = Math.Sin(balancePhase) * (0.15 + energy * 0.7);
        DrawGear(
            context,
            balanceCenter,
            balanceRadius,
            20,
            7,
            balanceGearAngle,
            gearAccentStrong,
            2.1,
            true);
        DrawCircle(context, balanceCenter, balanceRadius * 0.52, gearPrimarySubtle, 1.8);
        DrawHairspring(
            context,
            balanceCenter,
            balanceRadius * 0.56,
            balanceRadius * 0.88,
            3.5,
            balanceOscillation * 0.6 + balanceGearAngle * 0.3,
            WithAlpha(AccentColor, 46));
        DrawJewel(context, balanceCenter);

        var transmissionCenter = new Point(center.X + baseRadius * 0.32, center.Y + baseRadius * 0.78);
        var transmissionRadius = baseRadius * 0.34;
        var transmissionAngle = -gearRotation * 1.4;
        DrawGear(
            context,
            transmissionCenter,
            transmissionRadius,
            24,
            7,
            transmissionAngle,
            gearPrimary,
            1.8);
        DrawSpokedWheel(
            context,
            transmissionCenter,
            transmissionRadius * 0.25,
            transmissionRadius * 0.85,
            5,
            transmissionAngle,
            gearPrimarySubtle,
            1.5);
        DrawGenevaStripes(context, transmissionCenter, transmissionRadius, transmissionAngle, primary10);
        DrawJewel(context, transmissionCenter);

        var secondsCenter = new Point(center.X + baseRadius * 0.68, center.Y + baseRadius * 0.76);
        var secondsRadius = baseRadius * 0.16;
        var secondsAngle = Math.Floor(_clockSeconds) * Math.PI * 2 / 15;
        DrawGear(context, secondsCenter, secondsRadius, 15, 5, secondsAngle, gearAccent, 1.8, true);
        DrawSpokedWheel(
            context,
            secondsCenter,
            secondsRadius * 0.28,
            secondsRadius * 0.76,
            4,
            -secondsAngle,
            gearPrimarySubtle,
            1.3);
        DrawJewel(context, secondsCenter, 0.8);

        var idlerCenter = new Point(
            (transmissionCenter.X + secondsCenter.X) * 0.5 + baseRadius * 0.04,
            (transmissionCenter.Y + secondsCenter.Y) * 0.5 - baseRadius * 0.02);
        var idlerRadius = baseRadius * 0.08;
        DrawGear(context, idlerCenter, idlerRadius, 10, 3.5, gearRotation * 2.2, gearPrimarySubtle, 1.3);
        DrawCircle(context, idlerCenter, idlerRadius * 0.45, primary25, 0.8);
        DrawJewel(context, idlerCenter, 0.65);

        var focalEnd = lyricRadius - Math.Max(14, baseRadius * 0.025);
        var axisPen = GetPen(gearAccentStrong, 2);
        context.DrawLine(
            axisPen,
            new Point(center.X + baseRadius * 0.8, center.Y),
            new Point(center.X + focalEnd, center.Y));
        DrawArrowHead(context, new Point(center.X + focalEnd, center.Y), gearAccentStrong);
    }

    private void DrawWatchFace(
        DrawingContext context,
        Point center,
        double baseRadius,
        double rotation,
        Color primary10,
        Color primary15,
        Color accent,
        DialTickGeometries dialGeometries)
    {
        context.DrawEllipse(WatchFaceGlassBrush, null, center, baseRadius * 1.15, baseRadius * 1.15);

        foreach (var multiplier in WatchFaceRingMultipliers)
            DrawCircle(context, center, baseRadius * multiplier, primary15, 1);

        using (context.PushTransform(Matrix.CreateRotation(rotation * 0.2) * Matrix.CreateTranslation(center.X, center.Y)))
        {
            context.DrawGeometry(null, GetPen(accent, 1.5), dialGeometries.MajorTicks);
            context.DrawGeometry(null, GetPen(primary10, 1), dialGeometries.MinorTicks);
        }
    }

    private void DrawLyrics(
        DrawingContext context,
        PlayerViewModel player,
        Point center,
        double lyricRadius,
        double width,
        double height)
    {
        _lyricHitTargets.Clear();
        var lines = player.RenderLyricLines;
        if (lines.Count == 0)
        {
            DrawWaitingText(context, center, lyricRadius);
            return;
        }

        var focusIndex = _manualAnchorIndex.HasValue
            ? Math.Clamp(_manualAnchorIndex.Value, 0, lines.Count - 1)
            : player.CurrentLyricIndex >= 0
                ? player.CurrentLyricIndex
            : Math.Clamp((int)Math.Round(_displayLineIndex), 0, lines.Count - 1);
        var first = Math.Max(0, focusIndex - 5);
        var last = Math.Min(lines.Count - 1, focusIndex + 5);
        var angleStep = ArcAngleRadians / 8d;
        var baseFontSize = Math.Clamp(Math.Min(width, height) * 0.029, 20, 29);
        // Use the narrowest arc-crest horizontal budget as a stable layout width so lines never reflow or thrash FormattedText while gliding.
        var stableMaxTextWidth = Math.Max(150, width - (center.X + lyricRadius) - 34);
        var focusFontSize = baseFontSize * 1.25;
        var focusTypeface = new Typeface(LyricFontFamily, FontStyle.Normal, FontWeight.SemiBold);
        var neighborTypeface = new Typeface(LyricFontFamily, FontStyle.Normal, FontWeight.Normal);
        var focusUnsungColor = WithAlpha(LyricColor, (byte)(LyricColor.A * 133 / 255));
        var focusUnsungBrush = GetBrush(focusUnsungColor);
        var neighborBrush = GetBrush(LyricColor);

        for (var index = first; index <= last; index++)
        {
            var offset = index - _displayLineIndex;
            var angle = offset * angleStep;
            if (Math.Abs(angle) > 110d * Math.PI / 180d)
                continue;

            var distance = Math.Abs(offset);
            var anchor = PolarPoint(center, lyricRadius, angle);
            var line = lines[index];
            var lineRotation = angle * 0.35;

            if (index == focusIndex)
            {
                var text = _textCache.Get(index * 3, line.Text, focusTypeface, focusFontSize, stableMaxTextWidth, focusUnsungColor, focusUnsungBrush);
                var origin = new Point(
                    anchor.X,
                    Math.Clamp(anchor.Y - text.Height * 0.5, 20, Math.Max(20, height - text.Height - 20)));
                var alternateHeight = HasVisibleAlternate(line) ? 27d : 0d;
                var hitWidth = Math.Clamp(text.WidthIncludingTrailingWhitespace, 48, stableMaxTextWidth);
                _lyricHitTargets.Add(new LyricHitTarget(
                    new Rect(origin.X - 10, origin.Y - 8, hitWidth + 20, text.Height + alternateHeight + 16),
                    anchor,
                    lineRotation,
                    index,
                    line.Start));

                using (context.PushTransform(Matrix.CreateRotation(lineRotation, anchor)))
                {
                    context.DrawText(text, origin);
                    DrawActiveSweep(context, text, origin, line, player.EffectiveLyricPositionSeconds, focusTypeface, focusFontSize, index);
                    DrawAlternateText(context, line, origin, text.Height, stableMaxTextWidth, index);
                }
            }
            else
            {
                var scale = Math.Max(0.7, 1 - distance * 0.08);
                var curveAlpha = Math.Pow(Math.Max(0, Math.Cos(angle * 0.75)), 2.5);
                var opacity = Math.Clamp(curveAlpha * (1 - distance * 0.18), 0.12, 1);
                // Keep neighbor FormattedText at constant LyricColor and apply fade via PushOpacity
                // so spring scrolling never triggers SetForegroundBrush HarfBuzz re-shaping per frame.
                var text = _textCache.Get(index * 3, line.Text, neighborTypeface, baseFontSize, stableMaxTextWidth, LyricColor, neighborBrush);
                var scaledHeight = text.Height * scale;
                var scaledWidth = text.WidthIncludingTrailingWhitespace * scale;
                var origin = new Point(
                    anchor.X,
                    Math.Clamp(anchor.Y - scaledHeight * 0.5, 20, Math.Max(20, height - scaledHeight - 20)));
                var hitWidth = Math.Clamp(scaledWidth, 48, Math.Max(150, width - anchor.X - 34));
                _lyricHitTargets.Add(new LyricHitTarget(
                    new Rect(origin.X - 10, origin.Y - 8, hitWidth + 20, scaledHeight + 16),
                    anchor,
                    lineRotation,
                    index,
                    line.Start));

                var transform = Matrix.CreateTranslation(-origin.X, -origin.Y) *
                                Matrix.CreateScale(scale, scale) *
                                Matrix.CreateTranslation(origin.X, origin.Y) *
                                Matrix.CreateRotation(lineRotation, anchor);
                using (context.PushTransform(transform))
                using (context.PushOpacity(opacity))
                {
                    context.DrawText(text, origin);
                }
            }
        }
    }

    private bool TryGetLyricHitTarget(Point pointerPosition, out LyricHitTarget target)
    {
        var closestDistance = double.MaxValue;
        target = default;
        var found = false;

        foreach (var candidate in _lyricHitTargets)
        {
            var localPoint = RotateAround(
                pointerPosition,
                candidate.RotationCenter,
                -candidate.Rotation);
            if (!candidate.Bounds.Contains(localPoint))
                continue;

            var center = candidate.Bounds.Center;
            var distance = Math.Abs(localPoint.Y - center.Y);
            if (distance >= closestDistance)
                continue;

            closestDistance = distance;
            target = candidate;
            found = true;
        }

        return found;
    }

    private static void SeekTo(PlayerViewModel player, TimeSpan position)
    {
        var maxSeconds = player.TotalDurationSeconds > 0
            ? player.TotalDurationSeconds
            : Math.Max(0, position.TotalSeconds);
        var target = TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds, 0, maxSeconds));
        var command = player.SeekToLyricLineCommand;
        if (command.CanExecute(target))
            command.Execute(target);
    }

    private bool HasVisibleAlternate(LyricLine line)
    {
        return ShowTranslation && !string.IsNullOrWhiteSpace(line.Translation) ||
               ShowRomanization && !string.IsNullOrWhiteSpace(line.Romanization);
    }

    private static Point RotateAround(Point point, Point center, double angle)
    {
        var deltaX = point.X - center.X;
        var deltaY = point.Y - center.Y;
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        return new Point(
            center.X + deltaX * cos - deltaY * sin,
            center.Y + deltaX * sin + deltaY * cos);
    }

    private void DrawActiveSweep(
        DrawingContext context,
        FormattedText text,
        Point origin,
        LyricLine line,
        double playbackSeconds,
        Typeface typeface,
        double fontSize,
        int index)
    {
        var sweepWidth = ResolveSweepWidth(line, playbackSeconds, typeface, fontSize, text);
        if (sweepWidth <= 0)
            return;

        var sung = _textCache.Get(index * 3 + 1, line.Text, typeface, fontSize, text.MaxTextWidth, LyricColor, GetBrush(LyricColor));
        using (context.PushClip(new Rect(origin.X, origin.Y, sweepWidth, text.Height + 2)))
        {
            context.DrawText(sung, origin);
        }
    }

    private double ResolveSweepWidth(
        LyricLine line,
        double playbackSeconds,
        Typeface typeface,
        double fontSize,
        FormattedText fullText)
    {
        if (line.Words.Count == 0)
        {
            var duration = Math.Max(0.08, line.Duration.TotalSeconds);
            var progress = Math.Clamp((playbackSeconds - line.Start.TotalSeconds) / duration, 0, 1);
            return fullText.WidthIncludingTrailingWhitespace * progress;
        }

        var characterProgress = 0d;
        var searchStart = 0;
        foreach (var word in line.Words)
        {
            var wordStart = line.Text.IndexOf(word.Text, searchStart, StringComparison.Ordinal);
            if (wordStart < 0)
                wordStart = searchStart;

            var wordEnd = Math.Min(line.Text.Length, wordStart + word.Text.Length);
            var startSeconds = word.Start.TotalSeconds;
            var endSeconds = startSeconds + Math.Max(0.02, word.Duration.TotalSeconds);
            if (playbackSeconds >= endSeconds)
            {
                characterProgress = wordEnd;
                searchStart = wordEnd;
                continue;
            }

            if (playbackSeconds > startSeconds)
            {
                var localProgress = Math.Clamp((playbackSeconds - startSeconds) / (endSeconds - startSeconds), 0, 1);
                characterProgress = wordStart + word.Text.Length * localProgress;
            }
            break;
        }

        var wholeCharacters = Math.Clamp((int)Math.Floor(characterProgress), 0, line.Text.Length);
        var fractionalCharacter = characterProgress - wholeCharacters;
        var width = _textCache.PrefixWidth(line.Text, wholeCharacters, typeface, fontSize);
        if (fractionalCharacter > 0 && wholeCharacters < line.Text.Length)
        {
            var next = _textCache.PrefixWidth(line.Text, wholeCharacters + 1, typeface, fontSize);
            width += (next - width) * fractionalCharacter;
        }

        return Math.Clamp(width, 0, fullText.WidthIncludingTrailingWhitespace);
    }

    private void DrawAlternateText(
        DrawingContext context,
        LyricLine line,
        Point origin,
        double primaryHeight,
        double maxTextWidth,
        int index)
    {
        var alternate = ShowTranslation && !string.IsNullOrWhiteSpace(line.Translation)
            ? line.Translation
            : ShowRomanization && !string.IsNullOrWhiteSpace(line.Romanization)
                ? line.Romanization
                : null;
        if (alternate == null)
            return;

        var text = _textCache.Get(index * 3 + 2, alternate,
            new Typeface(LyricFontFamily, FontStyle.Normal, FontWeight.Normal), 13, maxTextWidth, TranslationColor, GetBrush(TranslationColor));
        context.DrawText(text, new Point(origin.X, origin.Y + primaryHeight + 7));
    }

    private void DrawWaitingText(DrawingContext context, Point center, double lyricRadius)
    {
        var waitingColor = WithAlpha(SecondaryColor, 180);
        var text = _textCache.Get(-1, "等待歌词时序",
            new Typeface(LyricFontFamily, FontStyle.Normal, FontWeight.Normal), 22, double.PositiveInfinity,
            waitingColor, GetBrush(waitingColor));
        context.DrawText(text, new Point(center.X + lyricRadius, center.Y - text.Height / 2));
    }

    internal ImmutableSolidColorBrush GetBrush(Color color)
    {
        var key = color.ToUInt32();
        if (_brushCache.TryGetValue(key, out var cached))
            return cached;

        if (_brushCache.Count >= MaxBrushCacheEntries)
            _brushCache.Clear();

        var brush = new ImmutableSolidColorBrush(color);
        _brushCache.Add(key, brush);
        return brush;
    }

    internal ImmutablePen GetPen(Color color, double thickness)
    {
        var key = (color.ToUInt32(), thickness);
        if (_penCache.TryGetValue(key, out var cached))
            return cached;

        if (_penCache.Count >= MaxPenCacheEntries)
            _penCache.Clear();

        var pen = new ImmutablePen(GetBrush(color), thickness);
        _penCache.Add(key, pen);
        return pen;
    }

    internal StreamGeometry GetGearGeometry(double radius, int teeth, double toothDepth)
    {
        var key = (radius, teeth, toothDepth);
        if (_gearGeometryCache.TryGetValue(key, out var cached))
            return cached;

        if (_gearGeometryCache.Count >= MaxGearGeometryCacheEntries)
            _gearGeometryCache.Clear();

        var points = _gearCache.Get(radius, teeth, toothDepth);
        var geometry = new StreamGeometry();
        if (points.Length > 0)
        {
            using var ctx = geometry.Open();
            ctx.BeginFigure(points[0], isFilled: false);
            for (var index = 1; index < points.Length; index++)
                ctx.LineTo(points[index]);
            ctx.EndFigure(isClosed: true);
        }

        _gearGeometryCache.Add(key, geometry);
        return geometry;
    }

    private StreamGeometry GetHairspringGeometry(double startRadius, double endRadius, double coils)
    {
        var key = (startRadius, endRadius, coils);
        if (_hairspringGeometryCache.TryGetValue(key, out var cached))
            return cached;

        if (_hairspringGeometryCache.Count >= MaxHairspringGeometryCacheEntries)
            _hairspringGeometryCache.Clear();

        var steps = Math.Max(1, (int)(coils * 60));
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(startRadius, 0), isFilled: false);
            for (var index = 1; index <= steps; index++)
            {
                var progress = index / (double)steps;
                var angle = progress * coils * Math.PI * 2;
                var radius = startRadius + (endRadius - startRadius) * Math.Pow(progress, 0.9);
                ctx.LineTo(new Point(Math.Cos(angle) * radius, Math.Sin(angle) * radius));
            }
            ctx.EndFigure(isClosed: false);
        }

        _hairspringGeometryCache.Add(key, geometry);
        return geometry;
    }

    internal DialTickGeometries GetDialTickGeometries(double baseRadius)
    {
        var key = Math.Round(baseRadius, 2);
        if (_dialGeometryCache.TryGetValue(key, out var cached))
            return cached;

        if (_dialGeometryCache.Count >= MaxDialGeometryCacheEntries)
            _dialGeometryCache.Clear();

        var outerStart = key * 1.15;
        var majorTicks = new StreamGeometry();
        var minorTicks = new StreamGeometry();
        using (var majorCtx = majorTicks.Open())
        using (var minorCtx = minorTicks.Open())
        {
            for (var index = 0; index < 60; index++)
            {
                var angle = index * Math.PI * 2 / 60;
                var cos = Math.Cos(angle);
                var sin = Math.Sin(angle);
                var major = index % 5 == 0;
                var endRadius = outerStart + (major ? 12 : 6);
                var ctx = major ? majorCtx : minorCtx;
                ctx.BeginFigure(new Point(cos * outerStart, sin * outerStart), isFilled: false);
                ctx.LineTo(new Point(cos * endRadius, sin * endRadius));
                ctx.EndFigure(isClosed: false);
            }
        }

        var innerEnd = key * 0.83;
        var innerEvenStart = key * 0.62;
        var innerOddStart = key * 0.683;
        var innerEvenTicks = new StreamGeometry();
        var innerOddTicks = new StreamGeometry();
        using (var evenCtx = innerEvenTicks.Open())
        using (var oddCtx = innerOddTicks.Open())
        {
            for (var index = 0; index < 48; index++)
            {
                var angle = index * Math.PI * 2 / 48;
                var cos = Math.Cos(angle);
                var sin = Math.Sin(angle);
                var isEven = index % 2 == 0;
                var startRadius = isEven ? innerEvenStart : innerOddStart;
                var ctx = isEven ? evenCtx : oddCtx;
                ctx.BeginFigure(new Point(cos * startRadius, sin * startRadius), isFilled: false);
                ctx.LineTo(new Point(cos * innerEnd, sin * innerEnd));
                ctx.EndFigure(isClosed: false);
            }
        }

        var geometries = new DialTickGeometries(majorTicks, minorTicks, innerEvenTicks, innerOddTicks);
        _dialGeometryCache.Add(key, geometries);
        return geometries;
    }

    private void DrawGear(
        DrawingContext context,
        Point center,
        double radius,
        int teeth,
        double toothDepth,
        double rotation,
        Color color,
        double lineWidth,
        bool fill = false)
    {
        var pen = GetPen(color, lineWidth);
        var innerRadius = Math.Max(2, radius - toothDepth);

        if (fill)
        {
            // The translucent inner plate is enough to give the wireframe assembly depth.
            context.DrawEllipse(GetBrush(WithAlpha(color, 15)), null, center, innerRadius, innerRadius);
        }

        var geometry = GetGearGeometry(radius, teeth, toothDepth);
        using (context.PushTransform(Matrix.CreateRotation(rotation) * Matrix.CreateTranslation(center.X, center.Y)))
            context.DrawGeometry(null, pen, geometry);
    }

    private void DrawSpokedWheel(
        DrawingContext context,
        Point center,
        double hubRadius,
        double rimRadius,
        int spokeCount,
        double rotation,
        Color color,
        double lineWidth)
    {
        DrawCircle(context, center, hubRadius, color, lineWidth);
        DrawCircle(context, center, rimRadius, color, lineWidth);
        var pen = GetPen(color, lineWidth);
        var middleRadius = (hubRadius + rimRadius) * 0.5;
        var holeRadius = (rimRadius - hubRadius) * 0.22;

        for (var index = 0; index < spokeCount; index++)
        {
            var angle = rotation + index * Math.PI * 2 / spokeCount;
            context.DrawLine(
                pen,
                PolarPoint(center, hubRadius, angle),
                PolarPoint(center, rimRadius, angle));
            DrawCircle(
                context,
                PolarPoint(center, middleRadius, angle + Math.PI / spokeCount),
                holeRadius,
                color,
                lineWidth);
        }
    }

    private void DrawHairspring(
        DrawingContext context,
        Point center,
        double startRadius,
        double endRadius,
        double coils,
        double rotation,
        Color color)
    {
        var pen = GetPen(color, 0.8);
        var geometry = GetHairspringGeometry(startRadius, endRadius, coils);
        using (context.PushTransform(Matrix.CreateRotation(rotation) * Matrix.CreateTranslation(center.X, center.Y)))
            context.DrawGeometry(null, pen, geometry);
    }

    private void DrawGenevaStripes(
        DrawingContext context,
        Point center,
        double radius,
        double rotation,
        Color color)
    {
        using (context.PushTransform(Matrix.CreateRotation(rotation, center)))
        {
            var pen = GetPen(color, 0.7);
            var span = radius * 1.6;
            for (var index = 1; index <= 9; index++)
            {
                var localY = -span * 0.5 + index * span / 10;
                var halfWidth = Math.Sqrt(Math.Max(0, radius * radius * 0.64 - localY * localY));
                context.DrawLine(
                    pen,
                    new Point(center.X - halfWidth, center.Y + localY),
                    new Point(center.X + halfWidth, center.Y + localY));
            }
        }
    }

    private void DrawJewel(DrawingContext context, Point center, double scale = 1)
    {
        DrawCircle(context, center, 4.5 * scale, WithAlpha(AccentColor, 166), 1.1);
        DrawCircle(context, center, 2.5 * scale, WithAlpha(AccentColor, 72), 0.8);
    }

    private void DrawArrowHead(DrawingContext context, Point tipBase, Color color)
    {
        var pen = GetPen(color, 2);
        context.DrawLine(pen, new Point(tipBase.X, tipBase.Y - 4), new Point(tipBase.X + 8, tipBase.Y));
        context.DrawLine(pen, new Point(tipBase.X + 8, tipBase.Y), new Point(tipBase.X, tipBase.Y + 4));
        context.DrawLine(pen, new Point(tipBase.X, tipBase.Y + 4), new Point(tipBase.X, tipBase.Y - 4));
    }

    private void DrawCircle(
        DrawingContext context,
        Point center,
        double radius,
        Color color,
        double lineWidth)
    {
        context.DrawEllipse(
            null,
            GetPen(color, lineWidth),
            center,
            radius,
            radius);
    }

    private static Point PolarPoint(Point center, double radius, double angle)
    {
        return new Point(
            center.X + Math.Cos(angle) * radius,
            center.Y + Math.Sin(angle) * radius);
    }

    private static double ResolveAudioEnergy(PlayerViewModel? player)
    {
        var bars = player?.NowPlayingVisualizerBars;
        return bars is { Length: > 0 }
            ? NowPlayingThemeHelper.AverageBandEnergy(bars, 0, Math.Min(22, bars.Length))
            : 0;
    }

    private static Color Mix(Color first, Color second, double amount, byte alpha)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            alpha,
            (byte)Math.Round(first.R + (second.R - first.R) * amount),
            (byte)Math.Round(first.G + (second.G - first.G) * amount),
            (byte)Math.Round(first.B + (second.B - first.B) * amount));
    }

    private static Color WithAlpha(Color color, byte alpha)
    {
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    internal readonly record struct DialTickGeometries(
        StreamGeometry MajorTicks,
        StreamGeometry MinorTicks,
        StreamGeometry InnerEvenTicks,
        StreamGeometry InnerOddTicks);

    private readonly record struct LyricHitTarget(
        Rect Bounds,
        Point RotationCenter,
        double Rotation,
        int Index,
        TimeSpan Position);
}
