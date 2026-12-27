using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AvaloniaLyrics;

public class LyricLineControl : UserControl
{
    private static readonly TimeSpan MaxPositionClockDrift = TimeSpan.FromMilliseconds(240);

    public static readonly StyledProperty<LyricViewPreset> PresetProperty =
        AvaloniaProperty.Register<LyricLineControl, LyricViewPreset>(nameof(Preset), LyricViewPreset.Default);

    public static readonly StyledProperty<LyricLine?> LineProperty =
        AvaloniaProperty.Register<LyricLineControl, LyricLine?>(nameof(Line));

    public static readonly StyledProperty<LyricLine?> ActiveLineProperty =
        AvaloniaProperty.Register<LyricLineControl, LyricLine?>(nameof(ActiveLine));

    public static readonly StyledProperty<TimeSpan> PositionProperty =
        AvaloniaProperty.Register<LyricLineControl, TimeSpan>(nameof(Position));

    public static readonly StyledProperty<bool> IsPositionClockRunningProperty =
        AvaloniaProperty.Register<LyricLineControl, bool>(nameof(IsPositionClockRunning));

    public static readonly StyledProperty<bool> ShowPrimaryTextProperty =
        AvaloniaProperty.Register<LyricLineControl, bool>(nameof(ShowPrimaryText), true);

    public static readonly StyledProperty<bool> ShowTranslationProperty =
        AvaloniaProperty.Register<LyricLineControl, bool>(nameof(ShowTranslation), true);

    public static readonly StyledProperty<bool> ShowRomanizationProperty =
        AvaloniaProperty.Register<LyricLineControl, bool>(nameof(ShowRomanization), true);

    public static readonly StyledProperty<LyricWordRenderMode> WordRenderModeProperty =
        AvaloniaProperty.Register<LyricLineControl, LyricWordRenderMode>(nameof(WordRenderMode), LyricWordRenderMode.Clip);

    public static readonly StyledProperty<KaraokeClipMode> ClipModeProperty =
        AvaloniaProperty.Register<LyricLineControl, KaraokeClipMode>(nameof(ClipMode), KaraokeClipMode.ByTextWidth);

    public static readonly StyledProperty<LyricLineOverflowMode> OverflowModeProperty =
        AvaloniaProperty.Register<LyricLineControl, LyricLineOverflowMode>(nameof(OverflowMode), LyricLineOverflowMode.Wrap);

    public new static readonly StyledProperty<FontFamily> FontFamilyProperty =
        TextBlock.FontFamilyProperty.AddOwner<LyricLineControl>();

    public static readonly StyledProperty<double> PrimaryFontSizeProperty =
        AvaloniaProperty.Register<LyricLineControl, double>(nameof(PrimaryFontSize), 26d);

    public static readonly StyledProperty<double> TranslationFontSizeProperty =
        AvaloniaProperty.Register<LyricLineControl, double>(nameof(TranslationFontSize), 16d);

    public static readonly StyledProperty<double> RomanizationFontSizeProperty =
        AvaloniaProperty.Register<LyricLineControl, double>(nameof(RomanizationFontSize), 16d);

    public static readonly StyledProperty<IBrush> PrimaryForegroundProperty =
        AvaloniaProperty.Register<LyricLineControl, IBrush>(nameof(PrimaryForeground), Brushes.White);

    public static readonly StyledProperty<IBrush> PrimaryPlayedForegroundProperty =
        AvaloniaProperty.Register<LyricLineControl, IBrush>(nameof(PrimaryPlayedForeground), Brushes.White);

    public static readonly StyledProperty<IBrush> TranslationForegroundProperty =
        AvaloniaProperty.Register<LyricLineControl, IBrush>(nameof(TranslationForeground), new SolidColorBrush(Color.Parse("#CCFFFFFF")));

    public static readonly StyledProperty<IBrush> TranslationPlayedForegroundProperty =
        AvaloniaProperty.Register<LyricLineControl, IBrush>(nameof(TranslationPlayedForeground), Brushes.White);

    public static readonly StyledProperty<IBrush> RomanizationForegroundProperty =
        AvaloniaProperty.Register<LyricLineControl, IBrush>(nameof(RomanizationForeground), new SolidColorBrush(Color.Parse("#CCFFFFFF")));

    public static readonly StyledProperty<TextAlignment> TextAlignmentProperty =
        TextBlock.TextAlignmentProperty.AddOwner<LyricLineControl>();

    public static readonly StyledProperty<double> SectionSpacingProperty =
        AvaloniaProperty.Register<LyricLineControl, double>(nameof(SectionSpacing), 0d);

    public static readonly StyledProperty<double> SecondaryTopSpacingProperty =
        AvaloniaProperty.Register<LyricLineControl, double>(nameof(SecondaryTopSpacing), 0d);

    public static readonly StyledProperty<double> InactivePrimaryOpacityProperty =
        AvaloniaProperty.Register<LyricLineControl, double>(nameof(InactivePrimaryOpacity), 0.48d);

    public static readonly StyledProperty<double> InactiveSecondaryOpacityProperty =
        AvaloniaProperty.Register<LyricLineControl, double>(nameof(InactiveSecondaryOpacity), 0.6d);

    private readonly StackPanel _rootPanel;
    private readonly TextBlock _primaryTextBlock;
    private readonly SingleLineScrollViewport _primaryTextViewport;
    private readonly AlignedWrapPanel _primaryWordPanel;
    private readonly SingleLineScrollViewport _primaryWordViewport;
    private readonly TextBlock _translationTextBlock;
    private readonly SingleLineScrollViewport _translationViewport;
    private readonly AlignedWrapPanel _translationWordPanel;
    private readonly TextBlock _romanizationTextBlock;
    private readonly SingleLineScrollViewport _romanizationViewport;
    private readonly List<WordVisual> _primaryWordVisuals = [];
    private readonly List<WordVisual> _translationWordVisuals = [];
    private bool _wordsMaterialized;
    private TopLevel? _topLevel;
    private TimeSpan _positionAnchor;
    private long _positionAnchorTimestamp;
    private bool _positionFrameQueued;
    private TimeSpan _renderPosition;
    private bool _isApplyingPreset;
    private IActivatableLifetime? _activatableLifetime;
    private bool _isLifetimeBackgrounded;
    private bool _isHostWindowMinimized;
    private readonly List<Visual> _visibilityAncestors = [];

    private bool IsBackgroundSuspended =>
        _isLifetimeBackgrounded || LyricRenderingState.IsBackgroundSuspended || _isHostWindowMinimized;

    private bool IsActiveLine => Line is { } line && ReferenceEquals(line, ActiveLine);

    internal int MaterializedWordVisualCount => _primaryWordVisuals.Count;

    internal bool IsPrimaryWordPanelVisible => _primaryWordPanel.IsVisible;

    internal bool IsPrimaryTextBlockVisible => _primaryTextBlock.IsVisible;

    internal TextWrapping PrimaryTextWrapping => _primaryTextBlock.TextWrapping;

    internal bool PrimaryWordAllowWrapping => _primaryWordPanel.AllowWrapping;

    internal double PrimaryTextScrollOffset => _primaryTextViewport.ScrollOffset;

    internal double PrimaryWordScrollOffset => _primaryWordViewport.ScrollOffset;

    internal double TranslationScrollOffset => _translationViewport.ScrollOffset;

    internal TopLevel? CachedTopLevel => _topLevel;

    internal Control? GetWordVisualControl(int index) =>
        index >= 0 && index < _primaryWordVisuals.Count ? _primaryWordVisuals[index].Control : null;

    private const FontWeight DefaultFontWeight = FontWeight.Bold;
    private const double TranslationStaticOpacity = 0.82d;

    public LyricLineControl()
    {
        _primaryTextBlock = CreateTextBlock();
        _translationTextBlock = CreateTextBlock();
        _romanizationTextBlock = CreateTextBlock();
        _primaryWordPanel = CreateWordPanel();
        _translationWordPanel = CreateWordPanel();

        _primaryTextViewport = CreateScrollViewport(_primaryTextBlock);
        _primaryWordViewport = CreateScrollViewport(_primaryWordPanel);
        _translationViewport = CreateScrollViewport(_translationTextBlock);
        _romanizationViewport = CreateScrollViewport(_romanizationTextBlock);

        _rootPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = SectionSpacing,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _rootPanel.Children.Add(_primaryTextViewport);
        _rootPanel.Children.Add(_primaryWordViewport);
        _rootPanel.Children.Add(_translationViewport);
        _rootPanel.Children.Add(_translationWordPanel);
        _rootPanel.Children.Add(_romanizationViewport);
        Content = _rootPanel;

        _positionAnchor = Position;
        _positionAnchorTimestamp = Stopwatch.GetTimestamp();
        _renderPosition = Position;
        UpdateLayoutState(rebuildWords: true);
    }

    public LyricViewPreset Preset
    {
        get => GetValue(PresetProperty);
        set => SetValue(PresetProperty, value);
    }

    public LyricLine? Line
    {
        get => GetValue(LineProperty);
        set => SetValue(LineProperty, value);
    }

    public LyricLine? ActiveLine
    {
        get => GetValue(ActiveLineProperty);
        set => SetValue(ActiveLineProperty, value);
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

    public bool ShowPrimaryText
    {
        get => GetValue(ShowPrimaryTextProperty);
        set => SetValue(ShowPrimaryTextProperty, value);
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

    public LyricLineOverflowMode OverflowMode
    {
        get => GetValue(OverflowModeProperty);
        set => SetValue(OverflowModeProperty, value);
    }

    public new FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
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

    public TextAlignment TextAlignment
    {
        get => GetValue(TextAlignmentProperty);
        set => SetValue(TextAlignmentProperty, value);
    }

    public double SectionSpacing
    {
        get => GetValue(SectionSpacingProperty);
        set => SetValue(SectionSpacingProperty, value);
    }

    public double SecondaryTopSpacing
    {
        get => GetValue(SecondaryTopSpacingProperty);
        set => SetValue(SecondaryTopSpacingProperty, value);
    }

    public double InactivePrimaryOpacity
    {
        get => GetValue(InactivePrimaryOpacityProperty);
        set => SetValue(InactivePrimaryOpacityProperty, value);
    }

    public double InactiveSecondaryOpacity
    {
        get => GetValue(InactiveSecondaryOpacityProperty);
        set => SetValue(InactiveSecondaryOpacityProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == PresetProperty)
        {
            ApplyPreset((LyricViewPreset)change.NewValue!);
            UpdateLayoutState(rebuildWords: true);
            return;
        }

        if (change.Property == LineProperty || change.Property == WordRenderModeProperty)
        {
            if (IsActiveLine)
            {
                SyncPositionAnchor();
                UpdateLayoutState(rebuildWords: true);
                EnsurePositionClockRunning();
            }
            else
            {
                StopPositionClock(syncToPosition: false);
                UpdateLayoutState(rebuildWords: true);
            }

            return;
        }

        if (change.Property == PositionProperty)
        {
            if (!IsActiveLine)
                return;

            SyncPositionAnchor();
            if (!ShouldRunPositionClock())
                SetRenderPosition(Position);

            RefreshWordProgress();
            RefreshHorizontalScroll();
            EnsurePositionClockRunning();
            return;
        }

        if (change.Property == ActiveLineProperty)
        {
            var line = Line;
            var wasActive = line != null && ReferenceEquals(line, change.OldValue as LyricLine);
            var isActive = line != null && ReferenceEquals(line, change.NewValue as LyricLine);
            if (!wasActive && !isActive)
                return;

            if (isActive)
                SyncPositionAnchor();
            else
                StopPositionClock(syncToPosition: false);

            UpdateLayoutState(rebuildWords: false);
            if (isActive)
                EnsurePositionClockRunning();
            return;
        }

        if (change.Property == IsPositionClockRunningProperty)
        {
            if (this.IsAttachedToVisualTree())
            {
                if (IsPositionClockRunning)
                    AttachVisibilityMonitoring();
                else
                    DetachVisibilityMonitoring();
            }

            if (!ShouldRunPositionClock())
                StopPositionClock(syncToPosition: !IsBackgroundSuspended && IsEffectivelyVisible);
            else
                EnsurePositionClockRunning();

            return;
        }

        if (change.Property == IsVisibleProperty)
        {
            if (!IsPositionClockRunning)
                return;

            if (!ShouldRunPositionClock())
                StopPositionClock(syncToPosition: !IsBackgroundSuspended && IsEffectivelyVisible);
            else
                EnsurePositionClockRunning();

            return;
        }

        if (change.Property == ShowPrimaryTextProperty ||
            change.Property == ShowTranslationProperty ||
            change.Property == ShowRomanizationProperty ||
            change.Property == PrimaryFontSizeProperty ||
            change.Property == TranslationFontSizeProperty ||
            change.Property == RomanizationFontSizeProperty ||
            change.Property == PrimaryForegroundProperty ||
            change.Property == PrimaryPlayedForegroundProperty ||
            change.Property == TranslationForegroundProperty ||
            change.Property == TranslationPlayedForegroundProperty ||
            change.Property == RomanizationForegroundProperty ||
            change.Property == FontFamilyProperty ||
            change.Property == TextAlignmentProperty ||
            change.Property == SectionSpacingProperty ||
            change.Property == SecondaryTopSpacingProperty ||
            change.Property == InactivePrimaryOpacityProperty ||
            change.Property == InactiveSecondaryOpacityProperty ||
            change.Property == ClipModeProperty ||
            change.Property == OverflowModeProperty)
        {
            UpdateLayoutState(rebuildWords: false);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        AttachBackgroundMonitoring();
        SyncPositionAnchor();
        EnsurePositionClockRunning();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _topLevel = null;
        DetachBackgroundMonitoring();
        StopPositionClock(syncToPosition: false);
        base.OnDetachedFromVisualTree(e);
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
        if (IsPositionClockRunning)
            AttachVisibilityMonitoring();
    }

    private void DetachBackgroundMonitoring()
    {
        DetachVisibilityMonitoring();
        LyricRenderingState.BackgroundSuspendedChanged -= OnBackgroundSuspendedChanged;
        if (_activatableLifetime is not null)
        {
            _activatableLifetime.Activated -= OnLifetimeActivated;
            _activatableLifetime.Deactivated -= OnLifetimeDeactivated;
            _activatableLifetime = null;
        }
        _isLifetimeBackgrounded = false;
    }

    private void AttachVisibilityMonitoring()
    {
        DetachVisibilityMonitoring();
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _visibilityAncestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
            if (ancestor is Window window && window.WindowState == WindowState.Minimized)
                _isHostWindowMinimized = true;
        }
    }

    private void DetachVisibilityMonitoring()
    {
        foreach (var ancestor in _visibilityAncestors)
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _visibilityAncestors.Clear();
        _isHostWindowMinimized = false;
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
        if (ShouldRunPositionClock())
        {
            SyncPositionAnchor();
            RefreshWordProgress();
            RefreshHorizontalScroll();
            EnsurePositionClockRunning();
        }
        else
        {
            StopPositionClock(syncToPosition: !IsBackgroundSuspended && IsEffectivelyVisible);
        }
    }

    private void ApplyPreset(LyricViewPreset preset)
    {
        if (_isApplyingPreset)
            return;

        _isApplyingPreset = true;
        try
        {
            ClipMode = KaraokeClipMode.ByTextWidth;
            switch (preset)
            {
                case LyricViewPreset.AppleMusicClassic:
                    TextAlignment = TextAlignment.Center;
                    SecondaryTopSpacing = 5d;
                    break;

                case LyricViewPreset.DesktopClassic:
                    TextAlignment = TextAlignment.Center;
                    SecondaryTopSpacing = 0d;
                    break;

                default:
                    TextAlignment = TextAlignment.Left;
                    SecondaryTopSpacing = 0d;
                    break;
            }

            SectionSpacing = 0d;
            InactivePrimaryOpacity = 0.48d;
            InactiveSecondaryOpacity = 0.6d;
        }
        finally
        {
            _isApplyingPreset = false;
        }
    }

    private void UpdateLayoutState(bool rebuildWords)
    {
        var line = Line;
        var isActive = line != null && ReferenceEquals(line, ActiveLine);
        _rootPanel.Spacing = SectionSpacing;

        var isScrollSingleLine = OverflowMode == LyricLineOverflowMode.ScrollSingleLine;
        var horizontalAlignment = ToHorizontalAlignment(TextAlignment);
        _primaryWordPanel.HorizontalContentAlignment = horizontalAlignment;
        _primaryWordPanel.AllowWrapping = !isScrollSingleLine;
        _translationWordPanel.HorizontalContentAlignment = horizontalAlignment;
        _primaryTextViewport.IsScrollEnabled = isScrollSingleLine;
        _primaryWordViewport.IsScrollEnabled = isScrollSingleLine;
        _translationViewport.IsScrollEnabled = isScrollSingleLine;
        _romanizationViewport.IsScrollEnabled = isScrollSingleLine;
        if (isScrollSingleLine)
        {
            _primaryTextViewport.MarkMetricsDirty();
            _primaryWordViewport.MarkMetricsDirty();
            _translationViewport.MarkMetricsDirty();
            _romanizationViewport.MarkMetricsDirty();
        }

        ApplyTextBlockStyle(_primaryTextBlock, PrimaryFontSize, PrimaryForeground, isActive, InactivePrimaryOpacity, DefaultFontWeight, DefaultFontWeight);
        ApplyTextBlockStyle(_translationTextBlock, TranslationFontSize, TranslationForeground, false, TranslationStaticOpacity, FontWeight.Medium, FontWeight.Medium);
        ApplyTextBlockStyle(_romanizationTextBlock, RomanizationFontSize, RomanizationForeground, isActive, InactiveSecondaryOpacity, FontWeight.Medium, FontWeight.Medium);

        _primaryTextBlock.Text = line?.Text ?? string.Empty;
        _translationTextBlock.Text = line?.Translation ?? string.Empty;
        _romanizationTextBlock.Text = line?.Romanization ?? string.Empty;
        _translationViewport.Margin = new Thickness(0, SecondaryTopSpacing, 0, 0);
        _translationWordPanel.Margin = new Thickness(0, SecondaryTopSpacing, 0, 0);
        _romanizationViewport.Margin = new Thickness(0, SecondaryTopSpacing, 0, 0);

        // Defer KaraokeTextBlock materialization until this line is actually active so
        // offscreen/inactive lines render via the lightweight TextBlock without allocating
        // hundreds of per-word controls on song load.
        var showPrimaryWords = isActive && ShowPrimaryText && line is { Words.Count: > 0 } && WordRenderMode != LyricWordRenderMode.Plain;
        if (showPrimaryWords)
        {
            if (rebuildWords || !_wordsMaterialized)
            {
                RebuildWordVisuals(_primaryWordPanel, _primaryWordVisuals, line!.Words, PrimaryFontSize, PrimaryForeground, PrimaryPlayedForeground);
                _wordsMaterialized = true;
            }
        }
        else if (_wordsMaterialized || _primaryWordVisuals.Count > 0)
        {
            _primaryWordPanel.Children.Clear();
            _primaryWordVisuals.Clear();
            _wordsMaterialized = false;
        }

        if (_translationWordVisuals.Count > 0 || _translationWordPanel.Children.Count > 0)
        {
            _translationWordPanel.Children.Clear();
            _translationWordVisuals.Clear();
        }

        var showPrimaryTextBlock = ShowPrimaryText && !showPrimaryWords && !string.IsNullOrWhiteSpace(line?.Text);
        var showTranslation = ShowTranslation && !string.IsNullOrWhiteSpace(line?.Translation);
        var showRomanization = ShowRomanization && !string.IsNullOrWhiteSpace(line?.Romanization);

        _primaryWordPanel.IsVisible = showPrimaryWords;
        _primaryWordViewport.IsVisible = showPrimaryWords;
        _primaryTextBlock.IsVisible = showPrimaryTextBlock;
        _primaryTextViewport.IsVisible = showPrimaryTextBlock;

        _translationWordPanel.IsVisible = false;
        _translationTextBlock.IsVisible = showTranslation;
        _translationViewport.IsVisible = showTranslation;
        _romanizationTextBlock.IsVisible = showRomanization;
        _romanizationViewport.IsVisible = showRomanization;

        if (showPrimaryWords)
            RefreshWordProgress();

        RefreshHorizontalScroll();
        if (ShouldRunPositionClock())
            EnsurePositionClockRunning();
    }

    private void RefreshWordProgress()
    {
        if (_primaryWordVisuals.Count == 0)
            return;

        var isActive = IsActiveLine;
        RefreshWordVisuals(_primaryWordVisuals, _renderPosition, isActive, PrimaryForeground, PrimaryPlayedForeground, 0.34d, WordRenderMode == LyricWordRenderMode.LegacyLift);
    }

    private void SyncPositionAnchor()
    {
        _positionAnchor = Position;
        _positionAnchorTimestamp = Stopwatch.GetTimestamp();
        _renderPosition = Position;
    }

    private void SetRenderPosition(TimeSpan value)
    {
        if (_renderPosition == value)
            return;

        _renderPosition = value;
    }

    internal bool ShouldRunPositionClock()
    {
        if (!IsPositionClockRunning || !IsActiveLine)
            return false;

        var topLevel = _topLevel;
        return EvaluatePositionClockActive(
            true,
            IsVisible,
            IsEffectivelyVisible,
            IsBackgroundSuspended,
            true,
            _primaryWordVisuals.Count,
            topLevel != null,
            (topLevel as Window)?.WindowState,
            HasScrollableOverflow());
    }

    internal static bool EvaluatePositionClockActive(
        bool isPositionClockRunning,
        bool isVisible,
        bool isEffectivelyVisible,
        bool isBackgroundSuspended,
        bool isActiveLine,
        int wordVisualCount,
        bool hasTopLevel,
        WindowState? hostWindowState,
        bool hasScrollableOverflow = false)
    {
        return isPositionClockRunning &&
               isVisible &&
               isEffectivelyVisible &&
               !isBackgroundSuspended &&
               isActiveLine &&
               (wordVisualCount > 0 || hasScrollableOverflow) &&
               hasTopLevel &&
               hostWindowState != WindowState.Minimized;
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

        SetRenderPosition(Position);
        RefreshWordProgress();
        RefreshHorizontalScroll();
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
        SetRenderPosition(_positionAnchor + cappedElapsed);
        RefreshWordProgress();
        RefreshHorizontalScroll();
        EnsurePositionClockRunning();
    }

    internal bool HasScrollableOverflow()
    {
        if (OverflowMode != LyricLineOverflowMode.ScrollSingleLine)
            return false;

        return (_primaryWordViewport.IsVisible && _primaryWordViewport.OverflowWidth > 0d) ||
               (_primaryTextViewport.IsVisible && _primaryTextViewport.OverflowWidth > 0d) ||
               (_translationViewport.IsVisible && _translationViewport.OverflowWidth > 0d) ||
               (_romanizationViewport.IsVisible && _romanizationViewport.OverflowWidth > 0d);
    }

    private void RefreshHorizontalScroll()
    {
        if (OverflowMode != LyricLineOverflowMode.ScrollSingleLine)
            return;

        var line = Line;
        var isActive = IsActiveLine && line != null;
        if (!isActive)
        {
            _primaryWordViewport.ApplyScroll(0d);
            _primaryTextViewport.ApplyScroll(0d);
            _translationViewport.ApplyScroll(0d);
            _romanizationViewport.ApplyScroll(0d);
            return;
        }

        if (_primaryWordViewport.IsVisible)
        {
            var offset = _primaryWordViewport.OverflowWidth > 0d
                ? LyricHorizontalScrollCalculator.CalculateWordFollowOffset(
                    ComputePrimaryWordCursorX(),
                    _primaryWordViewport.ContentWidth,
                    _primaryWordViewport.ViewportWidth)
                : 0d;
            _primaryWordViewport.ApplyScroll(offset);
        }
        else
        {
            _primaryWordViewport.ApplyScroll(0d);
        }

        ApplyTimedViewportScroll(_primaryTextViewport, line!);
        ApplyTimedViewportScroll(_translationViewport, line!);
        ApplyTimedViewportScroll(_romanizationViewport, line!);
    }

    private void ApplyTimedViewportScroll(SingleLineScrollViewport viewport, LyricLine line)
    {
        if (!viewport.IsVisible || viewport.OverflowWidth <= 0d)
        {
            viewport.ApplyScroll(0d);
            return;
        }

        var offset = LyricHorizontalScrollCalculator.CalculateTimedLineOffset(
            _renderPosition,
            line.Start,
            line.Duration,
            viewport.ContentWidth,
            viewport.ViewportWidth);
        viewport.ApplyScroll(offset);
    }

    private double ComputePrimaryWordCursorX()
    {
        var cursorX = 0d;
        var fallbackLeft = 0d;
        foreach (var visual in _primaryWordVisuals)
        {
            var bounds = visual.Control.Bounds;
            var width = bounds.Width > 0d ? bounds.Width : visual.Control.DesiredSize.Width;
            var left = bounds.Width > 0d ? bounds.X : fallbackLeft;
            fallbackLeft = left + width;

            var progress = LyricProgressCalculator.GetProgress(_renderPosition, visual.Word.Start, visual.Word.Duration);
            if (progress >= 1d)
                cursorX = Math.Max(cursorX, left + width);
            else if (progress > 0d)
                cursorX = Math.Max(cursorX, left + width * progress);
        }

        return cursorX;
    }

    private void OnScrollViewportMetricsChanged()
    {
        if (OverflowMode != LyricLineOverflowMode.ScrollSingleLine)
            return;

        RefreshHorizontalScroll();
        if (ShouldRunPositionClock())
            EnsurePositionClockRunning();
    }

    private SingleLineScrollViewport CreateScrollViewport(Control child)
    {
        var viewport = new SingleLineScrollViewport
        {
            Child = child,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        viewport.MetricsChanged += OnScrollViewportMetricsChanged;
        return viewport;
    }

    private void RebuildWordVisuals(
        Panel panel,
        List<WordVisual> visuals,
        IReadOnlyList<LyricWord>? words,
        double fontSize,
        IBrush foreground,
        IBrush playedForeground)
    {
        panel.Children.Clear();
        visuals.Clear();

        if (words == null || words.Count == 0)
            return;

        foreach (var word in words)
        {
            WordVisual visual = WordRenderMode switch
            {
                LyricWordRenderMode.Clip => CreateClipWordVisual(word, fontSize, foreground, playedForeground),
                _ => CreatePlainWordVisual(word, fontSize, foreground)
            };

            visuals.Add(visual);
            panel.Children.Add(visual.Control);
        }
    }

    private WordVisual CreateClipWordVisual(LyricWord word, double fontSize, IBrush foreground, IBrush playedForeground)
    {
        var control = new KaraokeTextBlock
        {
            Text = word.Text,
            FontFamily = FontFamily,
            FontSize = fontSize,
            FontWeight = DefaultFontWeight,
            Foreground = foreground,
            PlayedForeground = playedForeground,
            ClipMode = ClipMode,
            UsePlayedGradient = true
        };

        return new WordVisual(word, control);
    }

    private WordVisual CreatePlainWordVisual(LyricWord word, double fontSize, IBrush foreground)
    {
        var transform = new TranslateTransform();
        var control = new TextBlock
        {
            Text = word.Text,
            FontFamily = FontFamily,
            FontSize = fontSize,
            FontWeight = DefaultFontWeight,
            Foreground = foreground,
            RenderTransform = transform
        };

        return new WordVisual(word, control, transform);
    }

    private void RefreshWordVisuals(
        IReadOnlyList<WordVisual> visuals,
        TimeSpan position,
        bool isActive,
        IBrush foreground,
        IBrush playedForeground,
        double unplayedOpacity,
        bool enableLift)
    {
        foreach (var visual in visuals)
        {
            var progress = LyricProgressCalculator.GetProgress(position, visual.Word.Start, visual.Word.Duration);
            var isCurrent = LyricProgressCalculator.IsCurrent(progress);
            var isPlayed = LyricProgressCalculator.IsPlayed(progress);

            switch (visual.Control)
            {
                case KaraokeTextBlock karaoke:
                    karaoke.FontFamily = FontFamily;
                    karaoke.FontSize = PrimaryFontSize;
                    karaoke.Progress = progress;
                    karaoke.Foreground = foreground;
                    karaoke.PlayedForeground = playedForeground;
                    karaoke.ClipMode = ClipMode;
                    karaoke.UnplayedOpacity = isActive ? unplayedOpacity : Math.Min(0.78d, unplayedOpacity + 0.18d);
                    karaoke.Opacity = isActive ? 1d : 0.92d;
                    break;

                case TextBlock textBlock:
                    textBlock.FontFamily = FontFamily;
                    textBlock.FontSize = PrimaryFontSize;
                    textBlock.Foreground = foreground;
                    textBlock.Opacity = !isActive
                        ? Math.Min(0.84d, unplayedOpacity + 0.18d)
                        : isCurrent
                            ? 1d
                            : isPlayed
                                ? 0.96d
                                : unplayedOpacity;
                    textBlock.FontWeight = DefaultFontWeight;
                    visual.Transform?.Y = enableLift ? LyricProgressCalculator.GetLiftOffset(progress) : 0d;
                    break;
            }
        }
    }

    private void ApplyTextBlockStyle(
        TextBlock textBlock,
        double fontSize,
        IBrush foreground,
        bool isActive,
        double inactiveOpacity,
        FontWeight inactiveWeight,
        FontWeight activeWeight)
    {
        textBlock.FontSize = fontSize;
        textBlock.FontFamily = FontFamily;
        textBlock.Foreground = foreground;
        textBlock.TextAlignment = TextAlignment;
        textBlock.TextWrapping = OverflowMode == LyricLineOverflowMode.ScrollSingleLine
            ? TextWrapping.NoWrap
            : TextWrapping.Wrap;
        textBlock.HorizontalAlignment = HorizontalAlignment.Stretch;
        textBlock.Opacity = isActive ? 1d : inactiveOpacity;
        textBlock.FontWeight = isActive ? activeWeight : inactiveWeight;
    }

    private static TextBlock CreateTextBlock()
    {
        return new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
    }

    private static AlignedWrapPanel CreateWordPanel()
    {
        return new AlignedWrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
    }

    private static HorizontalAlignment ToHorizontalAlignment(TextAlignment textAlignment)
    {
        return textAlignment switch
        {
            TextAlignment.Center => HorizontalAlignment.Center,
            TextAlignment.Right => HorizontalAlignment.Right,
            TextAlignment.End => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Left
        };
    }

    private sealed class WordVisual(LyricWord word, Control control, TranslateTransform? transform = null)
    {
        public LyricWord Word { get; } = word;

        public Control Control { get; } = control;

        public TranslateTransform? Transform { get; } = transform;
    }
}
