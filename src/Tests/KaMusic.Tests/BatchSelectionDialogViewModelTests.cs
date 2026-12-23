using System.Collections.Specialized;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Tests;

public sealed class BatchSelectionDialogViewModelTests
{
    [Fact]
    public void SongBatchSelectAllAndClearNotifyOnceForThousandsOfSongs()
    {
        const int count = 2000;
        var songs = CreateSongs(count);
        IReadOnlyList<SongItem>? played = null;
        var vm = new SongBatchActionDialogViewModel(
            songs,
            allowAddToPlaylist: true,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            selected =>
            {
                played = selected;
                return Task.CompletedTask;
            },
            () => { });

        var selectedCountNotifications = 0;
        var syncRequests = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SongBatchActionDialogViewModel.SelectedCount))
                selectedCountNotifications++;
        };
        vm.SelectionSyncRequested += () => syncRequests++;

        vm.SelectAllFilteredCommand.Execute(null);
        Assert.Equal(count, vm.SelectedCount);
        Assert.True(vm.CanExecuteBatchActions);
        Assert.Equal(1, selectedCountNotifications);
        Assert.Equal(1, syncRequests);

        // 幂等再全选不重复刷事件
        vm.SelectAllFilteredCommand.Execute(null);
        Assert.Equal(1, selectedCountNotifications);
        Assert.Equal(1, syncRequests);

        vm.PlaySelectedCommand.Execute(null);
        Assert.NotNull(played);
        Assert.Equal(count, played!.Count);
        Assert.Same(songs[0], played[0]);
        Assert.Same(songs[^1], played[^1]);

        vm.ClearSelectionCommand.Execute(null);
        Assert.Equal(0, vm.SelectedCount);
        Assert.False(vm.CanExecuteBatchActions);
        Assert.Equal(2, selectedCountNotifications);
        Assert.Equal(2, syncRequests);

        // 幂等再清空不重复刷事件
        vm.ClearSelectionCommand.Execute(null);
        Assert.Equal(2, selectedCountNotifications);
        Assert.Equal(2, syncRequests);
    }

    [Fact]
    public void SongBatchFilterBatchesCollectionUpdatesAndPreservesHiddenSelections()
    {
        var songs = CreateSongs(1000);
        var vm = new SongBatchActionDialogViewModel(
            songs,
            allowAddToPlaylist: true,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            () => { });

        // 选中前 10 首（0..9）
        vm.ApplySelectionChanges(vm.FilteredSongs.Take(10).ToList(), Array.Empty<object>());
        Assert.Equal(10, vm.SelectedCount);

        var collectionEvents = new List<NotifyCollectionChangedAction>();
        var syncWhileUpdating = false;
        var syncRequests = 0;
        vm.FilteredSongs.CollectionChanged += (_, e) => collectionEvents.Add(e.Action);
        vm.SelectionSyncRequested += () =>
        {
            syncRequests++;
            if (vm.IsUpdatingFilter)
                syncWhileUpdating = true;
        };

        // 筛选匹配包含 "000" 的歌曲（仅 0000）
        vm.FilterText = "0000";

        Assert.False(syncWhileUpdating);
        Assert.Equal(1, syncRequests);
        Assert.Single(vm.FilteredSongs);
        Assert.Equal(10, vm.SelectedCount);
        Assert.True(vm.HasFilteredSongs);
        Assert.True(collectionEvents.Count <= 2);

        // 对被过滤隐藏项的移除不会误清选中，对可见项的移除会正常取消选中
        var hiddenSelectedSong = vm.FilteredSongs[0];
        var anotherHiddenSong = new SelectableSongItemViewModel(songs[1]) { IsSelected = true };
        vm.ApplySelectionChanges(Array.Empty<object>(), new object[] { anotherHiddenSong, hiddenSelectedSong });
        Assert.False(hiddenSelectedSong.IsSelected);
        Assert.True(anotherHiddenSong.IsSelected);
        Assert.Equal(9, vm.SelectedCount);

        // 筛选到 0 结果
        collectionEvents.Clear();
        vm.FilterText = "__no_such_song__";
        Assert.Empty(vm.FilteredSongs);
        Assert.False(vm.HasFilteredSongs);
        Assert.Equal(9, vm.SelectedCount);

        // 清空筛选恢复全部歌曲（批量 AddRange，仅 1 次 Add 事件）
        collectionEvents.Clear();
        vm.FilterText = "";
        Assert.Equal(1000, vm.FilteredSongs.Count);
        Assert.True(vm.HasFilteredSongs);
        Assert.Single(collectionEvents);
        Assert.Equal(NotifyCollectionChangedAction.Add, collectionEvents[0]);
        Assert.Equal(9, vm.SelectedCount);
    }

    [Fact]
    public void MultiPlaylistBatchSelectionTracksInitialStateAndBatchesNotifications()
    {
        var playlists = Enumerable.Range(0, 100)
            .Select(i => new PlaylistDialogPlaylistItemViewModel
            {
                Name = $"歌单 {i:D3}",
                ListId = i.ToString(),
                Cover = "",
                SongCount = i,
                IsSelected = i < 3
            })
            .ToList();

        var vm = new MultiPlaylistSelectionDialogViewModel(
            songCount: 50,
            playlists,
            _ => Task.CompletedTask,
            () => { });

        Assert.Equal(3, vm.SelectedCount);
        Assert.True(vm.CanConfirm);

        var selectedCountNotifications = 0;
        var syncRequests = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MultiPlaylistSelectionDialogViewModel.SelectedCount))
                selectedCountNotifications++;
        };
        vm.SelectionSyncRequested += () => syncRequests++;

        vm.SelectAllFilteredCommand.Execute(null);
        Assert.Equal(100, vm.SelectedCount);
        Assert.Equal(1, selectedCountNotifications);
        Assert.Equal(1, syncRequests);

        vm.FilterText = "00";
        Assert.Equal(10, vm.FilteredPlaylists.Count);
        Assert.Equal(100, vm.SelectedCount);
        Assert.Equal(2, syncRequests);

        vm.ClearSelectionCommand.Execute(null);
        Assert.Equal(0, vm.SelectedCount);
        Assert.False(vm.CanConfirm);
        Assert.Equal(2, selectedCountNotifications);
        Assert.Equal(3, syncRequests);
    }

    private static List<SongItem> CreateSongs(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new SongItem
            {
                Name = $"歌曲 {i:D4}",
                Singer = $"歌手 {i % 30}",
                AlbumName = $"专辑 {i % 50}",
                Hash = $"HASH_{i:D8}",
                DurationSeconds = 200
            })
            .ToList();
}
