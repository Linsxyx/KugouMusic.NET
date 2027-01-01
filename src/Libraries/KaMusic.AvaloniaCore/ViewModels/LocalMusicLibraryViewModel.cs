using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using Microsoft.Extensions.Logging;
using ZLinq;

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
    private LocalFolderWatcherService? _folderWatcher;
    private bool _suppressReload;

    public event Action<SongItem>? AudioInfoRequested;
    public event Action? SourceManagerRequested;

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
    public partial bool IsSectionLoading { get; set; }

    [ObservableProperty]
    public partial bool IsScanningProgressVisible { get; set; }

    [ObservableProperty]
    public partial double ScanProgressPercentage { get; set; }

    [ObservableProperty]
    public partial string ScanProgressMessage { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalLibraryHome))]
    [NotifyPropertyChangedFor(nameof(IsShowingDetailOverlay))]
    [NotifyPropertyChangedFor(nameof(IsShowingMultiDiscAlbum))]
    [NotifyPropertyChangedFor(nameof(IsShowingStandardSongDetail))]
    public partial bool IsShowingSongs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalLibraryHome))]
    [NotifyPropertyChangedFor(nameof(IsShowingDetailOverlay))]
    public partial bool IsShowingArtistDetail { get; set; }

    [ObservableProperty]
    public partial LocalDetailKind CurrentDetailKind { get; set; } = LocalDetailKind.None;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalPlaylist))]
    [NotifyPropertyChangedFor(nameof(IsLocalLibraryHome))]
    [NotifyPropertyChangedFor(nameof(CanEditSelectedPlaylist))]
    [NotifyPropertyChangedFor(nameof(CanAddFilesToSelectedPlaylist))]
    [NotifyPropertyChangedFor(nameof(CanRemoveSongFromSelectedPlaylist))]
    public partial PlaylistItem? SelectedPlaylist { get; set; }

    [ObservableProperty]
    public partial SongLocateRequest? PendingSongLocateRequest { get; set; }

    // ─── 全局源筛选（0=全部, 1=本地, 2=Jellyfin） ───
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedGlobalSource))]
    [NotifyPropertyChangedFor(nameof(IsSourceFilterActive))]
    [NotifyPropertyChangedFor(nameof(ActiveSourceFilterBannerText))]
    public partial int SelectedSourceFilterIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedLibrarySection))]
    [NotifyPropertyChangedFor(nameof(IsOverviewSection))]
    [NotifyPropertyChangedFor(nameof(IsAlbumsSection))]
    [NotifyPropertyChangedFor(nameof(IsArtistsSection))]
    [NotifyPropertyChangedFor(nameof(IsSongsSection))]
    [NotifyPropertyChangedFor(nameof(IsFoldersSection))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistsSection))]
    public partial int SelectedSectionIndex { get; set; }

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
    [NotifyPropertyChangedFor(nameof(HasAnyLibraryContent))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibraryState))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyFilterState))]
    [NotifyPropertyChangedFor(nameof(ShowContentArea))]
    public partial int TotalPlaylistCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyLibraryContent))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibraryState))]
    [NotifyPropertyChangedFor(nameof(LibraryStatsSummaryText))]
    public partial int TotalTrackCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryStatsSummaryText))]
    public partial int LocalTrackCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryStatsSummaryText))]
    public partial int JellyfinTrackCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryStatsSummaryText))]
    public partial int TotalAlbumCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryStatsSummaryText))]
    public partial int TotalArtistCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSourceAlerts))]
    public partial int OfflineSourceCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSourceAlerts))]
    public partial int MissingTrackCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFolderPlaylists))]
    [NotifyPropertyChangedFor(nameof(HasAnyLibraryContent))]
    public partial int FolderPlaylistCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasJellyfinPlaylists))]
    [NotifyPropertyChangedFor(nameof(HasAnyLibraryContent))]
    public partial int JellyfinPlaylistCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasManualPlaylists))]
    [NotifyPropertyChangedFor(nameof(HasAnyLibraryContent))]
    public partial int ManualPlaylistCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilteredPlaylists))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyFilterState))]
    [NotifyPropertyChangedFor(nameof(ShowContentArea))]
    public partial int FilteredPlaylistCount { get; set; }

    [ObservableProperty]
    public partial bool EnableFolderWatcher { get; set; }

    [ObservableProperty]
    public partial SongItem? InspectedAudioSong { get; set; }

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

        _suppressReload = true;
        CurrentSortText = GetSortText(SettingsManager.Settings.LocalPlaylistSongSortMode);
        EnableFolderWatcher = SettingsManager.Settings.LocalLibraryEnableFolderWatcher;
        SelectedAlbumViewModeIndex = (int)SettingsManager.Settings.LocalLibraryAlbumViewMode;
        FolderBrowseMode = SettingsManager.Settings.LocalLibraryFolderBrowseMode;
        SelectedSongSortOption = LocalSongSortOption.Find(SettingsManager.Settings.LocalLibrarySongSortField);
        SongSortDescending = SettingsManager.Settings.LocalLibrarySongSortDescending;
        _suppressReload = false;

        if (pageLoadOptions?.DeferInitialLoad != true)
            _ = LoadLocalLibraryAsync();
    }

    // ─── 全局源与导航派生状态 ───
    public LocalSourceFilter SelectedGlobalSource => SelectedSourceFilterIndex switch
    {
        1 => LocalSourceFilter.LocalOnly,
        2 => LocalSourceFilter.JellyfinOnly,
        _ => LocalSourceFilter.All
    };

    public bool IsSourceFilterActive => SelectedGlobalSource != LocalSourceFilter.All;

    public string ActiveSourceFilterBannerText => SelectedGlobalSource switch
    {
        LocalSourceFilter.LocalOnly => "当前仅显示「本地」曲库，Jellyfin 曲目已隐藏",
        LocalSourceFilter.JellyfinOnly => "当前仅显示「Jellyfin」曲库，本地文件已隐藏",
        _ => ""
    };

    public LocalLibrarySection SelectedLibrarySection => (LocalLibrarySection)Math.Clamp(SelectedSectionIndex, 0, 5);
    public bool IsOverviewSection => SelectedLibrarySection == LocalLibrarySection.Overview;
    public bool IsAlbumsSection => SelectedLibrarySection == LocalLibrarySection.Albums;
    public bool IsArtistsSection => SelectedLibrarySection == LocalLibrarySection.Artists;
    public bool IsSongsSection => SelectedLibrarySection == LocalLibrarySection.Songs;
    public bool IsFoldersSection => SelectedLibrarySection == LocalLibrarySection.Folders;
    public bool IsPlaylistsSection => SelectedLibrarySection == LocalLibrarySection.Playlists;

    public bool IsLocalPlaylist => SelectedPlaylist?.Type == PlaylistType.Local;
    public bool IsShowingDetailOverlay => IsShowingSongs || IsShowingArtistDetail;
    public bool IsShowingMultiDiscAlbum => IsShowingSongs && HasMultipleDiscs;
    public bool IsShowingStandardSongDetail => IsShowingSongs && !HasMultipleDiscs;
    public bool IsLocalLibraryHome => !IsShowingSongs && !IsShowingArtistDetail;
    public bool CanEditSelectedPlaylist => CurrentDetailKind == LocalDetailKind.ManualPlaylist && SelectedPlaylist is not null;
    public bool CanAddFilesToSelectedPlaylist => CurrentDetailKind == LocalDetailKind.ManualPlaylist && SelectedPlaylist is not null;
    public bool CanRemoveSongFromSelectedPlaylist => CurrentDetailKind == LocalDetailKind.ManualPlaylist && SelectedPlaylist is not null;

    public bool IsGridViewMode => SelectedViewModeIndex == 0;
    public bool IsListViewMode => SelectedViewModeIndex == 1;
    public bool HasAnyPlaylists => TotalPlaylistCount > 0;
    public bool HasAnyLibraryContent => TotalTrackCount > 0 || TotalPlaylistCount > 0 || FolderPlaylistCount > 0 || JellyfinPlaylistCount > 0;
    public bool HasFilteredPlaylists => FilteredPlaylistCount > 0;
    public bool HasFolderPlaylists => FolderPlaylistCount > 0;
    public bool HasJellyfinPlaylists => JellyfinPlaylistCount > 0;
    public bool HasManualPlaylists => ManualPlaylistCount > 0;
    public bool HasSourceAlerts => OfflineSourceCount > 0 || MissingTrackCount > 0;
    public bool ShowEmptyLibraryState => !IsInitialLoading && !HasAnyLibraryContent;
    public bool ShowEmptyFilterState => !IsInitialLoading && HasAnyPlaylists && !HasFilteredPlaylists;
    public bool ShowContentArea => !IsInitialLoading && HasFilteredPlaylists;

    public string LibraryStatsSummaryText => TotalTrackCount > 0
        ? $"{TotalTrackCount} 首曲目 · {TotalAlbumCount} 张专辑 · {TotalArtistCount} 位歌手"
        : "统一管理本地目录与 Jellyfin 媒体库";

    public override string DisplayName => "本地音乐库";
    public override string Icon => "/Assets/music-folder-8-svgrepo-com.svg";

    public IReadOnlyList<string> SortOptions { get; } = [DefaultSortText, ArtistSortText, AlbumSortText];
    public IReadOnlyList<string> LibrarySortOptions { get; } = [LibrarySortUpdatedText, LibrarySortTracksText, LibrarySortNameText];
    public IReadOnlyList<string> GlobalSourceOptions { get; } = ["全部来源", "仅本地", "仅 Jellyfin"];
    public IReadOnlyList<string> SectionTabs { get; } = ["概览", "专辑", "歌手", "歌曲", "文件夹", "歌单"];
    public IReadOnlyList<string> AzBuckets { get; } =
        ["A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M", "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z", "#"];

    public AvaloniaList<PlaylistItem> LocalLibraryPlaylists { get; } = new();
    public AvaloniaList<PlaylistItem> FilteredPlaylists { get; } = new();
    public AvaloniaList<PlaylistItem> ManualPlaylists { get; } = new();
    public AvaloniaList<SongItem> SelectedPlaylistSongs { get; } = new();

    public void AttachFolderWatcher(LocalFolderWatcherService watcher)
    {
        if (ReferenceEquals(_folderWatcher, watcher))
            return;

        if (_folderWatcher is not null)
            _folderWatcher.SourceRefreshed -= OnWatcherSourceRefreshed;

        _folderWatcher = watcher;
        _folderWatcher.SourceRefreshed += OnWatcherSourceRefreshed;
        _ = _folderWatcher.SetEnabledAsync(EnableFolderWatcher);
    }

    private void OnWatcherSourceRefreshed(object? sender, long sourceId)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = LoadLocalLibraryAsync());
    }

    partial void OnEnableFolderWatcherChanged(bool value)
    {
        if (_suppressReload)
            return;

        if (SettingsManager.Settings.LocalLibraryEnableFolderWatcher != value)
        {
            SettingsManager.Settings.LocalLibraryEnableFolderWatcher = value;
            SettingsManager.Save();
        }

        if (_folderWatcher is not null)
            _ = _folderWatcher.SetEnabledAsync(value);
    }

    partial void OnSelectedSourceFilterIndexChanged(int value)
    {
        if (_suppressReload)
            return;

        ApplyLibraryFilterAndSort();
        _ = ReloadStatsAndCurrentSectionAsync();
    }

    partial void OnSelectedSectionIndexChanged(int value)
    {
        if (_suppressReload)
            return;

        _ = LoadCurrentSectionAsync();
    }

    partial void OnFilterTextChanged(string value)
    {
        if (_suppressReload)
            return;

        ApplyLibraryFilterAndSort();
        if (!string.IsNullOrWhiteSpace(value) && (IsOverviewSection || IsFoldersSection))
        {
            // 在概览/文件夹页输入搜索词时，自动切至歌曲页实时呈现拼音/全库匹配结果，消除死搜索框
            SelectedSectionIndex = (int)LocalLibrarySection.Songs;
            return;
        }

        if (IsAlbumsSection)
            _ = LoadAlbumsAsync();
        else if (IsArtistsSection)
            _ = LoadArtistsAsync();
        else if (IsSongsSection)
            _ = LoadSongsAsync();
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
    private void ResetGlobalSourceFilter()
    {
        SelectedSourceFilterIndex = 0;
    }

    [RelayCommand]
    private void SelectSection(int index)
    {
        if (IsShowingSongs || IsShowingArtistDetail)
            GoBack();

        SelectedSectionIndex = Math.Clamp(index, 0, 5);
    }

    [RelayCommand]
    private void GoBack()
    {
        if (IsShowingSongs && CurrentDetailKind == LocalDetailKind.Album && SelectedArtistDetail is not null)
        {
            // 从歌手详情页点进专辑后，返回应回到歌手详情页
            IsShowingSongs = false;
            SelectedPlaylist = null;
            SelectedAlbum = null;
            HasMultipleDiscs = false;
            SelectedAlbumDiscGroups.Clear();
            PendingSongLocateRequest = null;
            _selectedPlaylistSongsDefaultOrder.Clear();
            SelectedPlaylistSongs.Clear();
            CurrentDetailKind = LocalDetailKind.Artist;
            IsShowingArtistDetail = true;
            OnPropertyChanged(nameof(IsLocalLibraryHome));
            return;
        }

        IsShowingSongs = false;
        IsShowingArtistDetail = false;
        SelectedPlaylist = null;
        SelectedAlbum = null;
        HasMultipleDiscs = false;
        SelectedArtistDetail = null;
        SelectedAlbumDiscGroups.Clear();
        SelectedArtistAlbums.Clear();
        SelectedArtistAppearsOnTracks.Clear();
        PendingSongLocateRequest = null;
        CurrentDetailKind = LocalDetailKind.None;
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
    private void OpenSourceManager()
    {
        SourceManagerRequested?.Invoke();
    }

    [RelayCommand]
    private void ShowTrackAudioInfo(SongItem? song)
    {
        if (song is null)
            return;

        InspectedAudioSong = song;
        AudioInfoRequested?.Invoke(song);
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

    [RelayCommand]
    private void ClearFilter()
    {
        SelectedSourceFilterIndex = 0;
        FilterText = "";
        ClearFocusFilters();
    }

    [RelayCommand]
    private void OpenLocalLibraryHome()
    {
        GoBack();
    }

    [RelayCommand]
    private async Task LoadLocalLibraryAsync()
    {
        var isFirstLoad = TotalTrackCount == 0 && LocalLibraryPlaylists.Count == 0 && LibrarySources.Count == 0;
        if (isFirstLoad)
            IsInitialLoading = true;

        try
        {
            await RefreshStatsAndSourcesInternalAsync();
            await RefreshManualPlaylistsInternalAsync();
            await LoadCurrentSectionAsync();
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

    private async Task ReloadStatsAndCurrentSectionAsync()
    {
        try
        {
            await RefreshStatsAndSourcesInternalAsync();
            await LoadCurrentSectionAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "切换源筛选后刷新曲库视图失败");
        }
    }

    private async Task LoadCurrentSectionAsync()
    {
        IsSectionLoading = true;
        try
        {
            switch (SelectedLibrarySection)
            {
                case LocalLibrarySection.Overview:
                    await LoadOverviewAsync();
                    break;
                case LocalLibrarySection.Albums:
                    await LoadAlbumsAsync();
                    break;
                case LocalLibrarySection.Artists:
                    await LoadArtistsAsync();
                    break;
                case LocalLibrarySection.Songs:
                    await LoadFacetsAsync();
                    await LoadSongsAsync();
                    break;
                case LocalLibrarySection.Folders:
                    await LoadFoldersAsync();
                    break;
                case LocalLibrarySection.Playlists:
                    await RefreshManualPlaylistsInternalAsync();
                    break;
            }
        }
        finally
        {
            IsSectionLoading = false;
        }
    }

    private async Task OpenSearchResultAsync(LocalTrackSearchResult result)
    {
        try
        {
            if (result.PlaylistId > 0)
            {
                var playlistId = result.PlaylistId.ToString();
                var playlist = LocalLibraryPlaylists
                    .AsValueEnumerable()
                    .FirstOrDefault(item => item.Id == playlistId);

                if (playlist is null)
                {
                    await RefreshManualPlaylistsInternalAsync();
                    playlist = LocalLibraryPlaylists
                        .AsValueEnumerable()
                        .FirstOrDefault(item => item.Id == playlistId);
                }

                if (playlist is not null)
                {
                    await OpenPlaylist(playlist);
                    if (IsShowingSongs && SelectedPlaylist == playlist &&
                        SelectedPlaylistSongs.AsValueEnumerable().Any(song => song.LocalTrackId == result.Track.Id))
                    {
                        PendingSongLocateRequest = new SongLocateRequest(result.Track.Id, ++_songLocateSequence);
                        return;
                    }
                }
            }

            // v2 曲库直接定位到「歌曲」视图并搜索/播放
            var song = ToSongItem(result.Track);
            await _playbackCommands.PlayAsync(song);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "打开本地搜索结果失败 playlistId={PlaylistId}, trackId={TrackId}", result.PlaylistId, result.Track.Id);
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

    private void RefreshLibraryDerivedState()
    {
        ManualPlaylistCount = LocalLibraryPlaylists.Count(p => p.IsManualSource);
        TotalPlaylistCount = LocalLibraryPlaylists.Count;
        ApplyLibraryFilterAndSort();
    }

    private void ApplyLibraryFilterAndSort()
    {
        var keyword = FilterText?.Trim() ?? "";

        // 1. v2 自建歌单集合（不受本地/Jellyfin 源筛选隐藏，支持混编跨源歌曲）
        IEnumerable<PlaylistItem> manualQuery = LocalLibraryPlaylists.Where(item => item.IsManualSource);
        if (!string.IsNullOrEmpty(keyword))
            manualQuery = manualQuery.Where(item => item.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        manualQuery = SelectedLibrarySort switch
        {
            LibrarySortTracksText => manualQuery.OrderByDescending(item => item.Count).ThenByDescending(item => item.UpdatedAt),
            LibrarySortNameText => manualQuery.OrderBy(item => item.Name, NaturalStringComparer.OrdinalIgnoreCase),
            _ => manualQuery.OrderByDescending(item => item.UpdatedAt)
        };
        var manualResult = manualQuery.ToArray();
        ManualPlaylists.Clear();
        ManualPlaylists.AddRange(manualResult);

        // 2. 兼容 FilteredPlaylists 视图（保留源过滤语义以兼容旧视图/单测）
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
            LibrarySortNameText => query.OrderBy(item => item.Name, NaturalStringComparer.OrdinalIgnoreCase),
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

    internal static SongItem ToSongItem(LocalTrackItem item)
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
            Singers = item.Artist
                .Split([',', '、', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(artist => new SingerLite { Id = -1, Name = artist })
                .ToList(),
            AlbumName = item.Album,
            AlbumArtist = item.AlbumArtist,
            Year = item.Year,
            Genre = item.Genre,
            TrackNumber = item.TrackNumber,
            DiscNumber = item.DiscNumber,
            DiscSubtitle = item.DiscSubtitle,
            Codec = item.Codec,
            BitrateKbps = item.BitrateKbps,
            SampleRateHz = item.SampleRateHz,
            BitDepth = item.BitDepth,
            Channels = item.Channels,
            FileSize = item.FileSize,
            QualityTier = item.QualityTier,
            ReplayGainTrackDb = item.ReplayGainTrackDb,
            ReplayGainAlbumDb = item.ReplayGainAlbumDb,
            DirectoryPath = item.DirectoryPath,
            SortBucket = item.SortBucket,
            DurationSeconds = item.DurationSeconds,
            LocalSourceType = item.SourceType,
            LocalFilePath = item.LocalPath,
            RemoteUrl = item.RemoteUrl,
            Cover = isJellyfinTrack
                ? string.IsNullOrWhiteSpace(item.CoverPath) ? DefaultSongCover : item.CoverPath
                : ResolveLocalSongCoverSource(item.CoverPath, item.LocalPath)
        };
    }

    private void ApplySongSort()
    {
        IEnumerable<SongItem> sortedSongs = GetSortMode(CurrentSortText) switch
        {
            PlaylistSongSortMode.Artist => _selectedPlaylistSongsDefaultOrder
                .OrderBy(song => song.Singer, NaturalStringComparer.OrdinalIgnoreCase).ToArray(),
            PlaylistSongSortMode.Album => _selectedPlaylistSongsDefaultOrder
                .OrderBy(song => song.AlbumName, NaturalStringComparer.OrdinalIgnoreCase)
                .ThenBy(song => song.DiscNumber)
                .ThenBy(song => song.TrackNumber).ToArray(),
            _ => _selectedPlaylistSongsDefaultOrder
        };

        SelectedPlaylistSongs.Clear();
        SelectedPlaylistSongs.AddRange(sortedSongs);
    }

    private static PlaylistSongSortMode GetSortMode(string? value) => value switch
    {
        ArtistSortText => PlaylistSongSortMode.Artist,
        AlbumSortText => PlaylistSongSortMode.Album,
        _ => PlaylistSongSortMode.Default
    };

    private static string GetSortText(PlaylistSongSortMode mode) => mode switch
    {
        PlaylistSongSortMode.Artist => ArtistSortText,
        PlaylistSongSortMode.Album => AlbumSortText,
        _ => DefaultSortText
    };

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

            if (Uri.TryCreate(coverPath, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == "avares"))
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
