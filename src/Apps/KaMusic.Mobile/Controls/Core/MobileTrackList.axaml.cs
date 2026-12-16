using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Mobile.Views;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Controls.Core;

public partial class MobileTrackList : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<SongItem>?> SongsProperty =
        AvaloniaProperty.Register<MobileTrackList, IReadOnlyList<SongItem>?>(nameof(Songs));
    public static readonly StyledProperty<Control?> HeaderProperty =
        AvaloniaProperty.Register<MobileTrackList, Control?>(nameof(Header));
    public static readonly StyledProperty<bool> IsLoadingProperty =
        AvaloniaProperty.Register<MobileTrackList, bool>(nameof(IsLoading));
    public static readonly StyledProperty<string> EmptyTitleProperty =
        AvaloniaProperty.Register<MobileTrackList, string>(nameof(EmptyTitle), "暂无歌曲");
    public static readonly StyledProperty<ICommand?> CollectCommandProperty =
        AvaloniaProperty.Register<MobileTrackList, ICommand?>(nameof(CollectCommand));
    public static readonly StyledProperty<string> CollectLabelProperty =
        AvaloniaProperty.Register<MobileTrackList, string>(nameof(CollectLabel), "收藏");
    public static readonly StyledProperty<ICommand?> LoadMoreCommandProperty =
        AvaloniaProperty.Register<MobileTrackList, ICommand?>(nameof(LoadMoreCommand));
    public static readonly StyledProperty<int?> LoadedCountProperty =
        AvaloniaProperty.Register<MobileTrackList, int?>(nameof(LoadedCount));
    public static readonly StyledProperty<int> PageSizeProperty =
        AvaloniaProperty.Register<MobileTrackList, int>(nameof(PageSize));

    public IReadOnlyList<SongItem>? Songs { get => GetValue(SongsProperty); set => SetValue(SongsProperty, value); }
    public Control? Header { get => GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public bool IsLoading { get => GetValue(IsLoadingProperty); set => SetValue(IsLoadingProperty, value); }
    public string EmptyTitle { get => GetValue(EmptyTitleProperty); set => SetValue(EmptyTitleProperty, value); }
    public ICommand? CollectCommand { get => GetValue(CollectCommandProperty); set => SetValue(CollectCommandProperty, value); }
    public string CollectLabel { get => GetValue(CollectLabelProperty); set => SetValue(CollectLabelProperty, value); }
    public ICommand? LoadMoreCommand { get => GetValue(LoadMoreCommandProperty); set => SetValue(LoadMoreCommandProperty, value); }
    public int? LoadedCount { get => GetValue(LoadedCountProperty); set => SetValue(LoadedCountProperty, value); }
    public int PageSize { get => GetValue(PageSizeProperty); set => SetValue(PageSizeProperty, value); }
    public static readonly StyledProperty<bool> IsRankedProperty =
        AvaloniaProperty.Register<MobileTrackList, bool>(nameof(IsRanked));
    public bool IsRanked { get => GetValue(IsRankedProperty); set => SetValue(IsRankedProperty, value); }

    public void ScrollToTop() => Scroller.ScrollToHome();

    // AppCore keeps its end-of-list flags private. A partial page is the last one.
    public static readonly IValueConverter FullAlbumPage =
        new FuncValueConverter<int, bool>(count => count > 0 && count % 50 == 0);

    public static readonly IMultiValueConverter CanPage =
        new FuncMultiValueConverter<object, bool>(values =>
        {
            // Search narrows the visible rows, but pagination belongs to the full source.
            if (values.ToArray() is not [var loaded, int rows, int size and > 0, ICommand])
                return false;
            var count = loaded is int total ? total : rows;
            return count > 0 && count % size == 0;
        });

    public MobileTrackList() => InitializeComponent();

    [RelayCommand]
    private Task PlayAllAsync() => ReplaceQueueAsync(shuffle: false);

    [RelayCommand]
    private Task ShuffleAsync() => ReplaceQueueAsync(shuffle: true);

    private async Task ReplaceQueueAsync(bool shuffle)
    {
        if (Songs is not { Count: > 0 } songs || this.FindAncestorOfType<MobileMainView>() is not { } view)
            return;
        var queue = songs.ToArray();
        if (shuffle)
            Random.Shared.Shuffle(queue);
        await view.Shell.Player.ReplacePlaybackQueueAsync(queue);
    }

    [RelayCommand]
    private async Task ShowBatchAsync()
    {
        if (Songs is { Count: > 0 } songs && this.FindAncestorOfType<MobileMainView>() is { } view)
            await view.Shell.SongInteractions.ShowBatchActionsAsync(songs);
    }

    internal int IndexOf(MobileSongRow row) => row.GetVisualAncestors().OfType<Control>()
        .Select(Rows.IndexFromContainer).FirstOrDefault(index => index >= 0, -1);

    private void OnIndexChanged(object? sender, ContainerIndexChangedEventArgs e)
    {
        if (IsRanked)
            e.Container.GetVisualDescendants().OfType<MobileSongRow>().FirstOrDefault()?.UpdateRank();
    }
}
