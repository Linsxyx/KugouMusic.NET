using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileCollectionDetailView : UserControl
{
    private MobilePlaylistDetail? _model;
    private MobileToastManager? _toastManager;
    private MobileShellViewModel? Shell => this.FindAncestorOfType<MobileMainView>()?.Shell;

    public MobileCollectionDetailView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Connect();
        ConnectToastManager();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DisconnectToastManager();
        if (_model is not null)
            _model.Source.PropertyChanged -= OnSourceChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void ConnectToastManager()
    {
        DisconnectToastManager();
        _toastManager = Shell?.ToastManager;
        if (_toastManager is not null)
            _toastManager.ToastQueued += OnToastQueued;
    }

    private void DisconnectToastManager()
    {
        if (_toastManager is not null)
        {
            _toastManager.ToastQueued -= OnToastQueued;
            _toastManager = null;
        }
    }

    private void OnToastQueued(NotificationType type, string? title, string? message)
    {
        if (type != NotificationType.Error || !IsEffectivelyVisible || _model is null || !_model.CanRetry)
            return;

        CollectionErrorBanner.Title = string.IsNullOrWhiteSpace(title) ? "歌曲列表加载失败" : title;
        CollectionErrorBanner.Message = string.IsNullOrWhiteSpace(message) ? "请检查网络连接后重试" : message;
        CollectionErrorBanner.IsVisible = true;
    }

    private void OnRetryLoad(object? sender, RoutedEventArgs e)
    {
        CollectionErrorBanner.IsVisible = false;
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
            return;
        if (_model?.Source != source)
        {
            Detail.DataContext = _model = new MobilePlaylistDetail(source);
            CollectionErrorBanner.IsVisible = false;
            LocateSong();
        }
        source.PropertyChanged += OnSourceChanged;
        _model.Refresh();
        if (_model.Songs.Count > 0)
            CollectionErrorBanner.IsVisible = false;
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DiscoverViewModel.IsLoadingMoreSongs) or nameof(RankViewModel.IsLoadingMore)
            or nameof(OnlineCollectionDetailViewModel.IsLoading) or nameof(SingerViewModel.IsLoadingAlbumSongs)
            or nameof(SingerViewModel.IsLoadingMoreAlbumSongs) or nameof(SingerViewModel.AlbumDetailTitle)
            or nameof(SingerViewModel.AlbumDetailSubTitle) or nameof(SingerViewModel.AlbumDetailCover))
        {
            _model?.Refresh();
            if (_model is { Songs.Count: > 0 })
                CollectionErrorBanner.IsVisible = false;
        }
        else if (e.PropertyName == nameof(LocalMusicLibraryViewModel.PendingSongLocateRequest))
            LocateSong();
    }

    private void LocateSong()
    {
        if (_model?.Source is LocalMusicLibraryViewModel { PendingSongLocateRequest: { } request } local)
        {
            SongQuery.IsVisible = true;
            SongQuery.Text = local.SelectedPlaylistSongs.FirstOrDefault(song => song.LocalTrackId == request.LocalTrackId)?.DisplayTitle;
        }
    }

    private void GoBack(object? sender, RoutedEventArgs e) => Shell?.Navigation.PopPage();

    private void ToggleSearch(object? sender, RoutedEventArgs e)
    {
        SongQuery.IsVisible = !SongQuery.IsVisible;
        if (SongQuery.IsVisible)
            SongQuery.Focus();
        else
            SongQuery.Text = "";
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
