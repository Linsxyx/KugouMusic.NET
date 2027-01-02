using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using ZLinq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AvaloniaLyrics;

public class LyricView : ItemsControl
{
    private static readonly TimeSpan MaxPositionClockDrift = TimeSpan.FromMilliseconds(240);

    private const int StaggerRange = 10;
    private const int StaggerStepMs = 20;
    private const int MaxStaggerSeekDelta = 3;
    private const int EntranceStepMs = 12;
    private const double EntranceRiseOffset = 48;
    private const double ViewportBufferRatio = 0.45d;
    private const double MinViewportBufferDip = 220d;
    private const double BaseSpringStiffness = 0.075;
    private const double BaseSpringDamping = 0.76;
    private const double BaseScrollDurationMs = 256;
    private const double ManualOffsetReturnStiffness = 0.052;
    private const double ManualOffsetReturnDamping = 0.78;
    private const double WheelScrollStep = 52d;
    private const double OpacityResponse = 9.0;
    private const double SettleTopThreshold = 0.22;
    private const double SettleVelocityThreshold = 0.12;
    private const double SettleManualOffsetThreshold = 0.35;
    private const double SettleManualVelocityThreshold = 0.2;
    private const double SettleOpacityThreshold = 0.008;
    private const double SettleScaleThreshold = 0.001;

    private const double DefaultEstimatedLineHeight = 72d;
    private const double VisualTopUpdateThreshold = 0.05d;
    private const double VisualOpacityUpdateThreshold = 0.002d;
    private const double VisualScaleUpdateThreshold = 0.0005d;
    private static readonly Easing SmoothScrollEasing = new CubicEaseOut();

    public static readonly StyledProperty<IEnumerable<LyricLine>?> LinesProperty =
        AvaloniaProperty.Register<LyricView, IEnumerable<LyricLine>?>(nameof(Lines));

    public static readonly StyledProperty<TimeSpan> PositionProperty =
        AvaloniaProperty.Register<LyricView, TimeSpan>(nameof(Position));

    public static readonly StyledProperty<bool> IsPositionClockRunningProperty =
        AvaloniaProperty.Register<LyricView, bool>(nameof(IsPositionClockRunning));

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<LyricView, bool>(nameof(IsActive), true);

    public static readonly StyledProperty<LyricViewPreset> PresetProperty =
        AvaloniaProperty.Register<LyricView, LyricViewPreset>(nameof(Preset));

    public static readonly StyledProperty<double> LineSpacingProperty =
        AvaloniaProperty.Register<LyricView, double>(nameof(LineSpacing), 14d);

    public static readonly StyledProperty<TimeSpan> ScrollDurationProperty =
        AvaloniaProperty.Register<LyricView, TimeSpan>(nameof(ScrollDuration), TimeSpan.FromMilliseconds(420));

    public static readonly StyledProperty<double> ActiveAnchorRatioProperty =
        AvaloniaProperty.Register<LyricView, double>(nameof(ActiveAnchorRatio), 0.5d);

    public static readonly StyledProperty<double> EdgeFadeRatioProperty =
        AvaloniaProperty.Register<LyricView, double>(nameof(EdgeFadeRatio), 0.15d);

    public static readonly StyledProperty<bool> EnableAnimationProperty =
        AvaloniaProperty.Register<LyricView, bool>(nameof(EnableAnimation));

    public static readonly StyledProperty<bool> EnableStaggerProperty =
        AvaloniaProperty.Register<LyricView, bool>(nameof(EnableStagger));

    public static readonly StyledProperty<bool> EnableScaleProperty =
        AvaloniaProperty.Register<LyricView, bool>(nameof(EnableScale));

    public static readonly StyledProperty<bool> UseLightweightScrollAnimationProperty =
        AvaloniaProperty.Register<LyricView, bool>(nameof(UseLightweightScrollAnimation));

    public static readonly StyledProperty<double> InactiveScaleProperty =
        AvaloniaProperty.Register<LyricView, double>(nameof(InactiveScale), 0.97d);

    public static readonly StyledProperty<bool> ShowTranslationProperty =
        AvaloniaProperty.Register<LyricView, bool>(nameof(ShowTranslation), true);

    public static readonly StyledProperty<bool> ShowRomanizationProperty =
        AvaloniaProperty.Register<LyricView, bool>(nameof(ShowRomanization), true);

    public static readonly StyledProperty<LyricWordRenderMode> WordRenderModeProperty =
        AvaloniaProperty.Register<LyricView, LyricWordRenderMode>(nameof(WordRenderMode), LyricWordRenderMode.Clip);

    public static readonly StyledProperty<Thickness> ItemMarginProperty =
        AvaloniaProperty.Register<LyricView, Thickness>(nameof(ItemMargin));

    public static readonly StyledProperty<double> SecondaryTopSpacingProperty =
        AvaloniaProperty.Register<LyricView, double>(nameof(SecondaryTopSpacing));

    public static readonly StyledProperty<KaraokeClipMode> ClipModeProperty =
        AvaloniaProperty.Register<LyricView, KaraokeClipMode>(nameof(ClipMode), KaraokeClipMode.ByTextWidth);

    public static readonly StyledProperty<bool> IsSeekIndicatorEnabledProperty =
        AvaloniaProperty.Register<LyricView, bool>(nameof(IsSeekIndicatorEnabled), true);

    public static readonly StyledProperty<ICommand?> SeekCommandProperty =
        AvaloniaProperty.Register<LyricView, ICommand?>(nameof(SeekCommand));

    public new static readonly StyledProperty<FontFamily> FontFamilyProperty =
        TextBlock.FontFamilyProperty.AddOwner<LyricView>();

    public static readonly StyledProperty<TextAlignment> TextAlignmentProperty =
        TextBlock.TextAlignmentProperty.AddOwner<LyricView>();

    public static readonly StyledProperty<double> PrimaryFontSizeProperty =
        AvaloniaProperty.Register<LyricView, double>(nameof(PrimaryFontSize), 26d);

    public static readonly StyledProperty<double> TranslationFontSizeProperty =
        AvaloniaProperty.Register<LyricView, double>(nameof(TranslationFontSize), 16d);

    public static readonly StyledProperty<double> RomanizationFontSizeProperty =
        AvaloniaProperty.Register<LyricView, double>(nameof(RomanizationFontSize), 16d);

    public static readonly StyledProperty<IBrush> PrimaryForegroundProperty =
        AvaloniaProperty.Register<LyricView, IBrush>(nameof(PrimaryForeground), Brushes.White);

    public static readonly StyledProperty<IBrush> PrimaryPlayedForegroundProperty =
        AvaloniaProperty.Register<LyricView, IBrush>(nameof(PrimaryPlayedForeground), Brushes.White);

    public static readonly StyledProperty<IBrush> TranslationForegroundProperty =
        AvaloniaProperty.Register<LyricView, IBrush>(nameof(TranslationForeground),
            new SolidColorBrush(Color.Parse("#CCFFFFFF")));

    public static readonly StyledProperty<IBrush> TranslationPlayedForegroundProperty =
        AvaloniaProperty.Register<LyricView, IBrush>(nameof(TranslationPlayedForeground), Brushes.White);

    public static readonly StyledProperty<IBrush> RomanizationForegroundProperty =
        AvaloniaProperty.Register<LyricView, IBrush>(nameof(RomanizationForeground),
            new SolidColorBrush(Color.Parse("#CCFFFFFF")));

    public static readonly DirectProperty<LyricView, LyricLine?> ActiveLineProperty =
        AvaloniaProperty.RegisterDirect<LyricView, LyricLine?>(nameof(ActiveLine), o => o.ActiveLine);

    public static readonly DirectProperty<LyricView, int> ActiveIndexProperty =
        AvaloniaProperty.RegisterDirect<LyricView, int>(nameof(ActiveIndex), o => o.ActiveIndex);

    public static readonly DirectProperty<LyricView, TimeSpan> RenderPositionProperty =
        AvaloniaProperty.RegisterDirect<LyricView, TimeSpan>(nameof(RenderPosition), o => o.RenderPosition);

    private readonly HashSet<Control> _activeContainers = new();
    private readonly List<Control> _staleStateBuffer = [];

    private readonly Dictionary<int, double> _knownHeights = new();
    private readonly Dictionary<Control, SpringState> _springStates = new();
    private readonly DispatcherTimer _userScrollResetTimer;
    private Canvas? _seekIndicatorLayer;
    private Border? _seekIndicatorLine;
    private Border? _seekIndicatorPanel;
    private Button? _seekIndicatorButton;
    private TextBlock? _seekIndicatorTextBlock;
    private int _activeIndex = -1;
    private int _lastLayoutActiveIndex = -1;
    private int _visibleRangeStart;
    private int _visibleRangeEnd = -1;
    private double _lastMeasuredWidth;
    private double _smoothedFrameSeconds = 1d / 60d;
    private LyricLine? _activeLine;
    private LyricLineControl? _activeLineControl;
    private TopLevel? _topLevel;
    private bool _animationFrameQueued;
    private INotifyCollectionChanged? _collectionChangedSource;
    private bool _hasLastFrameTimestamp;
    private bool _isApplyingPreset;
    private bool _isFirstLayoutPass = true;
    private bool _isManualOffsetReturning;
    private bool _isUserScrolling;
    private TimeSpan _lastFrameTimestamp;
    private bool _layoutUpdateQueued;
    private Control?[] _containers = [];
    private double[] _lineCenters = [];
    private double[] _lineHeights = [];
    private double[] _targetTops = [];
    private IReadOnlyList<LyricLine> _linesSnapshot = [];
    private int? _lockedActiveIndex;
    private double _manualOffset;
    private double _manualOffsetTarget;
    private double _manualOffsetVelocity;
    private TimeSpan _positionAnchor;
    private long _positionAnchorTimestamp;
    private bool _positionFrameQueued;
    private TimeSpan _renderPosition;
    private TimeSpan _seekIndicatorPosition;
    private bool _lifecycleEventsHooked;
    private IActivatableLifetime? _activatableLifetime;
    private bool _isLifetimeBackgrounded;
    private bool _isHostWindowMinimized;
    private readonly List<Visual> _visibilityAncestors = [];

    private bool IsBackgroundSuspended =>
        _isLifetimeBackgrounded || LyricRenderingState.IsBackgroundSuspended || _isHostWindowMinimized;

    public LyricView()
    {
        _userScrollResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        HookLifecycleEvents();
        ItemTemplate = CreateDefaultItemTemplate();
        _positionAnchor = Position;
        _positionAnchorTimestamp = Stopwatch.GetTimestamp();
        _renderPosition = Position;
    }

    protected override Type StyleKeyOverride => typeof(LyricView);

    public IEnumerable<LyricLine>? Lines
    {
        get => GetValue(LinesProperty);
        set => SetValue(LinesProperty, value);
    }

    public TimeSpan Position
    {
        get => GetValue(PositionProperty);
        set => SetValue(PositionProperty, value);
    }

    public bool IsPositionClockRunning
    {
        get => GetValue(IsPositionClockRunningProperty);
        set => SetValue(IsPositionClockRunningProperty, value);
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public LyricViewPreset Preset
    {
        get => GetValue(PresetProperty);
        set => SetValue(PresetProperty, value);
    }

    public double LineSpacing
    {
        get => GetValue(LineSpacingProperty);
        set => SetValue(LineSpacingProperty, value);
    }

    public TimeSpan ScrollDuration
    {
        get => GetValue(ScrollDurationProperty);
        set => SetValue(ScrollDurationProperty, value);
    }

    public double ActiveAnchorRatio
    {
        get => GetValue(ActiveAnchorRatioProperty);
        set => SetValue(ActiveAnchorRatioProperty, value);
    }

    public double EdgeFadeRatio
    {
        get => GetValue(EdgeFadeRatioProperty);
        set => SetValue(EdgeFadeRatioProperty, value);
    }

    public bool EnableScale
    {
        get => GetValue(EnableScaleProperty);
        set => SetValue(EnableScaleProperty, value);
    }

    public bool EnableAnimation
    {
        get => GetValue(EnableAnimationProperty);
        set => SetValue(EnableAnimationProperty, value);
    }

    public bool EnableStagger
    {
        get => GetValue(EnableStaggerProperty);
        set => SetValue(EnableStaggerProperty, value);
    }

    public bool UseLightweightScrollAnimation
    {
        get => GetValue(UseLightweightScrollAnimationProperty);
        set => SetValue(UseLightweightScrollAnimationProperty, value);
    }

    public double InactiveScale
    {
        get => GetValue(InactiveScaleProperty);
        set => SetValue(InactiveScaleProperty, value);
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

    public Thickness ItemMargin
    {
        get => GetValue(ItemMarginProperty);
        set => SetValue(ItemMarginProperty, value);
    }

    public double SecondaryTopSpacing
    {
        get => GetValue(SecondaryTopSpacingProperty);
        set => SetValue(SecondaryTopSpacingProperty, value);
    }

    public LyricWordRenderMode WordRenderMode
    {
        get => GetValue(WordRenderModeProperty);
        set => SetValue(WordRenderModeProperty, value);
    }

    public KaraokeClipMode ClipMode
    {
        get => GetValue(ClipModeProperty);
        set => SetValue(ClipModeProperty, value);
    }

    public bool IsSeekIndicatorEnabled
    {
        get => GetValue(IsSeekIndicatorEnabledProperty);
        set => SetValue(IsSeekIndicatorEnabledProperty, value);
    }

    public ICommand? SeekCommand
    {
        get => GetValue(SeekCommandProperty);
        set => SetValue(SeekCommandProperty, value);
    }

    public new FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public TextAlignment TextAlignment
    {
        get => GetValue(TextAlignmentProperty);
        set => SetValue(TextAlignmentProperty, value);
    }

    public double PrimaryFontSize
    {
        get => GetValue(PrimaryFontSizeProperty);
        set => SetValue(PrimaryFontSizeProperty, value);
    }

    public double TranslationFontSize
    {
        get => GetValue(TranslationFontSizeProperty);
        set => SetValue(TranslationFontSizeProperty, value);
    }

    public double RomanizationFontSize
    {
        get => GetValue(RomanizationFontSizeProperty);
        set => SetValue(RomanizationFontSizeProperty, value);
    }

    public IBrush PrimaryForeground
    {
        get => GetValue(PrimaryForegroundProperty);
        set => SetValue(PrimaryForegroundProperty, value);
    }

    public IBrush PrimaryPlayedForeground
    {
        get => GetValue(PrimaryPlayedForegroundProperty);
        set => SetValue(PrimaryPlayedForegroundProperty, value);
    }

    public IBrush TranslationForeground
    {
        get => GetValue(TranslationForegroundProperty);
        set => SetValue(TranslationForegroundProperty, value);
    }

    public IBrush TranslationPlayedForeground
    {
        get => GetValue(TranslationPlayedForegroundProperty);
        set => SetValue(TranslationPlayedForegroundProperty, value);
    }

    public IBrush RomanizationForeground
    {
        get => GetValue(RomanizationForegroundProperty);
        set => SetValue(RomanizationForegroundProperty, value);
    }

    public LyricLine? ActiveLine => _activeLine;

    public int ActiveIndex => _activeIndex;

    public TimeSpan RenderPosition => _renderPosition;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        AttachBackgroundMonitoring();
        HookLifecycleEvents();
        HookCollectionChanged(Lines);
        RefreshLinesSnapshot();
        SyncActiveLine();
        if (!IsBackgroundSuspended)
            QueueLayoutUpdate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _topLevel = null;
        DetachBackgroundMonitoring();
        StopPositionClock(syncToPosition: false);
        _animationFrameQueued = false;
        _hasLastFrameTimestamp = false;
        EndUserScroll(resetManualOffset: true);
        UnhookCollectionChanged();
        UnhookLifecycleEvents();
    }

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        base.PrepareContainerForItemOverride(container, item, index);
        Canvas.SetLeft(container, 0d);
        Canvas.SetTop(container, 0d);
        EnsureContainerWidth(container, Bounds.Width);
    }

    private static void EnsureContainerWidth(Control container, double viewportWidth)
    {
        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0d)
            return;

        if (!double.IsFinite(container.Width) || Math.Abs(container.Width - viewportWidth) > 0.01d)
            container.Width = viewportWidth;
    }

    protected override void ClearContainerForItemOverride(Control container)
    {
        if (_activeLineControl != null && ReferenceEquals(FindLineControl(container), _activeLineControl))
            DeactivateLineControl(ref _activeLineControl);

        base.ClearContainerForItemOverride(container);
    }

    private void AttachBackgroundMonitoring()
    {
        DetachBackgroundMonitoring();
        if (LyricRenderingState.ShouldTrackActivatableLifetime())
        {
            _activatableLifetime = Application.Current?.TryGetFeature<IActivatableLifetime>();
            if (_activatableLifetime is not null)
            {
                _activatableLifetime.Activated += OnLifetimeActivated;
                _activatableLifetime.Deactivated += OnLifetimeDeactivated;
            }
        }
        LyricRenderingState.BackgroundSuspendedChanged += OnBackgroundSuspendedChanged;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _visibilityAncestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
            if (ancestor is Window window && window.WindowState == WindowState.Minimized)
                _isHostWindowMinimized = true;
        }
    }

    private void DetachBackgroundMonitoring()
    {
        foreach (var ancestor in _visibilityAncestors)
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _visibilityAncestors.Clear();
        _isHostWindowMinimized = false;
        LyricRenderingState.BackgroundSuspendedChanged -= OnBackgroundSuspendedChanged;
        if (_activatableLifetime is not null)
        {
            _activatableLifetime.Activated -= OnLifetimeActivated;
            _activatableLifetime.Deactivated -= OnLifetimeDeactivated;
            _activatableLifetime = null;
        }
        _isLifetimeBackgrounded = false;
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty && sender is Window window)
        {
            var minimized = window.WindowState == WindowState.Minimized;
            if (_isHostWindowMinimized == minimized)
                return;

            _isHostWindowMinimized = minimized;
            HandleBackgroundStateChanged();
            return;
        }

        if (e.Property == IsVisibleProperty)
            HandleBackgroundStateChanged();
    }

    private void OnLifetimeActivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind != ActivationKind.Background) return;
        _isLifetimeBackgrounded = false;
        HandleBackgroundStateChanged();
    }

    private void OnLifetimeDeactivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind != ActivationKind.Background) return;
        _isLifetimeBackgrounded = true;
        HandleBackgroundStateChanged();
    }

    private void OnBackgroundSuspendedChanged(bool _) => HandleBackgroundStateChanged();

    private void HandleBackgroundStateChanged()
    {
        if (IsBackgroundSuspended || !IsEffectivelyVisible)
        {
            StopAnimationFrames();
            StopPositionClock(syncToPosition: false);
            return;
        }

        if (IsActive && IsVisible)
        {
            SyncPositionAnchor();
            UpdateRenderPositionAndSyncActiveLine(Position);
            QueueLayoutUpdate();
            EnsureAnimationFrameRunning();
            EnsurePositionClockRunning();
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        UnhookTemplateEvents();

        _seekIndicatorLayer = e.NameScope.Find<Canvas>("PART_SeekIndicatorLayer");
        _seekIndicatorLine = e.NameScope.Find<Border>("PART_SeekIndicatorLine");
        _seekIndicatorPanel = e.NameScope.Find<Border>("PART_SeekIndicatorPanel");
        _seekIndicatorTextBlock = e.NameScope.Find<TextBlock>("PART_SeekIndicatorTime");
        _seekIndicatorButton = e.NameScope.Find<Button>("PART_SeekIndicatorButton");

        if (_seekIndicatorButton != null)
            _seekIndicatorButton.Click += OnSeekIndicatorButtonClick;

        HideSeekIndicator();
    }

    private void HookLifecycleEvents()
    {
        if (_lifecycleEventsHooked)
            return;

        _userScrollResetTimer.Tick += OnUserScrollTimeout;
        LayoutUpdated += OnLayoutUpdated;
        _lifecycleEventsHooked = true;
    }

    private void UnhookLifecycleEvents()
    {
        if (!_lifecycleEventsHooked)
            return;

        _userScrollResetTimer.Tick -= OnUserScrollTimeout;
        LayoutUpdated -= OnLayoutUpdated;
        _lifecycleEventsHooked = false;
    }

    private void UnhookTemplateEvents()
    {
        if (_seekIndicatorButton != null)
            _seekIndicatorButton.Click -= OnSeekIndicatorButtonClick;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == PresetProperty)
        {
            ApplyPreset((LyricViewPreset)change.NewValue!);
            return;
        }

        if (change.Property == LinesProperty)
        {
            DeactivateLineControl(ref _activeLineControl);
            ItemsSource = Lines;
            // A hidden presenter may receive a data context without ever attaching.
            // Only a mounted view may subscribe to the player's long-lived collection.
            if (this.IsAttachedToVisualTree())
                HookCollectionChanged(change.NewValue);
            RefreshLinesSnapshot();
            ResetFirstLayoutState();
            SyncActiveLine();
            if (IsActive)
                QueueLayoutUpdate();
            return;
        }

        if (change.Property == PositionProperty)
        {
            if (!IsActive)
                return;

            SyncPositionAnchor();
            var activeLineChanged = UpdateRenderPositionAndSyncActiveLine(Position);
            if (_isUserScrolling)
            {
                EnsurePositionClockRunning();
                return;
            }

            if (activeLineChanged)
                QueueLayoutUpdate();

            EnsurePositionClockRunning();
            return;
        }

        if (change.Property == IsActiveProperty)
        {
            if (IsActive)
            {
                SyncPositionAnchor();
                UpdateRenderPositionAndSyncActiveLine(Position);
                QueueLayoutUpdate();
                EnsureAnimationFrameRunning();
                EnsurePositionClockRunning();
            }
            else
            {
                StopAnimationFrames();
                StopPositionClock(syncToPosition: true);
            }

            return;
        }

        if (change.Property == IsPositionClockRunningProperty)
        {
            if (!ShouldRunPositionClock())
                StopPositionClock(syncToPosition: true);
            else
                EnsurePositionClockRunning();

            return;
        }

        if (change.Property == BoundsProperty ||
            change.Property == LineSpacingProperty ||
            change.Property == ScrollDurationProperty ||
            change.Property == ActiveAnchorRatioProperty ||
            change.Property == EdgeFadeRatioProperty ||
            change.Property == EnableAnimationProperty ||
            change.Property == EnableStaggerProperty ||
            change.Property == EnableScaleProperty ||
            change.Property == UseLightweightScrollAnimationProperty ||
            change.Property == ShowTranslationProperty ||
            change.Property == ShowRomanizationProperty ||
            change.Property == FontFamilyProperty ||
            change.Property == TextAlignmentProperty ||
            change.Property == PrimaryFontSizeProperty ||
            change.Property == TranslationFontSizeProperty ||
            change.Property == RomanizationFontSizeProperty ||
            change.Property == ItemMarginProperty ||
            change.Property == SecondaryTopSpacingProperty)
        {
            if (change.Property == UseLightweightScrollAnimationProperty)
            {
                StopAnimationFrames();
                _springStates.Clear();
            }

            if (change.Property == BoundsProperty)
            {
                if (Math.Abs(Bounds.Width - _lastMeasuredWidth) > 0.5d)
                    _knownHeights.Clear();
            }
            else if (change.Property == ShowTranslationProperty ||
                     change.Property == ShowRomanizationProperty ||
                     change.Property == FontFamilyProperty ||
                     change.Property == TextAlignmentProperty ||
                     change.Property == PrimaryFontSizeProperty ||
                     change.Property == TranslationFontSizeProperty ||
                     change.Property == RomanizationFontSizeProperty ||
                     change.Property == ItemMarginProperty ||
                     change.Property == SecondaryTopSpacingProperty)
            {
                _knownHeights.Clear();
            }

            if (IsActive)
                QueueLayoutUpdate();
            return;
        }

        if (change.Property == IsSeekIndicatorEnabledProperty ||
            change.Property == SeekCommandProperty)
        {
            if (!IsSeekIndicatorEnabled)
                HideSeekIndicator();
            else
                UpdateSeekIndicatorButtonState();
            return;
        }

        if (change.Property == IsVisibleProperty)
        {
            if (IsVisible)
            {
                if (IsActive)
                    QueueLayoutUpdate();
                EnsureAnimationFrameRunning();
                EnsurePositionClockRunning();
            }
            else
            {
                StopAnimationFrames();
                StopPositionClock(syncToPosition: true);
            }
        }
    }

    private void ApplyPreset(LyricViewPreset preset)
    {
        if (_isApplyingPreset)
            return;

        _isApplyingPreset = true;
        try
        {
            switch (preset)
            {
                case LyricViewPreset.AppleMusicClassic:
                    ActiveAnchorRatio = 0.34d;
                    ScrollDuration = TimeSpan.FromMilliseconds(370);
                    EnableAnimation = true;
                    EnableStagger = true;
                    EnableScale = true;
                    InactiveScale = 0.97d;
                    LineSpacing = 22d;
                    ItemMargin = new Thickness(0d, 15d);
                    SecondaryTopSpacing = 5d;
                    EdgeFadeRatio = 0.15d;
                    ClipMode = KaraokeClipMode.ByTextWidth;
                    break;

                case LyricViewPreset.DesktopClassic:
                    ActiveAnchorRatio = 0.5d;
                    ScrollDuration = TimeSpan.FromMilliseconds(420);
                    EnableAnimation = false;
                    EnableStagger = false;
                    EnableScale = false;
                    InactiveScale = 0.97d;
                    LineSpacing = 14d;
                    ItemMargin = default;
                    SecondaryTopSpacing = 0d;
                    EdgeFadeRatio = 0.15d;
                    ClipMode = KaraokeClipMode.ByTextWidth;
                    break;

                default:
                    ActiveAnchorRatio = 0.5d;
                    ScrollDuration = TimeSpan.FromMilliseconds(420);
                    EnableAnimation = false;
                    EnableStagger = false;
                    EnableScale = false;
                    InactiveScale = 0.97d;
                    LineSpacing = 14d;
                    ItemMargin = default;
                    SecondaryTopSpacing = 0d;
                    EdgeFadeRatio = 0.15d;
                    ClipMode = KaraokeClipMode.ByTextWidth;
                    break;
            }
        }
        finally
        {
            _isApplyingPreset = false;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        if (ItemCount == 0)
            return;

        ScrollBy(e.Delta.Y * WheelScrollStep);
        e.Handled = true;
    }

    /// <summary>Move the lyrics by a vertical drag distance in device-independent pixels.</summary>
    public void ScrollBy(double offset)
    {
        if (ItemCount == 0 || offset == 0)
            return;

        if (!_isUserScrolling)
            _lockedActiveIndex = ActiveIndex;

        _isUserScrolling = true;
        _isManualOffsetReturning = false;

        _manualOffset += offset;
        _manualOffsetTarget = _manualOffset;
        _manualOffsetVelocity = offset * 0.35d;

        _userScrollResetTimer.Stop();
        _userScrollResetTimer.Start();

        QueueLayoutUpdate();
    }

    private FuncDataTemplate<LyricLine> CreateDefaultItemTemplate()
    {
        return new FuncDataTemplate<LyricLine>((item, _) =>
        {
            var control = new LyricLineControl();

            control.Bind(
                LyricLineControl.LineProperty,
                CompiledBinding.Create<LyricLine, LyricLine>(x => x));

            // Push ActiveLine and RenderPosition only to the active line control(s)
            // instead of binding every line in the song to 60-120Hz RenderPosition updates.
            if (item != null && ReferenceEquals(item, _activeLine))
            {
                control.Position = _renderPosition;
                control.ActiveLine = _activeLine;
                if (_activeLineControl == null)
                    _activeLineControl = control;
            }

            control.Bind(
                LyricLineControl.ShowTranslationProperty,
                CompiledBinding.Create<LyricView, bool>(x => x.ShowTranslation, this));

            control.Bind(
                LyricLineControl.ShowRomanizationProperty,
                CompiledBinding.Create<LyricView, bool>(x => x.ShowRomanization, this));

            control.Bind(
                LyricLineControl.WordRenderModeProperty,
                CompiledBinding.Create<LyricView, LyricWordRenderMode>(x => x.WordRenderMode, this));

            control.Bind(
                LyricLineControl.ClipModeProperty,
                CompiledBinding.Create<LyricView, KaraokeClipMode>(x => x.ClipMode, this));

            control.Bind(
                MarginProperty,
                CompiledBinding.Create<LyricView, Thickness>(x => x.ItemMargin, this));

            control.Bind(
                LyricLineControl.FontFamilyProperty,
                CompiledBinding.Create<LyricView, FontFamily>(x => x.FontFamily, this));

            control.Bind(
                LyricLineControl.TextAlignmentProperty,
                CompiledBinding.Create<LyricView, TextAlignment>(x => x.TextAlignment, this));

            control.Bind(
                LyricLineControl.SecondaryTopSpacingProperty,
                CompiledBinding.Create<LyricView, double>(x => x.SecondaryTopSpacing, this));

            control.Bind(
                LyricLineControl.PrimaryFontSizeProperty,
                CompiledBinding.Create<LyricView, double>(x => x.PrimaryFontSize, this));

            control.Bind(
                LyricLineControl.TranslationFontSizeProperty,
                CompiledBinding.Create<LyricView, double>(x => x.TranslationFontSize, this));

            control.Bind(
                LyricLineControl.RomanizationFontSizeProperty,
                CompiledBinding.Create<LyricView, double>(x => x.RomanizationFontSize, this));

            control.Bind(
                LyricLineControl.PrimaryForegroundProperty,
                CompiledBinding.Create<LyricView, IBrush?>(x => x.PrimaryForeground, this));

            control.Bind(
                LyricLineControl.PrimaryPlayedForegroundProperty,
                CompiledBinding.Create<LyricView, IBrush?>(x => x.PrimaryPlayedForeground, this));

            control.Bind(
                LyricLineControl.TranslationForegroundProperty,
                CompiledBinding.Create<LyricView, IBrush?>(x => x.TranslationForeground, this));

            control.Bind(
                LyricLineControl.TranslationPlayedForegroundProperty,
                CompiledBinding.Create<LyricView, IBrush?>(x => x.TranslationPlayedForeground, this));

            control.Bind(
                LyricLineControl.RomanizationForegroundProperty,
                CompiledBinding.Create<LyricView, IBrush?>(x => x.RomanizationForeground, this));

            return control;
        });
    }

    private void OnUserScrollTimeout(object? sender, EventArgs e)
    {
        EndUserScroll(resetManualOffset: false);
        _manualOffsetTarget = 0d;

        if (EnableAnimation)
        {
            _isManualOffsetReturning = Math.Abs(_manualOffset) > SettleManualOffsetThreshold;
        }
        else
        {
            _manualOffset = 0d;
            _manualOffsetVelocity = 0d;
            _isManualOffsetReturning = false;
        }

        if (IsActive)
            QueueLayoutUpdate();
    }

    private void HookCollectionChanged(object? itemsSource)
    {
        UnhookCollectionChanged();

        if (itemsSource is INotifyCollectionChanged changed)
        {
            _collectionChangedSource = changed;
            _collectionChangedSource.CollectionChanged += OnItemsSourceCollectionChanged;
        }
    }

    private void UnhookCollectionChanged()
    {
        if (_collectionChangedSource == null)
            return;

        _collectionChangedSource.CollectionChanged -= OnItemsSourceCollectionChanged;
        _collectionChangedSource = null;
    }

    private void OnItemsSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshLinesSnapshot();
        SyncActiveLine();
        SyncActiveLineControl();
        ResetFirstLayoutState();
        if (IsActive)
            QueueLayoutUpdate();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (_isUserScrolling || !IsActive || !IsEffectivelyVisible || IsBackgroundSuspended || ItemCount == 0)
            return;

        if (RefreshMeasuredHeights())
            QueueLayoutUpdate();
    }

    private void QueueLayoutUpdate()
    {
        if (_layoutUpdateQueued)
            return;

        if (!IsActive)
            return;

        _layoutUpdateQueued = true;
        Dispatcher.Post(() =>
        {
            _layoutUpdateQueued = false;
            ApplyMeasuredLayout();
        }, DispatcherPriority.Render);
    }

    internal void ApplyMeasuredLayout()
    {
        if (ItemCount == 0 || Bounds.Height <= 0 || Bounds.Width <= 0)
            return;

        if (!ShouldRunLayoutPass())
            return;

        SyncActiveLineControl();

        var activeIndex = _isUserScrolling
            ? _lockedActiveIndex ?? ActiveIndex
            : ActiveIndex;

        if (activeIndex < 0 || activeIndex >= ItemCount)
            activeIndex = 0;

        var itemCount = ItemCount;
        var viewportHeight = Bounds.Height;
        var viewportWidth = Bounds.Width;
        var cullMargin = GetViewportBufferMargin(viewportHeight);

        var widthChanged = Math.Abs(viewportWidth - _lastMeasuredWidth) > 0.5d;
        if (widthChanged)
        {
            _knownHeights.Clear();
            _lastMeasuredWidth = viewportWidth;
        }

        EnsureLayoutBuffers(itemCount);

        var naturalTop = 0d;
        for (var i = 0; i < itemCount; i++)
        {
            var container = GetContainerForIndex(i);
            _containers[i] = container;

            double height;
            if (container != null)
            {
                if (widthChanged || !double.IsFinite(container.Width))
                    EnsureContainerWidth(container, viewportWidth);

                height = container.Bounds.Height;
                if (height <= 0d)
                    height = container.DesiredSize.Height;
                if (height > 0d)
                    _knownHeights[i] = height;
                else
                    height = _knownHeights.GetValueOrDefault(i, DefaultEstimatedLineHeight);
            }
            else
            {
                height = _knownHeights.GetValueOrDefault(i, DefaultEstimatedLineHeight);
            }

            _lineHeights[i] = height;
            _lineCenters[i] = naturalTop + height / 2d;
            naturalTop += height + LineSpacing;
        }

        var seekAnchorY = viewportHeight * Math.Clamp(ActiveAnchorRatio, 0d, 1d);
        var centerY = seekAnchorY + _manualOffset;
        var activeNaturalCenter = _lineCenters[activeIndex];
        var seekLineIndex = -1;
        var seekLineDistance = double.MaxValue;
        var guideY = seekAnchorY;
        var firstVisibleIndex = -1;
        var lastVisibleIndex = -1;
        var isLightweight = UseLightweightScrollAnimation && !_isUserScrolling;

        for (var i = 0; i < itemCount; i++)
        {
            var height = _lineHeights[i];
            var targetTop = centerY + (_lineCenters[i] - activeNaturalCenter) - height / 2d;
            _targetTops[i] = targetTop;

            var isVisibleInTarget = targetTop + height > 0d && targetTop < viewportHeight;
            var isVisibleCurrently = false;
            if (!isVisibleInTarget && _containers[i] is { } existingContainer)
            {
                if (!isLightweight && _springStates.TryGetValue(existingContainer, out var existing) && existing.IsInitialized)
                    isVisibleCurrently = existing.CurrentTop + height > 0d && existing.CurrentTop < viewportHeight;
                else if (isLightweight && existingContainer.Opacity > 0d &&
                         existingContainer.RenderTransform is TranslateTransform currentT)
                    isVisibleCurrently = currentT.Y + height > 0d && currentT.Y < viewportHeight;
            }

            if (isVisibleInTarget || isVisibleCurrently)
            {
                if (firstVisibleIndex < 0)
                    firstVisibleIndex = i;
                lastVisibleIndex = i;
            }

            var targetCenter = targetTop + height / 2d;
            var distanceToSeekAnchor = Math.Abs(targetCenter - seekAnchorY);
            if (distanceToSeekAnchor < seekLineDistance)
            {
                seekLineDistance = distanceToSeekAnchor;
                seekLineIndex = i;
                // Put the guide in the gap below the selected lyric, outside its text.
                guideY = targetTop + height + (LineSpacing + ItemMargin.Top - ItemMargin.Bottom) / 2;
            }
        }

        if (firstVisibleIndex < 0)
        {
            firstVisibleIndex = activeIndex;
            lastVisibleIndex = activeIndex;
        }

        var isEntrance = EnableAnimation && _isFirstLayoutPass && !_isUserScrolling;
        var previousActiveIndex = _lastLayoutActiveIndex;
        var visibleRangeStart = int.MaxValue;
        var visibleRangeEnd = -1;
        var anySpringActive = false;
        _activeContainers.Clear();

        for (var i = 0; i < itemCount; i++)
        {
            var container = _containers[i];
            if (container == null)
                continue;

            var height = _lineHeights[i];
            var targetTop = _targetTops[i];
            var inTargetBand = IsInViewportBand(targetTop, height, viewportHeight, cullMargin);

            SpringState? existingState = null;
            var inCurrentBand = false;
            if (!isLightweight && _springStates.TryGetValue(container, out existingState) && existingState.IsInitialized)
            {
                inCurrentBand = IsInViewportBand(existingState.CurrentTop, height, viewportHeight, cullMargin);
            }
            else if (isLightweight && container.Opacity > 0d && container.RenderTransform is TranslateTransform currentTransform)
            {
                inCurrentBand = IsInViewportBand(currentTransform.Y, height, viewportHeight, cullMargin);
            }

            if (!inTargetBand && !inCurrentBand)
            {
                // Park off-screen containers via Opacity=0 instead of IsVisible=false so Avalonia's
                // compositor skips drawing them without triggering Measure/Arrange/LayoutUpdated spikes.
                if (container.Opacity != 0d)
                    container.Opacity = 0d;
                if (container.IsHitTestVisible)
                    container.IsHitTestVisible = false;

                if (existingState != null)
                    _springStates.Remove(container);
                else if (isLightweight && container.RenderTransform is TranslateTransform hiddenTransform &&
                         hiddenTransform.Transitions != null)
                    hiddenTransform.Transitions = null;

                continue;
            }

            _activeContainers.Add(container);
            if (i < visibleRangeStart)
                visibleRangeStart = i;
            if (i > visibleRangeEnd)
                visibleRangeEnd = i;

            var wasParked = !container.IsHitTestVisible && container.Opacity <= 0d && existingState == null;
            if (!container.IsHitTestVisible)
                container.IsHitTestVisible = true;

            if (wasParked || existingState == null)
            {
                if (Canvas.GetLeft(container) != 0d)
                    Canvas.SetLeft(container, 0d);
                if (Canvas.GetTop(container) != 0d)
                    Canvas.SetTop(container, 0d);
            }

            EnsureContainerWidth(container, viewportWidth);

            var targetCenter = targetTop + height / 2d;
            var distanceToSeekAnchor = Math.Abs(targetCenter - seekAnchorY);
            var distance = _isUserScrolling
                ? (int)Math.Round(distanceToSeekAnchor / Math.Max(1, height + LineSpacing))
                : Math.Abs(i - activeIndex);
            double targetOpacity;
            if (distance == 0)
                targetOpacity = 1d;
            else if (distance == 1)
                targetOpacity = 0.88d;
            else if (distance == 2)
                targetOpacity = 0.72d;
            else
                targetOpacity = Math.Clamp(0.58d - (distance - 3) * 0.10d, 0.16d, 1d);

            targetOpacity *= CalculateEdgeFadeFactor(targetTop, height);

            var targetScale = 1d;
            if (EnableScale && distance > 0)
                targetScale = InactiveScale;

            if (isLightweight)
            {
                _springStates.Remove(container);
                ApplyLightweightVisualState(container, targetTop, targetOpacity,
                    EnableAnimation && !_isFirstLayoutPass && !wasParked);
                continue;
            }

            var topDelay = isEntrance
                ? GetEntranceDelay(i, activeIndex)
                : _isManualOffsetReturning || _isUserScrolling || !EnableAnimation || !EnableStagger || !inTargetBand
                    ? TimeSpan.Zero
                    : GetViewportStaggerDelay(i, activeIndex, previousActiveIndex, firstVisibleIndex, lastVisibleIndex);

            if (UpdateSpringState(
                    container,
                    existingState,
                    targetTop,
                    targetOpacity,
                    targetScale,
                    height,
                    i,
                    activeIndex,
                    topDelay,
                    isEntrance,
                    inTargetBand,
                    wasParked,
                    viewportHeight))
            {
                anySpringActive = true;
            }
        }

        if (itemCount < _containers.Length)
            Array.Clear(_containers, itemCount, _containers.Length - itemCount);

        _visibleRangeStart = visibleRangeEnd >= visibleRangeStart ? visibleRangeStart : 0;
        _visibleRangeEnd = visibleRangeEnd;
        TrimStaleStates(_activeContainers);
        _isFirstLayoutPass = false;
        _lastLayoutActiveIndex = activeIndex;
        UpdateSeekIndicator(seekLineIndex, guideY);
        if (anySpringActive || _isManualOffsetReturning)
            EnsureAnimationFrameRunning();
    }

    private void HideSeekIndicator()
    {
        if (_seekIndicatorLayer != null)
            _seekIndicatorLayer.IsVisible = false;
    }

    internal static (Rect Pill, Rect Guide) GetSeekIndicatorBounds(Size viewport, double guideY)
    {
        const double margin = 10, gap = 8, height = 36;
        var width = Math.Min(92, Math.Max(0, viewport.Width - margin));
        var left = Math.Max(0, viewport.Width - margin - width);
        var top = Math.Clamp(guideY - height / 2, 0, Math.Max(0, viewport.Height - height));
        var pill = new Rect(left, top, width, height);
        var guide = new Rect(margin, pill.Center.Y - 0.5, Math.Max(0, left - gap - margin), 1);
        return (pill, guide);
    }

    private void UpdateSeekIndicator(int lineIndex, double anchorY)
    {
        if (!IsSeekIndicatorEnabled || !_isUserScrolling || lineIndex < 0 || lineIndex >= _linesSnapshot.Count)
            return;

        var line = _linesSnapshot[lineIndex];
        _seekIndicatorPosition = line.Start;

        if (_seekIndicatorTextBlock != null)
            _seekIndicatorTextBlock.Text = FormatTime(line.Start);

        var (pill, guide) = GetSeekIndicatorBounds(Bounds.Size, anchorY);
        if (_seekIndicatorPanel != null)
        {
            _seekIndicatorPanel.Width = pill.Width;
            _seekIndicatorPanel.Height = pill.Height;
            Canvas.SetLeft(_seekIndicatorPanel, pill.X);
            Canvas.SetTop(_seekIndicatorPanel, pill.Y);
        }

        if (_seekIndicatorLine != null)
        {
            _seekIndicatorLine.Width = guide.Width;
            Canvas.SetLeft(_seekIndicatorLine, guide.X);
            Canvas.SetTop(_seekIndicatorLine, guide.Y);
        }

        if (_seekIndicatorLayer != null)
            _seekIndicatorLayer.IsVisible = true;
        UpdateSeekIndicatorButtonState();
    }

    private void UpdateSeekIndicatorButtonState()
    {
        if (_seekIndicatorButton == null)
            return;

        var command = SeekCommand;
        _seekIndicatorButton.IsEnabled = command?.CanExecute(_seekIndicatorPosition) == true;
    }

    private void OnSeekIndicatorButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var command = SeekCommand;
        var position = _seekIndicatorPosition;
        EndUserScroll(resetManualOffset: true);
        if (command?.CanExecute(position) == true)
            command.Execute(position);
        QueueLayoutUpdate();
        e.Handled = true;
    }

    private void EndUserScroll(bool resetManualOffset)
    {
        _userScrollResetTimer.Stop();
        _isUserScrolling = false;
        _lockedActiveIndex = null;
        HideSeekIndicator();

        if (resetManualOffset)
        {
            _manualOffset = 0d;
            _manualOffsetTarget = 0d;
            _manualOffsetVelocity = 0d;
            _isManualOffsetReturning = false;
        }
    }

    private static string FormatTime(TimeSpan value)
    {
        var totalSeconds = Math.Max(0, (int)Math.Floor(value.TotalSeconds));
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return $"{minutes:00}:{seconds:00}";
    }

    private void EnsureLayoutBuffers(int itemCount)
    {
        if (_lineHeights.Length >= itemCount &&
            _lineCenters.Length >= itemCount &&
            _targetTops.Length >= itemCount &&
            _containers.Length >= itemCount)
            return;

        var capacity = Math.Max(itemCount, Math.Max(_lineHeights.Length, 8) * 2);
        _lineHeights = new double[capacity];
        _lineCenters = new double[capacity];
        _targetTops = new double[capacity];
        _containers = new Control?[capacity];
    }

    internal static double GetViewportBufferMargin(double viewportHeight) =>
        Math.Max(MinViewportBufferDip, viewportHeight * ViewportBufferRatio);

    internal static bool IsInViewportBand(double top, double height, double viewportHeight, double bufferMargin) =>
        top + height >= -bufferMargin && top <= viewportHeight + bufferMargin;

    private bool SyncActiveLine()
    {
        if (_linesSnapshot.Count == 0)
        {
            var changed = _activeLine != null || _activeIndex != -1;
            SetAndRaise(ActiveLineProperty, ref _activeLine, null);
            SetAndRaise(ActiveIndexProperty, ref _activeIndex, -1);
            if (changed || _activeLineControl != null)
                DeactivateLineControl(ref _activeLineControl);
            return changed;
        }

        var position = RenderPosition;
        var resultIndex = 0;
        var left = 0;
        var right = _linesSnapshot.Count - 1;

        if (position < _linesSnapshot[0].Start)
            resultIndex = 0;
        else if (position >= _linesSnapshot[^1].Start)
            resultIndex = _linesSnapshot.Count - 1;
        else
            while (left <= right)
            {
                var mid = left + (right - left) / 2;
                if (_linesSnapshot[mid].Start <= position)
                {
                    resultIndex = mid;
                    left = mid + 1;
                }
                else
                {
                    right = mid - 1;
                }
            }

        var nextActiveLine = _linesSnapshot[resultIndex];
        var changedActiveLine = !ReferenceEquals(_activeLine, nextActiveLine) || _activeIndex != resultIndex;
        SetAndRaise(ActiveLineProperty, ref _activeLine, nextActiveLine);
        SetAndRaise(ActiveIndexProperty, ref _activeIndex, resultIndex);
        if (changedActiveLine || _activeLineControl == null)
            SyncActiveLineControl();
        return changedActiveLine;
    }

    private static LyricLineControl? FindLineControl(Control? container)
    {
        return container as LyricLineControl
            ?? (container as ContentPresenter)?.Child as LyricLineControl;
    }

    internal virtual Control? GetContainerForIndex(int index) => ContainerFromIndex(index);

    private LyricLineControl? ResolveLineControl(int index)
    {
        if (index < 0 || index >= ItemCount)
            return null;

        return FindLineControl(GetContainerForIndex(index));
    }

    private static void DeactivateLineControl(ref LyricLineControl? control)
    {
        if (control == null)
            return;

        control.ActiveLine = null;
        control.Position = TimeSpan.Zero;
        control = null;
    }

    private void SyncActiveLineControl()
    {
        var targetControl = _activeLine != null ? ResolveLineControl(_activeIndex) : null;

        if (_activeLineControl != null && !ReferenceEquals(_activeLineControl, targetControl))
            DeactivateLineControl(ref _activeLineControl);

        if (_activeLine == null || targetControl == null)
        {
            if (_activeLine == null && _activeLineControl != null)
                DeactivateLineControl(ref _activeLineControl);
            return;
        }

        _activeLineControl = targetControl;
        if (!ReferenceEquals(targetControl.ActiveLine, _activeLine))
        {
            targetControl.Position = _renderPosition;
            targetControl.ActiveLine = _activeLine;
        }
        else
        {
            targetControl.Position = _renderPosition;
        }
    }

    private void PushPositionToActiveLineControl(TimeSpan position)
    {
        if (_activeLine == null)
            return;

        var control = _activeLineControl;
        if (control == null || !ReferenceEquals(control.Line, _activeLine))
        {
            SyncActiveLineControl();
            return;
        }

        if (!ReferenceEquals(control.ActiveLine, _activeLine))
        {
            control.Position = position;
            control.ActiveLine = _activeLine;
            return;
        }

        control.Position = position;
    }

    private bool UpdateRenderPositionAndSyncActiveLine(TimeSpan value)
    {
        SetRenderPosition(value);
        var activeLineChanged = SyncActiveLine();
        if (!activeLineChanged)
            PushPositionToActiveLineControl(_renderPosition);
        return activeLineChanged;
    }

    private void RefreshLinesSnapshot()
    {
        _linesSnapshot = Lines switch
        {
            null => [],
            IReadOnlyList<LyricLine> readOnlyList => readOnlyList,
            IList<LyricLine> list => list.AsValueEnumerable().ToList(),
            var enumerable => enumerable.AsValueEnumerable().ToList()
        };
    }

    private bool UpdateSpringState(
        Control container,
        SpringState? existingState,
        double targetTop,
        double targetOpacity,
        double targetScale,
        double lineHeight,
        int index,
        int activeIndex,
        TimeSpan topDelay,
        bool isEntrance,
        bool inTargetBand,
        bool wasHidden,
        double viewportHeight)
    {
        var state = existingState;
        if (state == null)
        {
            state = new SpringState();
            _springStates[container] = state;
        }

        state.LineHeight = lineHeight;
        state.IsInTargetBand = inTargetBand;

        if (_isUserScrolling || !EnableAnimation)
        {
            state.CurrentTop = targetTop;
            state.TargetTop = targetTop;
            state.Velocity = 0d;
            state.CurrentOpacity = targetOpacity;
            state.TargetOpacity = targetOpacity;
            state.CurrentScale = targetScale;
            state.TargetScale = targetScale;
            state.ClearPendingTarget();
            state.IsInitialized = true;
            state.IsActive = false;
            ApplyVisualState(container, state);
            return false;
        }

        if (!state.IsInitialized)
        {
            var entersDirectlyIntoViewport = !isEntrance && wasHidden && !_isManualOffsetReturning &&
                                             targetTop + lineHeight > 0d && targetTop < viewportHeight;

            state.CurrentTop = isEntrance
                ? targetTop + EntranceRiseOffset + Math.Abs(index - activeIndex) * 8d
                : targetTop;
            state.Velocity = 0d;
            state.CurrentOpacity = isEntrance || entersDirectlyIntoViewport ? 0d : targetOpacity;
            state.CurrentScale = isEntrance ? 0.985d : targetScale;
            state.IsInitialized = true;

            if (isEntrance && topDelay > TimeSpan.Zero)
            {
                state.TargetTop = state.CurrentTop;
                state.TargetOpacity = state.CurrentOpacity;
                state.TargetScale = state.CurrentScale;
                state.QueueTarget(targetTop, targetOpacity, targetScale, topDelay.TotalSeconds);
            }
            else
            {
                state.TargetTop = targetTop;
                state.TargetOpacity = targetOpacity;
                state.TargetScale = targetScale;
                state.ClearPendingTarget();
                state.IsActive = isEntrance || entersDirectlyIntoViewport;
            }

            ApplyVisualState(container, state);
            return state.IsActive;
        }

        state.ScheduleTarget(targetTop, targetOpacity, targetScale, topDelay.TotalSeconds);
        return state.IsActive;
    }

    private double CalculateEdgeFadeFactor(double top, double height)
    {
        var fadeLength = Bounds.Height * Math.Clamp(EdgeFadeRatio, 0d, 0.45d);
        if (fadeLength <= 0d)
            return 1d;

        var center = top + height / 2d;
        var topFactor = SmoothStep(Math.Clamp(center / fadeLength, 0d, 1d));
        var bottomFactor = SmoothStep(Math.Clamp((Bounds.Height - center) / fadeLength, 0d, 1d));
        return Math.Min(topFactor, bottomFactor);
    }

    private static double SmoothStep(double value)
    {
        return value * value * (3d - 2d * value);
    }

    private static TimeSpan GetEntranceDelay(int index, int activeIndex)
    {
        var distance = Math.Abs(index - activeIndex);
        return TimeSpan.FromMilliseconds(Math.Min(220, distance * EntranceStepMs));
    }

    internal static TimeSpan GetViewportStaggerDelay(
        int index,
        int activeIndex,
        int previousActiveIndex,
        int firstVisibleIndex,
        int lastVisibleIndex)
    {
        if (previousActiveIndex < 0 || activeIndex == previousActiveIndex)
            return TimeSpan.Zero;

        var activeDelta = activeIndex - previousActiveIndex;
        if (Math.Abs(activeDelta) > MaxStaggerSeekDelta)
            return TimeSpan.Zero;

        if (activeDelta > 0)
        {
            if (index < firstVisibleIndex)
                return TimeSpan.Zero;

            var step = Math.Min(index - firstVisibleIndex, StaggerRange);
            return TimeSpan.FromMilliseconds(step * StaggerStepMs);
        }

        if (index > lastVisibleIndex)
            return TimeSpan.Zero;

        var reverseStep = Math.Min(lastVisibleIndex - index, StaggerRange);
        return TimeSpan.FromMilliseconds(reverseStep * StaggerStepMs);
    }

    private void ApplyLightweightVisualState(Control container, double targetTop, double targetOpacity, bool animate)
    {
        if (container.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            container.RenderTransform = transform;
            container.RenderTransformOrigin = RelativePoint.Center;
        }

        if (animate)
        {
            if (transform.Transitions is { Count: > 0 } transitions &&
                transitions[0] is DoubleTransition transition)
            {
                transition.Duration = ScrollDuration;
            }
            else
            {
                transform.Transitions =
                [
                    new DoubleTransition
                    {
                        Property = TranslateTransform.YProperty,
                        Duration = ScrollDuration,
                        Easing = SmoothScrollEasing
                    }
                ];
            }
        }
        else
        {
            transform.Transitions = null;
        }

        transform.Y = targetTop;
        container.Opacity = targetOpacity;
    }

    private bool RefreshMeasuredHeights()
    {
        var itemCount = ItemCount;
        if (itemCount == 0 || _visibleRangeEnd < _visibleRangeStart)
            return false;

        var start = Math.Clamp(_visibleRangeStart, 0, itemCount - 1);
        var end = Math.Clamp(_visibleRangeEnd, start, itemCount - 1);
        var changed = false;
        for (var i = start; i <= end; i++)
        {
            var container = GetContainerForIndex(i);
            if (container == null)
                continue;

            var height = container.Bounds.Height;
            if (height <= 0d)
                continue;

            if (!_knownHeights.TryGetValue(i, out var knownHeight) || Math.Abs(knownHeight - height) > 0.5d)
            {
                _knownHeights[i] = height;
                changed = true;
            }
        }

        return changed;
    }

    private void EnsurePositionClockRunning()
    {
        if (_positionFrameQueued || !ShouldRunPositionClock())
            return;

        var topLevel = _topLevel;
        if (topLevel == null)
            return;

        _positionFrameQueued = true;
        topLevel.RequestAnimationFrame(OnPositionAnimationFrame);
    }

    private void StopPositionClock(bool syncToPosition)
    {
        _positionFrameQueued = false;
        if (!syncToPosition)
            return;

        SyncPositionAnchor();
        var activeLineChanged = UpdateRenderPositionAndSyncActiveLine(Position);
        if (activeLineChanged && IsActive && IsVisible && !_isUserScrolling)
            QueueLayoutUpdate();
    }

    internal bool ShouldRunPositionClock()
    {
        var topLevel = _topLevel;
        return EvaluatePositionClockActive(
            IsPositionClockRunning,
            IsActive,
            IsVisible,
            IsEffectivelyVisible,
            IsBackgroundSuspended,
            ItemCount,
            Bounds.Size,
            topLevel != null,
            (topLevel as Window)?.WindowState);
    }

    internal static bool EvaluatePositionClockActive(
        bool isPositionClockRunning,
        bool isActive,
        bool isVisible,
        bool isEffectivelyVisible,
        bool isBackgroundSuspended,
        int itemCount,
        Size bounds,
        bool hasTopLevel,
        WindowState? hostWindowState)
    {
        return isPositionClockRunning &&
               isActive &&
               isVisible &&
               isEffectivelyVisible &&
               !isBackgroundSuspended &&
               itemCount > 0 &&
               bounds.Height > 0d &&
               bounds.Width > 0d &&
               hasTopLevel &&
               hostWindowState != WindowState.Minimized;
    }

    private void SyncPositionAnchor()
    {
        _positionAnchor = Position;
        _positionAnchorTimestamp = Stopwatch.GetTimestamp();
    }

    private void SetRenderPosition(TimeSpan value)
    {
        SetAndRaise(RenderPositionProperty, ref _renderPosition, value);
    }

    private void OnPositionAnimationFrame(TimeSpan timestamp)
    {
        _positionFrameQueued = false;
        if (!ShouldRunPositionClock())
        {
            StopPositionClock(syncToPosition: !IsBackgroundSuspended && IsEffectivelyVisible);
            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(_positionAnchorTimestamp);
        var cappedElapsed = elapsed > MaxPositionClockDrift ? MaxPositionClockDrift : elapsed;
        var activeLineChanged = UpdateRenderPositionAndSyncActiveLine(_positionAnchor + cappedElapsed);
        if (activeLineChanged && !_isUserScrolling)
            QueueLayoutUpdate();

        EnsurePositionClockRunning();
    }

    private bool HasAnyActiveSpring()
    {
        foreach (var state in _springStates.Values)
            if (state.IsInitialized && state.IsActive)
                return true;

        return false;
    }

    private void EnsureAnimationFrameRunning()
    {
        if (!EnableAnimation)
            return;

        if (_isUserScrolling || (!_isManualOffsetReturning && !HasAnyActiveSpring()))
            return;

        if (_animationFrameQueued || !ShouldRunAnimationFrames())
            return;

        RequestNextAnimationFrame();
    }

    private void RequestNextAnimationFrame()
    {
        if (_animationFrameQueued)
            return;

        var topLevel = _topLevel;
        if (topLevel == null)
            return;

        _animationFrameQueued = true;
        topLevel.RequestAnimationFrame(OnAnimationFrame);
    }

    private void StopAnimationFrames()
    {
        _animationFrameQueued = false;
        _hasLastFrameTimestamp = false;
    }

    internal virtual bool ShouldRunLayoutPass() =>
        IsActive &&
        IsVisible &&
        IsEffectivelyVisible &&
        !IsBackgroundSuspended &&
        ItemCount > 0 &&
        Bounds.Height > 0d &&
        Bounds.Width > 0d &&
        _topLevel is { } topLevel &&
        topLevel is not Window { WindowState: WindowState.Minimized };

    internal bool ShouldRunAnimationFrames()
    {
        if (!EnableAnimation)
            return false;

        return ShouldRunLayoutPass();
    }

    internal int TrackedSpringCount => _springStates.Count;

    internal int ActiveSpringCount
    {
        get
        {
            var count = 0;
            foreach (var state in _springStates.Values)
                if (state.IsInitialized && state.IsActive)
                    count++;
            return count;
        }
    }

    internal bool StepAnimationFrame(double deltaSeconds)
    {
        if (_springStates.Count == 0 && !_isManualOffsetReturning)
            return false;

        var clampedDelta = Math.Clamp(deltaSeconds, 1d / 240d, 1d / 20d);
        var frameFactor = clampedDelta * 60d;
        var durationFactor = Math.Clamp(BaseScrollDurationMs / Math.Max(120d, ScrollDuration.TotalMilliseconds), 0.55d,
            2.2d);
        var springStiffness = BaseSpringStiffness * durationFactor * durationFactor;
        var springDamping = Math.Pow(BaseSpringDamping, durationFactor);
        var dampingFactor = Math.Pow(springDamping, frameFactor);
        var opacityFactor = 1d - Math.Exp(-OpacityResponse * clampedDelta);
        var viewportHeight = Bounds.Height;
        var cullMargin = GetViewportBufferMargin(viewportHeight);

        var hasActiveMotion = false;
        if (UpdateManualOffset(frameFactor))
        {
            ApplyMeasuredLayout();
            if (_isManualOffsetReturning)
                hasActiveMotion = true;
        }

        _staleStateBuffer.Clear();

        foreach (var (container, state) in _springStates)
        {
            if (!state.IsInitialized || !state.IsActive)
                continue;

            var stepDelta = clampedDelta;
            var stepFrameFactor = frameFactor;
            var stepDampingFactor = dampingFactor;
            var stepOpacityFactor = opacityFactor;

            if (state.HasPendingTarget)
            {
                var remainingDt = state.UpdatePendingTarget(clampedDelta);
                if (state.HasPendingTarget)
                {
                    // Delay still counting down: only continue integrating if there is residual motion.
                    var hasResidualMotion =
                        Math.Abs(state.TargetTop - state.CurrentTop) > SettleTopThreshold ||
                        Math.Abs(state.Velocity) > SettleVelocityThreshold ||
                        Math.Abs(state.TargetOpacity - state.CurrentOpacity) > SettleOpacityThreshold ||
                        Math.Abs(state.TargetScale - state.CurrentScale) > SettleScaleThreshold;
                    if (!hasResidualMotion)
                    {
                        hasActiveMotion = true;
                        continue;
                    }
                }
                else if (remainingDt > 0d && remainingDt < clampedDelta)
                {
                    // Preserve sub-frame stagger phase so lines do not clump onto identical VSync ticks.
                    stepDelta = remainingDt;
                    stepFrameFactor = stepDelta * 60d;
                    stepDampingFactor = Math.Pow(springDamping, stepFrameFactor);
                    stepOpacityFactor = 1d - Math.Exp(-OpacityResponse * stepDelta);
                }
            }

            var topDelta = state.TargetTop - state.CurrentTop;
            var opacityDelta = state.TargetOpacity - state.CurrentOpacity;
            var scaleDelta = state.TargetScale - state.CurrentScale;

            var needsTopStep = Math.Abs(topDelta) > SettleTopThreshold ||
                               Math.Abs(state.Velocity) > SettleVelocityThreshold;
            var needsOpacityStep = Math.Abs(opacityDelta) > SettleOpacityThreshold;
            var needsScaleStep = Math.Abs(scaleDelta) > SettleScaleThreshold;
            var stepped = needsTopStep || needsOpacityStep || needsScaleStep;

            if (needsTopStep)
            {
                state.Velocity += topDelta * springStiffness * stepFrameFactor;
                state.Velocity *= stepDampingFactor;
                state.CurrentTop += state.Velocity * stepFrameFactor;

                if (Math.Abs(state.TargetTop - state.CurrentTop) <= SettleTopThreshold &&
                    Math.Abs(state.Velocity) <= SettleVelocityThreshold)
                {
                    state.CurrentTop = state.TargetTop;
                    state.Velocity = 0d;
                    needsTopStep = false;
                }
            }
            else
            {
                state.CurrentTop = state.TargetTop;
                state.Velocity = 0d;
            }

            if (needsOpacityStep)
            {
                state.CurrentOpacity += opacityDelta * stepOpacityFactor;
                if (Math.Abs(state.TargetOpacity - state.CurrentOpacity) <= SettleOpacityThreshold)
                {
                    state.CurrentOpacity = state.TargetOpacity;
                    needsOpacityStep = false;
                }
            }
            else
            {
                state.CurrentOpacity = state.TargetOpacity;
            }

            if (needsScaleStep)
            {
                state.CurrentScale += scaleDelta * stepOpacityFactor;
                if (Math.Abs(state.TargetScale - state.CurrentScale) <= SettleScaleThreshold)
                {
                    state.CurrentScale = state.TargetScale;
                    needsScaleStep = false;
                }
            }
            else
            {
                state.CurrentScale = state.TargetScale;
            }

            var stillMoving = needsTopStep || needsOpacityStep || needsScaleStep;
            var stillPending = state.HasPendingTarget;

            if (!state.IsInTargetBand && !stillPending &&
                !IsInViewportBand(state.CurrentTop, state.LineHeight, viewportHeight, cullMargin))
            {
                state.CurrentTop = state.TargetTop;
                state.Velocity = 0d;
                state.CurrentOpacity = 0d;
                state.CurrentScale = state.TargetScale;
                state.IsActive = false;
                if (container.Opacity != 0d)
                    container.Opacity = 0d;
                if (container.IsHitTestVisible)
                    container.IsHitTestVisible = false;
                _staleStateBuffer.Add(container);
                continue;
            }

            if (stepped || !state.HasAppliedVisualState)
                ApplyVisualState(container, state);

            if (stillMoving || stillPending)
                hasActiveMotion = true;
            else
                state.IsActive = false;
        }

        if (_staleStateBuffer.Count > 0)
        {
            for (var i = 0; i < _staleStateBuffer.Count; i++)
                _springStates.Remove(_staleStateBuffer[i]);
            _staleStateBuffer.Clear();
        }

        return hasActiveMotion;
    }

    private void OnAnimationFrame(TimeSpan timestamp)
    {
        _animationFrameQueued = false;
        if (!ShouldRunAnimationFrames())
        {
            _hasLastFrameTimestamp = false;
            return;
        }

        double deltaSeconds;
        if (_hasLastFrameTimestamp)
        {
            deltaSeconds = (timestamp - _lastFrameTimestamp).TotalSeconds;
            if (deltaSeconds is >= 1d / 240d and <= 1d / 24d)
                _smoothedFrameSeconds = _smoothedFrameSeconds * 0.75d + deltaSeconds * 0.25d;
        }
        else
        {
            deltaSeconds = _smoothedFrameSeconds;
        }

        _hasLastFrameTimestamp = true;
        _lastFrameTimestamp = timestamp;

        if (!StepAnimationFrame(deltaSeconds))
        {
            _hasLastFrameTimestamp = false;
            return;
        }

        RequestNextAnimationFrame();
    }

    private bool UpdateManualOffset(double frameFactor)
    {
        if (!_isManualOffsetReturning)
            return false;

        var displacement = _manualOffsetTarget - _manualOffset;
        _manualOffsetVelocity += displacement * ManualOffsetReturnStiffness * frameFactor;
        _manualOffsetVelocity *= Math.Pow(ManualOffsetReturnDamping, frameFactor);
        _manualOffset += _manualOffsetVelocity * frameFactor;

        if (Math.Abs(_manualOffsetTarget - _manualOffset) <= SettleManualOffsetThreshold &&
            Math.Abs(_manualOffsetVelocity) <= SettleManualVelocityThreshold)
        {
            _manualOffset = _manualOffsetTarget;
            _manualOffsetVelocity = 0d;
            _isManualOffsetReturning = false;
            return true;
        }

        return true;
    }

    private static void ApplyVisualState(Control container, SpringState state)
    {
        state.EnsureTransform(container);

        var topChanged = !state.HasAppliedVisualState ||
                         Math.Abs(state.LastAppliedTop - state.CurrentTop) > VisualTopUpdateThreshold;
        var scaleChanged = !state.HasAppliedVisualState ||
                           Math.Abs(state.LastAppliedScale - state.CurrentScale) > VisualScaleUpdateThreshold;
        var opacityChanged = !state.HasAppliedVisualState ||
                             Math.Abs(state.LastAppliedOpacity - state.CurrentOpacity) > VisualOpacityUpdateThreshold;

        if (topChanged)
        {
            state.TranslateTransform!.Y = state.CurrentTop;
            state.LastAppliedTop = state.CurrentTop;
        }

        if (scaleChanged)
        {
            state.ScaleTransform!.ScaleX = state.CurrentScale;
            state.ScaleTransform.ScaleY = state.CurrentScale;
            state.LastAppliedScale = state.CurrentScale;
        }

        if (opacityChanged)
        {
            container.Opacity = state.CurrentOpacity;
            state.LastAppliedOpacity = state.CurrentOpacity;
        }

        state.HasAppliedVisualState = true;
    }

    private void TrimStaleStates(HashSet<Control> activeContainers)
    {
        if (_springStates.Count == 0)
            return;

        _staleStateBuffer.Clear();
        foreach (var container in _springStates.Keys)
            if (!activeContainers.Contains(container))
                _staleStateBuffer.Add(container);

        for (var i = 0; i < _staleStateBuffer.Count; i++)
            _springStates.Remove(_staleStateBuffer[i]);
        _staleStateBuffer.Clear();
    }

    private void ResetFirstLayoutState()
    {
        _isFirstLayoutPass = true;
        _lastLayoutActiveIndex = -1;
        _visibleRangeStart = 0;
        _visibleRangeEnd = -1;
        _knownHeights.Clear();
        _springStates.Clear();
        Array.Clear(_containers);
        EndUserScroll(resetManualOffset: true);
    }

    public void ForceSecondPassLayout()
    {
        if (!IsActive)
            return;

        InvalidateMeasure();
        InvalidateArrange();
        QueueLayoutUpdate();
        Dispatcher.Post(() =>
        {
            InvalidateMeasure();
            InvalidateArrange();
            QueueLayoutUpdate();
        }, DispatcherPriority.Render);
    }

    private sealed class SpringState
    {
        public bool IsInitialized { get; set; }

        public bool IsActive { get; set; }

        public bool IsInTargetBand { get; set; }

        public double LineHeight { get; set; }

        public double CurrentTop { get; set; }

        public double TargetTop { get; set; }

        public double Velocity { get; set; }

        public double CurrentOpacity { get; set; } = 1d;

        public double TargetOpacity { get; set; } = 1d;

        public double CurrentScale { get; set; } = 1d;

        public double TargetScale { get; set; } = 1d;

        public double DelayRemainingSeconds { get; set; }

        public bool HasPendingTarget { get; set; }

        public double PendingTargetTop { get; set; }

        public double PendingTargetOpacity { get; set; }

        public double PendingTargetScale { get; set; } = 1d;

        public bool HasAppliedVisualState { get; set; }

        public double LastAppliedTop { get; set; }

        public double LastAppliedOpacity { get; set; }

        public double LastAppliedScale { get; set; } = 1d;

        public TranslateTransform? TranslateTransform { get; set; }

        public ScaleTransform? ScaleTransform { get; set; }

        public void EnsureTransform(Control container)
        {
            if (TranslateTransform != null && ScaleTransform != null)
                return;

            ScaleTransform = new ScaleTransform(CurrentScale, CurrentScale);
            TranslateTransform = new TranslateTransform(0d, CurrentTop);
            container.RenderTransform = new TransformGroup
            {
                Children =
                {
                    ScaleTransform,
                    TranslateTransform
                }
            };
            container.RenderTransformOrigin = RelativePoint.Center;
        }

        public void ScheduleTarget(double targetTop, double targetOpacity, double targetScale, double delaySeconds)
        {
            var currentRequestedTop = HasPendingTarget ? PendingTargetTop : TargetTop;
            var currentRequestedOpacity = HasPendingTarget ? PendingTargetOpacity : TargetOpacity;
            var currentRequestedScale = HasPendingTarget ? PendingTargetScale : TargetScale;

            if (Math.Abs(currentRequestedTop - targetTop) <= 0.5d &&
                Math.Abs(currentRequestedOpacity - targetOpacity) <= 0.01d &&
                Math.Abs(currentRequestedScale - targetScale) <= 0.001d)
                return;

            IsActive = true;
            if (delaySeconds <= 0d)
            {
                TargetTop = targetTop;
                TargetOpacity = targetOpacity;
                TargetScale = targetScale;
                ClearPendingTarget();
                return;
            }

            QueueTarget(targetTop, targetOpacity, targetScale, delaySeconds);
        }

        public void QueueTarget(double targetTop, double targetOpacity, double targetScale, double delaySeconds)
        {
            PendingTargetTop = targetTop;
            PendingTargetOpacity = targetOpacity;
            PendingTargetScale = targetScale;
            DelayRemainingSeconds = Math.Max(0d, delaySeconds);
            HasPendingTarget = true;
            IsActive = true;
        }

        public double UpdatePendingTarget(double dt)
        {
            if (!HasPendingTarget)
                return dt;

            DelayRemainingSeconds -= dt;
            if (DelayRemainingSeconds > 0d)
                return 0d;

            var leftover = -DelayRemainingSeconds;
            TargetTop = PendingTargetTop;
            TargetOpacity = PendingTargetOpacity;
            TargetScale = PendingTargetScale;
            ClearPendingTarget();
            return leftover;
        }

        public void ClearPendingTarget()
        {
            HasPendingTarget = false;
            DelayRemainingSeconds = 0d;
        }
    }
}
