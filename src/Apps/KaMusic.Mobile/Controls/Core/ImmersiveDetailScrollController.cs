using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using KaMusic.Mobile.Services;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Controls.Core;

/// <summary>
/// Links an immersive detail page's full-bleed tracklist scroll offset to its floating
/// progressive-blur top chrome, hero fade, collapsed title reveal, and Light-mode status bar sync.
/// </summary>
internal sealed class ImmersiveDetailScrollController
{
    private readonly Control _owner;
    private readonly MobileTrackList _tracks;
    private readonly Control _topChrome;
    private readonly VelaProgressiveBlur _headerBlur;
    private readonly Control _heroContent;
    private readonly Control _sheetHeader;
    private readonly Control? _collapsedTitle;
    private readonly Func<bool>? _isSearchOpen;
    private readonly Func<MobileNavigationService?> _navigation;
    private readonly double _fallbackHeroHeight;
    private readonly TranslateTransform? _collapsedTitleTransform;

    private ScrollViewer? _scroller;
    private MobileNavigationService? _attachedNavigation;
    private bool _isScrolled;
    private bool _attached;

    public ImmersiveDetailScrollController(
        Control owner,
        MobileTrackList tracks,
        Control topChrome,
        VelaProgressiveBlur headerBlur,
        Control heroContent,
        Control sheetHeader,
        double fallbackHeroHeight,
        Func<MobileNavigationService?> navigation,
        Control? collapsedTitle = null,
        Func<bool>? isSearchOpen = null)
    {
        _owner = owner;
        _tracks = tracks;
        _topChrome = topChrome;
        _headerBlur = headerBlur;
        _heroContent = heroContent;
        _sheetHeader = sheetHeader;
        _fallbackHeroHeight = fallbackHeroHeight;
        _navigation = navigation;
        _collapsedTitle = collapsedTitle;
        _isSearchOpen = isSearchOpen;

        if (_collapsedTitle is not null)
        {
            _collapsedTitleTransform = new TranslateTransform();
            _collapsedTitle.RenderTransform = _collapsedTitleTransform;
        }
    }

    public void Attach()
    {
        if (_attached)
        {
            Update();
            return;
        }

        _attached = true;
        _scroller = _tracks.ScrollViewer;
        _scroller.PropertyChanged += OnScrollerPropertyChanged;
        _topChrome.PropertyChanged += OnGeometryPropertyChanged;
        _sheetHeader.PropertyChanged += OnGeometryPropertyChanged;

        _attachedNavigation = _navigation();
        if (_attachedNavigation is not null)
            _attachedNavigation.CurrentPageChanged += OnCurrentPageChanged;

        Update();
    }

    public void Detach()
    {
        if (!_attached)
            return;

        _attached = false;
        if (_scroller is not null)
        {
            _scroller.PropertyChanged -= OnScrollerPropertyChanged;
            _scroller = null;
        }
        _topChrome.PropertyChanged -= OnGeometryPropertyChanged;
        _sheetHeader.PropertyChanged -= OnGeometryPropertyChanged;

        if (_attachedNavigation is not null)
        {
            _attachedNavigation.CurrentPageChanged -= OnCurrentPageChanged;
            _attachedNavigation.ClearImmersiveHeaderScrolled(_owner);
            _attachedNavigation = null;
        }
    }

    public void Update()
    {
        var offset = Math.Max(0, _scroller?.Offset.Y ?? 0);
        var topHeight = _topChrome.Bounds.Height;
        if (topHeight <= 0)
            topHeight = 48;

        var measuredHeroHeight = _sheetHeader.Bounds.Top - topHeight;
        var heroHeight = measuredHeroHeight > 40 ? measuredHeroHeight : _fallbackHeroHeight;

        // Fade the hero cover/pills gracefully before they collide with the status bar.
        var heroFade = SmoothStep(heroHeight * 0.12, heroHeight * 0.78, offset);
        _heroContent.Opacity = 1 - heroFade;

        // Bring in the borderless progressive blur right as the rounded sheet approaches TopChrome,
        // melting the hero-to-sheet transition and subsequent scrolling rows with zero hard seam.
        var blurReveal = SmoothStep(Math.Max(0, heroHeight - 28), heroHeight + topHeight * 0.60, offset);
        var showBlur = blurReveal > 0.01;
        if (_headerBlur.IsVisible != showBlur)
            _headerBlur.IsVisible = showBlur;
        _headerBlur.Opacity = blurReveal;

        // Reveal the centered collapsed title once the hero title scrolls out of view.
        if (_collapsedTitle is not null)
        {
            var searchOpen = _isSearchOpen?.Invoke() == true;
            var titleReveal = searchOpen ? 0 : SmoothStep(heroHeight * 0.50, heroHeight * 0.92, offset);
            var showTitle = !searchOpen && titleReveal > 0.01;
            if (_collapsedTitle.IsVisible != showTitle)
                _collapsedTitle.IsVisible = showTitle;
            _collapsedTitle.Opacity = titleReveal;
            if (_collapsedTitleTransform is not null)
                _collapsedTitleTransform.Y = 6 * (1 - titleReveal);
        }

        // Flip chrome tokens (and Light-mode status bar ink) once the opaque sheet passes halfway behind TopChrome.
        var sheetScreenY = (topHeight + heroHeight) - offset;
        var isScrolled = sheetScreenY <= topHeight * 0.55;
        if (_isScrolled != isScrolled)
        {
            _isScrolled = isScrolled;
            _topChrome.Classes.Set("scrolled", isScrolled);
        }

        var navigation = _attachedNavigation ?? _navigation();
        if (navigation is not null && _owner.IsEffectivelyVisible)
            navigation.SetImmersiveHeaderScrolled(_owner, isScrolled);
    }

    private void OnScrollerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.OffsetProperty)
            Update();
    }

    private void OnGeometryPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.BoundsProperty)
            Update();
    }

    private void OnCurrentPageChanged(KugouAvaloniaPlayer.ViewModels.PageViewModelBase? _)
    {
        if (_attached && _owner.IsEffectivelyVisible)
            _attachedNavigation?.SetImmersiveHeaderScrolled(_owner, _isScrolled);
    }

    private static double SmoothStep(double from, double to, double value)
    {
        if (to <= from)
            return value >= to ? 1 : 0;
        var t = Math.Clamp((value - from) / (to - from), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
