using System;
using System.Collections.Generic;
using System.Linq;
using ZLinq;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Library;
using Microsoft.Extensions.Logging;
using KaMusic.Core.Contracts;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class LocalMusicLibraryViewModel : PageViewModelBase
{
    private const string DefaultSortText = "默认排序";
    private const string ArtistSortText = "按歌手排序";
    private const string AlbumSortText = "按专辑排序";
    private const string LibrarySortUpdatedText = "最近更新";
    private const string LibrarySortTracksText = "歌曲最多";
    private const string LibrarySortNameText = "名称 A-Z";
    private const string DefaultCover = CoverAssets.Playlist;
    private const string DefaultSongCover = CoverAssets.Song;

    private readonly ICreatePlaylistDialogService _createPlaylistDialogService;
    private readonly IFolderPickerService _folderPickerService;
    private readonly IJellyfinClient _jellyfinClient;
    private readonly ILocalMusicLibraryService _localMusicLibraryService;
    private readonly ILocalMusicSearchDialogService _localMusicSearchDialogService;
    private readonly IPlaybackCommands _playbackCommands;
    private readonly ITrackPlaylistSearchDialogService _trackPlaylistSearchDialogService;
    private readonly ILogger<LocalMusicLibraryViewModel> _logger;
    private readonly IKugouToastManager _toastManager;
    private readonly IKugouDialogManager _dialogManager;
    private readonly List<SongItem> _selectedPlaylistSongsDefaultOrder = new();

    [ObservableProperty]
    public partial string CurrentSortText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibraryState))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyFilterState))]
    [NotifyPropertyChangedFor(nameof(ShowContentArea))]
    public partial bool IsInitialLoading { get; set; } = true;

    [ObservableProperty]
    public partial bool IsImportingJellyfinLibrary { get; set; }

    [ObservableProperty]
    public partial bool IsRefreshingLocalLibrary { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalLibraryHome))]
    public partial bool IsShowingSongs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalPlaylist))]
    [NotifyPropertyChangedFor(nameof(IsLocalLibraryHome))]
    public partial PlaylistItem? SelectedPlaylist { get; set; }

    [ObservableProperty]
    public partial SongLocateRequest? PendingSongLocateRequest { get; set; }

    [ObservableProperty]
    public partial int SelectedSourceFilterIndex { get; set; }

    [ObservableProperty]
    public partial string FilterText { get; set; } = "";

    [ObservableProperty]
    public partial string SelectedLibrarySort { get; set; } = LibrarySortUpdatedText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGridViewMode))]
    [NotifyPropertyChangedFor(nameof(IsListViewMode))]
    public partial int SelectedViewModeIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyPlaylists))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibraryState))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyFilterState))]
    [NotifyPropertyChangedFor(nameof(ShowContentArea))]
    public partial int TotalPlaylistCount { get; set; }

    [ObservableProperty]
    public partial int TotalTrackCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFolderPlaylists))]
    public partial int FolderPlaylistCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasJellyfinPlaylists))]
    public partial int JellyfinPlaylistCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasManualPlaylists))]
    public partial int ManualPlaylistCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilteredPlaylists))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyFilterState))]
    [NotifyPropertyChangedFor(nameof(ShowContentArea))]
    public partial int FilteredPlaylistCount { get; set; }

    private long _songLocateSequence;

    public LocalMusicLibraryViewModel(
        ICreatePlaylistDialogService createPlaylistDialogService,
        IFolderPickerService folderPickerService,
        IJellyfinClient jellyfinClient,
        ILocalMusicLibraryService localMusicLibraryService,
        ILocalMusicSearchDialogService localMusicSearchDialogService,
        IPlaybackCommands playbackCommands,
        ITrackPlaylistSearchDialogService trackPlaylistSearchDialogService,
        IKugouToastManager toastManager,
        IKugouDialogManager dialogManager,
        ILogger<LocalMusicLibraryViewModel> logger,
        PageLoadOptions? pageLoadOptions = null)
    {
        _createPlaylistDialogService = createPlaylistDialogService;
        _folderPickerService = folderPickerService;
        _jellyfinClient = jellyfinClient;
        _localMusicLibraryService = localMusicLibraryService;
        _localMusicSearchDialogService = localMusicSearchDialogService;
        _playbackCommands = playbackCommands;
        _trackPlaylistSearchDialogService = trackPlaylistSearchDialogService;
        _toastManager = toastManager;
        _dialogManager = dialogManager;
        _logger = logger;
        CurrentSortText = GetSortText(SettingsManager.Settings.LocalPlaylistSongSortMode);

        if (pageLoadOptions?.DeferInitialLoad != true)
            _ = LoadLocalLibraryAsync();
    }

    public bool IsLocalPlaylist => SelectedPlaylist?.Type == PlaylistType.Local;
    public bool IsLocalLibraryHome => !IsShowingSongs;
    public bool IsGridViewMode => SelectedViewModeIndex == 0;
    public bool IsListViewMode => SelectedViewModeIndex == 1;
    public bool HasAnyPlaylists => TotalPlaylistCount > 0;
    public bool HasFilteredPlaylists => FilteredPlaylistCount > 0;
    public bool HasFolderPlaylists => FolderPlaylistCount > 0;
    public bool HasJellyfinPlaylists => JellyfinPlaylistCount > 0;
    public bool HasManualPlaylists => ManualPlaylistCount > 0;
    public bool ShowEmptyLibraryState => !IsInitialLoading && !HasAnyPlaylists;
    public bool ShowEmptyFilterState => !IsInitialLoading && HasAnyPlaylists && !HasFilteredPlaylists;
    public bool ShowContentArea => !IsInitialLoading && HasFilteredPlaylists;

    public override string DisplayName => "本地音乐库";
    public override string Icon => "/Assets/music-folder-8-svgrepo-com.svg";

    public IReadOnlyList<string> SortOptions { get; } = [DefaultSortText, ArtistSortText, AlbumSortText];
    public IReadOnlyList<string> LibrarySortOptions { get; } = [LibrarySortUpdatedText, LibrarySortTracksText, LibrarySortNameText];

    public AvaloniaList<PlaylistItem> LocalLibraryPlaylists { get; } = new();
    public AvaloniaList<PlaylistItem> FilteredPlaylists { get; } = new();
    public AvaloniaList<SongItem> SelectedPlaylistSongs { get; } = new();

    partial void OnSelectedSourceFilterIndexChanged(int value)
    {
        ApplyLibraryFilterAndSort();
    }

    partial void OnFilterTextChanged(string value)
    {
        ApplyLibraryFilterAndSort();
    }

    partial void OnSelectedLibrarySortChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            SelectedLibrarySort = LibrarySortUpdatedText;
            return;
        }

        ApplyLibraryFilterAndSort();
    }

    partial void OnCurrentSortTextChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            CurrentSortText = GetSortText(SettingsManager.Settings.LocalPlaylistSongSortMode);
            return;
        }

        var mode = GetSortMode(value);
        if (SettingsManager.Settings.LocalPlaylistSongSortMode != mode)
        {
            SettingsManager.Settings.LocalPlaylistSongSortMode = mode;
            SettingsManager.Save();
        }
        ApplySongSort();
    }

    [RelayCommand]
    private void GoBack()
    {
        IsShowingSongs = false;
        SelectedPlaylist = null;
        PendingSongLocateRequest = null;
        _selectedPlaylistSongsDefaultOrder.Clear();
        SelectedPlaylistSongs.Clear();
        OnPropertyChanged(nameof(IsLocalLibraryHome));
    }

    [RelayCommand]
    private void BackFromPlaylist()
    {
        GoBack();
    }

    [RelayCommand]
    private void ShowLocalMusicSearchDialog()
    {
        _localMusicSearchDialogService.Show(OpenSearchResultAsync);
    }

    [RelayCommand]
    private void ShowTrackPlaylistSearchDialog(SongItem? song)
    {
        if (song is null || song.LocalTrackId <= 0)
            return;

        _trackPlaylistSearchDialogService.Show(song, OpenSearchResultAsync);
    }

    private async Task OpenSearchResultAsync(LocalTrackSearchResult result)
    {
        try
        {
            var playlistId = result.PlaylistId.ToString();
            var playlist = LocalLibraryPlaylists
                .AsValueEnumerable()
                .FirstOrDefault(item => item.Id == playlistId);

            if (playlist is null)
            {
                await LoadLocalLibraryAsync();
                playlist = LocalLibraryPlaylists
                    .AsValueEnumerable()
                    .FirstOrDefault(item => item.Id == playlistId);
            }

            if (playlist is null)
            {
                ShowSearchNavigationError("对应歌单已不存在，请重新搜索。");
                return;
            }

            await OpenPlaylist(playlist);
            if (!IsShowingSongs || SelectedPlaylist != playlist)
                return;
            if (!SelectedPlaylistSongs.AsValueEnumerable().Any(song => song.LocalTrackId == result.Track.Id))
            {
                ShowSearchNavigationError("歌曲已不在对应歌单中，请重新搜索。");
                return;
            }

            PendingSongLocateRequest = new SongLocateRequest(
                result.Track.Id,
                ++_songLocateSequence);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "打开本地搜索结果失败 playlistId={PlaylistId}, trackId={TrackId}",
                result.PlaylistId,
                result.Track.Id);
            ShowSearchNavigationError(ex.Message);
        }
    }

    private void ShowSearchNavigationError(string message)
    {
        _toastManager.CreateToast()
            .OfType(NotificationType.Warning)
            .WithTitle("无法打开搜索结果")
            .WithContent(message)
            .Dismiss().After(TimeSpan.FromSeconds(4))
            .Dismiss().ByClicking()
            .Queue();
    }

    [RelayCommand]
    private void ClearFilter()
    {
        SelectedSourceFilterIndex = 0;
        FilterText = "";
    }

    [RelayCommand]
    private async Task PlayPlaylist(PlaylistItem? item)
    {
        if (item == null || item.Type != PlaylistType.Local || !long.TryParse(item.Id, out var playlistId))
            return;

        try
        {
            var tracks = await _localMusicLibraryService.GetPlaylistTracksAsync(playlistId);
            if (tracks.Count == 0)
            {
                _toastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("歌单为空")
                    .WithContent($"「{item.Name}」中暂无可播放歌曲。")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
                return;
            }

            var songs = tracks.AsValueEnumerable().Select(ToSongItem).ToArray();
            await _playbackCommands.PlayAsync(songs[0], songs);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "直接播放本地歌单失败 playlistId={PlaylistId}", item.Id);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("播放失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private async Task LoadLocalLibraryAsync()
    {
        var isFirstLoad = LocalLibraryPlaylists.Count == 0;
        if (isFirstLoad)
            IsInitialLoading = true;

        LocalLibraryPlaylists.Clear();

        try
        {
            var localPlaylists = await _localMusicLibraryService.GetPlaylistsAsync();
            LocalLibraryPlaylists.AddRange(localPlaylists.AsValueEnumerable().Select(ToLocalPlaylistItem).ToArray());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载本地音乐库失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("本地音乐库加载失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsInitialLoading = false;
            RefreshLibraryDerivedState();
        }
    }

    [RelayCommand]
    private async Task OpenPlaylist(PlaylistItem item)
    {
        if (item.Type != PlaylistType.Local)
            return;

        PendingSongLocateRequest = null;
        SelectedPlaylist = item;
        IsShowingSongs = true;
        _selectedPlaylistSongsDefaultOrder.Clear();
        SelectedPlaylistSongs.Clear();
        await LoadLocalPlaylistSongsAsync(item);
    }

    private async Task LoadLocalPlaylistSongsAsync(PlaylistItem item)
    {
        if (!long.TryParse(item.Id, out var playlistId))
            return;

        IsLoadingMore = true;
        try
        {
            var tracks = await _localMusicLibraryService.GetPlaylistTracksAsync(playlistId);
            if (!IsShowingSongs || SelectedPlaylist != item)
                return;
            _selectedPlaylistSongsDefaultOrder.Clear();
            _selectedPlaylistSongsDefaultOrder.AddRange(tracks.AsValueEnumerable().Select(ToSongItem).ToArray());
            ApplySongSort();
            item.Count = tracks.Count;
            item.Subtitle = $"{tracks.Count} 首歌曲";
            RefreshLibraryDerivedState();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载本地歌单歌曲失败 playlistId={PlaylistId}", item.Id);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("加载失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task DeleteLocalPlaylist(PlaylistItem? item)
    {
        if (item == null || item.Type != PlaylistType.Local)
            return;

        if (!long.TryParse(item.Id, out var playlistId))
            return;

        var confirmed = await _dialogManager.ConfirmDestructiveAsync(
            "删除本地歌单？",
            $"确定要删除本地歌单「{item.Name}」吗？此操作仅移除歌单记录，不会删除磁盘上的音频文件。",
            "删除歌单");
        if (!confirmed)
            return;

        try
        {
            await _localMusicLibraryService.DeletePlaylistAsync(playlistId);
            LocalLibraryPlaylists.Remove(item);
            RefreshLibraryDerivedState();

            if (SelectedPlaylist != null && SelectedPlaylist.Id == item.Id)
            {
                SelectedPlaylist = null;
                _selectedPlaylistSongsDefaultOrder.Clear();
                SelectedPlaylistSongs.Clear();
                IsShowingSongs = false;
            }

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("已删除")
                .WithContent($"已删除本地歌单「{item.Name}」")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除本地歌单失败 playlistId={PlaylistId}", item.Id);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("删除失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private async Task EditLocalPlaylist(PlaylistItem? item)
    {
        item ??= SelectedPlaylist;
        if (item?.Type != PlaylistType.Local || !long.TryParse(item.Id, out var playlistId))
            return;

        var result = await _createPlaylistDialogService.PromptLocalPlaylistEditAsync(item.Name, LocalPathFromImageSource(item.Cover));
        if (result == null)
            return;

        await _localMusicLibraryService.UpdatePlaylistAsync(playlistId, result.Name, result.CoverPath);

        item.Name = result.Name;
        item.Cover = GetImageSourceOrDefault(result.CoverPath, DefaultCover);
        item.Subtitle = $"{item.Count} 首歌曲";
        item.UpdatedAt = DateTime.UtcNow;
        RefreshLibraryDerivedState();

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("已保存")
            .WithContent($"已更新本地歌单「{item.Name}」")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    [RelayCommand]
    private async Task SetLocalSongCover(SongItem? song)
    {
        if (song == null || SelectedPlaylist?.Type != PlaylistType.Local || song.LocalTrackId <= 0)
            return;

        if (LocalMediaAccess.IsContentUri(song.LocalFilePath))
        {
            _toastManager.CreateToast()
                .OfType(NotificationType.Warning)
                .WithTitle("此音频文档为只读，无法写入嵌入封面。")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
            return;
        }

        var coverPath = await _folderPickerService.PickSingleImageFileAsync("选择歌曲封面");
        if (string.IsNullOrWhiteSpace(coverPath))
            return;

        await _localMusicLibraryService.SetTrackCoverAsync(song.LocalTrackId, coverPath);
        if (!string.IsNullOrWhiteSpace(song.LocalFilePath))
            song.Cover = LocalImageSourceHelper.BuildEmbeddedCoverSource(song.LocalFilePath);

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("已设置封面")
            .WithContent($"已将封面写入「{song.Name}」的音频标签")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
                .Queue();
    }

    [RelayCommand]
    private async Task RemoveSongFromPlaylist(SongItem? song)
    {
        var playlist = SelectedPlaylist;
        if (song == null || playlist?.Type != PlaylistType.Local || song.LocalTrackId <= 0)
            return;

        if (!long.TryParse(playlist.Id, out var playlistId))
            return;

        var confirmed = await _dialogManager.ConfirmDestructiveAsync(
            "从本地歌单移除歌曲？",
            $"确定要从本地歌单「{playlist.Name}」中移除「{song.Name}」吗？磁盘上的原音频文件不会被删除。",
            "移除");
        if (!confirmed)
            return;

        await _localMusicLibraryService.RemoveTrackFromPlaylistAsync(playlistId, song.LocalTrackId);

        if (ReferenceEquals(SelectedPlaylist, playlist))
        {
            _selectedPlaylistSongsDefaultOrder.Remove(song);
            SelectedPlaylistSongs.Remove(song);
        }
        if (playlist.Count > 0)
            playlist.Count--;
        playlist.Subtitle = $"{playlist.Count} 首歌曲";

        var sidebarItem = LocalLibraryPlaylists.AsValueEnumerable().FirstOrDefault(x => x.Id == playlist.Id);
        if (sidebarItem != null)
        {
            sidebarItem.Count = playlist.Count;
            sidebarItem.Subtitle = playlist.Subtitle;
        }
        RefreshLibraryDerivedState();

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("移除成功")
            .WithContent($"已从歌单移除「{song.Name}」")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    [RelayCommand]
    private async Task ShowCreateLocalPlaylistDialog()
    {
        var name = await _createPlaylistDialogService.PromptPlaylistNameAsync("新建本地歌单");
        if (string.IsNullOrWhiteSpace(name))
            return;

        try
        {
            var playlist = await _localMusicLibraryService.CreatePlaylistAsync(name);
            await LoadLocalLibraryAsync();
            var item = LocalLibraryPlaylists.AsValueEnumerable().FirstOrDefault(x => x.Id == playlist.Id.ToString());
            if (item != null)
                await OpenPlaylist(item);

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("创建成功")
                .WithContent($"已创建本地歌单「{playlist.Name}」")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建本地歌单失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("创建失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private async Task AddLocalFiles()
    {
        var files = await _folderPickerService.PickAudioFilesAsync("选择本地歌曲");
        if (files.Count == 0)
            return;

        try
        {
            var target = SelectedPlaylist?.Type == PlaylistType.Local ? SelectedPlaylist : LocalLibraryPlaylists
                .AsValueEnumerable().FirstOrDefault();
            if (target == null)
            {
                var playlist = await _localMusicLibraryService.CreatePlaylistAsync("本地歌曲");
                await LoadLocalLibraryAsync();
                target = LocalLibraryPlaylists.AsValueEnumerable().FirstOrDefault(x => x.Id == playlist.Id.ToString());
            }

            if (target == null || !long.TryParse(target.Id, out var playlistId))
                return;

            await _localMusicLibraryService.AddFilesToPlaylistAsync(playlistId, files);
            await LoadLocalLibraryAsync();

            target = LocalLibraryPlaylists.AsValueEnumerable().FirstOrDefault(x => x.Id == playlistId.ToString());
            if (target != null)
                await OpenPlaylist(target);

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("已添加")
                .WithContent($"已添加 {files.Count} 首本地歌曲。")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "添加本地歌曲失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("添加失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private void OpenLocalLibraryHome()
    {
        IsShowingSongs = false;
        SelectedPlaylist = null;
        _selectedPlaylistSongsDefaultOrder.Clear();
        SelectedPlaylistSongs.Clear();
    }

    [RelayCommand]
    private async Task ImportLocalFolder()
    {
        var path = await _folderPickerService.PickSingleFolderAsync("选择本地音乐文件夹");
        if (string.IsNullOrWhiteSpace(path))
            return;

        IsLoadingMore = true;
        try
        {
            var imported = await _localMusicLibraryService.ImportFolderAsync(path);
            await LoadLocalLibraryAsync();
            var item = LocalLibraryPlaylists.AsValueEnumerable().FirstOrDefault(x => x.Id == imported.Id.ToString());
            if (item != null)
                await OpenPlaylist(item);

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("导入完成")
                .WithContent($"已导入本地歌单「{imported.Name}」，共 {imported.TrackCount} 首。")
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入本地文件夹失败 path={Path}", path);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("导入失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task RefreshLocalLibrary()
    {
        if (IsRefreshingLocalLibrary)
            return;

        IsRefreshingLocalLibrary = true;
        var progressToast = _toastManager.CreateToast()
            .WithTitle("正在刷新本地音乐库...")
            .WithContent("正在重新扫描已导入的文件夹和 Jellyfin 媒体库。")
            .Queue();
        try
        {
            var refreshed = await _localMusicLibraryService.RefreshImportedLibrariesAsync();
            await LoadLocalLibraryAsync();

            if (SelectedPlaylist?.Type == PlaylistType.Local &&
                long.TryParse(SelectedPlaylist.Id, out var playlistId) &&
                refreshed.AsValueEnumerable().Any(x => x.Id == playlistId))
            {
                await LoadLocalPlaylistSongsAsync(SelectedPlaylist);
            }

            var songCount = refreshed.AsValueEnumerable().Sum(x => x.TrackCount);
            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("刷新完成")
                .WithContent(refreshed.Count == 0
                    ? "没有可刷新的导入音乐库。"
                    : $"已刷新 {refreshed.Count} 个歌单，共 {songCount} 首。")
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "刷新本地音乐库失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("刷新失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            _toastManager.Dismiss(progressToast);
            IsRefreshingLocalLibrary = false;
        }
    }

    [RelayCommand]
    private async Task ImportJellyfinLibrary()
    {
        if (IsImportingJellyfinLibrary)
            return;

        var lastSettings = GetLastJellyfinSettings();
        var options = await _createPlaylistDialogService.PromptJellyfinConnectionAsync(lastSettings);
        if (options == null)
            return;

        IsImportingJellyfinLibrary = true;
        try
        {
            var libraries = await _jellyfinClient.GetMusicLibrariesAsync(options);
            if (libraries.Count == 0)
            {
                _toastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("未找到音乐库")
                    .WithContent("当前 Jellyfin 用户没有可导入的音乐媒体库。")
                    .Dismiss().After(TimeSpan.FromSeconds(4))
                    .Dismiss().ByClicking()
                    .Queue();
                return;
            }

            SaveJellyfinSettings(options);

            var library = await _createPlaylistDialogService.PromptJellyfinLibraryAsync(libraries);
            if (library == null)
                return;

            var progressBar = new ProgressBar
            {
                Value = 0,
                Minimum = 0,
                Maximum = 100,
                ShowProgressText = true
            };
            var progressText = new TextBlock { Text = "准备导入..." };
            var progressContent = new StackPanel
            {
                Spacing = 8,
                Children = { progressText, progressBar }
            };

            var progressToast = _toastManager.CreateToast()
                .WithTitle("正在导入 Jellyfin...")
                .WithContent(progressContent)
                .Queue();

            var progressReporter = new Progress<JellyfinImportProgress>(p =>
            {
                progressBar.Value = p.Percentage;
                progressText.Text = p.Message;
            });

            IReadOnlyList<LocalPlaylistSummary> imported;
            try
            {
                imported = await _localMusicLibraryService.ImportJellyfinLibraryAsync(
                    options,
                    library,
                    progressReporter);
            }
            finally
            {
                _toastManager.Dismiss(progressToast);
            }

            await LoadLocalLibraryAsync();
            var firstImported = imported.AsValueEnumerable().FirstOrDefault();
            var item = firstImported == null
                ? null
                : LocalLibraryPlaylists.AsValueEnumerable().FirstOrDefault(x => x.Id == firstImported.Id.ToString());
            if (item != null)
                await OpenPlaylist(item);

            var importedSongCount = imported.AsValueEnumerable().Sum(x => x.TrackCount);
            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("导入完成")
                .WithContent($"已按专辑同步 Jellyfin 媒体库「{library.Name}」，生成 {imported.Count} 个本地歌单，共 {importedSongCount} 首。")
                .Dismiss().After(TimeSpan.FromSeconds(5))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入 Jellyfin 媒体库失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("导入失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(5))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsImportingJellyfinLibrary = false;
        }
    }

    private void RefreshLibraryDerivedState()
    {
        var folderCount = 0;
        var jellyfinCount = 0;
        var manualCount = 0;
        var trackSum = 0;

        foreach (var item in LocalLibraryPlaylists)
        {
            trackSum += Math.Max(0, item.Count);
            if (item.IsFolderSource)
                folderCount++;
            else if (item.IsJellyfinSource)
                jellyfinCount++;
            else
                manualCount++;
        }

        TotalPlaylistCount = LocalLibraryPlaylists.Count;
        TotalTrackCount = trackSum;
        FolderPlaylistCount = folderCount;
        JellyfinPlaylistCount = jellyfinCount;
        ManualPlaylistCount = manualCount;

        ApplyLibraryFilterAndSort();
    }

    private void ApplyLibraryFilterAndSort()
    {
        var keyword = FilterText?.Trim() ?? "";
        IEnumerable<PlaylistItem> query = LocalLibraryPlaylists;

        query = SelectedSourceFilterIndex switch
        {
            1 => query.Where(item => item.IsFolderSource),
            2 => query.Where(item => item.IsJellyfinSource),
            3 => query.Where(item => item.IsManualSource),
            _ => query
        };

        if (!string.IsNullOrEmpty(keyword))
        {
            query = query.Where(item =>
                item.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                item.SourceBadgeText.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        query = SelectedLibrarySort switch
        {
            LibrarySortTracksText => query.OrderByDescending(item => item.Count).ThenByDescending(item => item.UpdatedAt),
            LibrarySortNameText => query.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => query.OrderByDescending(item => item.UpdatedAt)
        };

        var result = query.ToArray();
        FilteredPlaylists.Clear();
        FilteredPlaylists.AddRange(result);
        FilteredPlaylistCount = result.Length;
    }

    private static PlaylistItem ToLocalPlaylistItem(LocalPlaylistSummary item)
    {
        return new PlaylistItem
        {
            Name = item.Name,
            Id = item.Id.ToString(),
            Count = item.TrackCount,
            Type = PlaylistType.Local,
            LocalKind = item.Kind,
            UpdatedAt = item.UpdatedAt,
            Cover = GetImageSourceOrDefault(item.CoverPath, DefaultCover),
            Subtitle = $"{item.TrackCount} 首歌曲"
        };
    }

    private static SongItem ToSongItem(LocalTrackItem item)
    {
        var isJellyfinTrack = string.Equals(
            item.SourceType,
            LocalMusicLibraryService.SourceTypeJellyfin,
            StringComparison.Ordinal);

        return new SongItem
        {
            LocalTrackId = item.Id,
            Name = item.Title,
            Singer = item.Artist,
            Singers = item.Artist.Split([',', '/', '、', ';', '\0', '&'],StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(artist=>new SingerLite {Id=-1,Name=artist}).ToList(),
            AlbumName = item.Album,
            DurationSeconds = item.DurationSeconds,
            LocalSourceType = item.SourceType,
            LocalFilePath = item.LocalPath,
            RemoteUrl = item.RemoteUrl,
            Cover = isJellyfinTrack
                ? string.IsNullOrWhiteSpace(item.CoverPath) ? DefaultSongCover : item.CoverPath
                : ResolveLocalSongCoverSource(item.CoverPath, item.LocalPath)
        };
    }

    private static JellyfinServerSettings? GetLastJellyfinSettings()
    {
        var fingerprint = SettingsManager.Settings.LastJellyfinServerFingerprint;
        if (string.IsNullOrWhiteSpace(fingerprint))
            return null;

        return SettingsManager.Settings.JellyfinServers.GetValueOrDefault(fingerprint);
    }

    private void SaveJellyfinSettings(JellyfinConnectionOptions options)
    {
        var fingerprint = _jellyfinClient.GetServerFingerprint(options.ServerUrl);
        SettingsManager.Settings.JellyfinServers[fingerprint] = new JellyfinServerSettings
        {
            ServerUrl = options.ServerUrl.Trim().TrimEnd('/'),
            UserId = options.UserId.Trim(),
            ApiKey = options.ApiKey.Trim()
        };
        SettingsManager.Settings.LastJellyfinServerFingerprint = fingerprint;
        SettingsManager.Save();
    }

    private void ApplySongSort()
    {
        IEnumerable<SongItem> sortedSongs = GetSortMode(CurrentSortText) switch
        {
            PlaylistSongSortMode.Artist => _selectedPlaylistSongsDefaultOrder
                .AsValueEnumerable().OrderBy(song => song.Singer, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            PlaylistSongSortMode.Album => _selectedPlaylistSongsDefaultOrder
                .AsValueEnumerable().OrderBy(song => song.AlbumName, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            _ => _selectedPlaylistSongsDefaultOrder
        };

        SelectedPlaylistSongs.Clear();
        SelectedPlaylistSongs.AddRange(sortedSongs);
    }

    private static PlaylistSongSortMode GetSortMode(string? value)
    {
        return value switch
        {
            ArtistSortText => PlaylistSongSortMode.Artist,
            AlbumSortText => PlaylistSongSortMode.Album,
            _ => PlaylistSongSortMode.Default
        };
    }

    private static string GetSortText(PlaylistSongSortMode mode)
    {
        return mode switch
        {
            PlaylistSongSortMode.Artist => ArtistSortText,
            PlaylistSongSortMode.Album => AlbumSortText,
            _ => DefaultSortText
        };
    }

    private static string GetImageSourceOrDefault(string? imagePath, string defaultSource)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return defaultSource;

        if (LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(imagePath, out _))
            return imagePath;

        if (Uri.TryCreate(imagePath, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == "avares"))
        {
            return imagePath;
        }

        if (!LocalMediaAccess.Exists(imagePath))
            return defaultSource;

        return new Uri(imagePath).AbsoluteUri;
    }

    private static string ResolveLocalSongCoverSource(string? coverPath, string? localPath)
    {
        if (!string.IsNullOrWhiteSpace(coverPath))
        {
            if (LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(coverPath, out _))
                return coverPath;

            if (LocalMediaAccess.Exists(coverPath))
                return new Uri(coverPath).AbsoluteUri;
        }

        return string.IsNullOrWhiteSpace(localPath) || !LocalMediaAccess.Exists(localPath)
            ? DefaultSongCover
            : LocalImageSourceHelper.BuildEmbeddedCoverSource(localPath);
    }

    private static string? LocalPathFromImageSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || !Uri.TryCreate(source, UriKind.Absolute, out var uri) || !uri.IsFile)
            return null;

        return uri.LocalPath;
    }
}
