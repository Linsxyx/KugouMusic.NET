using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileCollectionDetailView : UserControl
{
    private MobilePlaylistDetail? _model;
    private readonly ImmersiveDetailScrollController _scrollChrome;
    private MobileShellViewModel? Shell => this.FindAncestorOfType<MobileMainView>()?.Shell;

    public MobileCollectionDetailView()
    {
        InitializeComponent();
        _scrollChrome = new ImmersiveDetailScrollController(
            this,
            Tracks,
            TopChrome,
            HeaderBlur,
            HeroContent,
            SheetHeader,
            fallbackHeroHeight: 210,
            navigation: () => Shell?.Navigation,
            collapsedTitle: CollapsedTitle,
            isSearchOpen: () => SongQuery.IsVisible);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Connect();
        _scrollChrome.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _scrollChrome.Detach();
        if (_model is not null)
            _model.Source.PropertyChanged -= OnSourceChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void SyncLoadError()
    {
        if (_model is null || !_model.CanRetry)
        {
            CollectionErrorBanner.IsVisible = false;
            return;
        }

        if (_model.Source is IDetailLoadErrorState detailError)
        {
            if (detailError.HasDetailLoadError)
            {
                CollectionErrorBanner.Title = string.IsNullOrWhiteSpace(detailError.DetailLoadErrorTitle)
                    ? "歌曲列表加载失败"
                    : detailError.DetailLoadErrorTitle;
                CollectionErrorBanner.Message = string.IsNullOrWhiteSpace(detailError.DetailLoadErrorMessage)
                    ? "请检查网络连接后重试"
                    : detailError.DetailLoadErrorMessage;
                CollectionErrorBanner.IsVisible = true;
            }
            else
            {
                CollectionErrorBanner.IsVisible = false;
            }
            return;
        }

        if (_model.Source is ILoadErrorState loadError)
        {
            if (loadError.HasLoadError)
            {
                CollectionErrorBanner.Title = string.IsNullOrWhiteSpace(loadError.LoadErrorTitle)
                    ? "歌曲列表加载失败"
                    : loadError.LoadErrorTitle;
                CollectionErrorBanner.Message = string.IsNullOrWhiteSpace(loadError.LoadErrorMessage)
                    ? "请检查网络连接后重试"
                    : loadError.LoadErrorMessage;
                CollectionErrorBanner.IsVisible = true;
            }
            else
            {
                CollectionErrorBanner.IsVisible = false;
            }
            return;
        }

        CollectionErrorBanner.IsVisible = false;
    }

    private void OnRetryLoad(object? sender, RoutedEventArgs e)
    {
        if (_model?.Source is IDetailLoadErrorState detailError)
            detailError.ClearDetailLoadError();
        else if (_model?.Source is ILoadErrorState loadError)
            loadError.ClearLoadError();

        SyncLoadError();
        _model?.Retry();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            Connect();
    }

    private void Connect()
    {
        if (_model is not null)
            _model.Source.PropertyChanged -= OnSourceChanged;
        if (DataContext is not PageViewModelBase source)
        {
            CollectionErrorBanner.IsVisible = false;
            return;
        }
        if (_model?.Source != source)
        {
            Detail.DataContext = _model = new MobilePlaylistDetail(source);
            LocateSong();
        }
        source.PropertyChanged += OnSourceChanged;
        _model.Refresh();
        SyncLoadError();
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DiscoverViewModel.IsLoadingMoreSongs) or nameof(RankViewModel.IsLoadingMore)
            or nameof(OnlineCollectionDetailViewModel.IsLoading) or nameof(OnlineCollectionDetailViewModel.IsLoadingMore)
            or nameof(OnlineCollectionDetailViewModel.DetailTitle) or nameof(OnlineCollectionDetailViewModel.DetailSubTitle)
            or nameof(OnlineCollectionDetailViewModel.DetailCover) or nameof(SingerViewModel.IsLoadingAlbumSongs)
            or nameof(SingerViewModel.IsLoadingMoreAlbumSongs) or nameof(SingerViewModel.AlbumDetailTitle)
            or nameof(SingerViewModel.AlbumDetailSubTitle) or nameof(SingerViewModel.AlbumDetailCover))
        {
            _model?.Refresh();
        }
        else if (e.PropertyName == nameof(LocalMusicLibraryViewModel.PendingSongLocateRequest))
        {
            LocateSong();
        }

        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(IDetailLoadErrorState.HasDetailLoadError)
                or nameof(IDetailLoadErrorState.DetailLoadErrorTitle)
                or nameof(IDetailLoadErrorState.DetailLoadErrorMessage)
                or nameof(ILoadErrorState.HasLoadError)
                or nameof(ILoadErrorState.LoadErrorTitle)
                or nameof(ILoadErrorState.LoadErrorMessage))
        {
            SyncLoadError();
        }
    }

    private void LocateSong()
    {
        if (_model?.Source is LocalMusicLibraryViewModel { PendingSongLocateRequest: { } request } local)
        {
            SongQuery.IsVisible = true;
            SongQuery.Text = local.SelectedPlaylistSongs.FirstOrDefault(song => song.LocalTrackId == request.LocalTrackId)?.DisplayTitle;
            _scrollChrome.Update();
        }
    }

    private void GoBack(object? sender, RoutedEventArgs e) => Shell?.Navigation.PopPage();

    private void ToggleSearch(object? sender, RoutedEventArgs e)
    {
        SongQuery.IsVisible = !SongQuery.IsVisible;
        if (SongQuery.IsVisible)
            SongQuery.Focus();
        else if (!string.IsNullOrEmpty(SongQuery.Text))
            SongQuery.Text = "";
        _scrollChrome.Update();
    }

    private void OnQueryChanged(object? sender, TextChangedEventArgs e)
    {
        Tracks.ScrollToTop();
        Tracks.EmptyTitle = string.IsNullOrWhiteSpace(SongQuery.Text) ? "暂无歌曲" : "暂无匹配的歌曲";
    }

    private static IEnumerable<VelaActionSheetItem> SortActions(MobilePlaylistDetail model) =>
        model.SortOptions.Select(option => new VelaActionSheetItem
        {
            Title = option, Icon = model.Sort == option ? PlayerIcons.Check : null,
            OnClick = () => model.Sort = option
        });

    private void ShowSort(object? sender, RoutedEventArgs e)
    {
        if (_model is not null)
            Shell?.ActionSheets.ShowActionSheet(SortActions(_model));
    }

    private void ShowMore(object? sender, RoutedEventArgs e)
    {
        if (_model is not { } model)
            return;
        var actions = SortActions(model).ToList();
        if (model.Collect is { } collect)
            actions.Add(new() { Title = model.CollectLabel, IsEnabled = collect.CanExecute(null), OnClick = () => collect.Execute(null) });
        if (model.AddFiles is { } add)
            actions.Add(new() { Title = "添加歌曲", IsEnabled = add.CanExecute(null), OnClick = () => add.Execute(null) });
        actions.Add(new() { Title = "批量管理", IsEnabled = Tracks.Songs?.Count > 0, Command = Tracks.ShowBatchCommand });
        Shell?.ActionSheets.ShowActionSheet(actions);
    }
}
