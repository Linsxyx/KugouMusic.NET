using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Mobile.Views.Core;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;

namespace KaMusic.Mobile.Services;

/// <summary>Adapts an AppCore overlay model to page navigation, retaining its typed view context.</summary>
public sealed class MobilePage(string title, object model) : PageViewModelBase
{
    public object Model { get; } = model;
    internal PageViewModelBase? PlaylistSource { get; init; }
    public override string DisplayName => title;
    public override string Icon => "";
}

// The same AppCore model drives the list and its pushed detail. Keep the two
// navigation entries distinct, including while the Activity has no visual tree.
internal sealed class PlaylistPage(PageViewModelBase source) : PageViewModelBase, IActiveAlbumPage
{
    public PageViewModelBase Source { get; } = source;
    public long ActiveAlbumId => Source is IActiveAlbumPage albumPage ? albumPage.ActiveAlbumId : 0;
    public override string DisplayName => Source.DisplayName;
    public override string Icon => "";
}

public sealed class MobileNavigationService : INavigationService, IDisposable
{
    private readonly List<(PageViewModelBase Page, bool Transient)> _details = [];
    private IReadOnlyList<PageViewModelBase> _tabs = [];
    private VelaNavigationStack? _stack;
    private PageViewModelBase? _observed;
    private WeakReference<Control>? _immersiveScrollOwner;
    private bool _immersiveHeaderScrolled;
    internal bool IsImmersive => CurrentPage is PlaylistPage or OnlineCollectionDetailViewModel or SingerViewModel or DailyRecommendViewModel;
    internal bool IsImmersiveHeaderScrolled => IsImmersive && _immersiveHeaderScrolled;

    public int SelectedTabIndex { get; private set; }
    public PageViewModelBase? CurrentPage => CanGoBack ? _details[^1].Page : _tabs.ElementAtOrDefault(SelectedTabIndex);
    public bool CanGoBack => _details.Count > 0;
    public event Action<PageViewModelBase?>? CurrentPageChanged;
    internal event Action? SystemBarsInvalidated;

    internal void SetImmersiveHeaderScrolled(Control owner, bool scrolled)
    {
        if (!IsImmersive)
            return;
        if (_stack is not null && !ReferenceEquals(_stack.CurrentContent, owner))
            return;

        _immersiveScrollOwner = new WeakReference<Control>(owner);
        if (_immersiveHeaderScrolled == scrolled)
            return;

        _immersiveHeaderScrolled = scrolled;
        SystemBarsInvalidated?.Invoke();
    }

    internal void ClearImmersiveHeaderScrolled(Control owner)
    {
        if (_immersiveScrollOwner?.TryGetTarget(out var current) == true && !ReferenceEquals(current, owner))
            return;

        _immersiveScrollOwner = null;
        if (!_immersiveHeaderScrolled)
            return;

        _immersiveHeaderScrolled = false;
        SystemBarsInvalidated?.Invoke();
    }

    internal void SetTabs(params PageViewModelBase[] tabs)
    {
        _tabs = tabs;
        ActivateCurrentPage();
    }

    public void AttachStack(VelaNavigationStack stack)
    {
        if (ReferenceEquals(_stack, stack))
            return;
        if (_stack is not null)
            DetachStack(_stack);
        _stack = stack;
        stack.PopToRoot();
        foreach (var entry in _details)
            stack.Push(BuildDetail(entry.Page));
        stack.Popped += OnPopped;
    }

    public void DetachStack(VelaNavigationStack stack)
    {
        if (!ReferenceEquals(_stack, stack))
            return;
        stack.Popped -= OnPopped;
        _stack = null;
    }

    public void SelectTab(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _tabs.Count);
        var changed = SelectedTabIndex != index;
        SelectedTabIndex = index;
        if (!PopToRoot() && changed)
            ActivateCurrentPage();
    }

    public void NavigateRoot(PageViewModelBase page)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (!ReferenceEquals(_tabs[i], page))
                continue;
            SelectTab(i);
            return;
        }
        PopToRoot();
        PushPage(page);
    }

    // Discover can open a chart directly, without visiting the rank list first.
    public void Navigate(PageViewModelBase page) =>
        PushPage(page is RankViewModel { IsShowingSongs: true } ? new PlaylistPage(page) : page);
    public void NavigateTransient(PageViewModelBase page) => Push(page, true);
    public void PushPage(PageViewModelBase page) => Push(page, false);
    public bool GoBack() => PopPage();

    private void Push(PageViewModelBase page, bool transient)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Push(page, transient));
            return;
        }
        if (ReferenceEquals(CurrentPage, page))
            return;
        _stack?.Push(BuildDetail(page));
        _details.Add((page, transient));
        ActivateCurrentPage();
    }

    private Control BuildDetail(PageViewModelBase page)
    {
        if (page is PlaylistPage playlist)
            return new MobileCollectionDetailView { DataContext = playlist.Source };
        if (page is OnlineCollectionDetailViewModel or SingerViewModel or DailyRecommendViewModel)
            return MobileViewLocator.Create(page);
        if (page is MobilePage { Model: LoginViewModel } login)
            return MobileViewLocator.Create(login.Model);

        var bar = new VelaNavigationBar
        {
            Title = page.DisplayName, ShowBackButton = true, ApplyTopSafeArea = true,
            UseGlassChrome = true, SurfaceMaterial = VelaSurfaceMaterial.LiquidGlass,
            ScrollEdgeStyle = VelaScrollEdgeStyle.SoftBlur,
            BackCommand = new RelayCommand(() => PopPage())
        };
        DockPanel.SetDock(bar, Dock.Top);
        var model = page is MobilePage adapter ? adapter.Model : page;
        return new DockPanel
        {
            Classes = { "mobile-detail" },
            DataContext = page,
            Children =
            {
                bar,
                new VelaSafeArea
                {
                    Classes = { "detail" },
                    Edges = VelaSafeAreaEdges.Bottom,
                    AvoidKeyboard = true,
                    Content = model,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch
                }
            }
        };
    }

    // Only the foreground source can initiate navigation. Reconcile on return,
    // too, since a model can close its detail while another page covers it.
    private void ActivateCurrentPage()
    {
        StopObserving();
        _immersiveHeaderScrolled = false;
        _immersiveScrollOwner = null;
        var page = CurrentPage;
        _observed = page switch
        {
            PlaylistPage playlist => playlist.Source,
            MobilePage { PlaylistSource: { } source } => source,
            _ => page
        };
        if (_observed is not null)
            _observed.PropertyChanged += OnSourceChanged;
        if (!SyncPlaylist())
            CurrentPageChanged?.Invoke(page);
    }

    private void StopObserving()
    {
        if (_observed is not null)
            _observed.PropertyChanged -= OnSourceChanged;
        _observed = null;
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _observed) &&
            e.PropertyName is nameof(DiscoverViewModel.IsShowingSongs) or nameof(SingerViewModel.IsAlbumDetailVisible))
            SyncPlaylist();
    }

    private bool SyncPlaylist()
    {
        if (CurrentPage is PlaylistPage detail)
            return BackCommand(detail.Source) is null && PopPage();
        if (_observed is not { } source || BackCommand(source) is null)
            return false;
        PushPage(new PlaylistPage(source));
        return true;
    }

    private static ICommand? BackCommand(PageViewModelBase? page) => page switch
    {
        MyPlaylistsViewModel { IsShowingSongs: true } library => library.GoBackCommand,
        DiscoverViewModel { IsShowingSongs: true } discover => discover.GoBackCommand,
        DiscoverTagViewModel { IsShowingSongs: true } tags => tags.GoBackCommand,
        RankViewModel { IsShowingSongs: true } rank => rank.GoBackCommand,
        LocalMusicLibraryViewModel { IsShowingSongs: true } local => local.BackFromPlaylistCommand,
        SingerViewModel { IsAlbumDetailVisible: true } singer => singer.BackToAlbumsCommand,
        _ => null
    };

    internal bool TryCloseInlinePlaylist()
    {
        if (BackCommand(CurrentPage) is not { } command)
            return false;
        command.Execute(null);
        return true;
    }

    public bool PopPage() => _stack?.Pop() ?? TrimTo(_details.Count - 1);
    public bool PopToRoot() => _stack?.PopToRoot() ?? TrimTo(0);

    // Vela handles edge swipes, hardware Back and PopToRoot. All paths report the final depth.
    private void OnPopped(object? sender, object page) => TrimTo(_stack!.Depth - 1);

    private bool TrimTo(int count)
    {
        if (count < 0 || count >= _details.Count)
            return false;
        // Unsubscribe before resetting the source. Its command synchronously
        // changes the detail visibility and must never pop the page underneath.
        StopObserving();
        while (_details.Count > count)
        {
            var entry = _details[^1];
            _details.RemoveAt(_details.Count - 1);
            if (entry.Page is PlaylistPage detail)
            {
                // Direct rank cards use a desktop back command that navigates
                // again. Reset that mode locally after the stack has popped.
                if (detail.Source is RankViewModel rank && CurrentPage != rank)
                    rank.ShowRankList();
                else
                    BackCommand(detail.Source)?.Execute(null);
            }
            if (entry.Page is MobilePage { Model: LoginViewModel login })
                login.StopQrPolling();
            if (entry.Page is KaMusic.Mobile.ViewModels.MobileMultiPlatformDailyViewModel localDaily)
                localDaily.StopQrPolling();
            if (entry.Page is MobilePage { Model: SearchViewModel search })
                search.IsOpen = false;
            if (entry.Transient)
                (entry.Page as IDisposable)?.Dispose();
        }
        ActivateCurrentPage();
        return true;
    }

    public void Dispose()
    {
        if (_stack is not null)
            DetachStack(_stack);
        _tabs = [];
        TrimTo(0);
        StopObserving();
    }
}
