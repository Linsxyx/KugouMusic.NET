using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views.Player;
using KugouAvaloniaPlayer.Converters;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views;

public partial class MobileMainView : UserControl
{
    private MobileShellViewModel? _attached;
    private TopLevel? _top;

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
                UpdateTabVisibility();
        };
        BottomInset.PropertyChanged += (_, change) =>
        {
            if (change.Property == PaddingProperty)
                UpdateChromeInsets();
        };
    }

    public MobileShellViewModel Shell => (MobileShellViewModel)DataContext!;
    public Image TrackCover => CoverLoader;
    public static FuncValueConverter<string?, string?> PlaybackCover { get; } = new(LocalImageSourceHelper.ForPlayback);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is not MobileShellViewModel shell)
            return;
        _attached = shell;
        UpdatePlayerInsets();
        _top = TopLevel.GetTopLevel(this);
        if (_top is not null)
            _top.BackRequested += OnBackRequested;
        (Application.Current as MobileApp)?.SyncSystemBars();
        shell.ToastManager.AttachHost(ToastHost);
        shell.DialogManager.AttachHost(DialogHost);
        shell.ActionSheets.AttachHost(SheetHost);
        shell.PropertyChanged += OnShellChanged;
        shell.Discover.PropertyChanged += OnTabContentChanged;
        shell.Library.PropertyChanged += OnTabContentChanged;
        shell.Navigation.AttachStack(MainNavStack);
        ActivateTab(shell);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_top is not null)
            _top.BackRequested -= OnBackRequested;
        _top = null;
        if (_attached is { } shell)
        {
            shell.PropertyChanged -= OnShellChanged;
            shell.Discover.PropertyChanged -= OnTabContentChanged;
            shell.Library.PropertyChanged -= OnTabContentChanged;
            shell.Navigation.DetachStack(MainNavStack);
            shell.DialogManager.DetachHost(DialogHost);
            shell.ActionSheets.DetachHost(SheetHost);
            shell.ToastManager.DetachHost(ToastHost);
            _attached = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Handled || !DialogHost.IsDialogOpen)
            return;
        DialogHost.Close();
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

    private void OnTabContentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Shell.Discover.IsShowingSongs) && _attached is { } shell &&
            ReferenceEquals(sender, shell.Navigation.CurrentPage))
            ActivateTab(shell);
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
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        });

        // KeepAlive preserves each tab's scroll position. Only the foreground
        // scroller drives the dock, including an inline playlist on either tab.
        var page = PageDeck.Children.Single(child => child.IsVisible);
        var showingTracks = index == 0 && shell.Discover.IsShowingSongs || index == 2 && shell.Library.IsShowingSongs;
        var scroll = shell.Navigation.CanGoBack ? this : page.GetControl<Control>(showingTracks ? "TabTracks" : "TabScroll");
        VelaMobileChrome.SetIsMinimized(ActiveScroll, false);
        VelaMobileChrome.SetIsMinimized(scroll, false);
        SetAndRaise(ActiveScrollProperty, ref _activeScroll, scroll);
        UpdateChromeInsets();
    }
}
