using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views.Player;
using KugouAvaloniaPlayer.Services;
using Vela.Avalonia.Controls;
using KaMusic.Core.Playback;

namespace KaMusic.Mobile.Views;

public partial class MobileMainView : UserControl
{
    private MobileShellViewModel? _attached;

    // Vela registers instance handlers on the TopLevel. A class handler runs
    // first even if a replacement shell attaches to an existing TopLevel.
    static MobileMainView() => TopLevel.BackRequestedEvent.AddClassHandler<TopLevel>(
        static (top, args) => top.GetVisualDescendants().OfType<MobileMainView>()
            .FirstOrDefault(view => view.IsEffectivelyVisible)?.OnBackRequested(args));

    public static readonly DirectProperty<MobileMainView, Control> ActiveScrollProperty =
        AvaloniaProperty.RegisterDirect<MobileMainView, Control>(nameof(ActiveScroll), view => view.ActiveScroll);

    private Control _activeScroll;
    public Control ActiveScroll => _activeScroll;

    public MobileMainView()
    {
        _activeScroll = this;
        InitializeComponent();
        SizeChanged += (_, _) => UpdatePlayerInsets();
        // ShaderFile searches the entry assembly and Vela.Glass. Both hosts load this view from a library.
        if (VelaShaderEffect.TryFromEmbeddedResource(Ambient.ShaderFile!, out var effect, out _, typeof(MobileMainView).Assembly))
            Ambient.ShaderCode = effect!.RawSource;

        MainNavStack.PropertyChanged += (_, change) =>
        {
            if (change.Property == VelaNavigationStack.DetailProgressProperty)
                UpdateDock();
        };
        PlayerSheet.PropertyChanged += (_, change) =>
        {
            if (change.Property == VelaExpandableSheet.ExpansionProgressProperty)
            {
                // A drag moves the sheet before IsExpanded is committed on release.
                if (PlayerSheet.ExpansionProgress > 0)
                    EnsureExpandedPlayer();
                UpdateTabVisibility();
            }
            else if (change.Property == VelaExpandableSheet.IsExpandedProperty && PlayerSheet.IsExpanded)
                EnsureExpandedPlayer();
        };
        CoverLoader.PropertyChanged += (_, change) =>
        {
            if (change.Property == Image.SourceProperty)
                PrewarmExpandedPlayer();
        };
        BottomInset.PropertyChanged += (_, change) =>
        {
            if (change.Property == PaddingProperty)
                UpdateChromeInsets();
        };
    }

    public MobileShellViewModel Shell => (MobileShellViewModel)DataContext!;
    public Image TrackCover => CoverLoader;
    public static FuncValueConverter<string?, string?> PlaybackCover { get; } = new(BoundedDiskCachedWebImageLoader.ForPlaybackCover);
    public static FuncValueConverter<string?, string?> ThumbnailCover { get; } = new(source => BoundedDiskCachedWebImageLoader.ForThumbnailCover(source, 192));
    public static FuncValueConverter<string?, string?> CardCover { get; } = new(source => BoundedDiskCachedWebImageLoader.ForThumbnailCover(source, 384));

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Avalonia Android defaults DisplayEdgeToEdgePreference to false on API < 35,
        // which causes InsetsManager.SafeAreaPadding to report 0 even when edge-to-edge.
        if (TopLevel.GetTopLevel(this)?.InsetsManager is { } insets && !insets.DisplayEdgeToEdgePreference)
            insets.DisplayEdgeToEdgePreference = true;
        if (DataContext is not MobileShellViewModel shell)
            return;
        _attached = shell;
        UpdatePlayerInsets();
        (Application.Current as MobileApp)?.SyncSystemBars();
        shell.ToastManager.AttachHost(ToastHost);
        shell.DialogManager.AttachHost(DialogHost);
        shell.ActionSheets.AttachHost(SheetHost);
        shell.PropertyChanged += OnShellChanged;
        shell.Navigation.AttachStack(MainNavStack);
        MobileBackgroundLifecycle.SuspendedChanged += OnBackgroundSuspendedChanged;
        MobileBackgroundLifecycle.MemoryTrimRequested += OnMemoryTrimRequested;
        ActivateTab(shell);
        if (shell.IsNowPlayingExpanded)
            EnsureExpandedPlayer();
        else
            PrewarmExpandedPlayer();
        (Application.Current as MobileApp)?.OnMainViewAttached(shell);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        MobileBackgroundLifecycle.SuspendedChanged -= OnBackgroundSuspendedChanged;
        MobileBackgroundLifecycle.MemoryTrimRequested -= OnMemoryTrimRequested;
        if (_attached is { } shell)
        {
            shell.PropertyChanged -= OnShellChanged;
            shell.Navigation.DetachStack(MainNavStack);
            shell.DialogManager.DetachHost(DialogHost);
            shell.ActionSheets.DetachHost(SheetHost);
            shell.ToastManager.DetachHost(ToastHost);
            _attached = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackRequested(RoutedEventArgs e)
    {
        if (e.Handled || _attached is null)
            return;
        if (DialogHost.IsDialogOpen)
            DialogHost.Close();
        else if (SheetHost.IsSheetOpen)
            SheetHost.Close();
        else if (PlayerSheet.IsSheetVisible && PlayerSheet.IsExpanded)
            PlayerSheet.Collapse();
        else if (!_attached.Navigation.TryCloseInlinePlaylist())
        {
            if (!MainNavStack.CanGoBack)
                return;
            MainNavStack.Pop();
        }
        e.Handled = true;
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Shell.SelectedTabIndex) && _attached is { } shell)
            ActivateTab(shell);
        else if (e.PropertyName == nameof(Shell.HasActiveTrack))
            UpdateChromeInsets();
        else if (e.PropertyName == nameof(Shell.IsNowPlayingExpanded))
        {
            if (MobileNowPlayingView.IsLandscape(Bounds.Size))
                UpdatePlayerInsets();
            (Application.Current as MobileApp)?.SyncSystemBars();
        }
    }

    private void OnBackgroundSuspendedChanged(bool suspended)
    {
        if (!suspended)
            PrewarmExpandedPlayer();
    }

    private void OnMemoryTrimRequested(MemoryTrimSeverity severity)
    {
        if (!MobileBackgroundLifecycle.IsBackgroundSuspended || severity < MemoryTrimSeverity.Critical)
            return;

        PageDeck.ClearInactiveCache();
    }

    private void PrewarmExpandedPlayer()
    {
        // Postpone the full layout and blurred backdrop until there is artwork to prepare.
        if (_attached is null || CoverLoader.Source is null || PlayerSheet.ExpandedContent is not null ||
            MobileBackgroundLifecycle.IsBackgroundSuspended)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_attached?.HasActiveTrack == true && CoverLoader.Source is not null &&
                !MobileBackgroundLifecycle.IsBackgroundSuspended)
                EnsureExpandedPlayer();
        }, DispatcherPriority.Background);
    }

    private void EnsureExpandedPlayer()
    {
        if (_attached is not { } shell || PlayerSheet.ExpandedContent is not null)
            return;

        var player = new MobileNowPlayingView { DataContext = shell.NowPlaying };
        player.PropertyChanged += (_, change) =>
        {
            if (change.Property != MobileNowPlayingView.IsLyricsPageActiveProperty)
                return;
            PlayerSheet.Classes.Set("lyrics", player.IsLyricsPageActive);
            FlightCover.Classes.Set("artwork", !player.IsLyricsPageActive);
        };
        PlayerSheet.ExpandedContent = player;
    }

    private void UpdatePlayerInsets()
    {
        // Let the expanded stage draw under the cutout. Its chrome owns the safe area.
        ShellInsets.Edges = _attached?.IsNowPlayingExpanded == true && MobileNowPlayingView.IsLandscape(Bounds.Size)
            ? VelaSafeAreaEdges.None : VelaSafeAreaEdges.Horizontal;
    }

    private void UpdateTabVisibility()
    {
        var hide = Math.Max(PlayerSheet.ExpansionProgress, MainNavStack.DetailProgress);
        BottomTabBar.HideProgress = hide;
        TabBackdrop.Opacity = 1 - hide;
    }

    private void UpdateDock()
    {
        // Follow the slide even when a swipe reverses, without changing page margins on each frame.
        PlayerSheet.BottomOffset = BottomInset.Padding.Bottom + double.Lerp(84, 12, MainNavStack.DetailProgress);
        UpdateTabVisibility();
    }

    private void UpdateChromeInsets()
    {
        if (_attached is not { } shell)
            return;

        // Floating tabs sit 12 above the home indicator. Align the 58px pill
        // with the centers of the two 56px orbs when the tabs minimize.
        var safe = BottomInset.Padding.Bottom;
        UpdateDock();
        PlayerSheet.MinimizedBottomOffset = safe + 11;
        // Reserve the fully expanded dock even at the end of a minimized list.
        Resources["TabContentMargin"] = new Thickness(16, 0, 16,
            safe + 100 + (shell.HasActiveTrack ? PlayerSheet.CollapsedHeight : 0));
        // Keep notifications clear of bottom actions even on detail pages.
        ToastHost.Margin = new Thickness(12, 0, 12,
            safe + 84 + (shell.HasActiveTrack ? PlayerSheet.CollapsedHeight + 10 : 0));
    }

    private void ActivateTab(MobileShellViewModel shell)
    {
        var index = shell.SelectedTabIndex;
        PageDeck.Activate(index, () => index switch
        {
            0 => MobileViewLocator.Create(shell.Discover),
            1 => new MobilePersonalFmView { DataContext = shell.DailyRecommend },
            2 => MobileViewLocator.Create(shell.Library),
            3 => MobileViewLocator.Create(shell.Profile),
            _ => throw new ArgumentOutOfRangeException(nameof(shell), index, "Unsupported mobile tab index.")
        });

        // DetailProgress owns the dock while the tab scroller is offscreen.
        var page = PageDeck.Children.Single(child => child.IsVisible);
        var scroll = shell.Navigation.CanGoBack ? this : page.GetControl<Control>("TabScroll");
        VelaMobileChrome.SetIsMinimized(ActiveScroll, false);
        VelaMobileChrome.SetIsMinimized(scroll, false);
        SetAndRaise(ActiveScrollProperty, ref _activeScroll, scroll);
        UpdateChromeInsets();
    }
}
