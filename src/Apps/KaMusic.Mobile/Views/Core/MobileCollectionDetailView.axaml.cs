using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileCollectionDetailView : UserControl
{
    private MobilePlaylistDetail? _model;
    private MobileShellViewModel? Shell => this.FindAncestorOfType<MobileMainView>()?.Shell;

    public MobileCollectionDetailView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Connect();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_model is not null)
            _model.Source.PropertyChanged -= OnSourceChanged;
        base.OnDetachedFromVisualTree(e);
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
            LocateSong();
        }
        source.PropertyChanged += OnSourceChanged;
        _model.RefreshLoading();
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DiscoverViewModel.IsLoadingMoreSongs) or nameof(RankViewModel.IsLoadingMore)
            or nameof(OnlineCollectionDetailViewModel.IsLoading))
            _model?.RefreshLoading();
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

    private async void PlayAllSongs(object? sender, RoutedEventArgs e)
    {
        if (Shell is { } shell && Tracks.Songs is { Count: > 0 } songs)
            await shell.Player.ReplacePlaybackQueueAsync(songs.ToArray());
    }

    private async void ShuffleAll(object? sender, RoutedEventArgs e)
    {
        if (Shell is { } shell && Tracks.Songs is { Count: > 0 } songs)
        {
            var queue = songs.ToArray();
            Random.Shared.Shuffle(queue);
            await shell.Player.ReplacePlaybackQueueAsync(queue);
        }
    }

    private void ShowBatch(object? sender, RoutedEventArgs e) => BatchSongs();

    private async void BatchSongs()
    {
        if (Shell is { } shell && Tracks.Songs is { Count: > 0 } songs)
            await shell.SongInteractions.ShowBatchActionsAsync(songs);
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
        actions.Add(new() { Title = "批量管理", IsEnabled = Tracks.Songs?.Count > 0, OnClick = BatchSongs });
        Shell?.ActionSheets.ShowActionSheet(actions);
    }
}
