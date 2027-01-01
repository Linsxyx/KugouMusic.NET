using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Mobile.Views;
using KugouAvaloniaPlayer.Models;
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

    internal ScrollViewer ScrollViewer => Scroller;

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
    private Task PlayAllAsync() => ReplaceQueueAsync(enableShuffleMode: false);

    [RelayCommand]
    private Task ShuffleAsync() => ReplaceQueueAsync(enableShuffleMode: true);

    private async Task ReplaceQueueAsync(bool enableShuffleMode)
    {
        if (Songs is not { Count: > 0 } songs || this.FindAncestorOfType<MobileMainView>() is not { } view)
            return;

        var player = view.Shell.Player;
        if (enableShuffleMode)
            player.ApplyPlayMode(PlayMode.Shuffle, saveSettings: true);

        await player.ReplacePlaybackQueueAsync(songs.ToArray());
    }

    [RelayCommand]
    private async Task ShowBatchAsync()
    {
        if (Songs is { Count: > 0 } songs && this.FindAncestorOfType<MobileMainView>() is { } view)
            await view.Shell.SongInteractions.ShowBatchActionsAsync(songs);
    }

    internal int IndexOf(MobileSongRow row) => Rows.IndexFromContainer(row);
}

// Recycle the row itself. Clearing a templated ContentPresenter discards its song view.
internal sealed class MobileSongItemsControl : ItemsControl
{
    protected override Type StyleKeyOverride => typeof(ItemsControl);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) =>
        new MobileSongRow();

    // During backward realization IndexFromContainer isn't populated yet.
    protected override void PrepareContainerForItemOverride(Control container, object? item, int index) =>
        ((MobileSongRow)container).UpdateRank(index);

    protected override void ContainerIndexChangedOverride(Control container, int oldIndex, int newIndex) =>
        ((MobileSongRow)container).UpdateRank(newIndex);

    // Keep the row's XAML content, but release the song and its cover while pooled.
    protected override void ClearContainerForItemOverride(Control container) => container.DataContext = null;
}
