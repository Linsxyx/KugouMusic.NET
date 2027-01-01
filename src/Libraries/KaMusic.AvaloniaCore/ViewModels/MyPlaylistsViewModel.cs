using System;
using System.Collections.Generic;
using System.Globalization;
using ZLinq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using KaMusic.Core.Favorites;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class MyPlaylistsViewModel : PageViewModelBase, IDetailLoadErrorState, IActiveAlbumPage, IDisposable
{
    private const string DefaultSortText = "默认排序";
    private const string ArtistSortText = "按歌手排序";
    private const string AlbumSortText = "按专辑排序";
    private const string DefaultDetailLoadErrorTitle = "歌曲列表加载失败";
    private const string DefaultDetailLoadErrorMessage = "请检查网络连接后重试";
    private const int UserPlaylistPageSize = 100;
    private const int PlaylistSongPageSize = 200;
    private const int MaxUserPlaylistPages = 200;
    private const string DefaultCover = CoverAssets.Playlist;
    private const string DefaultSongCover = CoverAssets.Song;
    private const string LikeCover = CoverAssets.Favorites;

    private readonly ICreatePlaylistDialogService _createPlaylistDialogService;
    private readonly IExternalPlaylistImportService _externalPlaylistImportService;
    private readonly INavigationService _navigationService;
    private readonly IMessenger _messenger;
    private readonly FavoritePlaylistService _favoritePlaylistService;
    private readonly UserCreatedPlaylistCacheService _userCreatedPlaylistCacheService;
    private readonly ILogger<MyPlaylistsViewModel> _logger;
    private readonly AlbumClient _albumClient;
    private readonly PlaylistClient _playlistClient;
    private readonly IKugouToastManager _toastManager;
    private readonly IKugouDialogManager _dialogManager;
    private readonly UserClient _userClient;

    private int _currentPage = 1;
    private CancellationTokenSource? _playlistBackgroundLoadCts;
    private int _playlistLoadVersion;
    private int _libraryLoadVersion;
    private bool _hasMoreSongs = true;
    private bool _isBackgroundLoading;
    [ObservableProperty]
    public partial bool IsImportingExternalPlaylist { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingPlaylists { get; set; }

    private bool _isLikePlaylistLocalMode;
    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool IsShowingSongs { get; set; }

    [ObservableProperty]
    public partial bool HasDetailLoadError { get; set; }

    [ObservableProperty]
    public partial string DetailLoadErrorTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DetailLoadErrorMessage { get; set; } = string.Empty;

    private CancellationTokenSource? _refreshPlaylistsCts;
    private bool _isDisposed;
    private readonly List<SongItem> _selectedPlaylistSongsDefaultOrder = new();

    [ObservableProperty]
    public partial string CurrentSortText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnlinePlaylist))]
    public partial PlaylistItem? SelectedPlaylist { get; set; }

    public MyPlaylistsViewModel(
        UserClient userClient,
        PlaylistClient playlistClient,
        AlbumClient albumClient,
        FavoritePlaylistService favoritePlaylistService,
        UserCreatedPlaylistCacheService userCreatedPlaylistCacheService,
        IKugouToastManager toastManager,
        IKugouDialogManager dialogManager,
        ICreatePlaylistDialogService createPlaylistDialogService,
        IExternalPlaylistImportService externalPlaylistImportService,
        INavigationService navigationService,
        IMessenger messenger,
        ILogger<MyPlaylistsViewModel> logger,
        PageLoadOptions? pageLoadOptions = null)
    {
        _userClient = userClient;
        _playlistClient = playlistClient;
        _albumClient = albumClient;
        _favoritePlaylistService = favoritePlaylistService;
        _userCreatedPlaylistCacheService = userCreatedPlaylistCacheService;
        _toastManager = toastManager;
        _dialogManager = dialogManager;
        _createPlaylistDialogService = createPlaylistDialogService;
        _externalPlaylistImportService = externalPlaylistImportService;
        _navigationService = navigationService;
        _messenger = messenger;
        _logger = logger;
        CurrentSortText = GetSortText(SettingsManager.Settings.UserPlaylistSongSortMode);

        if (pageLoadOptions is not ({ DeferInitialLoad: true } or { DeferOnlinePlaylistsLoad: true }))
            _ = LoadAllPlaylists();

        _messenger.Register<AuthStateChangedEvent>(this, (_, _) => RefreshIfLoaded());
        _messenger.Register<PlaylistCollectionChangedEvent>(this, (_, change) => RefreshIfLoaded(change));
    }

    private void RefreshIfLoaded(PlaylistCollectionChangedEvent? change = null)
    {
        if (_libraryLoadVersion == 0)
        {
            // Add-to-playlist can populate this cache before the library tab has ever opened.
            _userCreatedPlaylistCacheService.Clear();
            return;
        }

        _ = change is null
            ? ReloadPlaylistsAsync(accountChanged: true)
            : SchedulePlaylistsRefreshAsync($"PlaylistCollectionChanged:{change.Kind}", 1500);
    }

    // 标识当前选中的歌单是否为网络歌单
    public bool IsOnlinePlaylist => SelectedPlaylist?.Type == PlaylistType.Online;

    public long ActiveAlbumId =>
        IsShowingSongs &&
        SelectedPlaylist?.Type == PlaylistType.Album &&
        long.TryParse(SelectedPlaylist.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var albumId) &&
        albumId > 0
            ? albumId
            : 0;

    public override string DisplayName => "我的歌单";
    public override string Icon => "/Assets/music-player-svgrepo-com.svg";

    public IReadOnlyList<string> SortOptions { get; } = [DefaultSortText, ArtistSortText, AlbumSortText];

    public AvaloniaList<PlaylistItem> Playlists { get; } = new();

    public AvaloniaList<SongItem> SelectedPlaylistSongs { get; } = new();

    public AvaloniaList<PlaylistItem> Items { get; } = new();

    partial void OnCurrentSortTextChanged(string value)
    {
        if (_isDisposed)
            return;

        if (string.IsNullOrWhiteSpace(value))
        {
            CurrentSortText = GetSortText(SettingsManager.Settings.UserPlaylistSongSortMode);
            return;
        }

        var mode = GetSortMode(value);
        if (SettingsManager.Settings.UserPlaylistSongSortMode != mode)
        {
            SettingsManager.Settings.UserPlaylistSongSortMode = mode;
            SettingsManager.Save();
        }
        ApplySongSort();
    }

    public void ClearDetailLoadError()
    {
        HasDetailLoadError = false;
        DetailLoadErrorTitle = string.Empty;
        DetailLoadErrorMessage = string.Empty;
    }

    internal void SetDetailLoadError(string title, string? message)
    {
        DetailLoadErrorTitle = string.IsNullOrWhiteSpace(title) ? DefaultDetailLoadErrorTitle : title;
        DetailLoadErrorMessage = string.IsNullOrWhiteSpace(message) ? DefaultDetailLoadErrorMessage : message;
        HasDetailLoadError = true;
    }

    private static Task RunOnUiThreadAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    [RelayCommand]
    private void GoBack()
    {
        CancelPlaylistBackgroundLoad();
        ClearDetailLoadError();
        IsShowingSongs = false;
        SelectedPlaylist = null;
        _selectedPlaylistSongsDefaultOrder.Clear();
        SelectedPlaylistSongs.Clear();
    }

    [RelayCommand]
    private Task LoadAllPlaylists() => ReloadPlaylistsAsync(accountChanged: false);

    private async Task ReloadPlaylistsAsync(bool accountChanged)
    {
        if (_isDisposed)
            return;

        var version = Interlocked.Increment(ref _libraryLoadVersion);
        try
        {
            var loggedIn = _userClient.IsLoggedIn();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != _libraryLoadVersion)
                    return;
                IsLoadingPlaylists = loggedIn;
                if (accountChanged || !loggedIn)
                    Items.Clear();
            });
            if (!loggedIn)
            {
                _userCreatedPlaylistCacheService.Clear();
                return;
            }

            var onlinePlaylists = await LoadAllOnlinePlaylistsAsync();
            if (_isDisposed || version != _libraryLoadVersion)
                return;

            if (onlinePlaylists is not null && onlinePlaylists.Status == 1)
            {
                var orderedPlaylists = UserPlaylistDisplayHelper.OrderForDisplay(onlinePlaylists.Playlists).AsValueEnumerable().ToArray();
                _userCreatedPlaylistCacheService.Update(orderedPlaylists.AsValueEnumerable()
                    .Where(item => !string.IsNullOrEmpty(item.ListCreateId) && item.Type == 0)
                    .ToArray());

                var onlineItems = new List<PlaylistItem>();
                for (var index = 0; index < orderedPlaylists.Length; index++)
                {
                    var item = orderedPlaylists[index];
                    var isLikePlaylist = index == 1;
                    if (!string.IsNullOrEmpty(item.ListCreateId) || item.IsCollectedAlbum)
                        onlineItems.Add(new PlaylistItem
                        {
                            Name = item.Name,
                            Id = item.IsCollectedAlbum ? item.AlbumId.ToString() : item.ListCreateId,
                            ListId = item.ListId,
                            Count = item.Count,
                            Type = item.IsCollectedAlbum ? PlaylistType.Album : PlaylistType.Online,
                            UserPlaylistType = item.Type,
                            Cover = string.IsNullOrWhiteSpace(item.Pic)
                                ? isLikePlaylist ? LikeCover : DefaultCover
                                : item.Pic,
                            Subtitle = item.ListCreateUsername,
                            IsLikePlaylist = isLikePlaylist
                        });
                }

                // Keep the current list visible until its replacement is ready, including on slow refreshes.
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (version != _libraryLoadVersion)
                        return;
                    Items.Clear();
                    Items.AddRange(onlineItems);
                });
            }
            else
            {
                _logger.LogError("加载失败,err_code{ErrorCode}", onlinePlaylists?.ErrorCode);
                if (_favoritePlaylistService.TryGetLikePlaylistCache(out var cachedLike))
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (version == _libraryLoadVersion && Items.Count == 0)
                            Items.Add(cachedLike.Playlist);
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载歌单列表失败");
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version == _libraryLoadVersion)
                    IsLoadingPlaylists = false;
            });
        }
    }

    private async Task<UserPlaylistResponse?> LoadAllOnlinePlaylistsAsync()
    {
        UserPlaylistResponse? result = null;

        for (var page = 1; page <= MaxUserPlaylistPages; page++)
        {
            var data = await _userClient.GetPlaylistsAsync(page, UserPlaylistPageSize);
            if (data is null)
                return result;

            result ??= data with { Playlists = new List<UserPlaylistItem>() };

            if (data.Status != 1)
            {
                result.Status = data.Status;
                result.ErrorCode = data.ErrorCode;
                return result;
            }

            if (data.Playlists.Count == 0)
                break;

            result.Playlists.AddRange(data.Playlists);
            result.ListCount = Math.Max(result.ListCount, data.ListCount);

            if (data.ListCount > 0 && result.Playlists.Count >= data.ListCount)
                break;

            if (data.Playlists.Count < UserPlaylistPageSize)
                break;
        }

        return result;
    }

    [RelayCommand]
    private async Task OpenPlaylist(PlaylistItem item)
    {
        if (_isDisposed)
            return;

        if (item.Type == PlaylistType.AddButton) return;

        CancelPlaylistBackgroundLoad();
        ClearDetailLoadError();
        var loadVersion = Interlocked.Increment(ref _playlistLoadVersion);

        SelectedPlaylist = item;
        IsShowingSongs = true;
        _selectedPlaylistSongsDefaultOrder.Clear();
        SelectedPlaylistSongs.Clear();

        _currentPage = 1;
        _hasMoreSongs = true;
        IsLoadingMore = false;
        _isLikePlaylistLocalMode = false;

        if (item.Type == PlaylistType.Online)
        {
            if (IsLikePlaylist(item))
            {
                var loadedLocal = false;
                if (_favoritePlaylistService.TryGetLikePlaylistCache(out var likeCache) && likeCache.Songs.Count > 0)
                {
                    AddSongsInDefaultOrder(likeCache.Songs);
                    _isLikePlaylistLocalMode = true;
                    _hasMoreSongs = false; // 本地快照阶段禁分页，等待远端接管
                    loadedLocal = true;
                    /*_logger.LogInformation("打开“我喜欢”歌单命中本地缓存: source={Source}, songs={SongCount}, updatedAt={UpdatedAt}",
                        likeCache.Source, likeCache.Songs.Count, likeCache.UpdatedAt);*/
                }

                if (loadedLocal)
                {
                    _ = RefreshLikePlaylistAfterOpenAsync(item, hadLocalSnapshot: true, loadVersion);
                }
                else
                {
                    var loaded = await LoadOnlinePlaylistPageAsync(item, 1, replaceExisting: false, loadVersion);
                    if (loaded)
                        StartPlaylistBackgroundLoad(item, loadVersion);
                }
            }
            else
            {
                var loaded = await LoadOnlinePlaylistPageAsync(item, 1, replaceExisting: false, loadVersion);
                if (loaded)
                    StartPlaylistBackgroundLoad(item, loadVersion);
            }
        }
        else if (item.Type == PlaylistType.Album)
        {
            await LoadAlbumSongsAsync();
        }
    }

    [RelayCommand]
    private async Task LoadMore()
    {
        if ((SelectedPlaylist?.Type != PlaylistType.Online && SelectedPlaylist?.Type != PlaylistType.Album) ||
            IsLoadingMore || !_hasMoreSongs ||
            _isLikePlaylistLocalMode ||
            _isBackgroundLoading)
            return;

        _currentPage++;
        if (SelectedPlaylist?.Type == PlaylistType.Album)
            await LoadAlbumSongsAsync();
        else
        {
            var selectedPlaylist = SelectedPlaylist;
            if (selectedPlaylist != null)
                await LoadOnlinePlaylistPageAsync(selectedPlaylist, _currentPage, replaceExisting: false, _playlistLoadVersion);
        }
    }

    private async Task<bool> LoadOnlinePlaylistPageAsync(PlaylistItem playlist, int page, bool replaceExisting, int loadVersion)
    {
        if (_isDisposed)
            return false;

        await RunOnUiThreadAsync(ClearDetailLoadError);
        IsLoadingMore = true;
        try
        {
            var data = await _playlistClient.GetSongsAsync(playlist.Id, page, PlaylistSongPageSize);
            if (!IsCurrentPlaylistLoad(playlist, loadVersion))
                return false;

            if (data is null)
            {
                if (!replaceExisting && page > 1)
                    _currentPage = Math.Max(1, page - 1);

                await RunOnUiThreadAsync(() =>
                {
                    if (IsCurrentPlaylistLoad(playlist, loadVersion))
                        SetDetailLoadError(DefaultDetailLoadErrorTitle, "服务器未返回歌单数据，请稍后重试");
                });
                return false;
            }

            if (data.Status != 1)
            {
                _logger.LogWarning("加载歌单分页失败。 playlistId={PlaylistId}, page={Page}, error={ErrorCode}",
                    playlist.Id, page, data.ErrorCode);
                if (!replaceExisting && page > 1)
                    _currentPage = Math.Max(1, page - 1);

                var errorMessage = data.ErrorCode is > 0
                    ? $"歌单歌曲加载失败（错误码：{data.ErrorCode}）"
                    : DefaultDetailLoadErrorMessage;
                await RunOnUiThreadAsync(() =>
                {
                    if (IsCurrentPlaylistLoad(playlist, loadVersion))
                        SetDetailLoadError(DefaultDetailLoadErrorTitle, errorMessage);
                });
                return false;
            }

            var songs = data.Songs;
            var hasMoreSongs = songs.Count >= PlaylistSongPageSize;

            var songItems = MapPlaylistSongs(songs);
            if (!IsCurrentPlaylistLoad(playlist, loadVersion))
                return false;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentPlaylistLoad(playlist, loadVersion))
                    return;

                ClearDetailLoadError();
                if (replaceExisting)
                {
                    _selectedPlaylistSongsDefaultOrder.Clear();
                    if (songItems.Count > 0)
                        _selectedPlaylistSongsDefaultOrder.AddRange(songItems);
                    ApplySongSort();
                }
                else if (songItems.Count > 0)
                {
                    AddSongsInDefaultOrder(songItems);
                }

                _currentPage = page;
                _hasMoreSongs = hasMoreSongs;
                if (replaceExisting)
                    _isLikePlaylistLocalMode = false;
            });

            return true;
        }
        catch (Exception ex)
        {
            if (!replaceExisting && page > 1)
                _currentPage = Math.Max(1, page - 1);

            _logger.LogWarning(ex, "加载歌单分页异常。 playlistId={PlaylistId}, page={Page}", playlist.Id, page);
            await RunOnUiThreadAsync(() =>
            {
                if (IsCurrentPlaylistLoad(playlist, loadVersion))
                    SetDetailLoadError(DefaultDetailLoadErrorTitle, ex.Message);
            });
            return false;
        }
        finally
        {
            if (loadVersion == _playlistLoadVersion)
                IsLoadingMore = false;
        }
    }

    private List<SongItem> MapPlaylistSongs(IReadOnlyList<PlaylistSong> songs)
    {
        return songs.AsValueEnumerable().Select(s => new SongItem
        {
            Name = s.Name,
            Singer = s.Singers.Count > 0 ? string.Join("、", s.Singers.AsValueEnumerable().Select(x => x.Name).ToArray()) : "未知",
            Hash = s.Hash,
            AlbumId = s.AlbumId,
            AlbumAudioId = s.MixSongId,
            AlbumName = s.Album?.Name ?? "",
            FileId = s.FileId,
            Singers = s.Singers,
            Cover = string.IsNullOrWhiteSpace(s.Cover) ? DefaultSongCover : s.Cover,
            DurationSeconds = s.DurationMs / 1000.0
        }).ToList();
    }

    private void StartPlaylistBackgroundLoad(PlaylistItem playlist, int loadVersion)
    {
        if (_isDisposed || playlist.Type != PlaylistType.Online || !IsCurrentPlaylistLoad(playlist, loadVersion) || !_hasMoreSongs)
            return;

        CancelPlaylistBackgroundLoad();

        var cts = new CancellationTokenSource();
        _playlistBackgroundLoadCts = cts;
        _isBackgroundLoading = true;
        _ = CompletePlaylistInBackgroundAsync(playlist, loadVersion, cts);
    }

    private async Task CompletePlaylistInBackgroundAsync(PlaylistItem playlist, int loadVersion, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested && !_isDisposed && IsCurrentPlaylistLoad(playlist, loadVersion) && _hasMoreSongs)
            {
                var nextPage = _currentPage + 1;
                var loaded = await LoadOnlinePlaylistPageAsync(playlist, nextPage, replaceExisting: false, loadVersion);
                if (!loaded)
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "后台补全歌单失败。 playlistId={PlaylistId}", playlist.Id);
        }
        finally
        {
            if (ReferenceEquals(_playlistBackgroundLoadCts, cts))
            {
                _playlistBackgroundLoadCts = null;
                _isBackgroundLoading = false;
                cts.Dispose();
            }
        }
    }

    private bool IsCurrentPlaylistLoad(PlaylistItem playlist, int loadVersion)
    {
        return !_isDisposed &&
               IsShowingSongs &&
               _playlistLoadVersion == loadVersion &&
               SelectedPlaylist?.Type == playlist.Type &&
               SelectedPlaylist.Id == playlist.Id &&
               SelectedPlaylist.ListId == playlist.ListId;
    }

    private void CancelPlaylistBackgroundLoad()
    {
        var cts = _playlistBackgroundLoadCts;
        _playlistBackgroundLoadCts = null;
        _isBackgroundLoading = false;

        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private async Task LoadAlbumSongsAsync()
    {
        if (SelectedPlaylist == null || SelectedPlaylist.Type != PlaylistType.Album) return;

        var playlist = SelectedPlaylist;
        var version = _playlistLoadVersion;
        ClearDetailLoadError();
        IsLoadingMore = true;
        try
        {
            var response = await _albumClient.GetAlbumSongsPageAsync(playlist.Id, _currentPage, 50);
            if (!IsCurrentPlaylistLoad(playlist, version))
                return;

            if (response.Status is not null and not 1 && (response.Songs == null || response.Songs.Count == 0))
            {
                _logger.LogWarning("加载收藏专辑歌曲失败。 albumId={AlbumId}, page={Page}, error={ErrorCode}",
                    playlist.Id, _currentPage, response.ErrorCode);
                if (_currentPage > 1)
                    _currentPage--;
                var errorMessage = response.ErrorCode is > 0
                    ? $"专辑歌曲加载失败（错误码：{response.ErrorCode}）"
                    : "服务器未返回专辑数据，请稍后重试";
                SetDetailLoadError(DefaultDetailLoadErrorTitle, errorMessage);
                return;
            }

            var songs = response.Songs;
            if (songs == null)
            {
                if (_currentPage > 1)
                    _currentPage--;
                SetDetailLoadError(DefaultDetailLoadErrorTitle, "服务器未返回专辑数据，请稍后重试");
                return;
            }

            if (songs.Count < 50) _hasMoreSongs = false;

            var songItems = songs.AsValueEnumerable().Select(s => new SongItem
            {
                Name = s.Name,
                Singer = s.Singers.Count > 0 ? string.Join("、", s.Singers.AsValueEnumerable().Select(x => x.Name).ToArray()) : "未知",
                Hash = s.Hash,
                AlbumId = s.AlbumId,
                AlbumName = s.AlbumInfo.AlbumName,
                Singers = s.Singers,
                Cover = string.IsNullOrWhiteSpace(s.Cover) ? DefaultSongCover : s.Cover,
                DurationSeconds = s.DurationMs / 1000.0
            }).ToList();

            ClearDetailLoadError();
            if (songItems.Count > 0)
            {
                _selectedPlaylistSongsDefaultOrder.AddRange(songItems);
                ApplySongSort();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载收藏专辑歌曲异常。 albumId={AlbumId}, page={Page}", playlist.Id, _currentPage);
            if (IsCurrentPlaylistLoad(playlist, version))
            {
                if (_currentPage > 1)
                    _currentPage--;
                SetDetailLoadError(DefaultDetailLoadErrorTitle, ex.Message);
            }
        }
        finally
        {
            if (version == _playlistLoadVersion)
                IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task ImportExternalPlaylist()
    {
        if (IsImportingExternalPlaylist)
            return;

        var link = await _createPlaylistDialogService.PromptTextAsync(
            "导入其他平台歌单",
            "请输入网易云或QQ音乐歌单分享链接",
            confirmText: "下一步");

        if (string.IsNullOrWhiteSpace(link))
            return;

        IsImportingExternalPlaylist = true;
        try
        {
            var parseResult = await _externalPlaylistImportService.ParseAndLoadAsync(link);
            if (!parseResult.Success)
            {
                _toastManager.CreateToast()
                    .OfType(NotificationType.Error)
                    .WithTitle("解析失败")
                    .WithContent(parseResult.ErrorMessage)
                    .Dismiss().After(TimeSpan.FromSeconds(4))
                    .Dismiss().ByClicking()
                    .Queue();
                return;
            }

            var targetName = await _createPlaylistDialogService.PromptPlaylistNameAsync(parseResult.SourcePlaylistName);
            if (string.IsNullOrWhiteSpace(targetName))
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
                .WithTitle("正在导入歌单...")
                .WithContent(progressContent)
                .Queue();

            var progressReporter = new Progress<ExternalPlaylistImportProgress>(p =>
            {
                progressBar.Value = p.Percentage;
                progressText.Text = p.Message;
            });

            ExternalPlaylistImportResult importResult;
            try
            {
                importResult = await _externalPlaylistImportService.ImportToKugouAsync(
                    parseResult,
                    targetName,
                    progressReporter);
            }
            finally
            {
                _toastManager.Dismiss(progressToast);
            }

            if (!importResult.Success)
            {
                _toastManager.CreateToast()
                    .OfType(NotificationType.Error)
                    .WithTitle("导入失败")
                    .WithContent(importResult.ErrorMessage)
                    .Dismiss().After(TimeSpan.FromSeconds(4))
                    .Dismiss().ByClicking()
                    .Queue();
                return;
            }

            _messenger.Send(new PlaylistCollectionChangedEvent(PlaylistChangeKind.FullRefreshRequired));

            var preview = string.Join("、", importResult.FailedNames.AsValueEnumerable().Take(10).ToArray());
            var summary =
                $"来源：{parseResult.SourcePlatform}\n总计 {importResult.Total} 首，匹配 {importResult.Matched} 首，成功导入 {importResult.Imported} 首。";
            if (importResult.FailedNames.Count > 0)
                summary += $"\n未命中 {importResult.FailedNames.Count} 首：{preview}";
            else if (importResult.Matched == 0)
                summary += "\n未匹配到可导入歌曲。";

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("导入完成")
                .WithContent(summary)
                .Dismiss().After(TimeSpan.FromSeconds(6))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入其他平台歌单时发生异常");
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
            IsImportingExternalPlaylist = false;
        }
    }

    [RelayCommand]
    private async Task CreateOnlinePlaylist(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            var result = await _playlistClient.CreatePlaylistAsync(name);
            if (result != null)
            {
                _messenger.Send(new PlaylistCollectionChangedEvent(PlaylistChangeKind.Created));
                _toastManager.CreateToast()
                    .OfType(NotificationType.Success)
                    .WithTitle("创建成功")
                    .WithContent($"已创建歌单「{name}」")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
            }
        }
        catch (Exception ex)
        {
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("创建失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private async Task ShowCreatePlaylistDialog()
    {
        var name = await _createPlaylistDialogService.PromptPlaylistNameAsync();
        if (!string.IsNullOrWhiteSpace(name))
            await CreateOnlinePlaylistCommand.ExecuteAsync(name);
    }

    [RelayCommand]
    private async Task DeleteOnlinePlaylist(PlaylistItem? item)
    {
        if (_isDisposed || item == null || (item.Type != PlaylistType.Online && item.Type != PlaylistType.Album)) return;

        var isAlbum = item.Type == PlaylistType.Album;
        var confirmed = await _dialogManager.ConfirmDestructiveAsync(
            isAlbum ? "取消收藏专辑？" : "删除歌单？",
            isAlbum
                ? $"确定要取消收藏专辑「{item.Name}」吗？"
                : $"确定要删除歌单「{item.Name}」吗？删除后将无法恢复。",
            isAlbum ? "取消收藏" : "删除歌单");
        if (!confirmed || _isDisposed) return;

        try
        {
            var result = await _playlistClient.DeletePlaylistAsync(item.ListId.ToString());
            if (result != null)
            {
                var removed = RemoveOnlinePlaylistLocally(item);
                _logger.LogInformation("移除收藏项后本地移除结果: removed={Removed}, type={Type}, listId={ListId}, id={Id}",
                    removed, item.Type, item.ListId, item.Id);
                _ = SchedulePlaylistsRefreshAsync("DeleteOnlinePlaylist", 1500);

                var successTitle = item.Type == PlaylistType.Album ? "取消收藏成功" : "删除成功";
                var successContent = item.Type == PlaylistType.Album
                    ? $"已取消收藏专辑「{item.Name}」"
                    : $"已删除歌单「{item.Name}」";

                _toastManager.CreateToast()
                    .OfType(NotificationType.Success)
                    .WithTitle(successTitle)
                    .WithContent(successContent)
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
            }
        }
        catch (Exception ex)
        {
            var failTitle = item.Type == PlaylistType.Album ? "取消收藏失败" : "删除失败";
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle(failTitle)
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    private bool RemoveOnlinePlaylistLocally(PlaylistItem item)
    {
        var target = Items.AsValueEnumerable().FirstOrDefault(x =>
            (x.Type == PlaylistType.Online || x.Type == PlaylistType.Album) &&
            (x.ListId == item.ListId || (!string.IsNullOrEmpty(item.Id) && x.Id == item.Id)));

        if (target == null)
            return false;

        Items.Remove(target);
        if (SelectedPlaylist != null &&
            (SelectedPlaylist.ListId == target.ListId || SelectedPlaylist.Id == target.Id))
        {
            CancelPlaylistBackgroundLoad();
            ClearDetailLoadError();
            SelectedPlaylist = null;
            _selectedPlaylistSongsDefaultOrder.Clear();
            SelectedPlaylistSongs.Clear();
            IsShowingSongs = false;
            _navigationService.GoBack();
        }

        return true;
    }

    private async Task SchedulePlaylistsRefreshAsync(string reason, int delayMs)
    {
        if (_isDisposed)
            return;

        _refreshPlaylistsCts?.Cancel();
        _refreshPlaylistsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _refreshPlaylistsCts = cts;

        try
        {
            await Task.Delay(delayMs, cts.Token);
            if (cts.IsCancellationRequested || _isDisposed) return;
            await LoadAllPlaylists();
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("取消歌单刷新: reason={Reason}", reason);
        }
    }

    [RelayCommand]
    private async Task RemoveSongFromPlaylist(SongItem? song)
    {
        var playlist = SelectedPlaylist;
        if (_isDisposed || song == null || playlist?.Type != PlaylistType.Online) return;

        var confirmed = await _dialogManager.ConfirmDestructiveAsync(
            "从歌单移除歌曲？",
            $"确定要从歌单「{playlist.Name}」中移除「{song.Name}」吗？",
            "移除");
        if (!confirmed || _isDisposed) return;

        try
        {
            var result =
                await _playlistClient.RemoveSongsAsync(playlist.ListId.ToString(), new[] { song.FileId });
            if (result != null)
            {
                if (ReferenceEquals(SelectedPlaylist, playlist) || SelectedPlaylist?.ListId == playlist.ListId)
                {
                    _selectedPlaylistSongsDefaultOrder.Remove(song);
                    SelectedPlaylistSongs.Remove(song);
                }
                // 更新歌单歌曲数量
                if (playlist.Count > 0)
                    playlist.Count--;

                _toastManager.CreateToast()
                    .OfType(NotificationType.Success)
                    .WithTitle("移除成功")
                    .WithContent($"已从歌单移除「{song.Name}」")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
            }
        }
        catch (Exception ex)
        {
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("移除失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    private async Task RefreshLikePlaylistAfterOpenAsync(PlaylistItem openedItem, bool hadLocalSnapshot, int loadVersion)
    {
        try
        {
            if (_isDisposed || !IsCurrentPlaylistLoad(openedItem, loadVersion))
                return;

            await _favoritePlaylistService.LoadLikeListAsync();
            if (!IsCurrentPlaylistLoad(openedItem, loadVersion))
                return;

            var firstPage = await _playlistClient.GetSongsAsync(openedItem.Id, 1, PlaylistSongPageSize);
            if (_isDisposed || !IsCurrentPlaylistLoad(openedItem, loadVersion))
                return;

            if (firstPage is null || firstPage.Status != 1)
            {
                _logger.LogWarning("打开“我喜欢”后远端接管失败，保留本地列表。 err_code={ErrorCode}, hadLocalSnapshot={HadLocalSnapshot}",
                    firstPage?.ErrorCode, hadLocalSnapshot);
                return;
            }

            var remoteSongs = firstPage.Songs ?? new List<PlaylistSong>();
            var songItems = MapPlaylistSongs(remoteSongs);
            var hasMoreSongs = remoteSongs.Count >= PlaylistSongPageSize;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentPlaylistLoad(openedItem, loadVersion) || SelectedPlaylist == null || !IsLikePlaylist(SelectedPlaylist))
                    return;

                _selectedPlaylistSongsDefaultOrder.Clear();
                _selectedPlaylistSongsDefaultOrder.AddRange(songItems);
                ApplySongSort();
                _currentPage = 1;
                _hasMoreSongs = hasMoreSongs;
                _isLikePlaylistLocalMode = false;
            });

            if (hasMoreSongs)
                StartPlaylistBackgroundLoad(openedItem, loadVersion);

            /*_logger.LogInformation("打开“我喜欢”后远端分页接管成功: songs={SongCount}, hasMore={HasMore}",
                songItems.Count, _hasMoreSongs);*/
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开“我喜欢”后后台刷新失败，保留本地数据。");
        }
    }

    private static bool IsLikePlaylist(PlaylistItem item)
    {
        return item.IsLikePlaylist || item.ListId == 2 || string.Equals(item.Name, "我喜欢", StringComparison.OrdinalIgnoreCase);
    }

    private void AddSongsInDefaultOrder(IEnumerable<SongItem> songs)
    {
        var items = songs as IReadOnlyCollection<SongItem> ?? new List<SongItem>(songs);
        if (items.Count == 0)
            return;

        _selectedPlaylistSongsDefaultOrder.AddRange(items);
        if (GetSortMode(CurrentSortText) == PlaylistSongSortMode.Default)
            SelectedPlaylistSongs.AddRange(items);
        else
            ApplySongSort();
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

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        CancelPlaylistBackgroundLoad();
        _refreshPlaylistsCts?.Cancel();
        _refreshPlaylistsCts?.Dispose();
        _refreshPlaylistsCts = null;
        _messenger.UnregisterAll(this);
        GC.SuppressFinalize(this);
    }

}
