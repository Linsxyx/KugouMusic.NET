using System;
using System.Collections.Generic;
using System.IO;
using ZLinq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services;

public sealed record PlaylistProgress(string Title, string Message);

public partial class FavoritePlaylistService(
    UserClient userClient,
    PlaylistClient playlistClient,
    KgSessionManager sessionManager,
    UserCreatedPlaylistCacheService userCreatedPlaylistCacheService,
    IKugouToastManager toastManager,
    IKugouDialogManager dialogManager,
    IUiDispatcherService uiDispatcher,
    ILogger<FavoritePlaylistService> logger)
{
    private const string LikeListIdForAction = "2";
    private const int CacheSchemaVersion = 2;
    private const string StoreScope = "favorite_like_cache";
    private const int AddToPlaylistDialogPageSize = 100;
    private const int MaxUserPlaylistPages = 200;
    private static readonly TimeSpan LoadPlaylistDialogTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AddSongToPlaylistTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan AddSongsToMultiplePlaylistsTimeout = TimeSpan.FromSeconds(20);
    private readonly Dictionary<string, int> _hashToFileId = new();
    private readonly SemaphoreSlim _addToPlaylistDialogLock = new(1, 1);
    private readonly SemaphoreSlim _likeCacheLoadLock = new(1, 1);
    private readonly Lock _likeCacheStateLock = new();
    private readonly HashSet<string> _likedHashes = [];
    private bool _hasLoggedFirstLikeCacheSuccess;
    private string _likeListIdForAction = LikeListIdForAction;

    private LikeCacheFileModel? _latestCache;
    private int _likeCacheLoadAttemptCount;
    private long _likeCacheMutationVersion;
    private bool _loadedFromLocalCache;

    private string? _activeUserId;
    private long _accountGeneration;
    private readonly Dictionary<string, ToggleGate> _toggleGates = new();
    internal TimeSpan UnlikeRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly record struct AccountContext(string UserId, long Generation);

    private sealed class ToggleGate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int References;
        public (long Generation, bool Liked)? LastChange;
    }

    private AccountContext EnsureAccountContextLocked()
    {
        var userId = GetCurrentUserId();
        if (_activeUserId != userId)
        {
            _likedHashes.Clear();
            _hashToFileId.Clear();
            _latestCache = null;
            _loadedFromLocalCache = false;
            _likeListIdForAction = LikeListIdForAction;
            _accountGeneration++;
            _likeCacheMutationVersion++;
            _activeUserId = userId;
        }

        return new AccountContext(userId, _accountGeneration);
    }

    private AccountContext CaptureAccount()
    {
        lock (_likeCacheStateLock)
            return EnsureAccountContextLocked();
    }

    public Task LoadLikeListAsync() => LoadLikeListAsync(CaptureAccount());

    private async Task<bool> LoadLikeListAsync(AccountContext account, string? addedHash = null)
    {
        var attempt = Interlocked.Increment(ref _likeCacheLoadAttemptCount);
        var isFirstAttempt = attempt == 1;
        if (isFirstAttempt)
            logger.LogInformation("开始首次加载“我喜欢”缓存。");

        await _likeCacheLoadLock.WaitAsync();
        try
        {
            long refreshStartVersion;
            lock (_likeCacheStateLock)
            {
                if (EnsureAccountContextLocked() != account ||
                    (addedHash != null && !_likedHashes.Contains(addedHash)))
                    return false;

                // 本地优先：先让红心和列表可用，不阻塞后续远端刷新。
                if (LoadLocalCacheLocked(account) && isFirstAttempt)
                {
                    _hasLoggedFirstLikeCacheSuccess = true;
                    logger.LogInformation(
                        "我喜欢缓存本地命中秒开: source=local cache_hit=true songs={SongCount} hashes={HashCount} fileIds={FileIdCount} updatedAt={UpdatedAt}",
                        _latestCache!.Items.Count, _likedHashes.Count, _hashToFileId.Count, _latestCache.UpdatedAt);
                }

                if (EnsureAccountContextLocked() != account)
                    return false;
                refreshStartVersion = _likeCacheMutationVersion;
            }

            var playlists = await userClient.GetPlaylistsAsync();
            if (playlists is null || playlists.Status != 1)
            {
                logger.LogWarning(
                    "我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=playlist_list_error remote_err_code={ErrorCode}",
                    HasLikeCache(),
                    playlists?.ErrorCode);
                return false;
            }

            if (playlists.Playlists.Count < 1)
            {
                logger.LogWarning("我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=no_playlists",
                    HasLikeCache());
                return false;
            }

            var likePlaylist = ResolveLikePlaylist(playlists.Playlists);
            if (likePlaylist == null)
            {
                logger.LogWarning(
                    "我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=like_playlist_not_found",
                    HasLikeCache());
                return false;
            }

            if (CaptureAccount() != account)
                return false;

            if (string.IsNullOrWhiteSpace(likePlaylist.ListCreateId))
            {
                logger.LogWarning(
                    "我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=like_playlist_missing_create_id",
                    HasLikeCache());
                return false;
            }

            var data = await playlistClient.GetSongsAsync(likePlaylist.ListCreateId, pageSize: 1000);
            if (data is null)
            {
                logger.LogWarning("我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=response_null",
                    HasLikeCache());
                return false;
            }

            if (data.Status != 1)
            {
                logger.LogWarning(
                    "我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=remote_error remote_err_code={ErrorCode} status={Status}",
                    HasLikeCache(),
                    data.ErrorCode,
                    data.Status);
                return false;
            }

            var songs = data.Songs ?? new List<PlaylistSong>();
            // 服务端单页上限 300，大歌单需翻页补齐
            for (var page = 2; songs.Count < data.Count; page++)
            {
                if (CaptureAccount() != account)
                    return false;
                var next = await playlistClient.GetSongsAsync(likePlaylist.ListCreateId, page, 300);
                if (next?.Status != 1 || next.Songs is not { Count: > 0 } pageSongs) return false;
                songs.AddRange(pageSongs);
            }
            var remoteCache = BuildCacheModelFromRemote(account.UserId, likePlaylist, songs);
            LikeCacheStateCounts remoteCounts;
            lock (_likeCacheStateLock)
            {
                if (EnsureAccountContextLocked() != account)
                    return false;
                if (_likeCacheMutationVersion != refreshStartVersion)
                {
                    logger.LogInformation(
                        "跳过过期的我喜欢远端刷新: source=remote refresh_version={RefreshVersion} current_version={CurrentVersion}",
                        refreshStartVersion,
                        _likeCacheMutationVersion);
                    return false;
                }

                ApplyCacheToMemory(remoteCache, "remote");
                SaveLikeCacheToDisk(account, remoteCache);
                remoteCounts = GetLikeCacheStateCounts();
            }

            if (isFirstAttempt || !_hasLoggedFirstLikeCacheSuccess)
            {
                _hasLoggedFirstLikeCacheSuccess = true;
                logger.LogInformation(
                    "我喜欢远端刷新成功: source=remote songs={SongCount} hashes={HashCount} fileIds={FileIdCount}",
                    songs.Count, remoteCounts.HashCount, remoteCounts.FileIdCount);
            }
            else
            {
                logger.LogDebug("我喜欢远端刷新成功: source=remote songs={SongCount} hashes={HashCount} fileIds={FileIdCount}",
                    songs.Count, remoteCounts.HashCount, remoteCounts.FileIdCount);
            }
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载我喜欢缓存异常。");
            return false;
        }
        finally
        {
            _likeCacheLoadLock.Release();
        }
    }

    private bool LoadLocalCacheLocked(AccountContext account)
    {
        if (_loadedFromLocalCache || _latestCache != null ||
            !TryLoadLikeCacheFromDisk(account, out var cache) || EnsureAccountContextLocked() != account)
            return false;

        ApplyCacheToMemory(cache!, "local");
        _loadedFromLocalCache = true;
        return true;
    }

    public bool TryGetLikePlaylistCache(out LikePlaylistCacheSnapshot snapshot)
    {
        lock (_likeCacheStateLock)
        {
            LoadLocalCacheLocked(EnsureAccountContextLocked());
            snapshot = _latestCache == null ? new LikePlaylistCacheSnapshot() : ToSnapshot(_latestCache);
            return snapshot.Songs.Count > 0;
        }
    }

    public bool IsLiked(string hash)
    {
        var normalizedHash = NormalizeHash(hash);
        if (normalizedHash.Length == 0)
            return false;

        lock (_likeCacheStateLock)
        {
            EnsureAccountContextLocked();
            return _likedHashes.Contains(normalizedHash);
        }
    }

    public async Task<bool> ToggleLikeAsync(SongItem song, bool currentIsLiked)
    {
        var hash = NormalizeHash(song.Hash);
        if (hash.Length == 0)
            return currentIsLiked;

        AccountContext account;
        ToggleGate gate;
        lock (_likeCacheStateLock)
        {
            account = EnsureAccountContextLocked();
            if (!_toggleGates.TryGetValue(hash, out gate!))
                _toggleGates.Add(hash, gate = new ToggleGate());
            gate.References++;
        }

        await gate.Semaphore.WaitAsync();
        try
        {
            string likeListId;
            int fileId;
            lock (_likeCacheStateLock)
            {
                if (EnsureAccountContextLocked() != account)
                    return _likedHashes.Contains(hash);

                LoadLocalCacheLocked(account);
                if (EnsureAccountContextLocked() != account)
                    return _likedHashes.Contains(hash);

                // 排队期间若同一账号的上一次操作已达到目标状态，跳过重复请求。
                if (gate.LastChange == (account.Generation, !currentIsLiked) &&
                    _likedHashes.Contains(hash) == !currentIsLiked)
                    return !currentIsLiked;

                likeListId = _likeListIdForAction;
                _hashToFileId.TryGetValue(hash, out fileId);
            }

            if (currentIsLiked)
            {
                for (var attempt = 0; fileId == 0 && attempt < 2; attempt++)
                {
                    if (attempt > 0)
                        await Task.Delay(UnlikeRetryDelay);

                    var refreshed = await LoadLikeListAsync(account);
                    lock (_likeCacheStateLock)
                    {
                        if (EnsureAccountContextLocked() != account)
                            return _likedHashes.Contains(hash);

                        likeListId = _likeListIdForAction;
                        if (!_hashToFileId.TryGetValue(hash, out fileId) && !_likedHashes.Contains(hash))
                            return !refreshed; // 刷新失败不能当作远端已取消收藏。
                    }
                }

                if (fileId == 0)
                    return true;

                var result = await playlistClient.RemoveSongsAsync(likeListId, new List<long> { fileId });
                lock (_likeCacheStateLock)
                {
                    if (EnsureAccountContextLocked() != account)
                        return _likedHashes.Contains(hash);
                    if (result?.Status != 1)
                        return true;

                    gate.LastChange = (account.Generation, false);
                    _likedHashes.Remove(hash);
                    _hashToFileId.Remove(hash);
                    _likeCacheMutationVersion++;
                    PersistCurrentLikeCacheSnapshot(account);
                    return false;
                }
            }

            var songList = new List<(string Name, string Hash, string AlbumId, string MixSongId)>
            {
                (song.Name, song.Hash, song.AlbumId, "0")
            };
            var added = await playlistClient.AddSongsAsync(likeListId, songList);
            lock (_likeCacheStateLock)
            {
                if (EnsureAccountContextLocked() != account)
                    return _likedHashes.Contains(hash);
                if (added?.Status != 1)
                    return false;

                gate.LastChange = (account.Generation, true);
                _likedHashes.Add(hash);
                UpsertSongInCache(song);
                _likeCacheMutationVersion++;
                PersistCurrentLikeCacheSnapshot(account);
            }

            ScheduleLikeRefresh(account, hash);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "操作收藏失败");
            return currentIsLiked;
        }
        finally
        {
            gate.Semaphore.Release();
            lock (_likeCacheStateLock)
            {
                if (--gate.References == 0)
                {
                    _toggleGates.Remove(hash);
                    gate.Semaphore.Dispose();
                }
            }
        }
    }

    private void ScheduleLikeRefresh(AccountContext account, string? addedHash = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3000);
                await LoadLikeListAsync(account, addedHash);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "收藏成功后刷新喜欢列表失败");
            }
        });
    }

    public async Task ShowAddToPlaylistDialogAsync(SongItem song)
    {
        if (!await _addToPlaylistDialogLock.WaitAsync(0))
        {
            ShowToast(NotificationType.Information, "请稍候", "歌单列表正在加载中...");
            return;
        }

        try
        {
            var onlinePlaylists = await EnsureOnlinePlaylistsLoadedAsync();

            if (onlinePlaylists.Count == 0)
            {
                ShowToast(NotificationType.Warning, "提示", "请先创建歌单");
                return;
            }

            var dialogViewModel = new AddToPlaylistDialogViewModel(
                song.Name,
                song.Singer,
                song.Cover,
                onlinePlaylists.AsValueEnumerable().Select(AddToPlaylistDialogViewModel.ToPlaylistDialogItem).ToArray(),
                async selectedPlaylist =>
                {
                    DismissDialog();
                    await AddSongToPlaylistInnerAsync(song, selectedPlaylist.ListId, selectedPlaylist.Name);
                },
                DismissDialog);

            ShowDialog(dialogViewModel);
        }
        catch (TimeoutException ex)
        {
            DismissDialog();
            logger.LogWarning(ex, "获取歌单列表超时");
            ShowToast(NotificationType.Error, "加载超时", ex.Message);
        }
        catch (Exception ex)
        {
            DismissDialog();
            logger.LogError(ex, "获取歌单列表失败");
            ShowToast(NotificationType.Error, "加载失败", ex.Message);
        }
        finally
        {
            _addToPlaylistDialogLock.Release();
        }
    }

    public Task ShowSongBatchActionDialogAsync(
        IReadOnlyList<SongItem> songs,
        IPlaybackCommands playbackCommands,
        bool allowAddToPlaylist = true)
    {
        if (songs.Count == 0)
        {
            ShowToast(NotificationType.Warning, "没有可操作的歌曲", "当前详情页还没有已加载的歌曲。");
            return Task.CompletedTask;
        }

        var dialogViewModel = new SongBatchActionDialogViewModel(
            songs,
            allowAddToPlaylist,
            selectedSongs =>
            {
                DismissDialog();
                playbackCommands.AddToQueue(selectedSongs.AsValueEnumerable().ToList());
                return Task.CompletedTask;
            },
            async selectedSongs =>
            {
                DismissDialog();
                await ShowMultiPlaylistSelectionDialogAsync(selectedSongs);
            },
            selectedSongs =>
            {
                DismissDialog();
                return playbackCommands.ReplaceQueueAsync(
                    selectedSongs.AsValueEnumerable().ToList(),
                    selectedSongs[0]);
            },
            DismissDialog);

        ShowDialog(dialogViewModel);

        return Task.CompletedTask;
    }

    private async Task ShowMultiPlaylistSelectionDialogAsync(IReadOnlyList<SongItem> songs)
    {
        if (!await _addToPlaylistDialogLock.WaitAsync(0))
        {
            ShowToast(NotificationType.Information, "请稍候", "歌单列表正在加载中...");
            return;
        }

        try
        {
            var onlinePlaylists = await EnsureOnlinePlaylistsLoadedAsync();
            if (onlinePlaylists.Count == 0)
            {
                ShowToast(NotificationType.Warning, "提示", "请先创建歌单");
                return;
            }

            var dialogViewModel = new MultiPlaylistSelectionDialogViewModel(
                songs.Count,
                onlinePlaylists.AsValueEnumerable().Select(AddToPlaylistDialogViewModel.ToPlaylistDialogItem).ToArray(),
                async selectedPlaylists =>
                {
                    DismissDialog();
                    await AddSongsToMultiplePlaylistsInnerAsync(songs, selectedPlaylists);
                },
                DismissDialog);

            ShowDialog(dialogViewModel);
        }
        catch (TimeoutException ex)
        {
            DismissDialog();
            logger.LogWarning(ex, "获取歌单列表超时");
            ShowToast(NotificationType.Error, "加载超时", ex.Message);
        }
        catch (Exception ex)
        {
            DismissDialog();
            logger.LogError(ex, "获取歌单列表失败");
            ShowToast(NotificationType.Error, "加载失败", ex.Message);
        }
        finally
        {
            _addToPlaylistDialogLock.Release();
        }
    }

    private async Task<IReadOnlyList<UserPlaylistItem>> EnsureOnlinePlaylistsLoadedAsync()
    {
        var onlinePlaylists = userCreatedPlaylistCacheService.GetSnapshot();
        if (onlinePlaylists.Count > 0)
            return onlinePlaylists;

        ShowProgressDialog("加载歌单", "正在获取你的歌单列表...");

        try
        {
            var playlists = await WaitWithTimeoutAsync(
                LoadAllCreatedPlaylistsAsync(),
                LoadPlaylistDialogTimeout,
                "加载歌单超时，请检查网络后重试。");

            if (playlists is null)
            {
                logger.LogError("获取歌单列表失败");
                ShowToast(NotificationType.Error, "加载失败", "歌单列表获取失败，请稍后再试。");
                return [];
            }

            onlinePlaylists = playlists;
            userCreatedPlaylistCacheService.Update(onlinePlaylists);
            return onlinePlaylists;
        }
        finally
        {
            DismissDialog();
        }
    }

    private async Task<IReadOnlyList<UserPlaylistItem>?> LoadAllCreatedPlaylistsAsync()
    {
        var allPlaylists = new List<UserPlaylistItem>();

        for (var page = 1; page <= MaxUserPlaylistPages; page++)
        {
            var response = await userClient.GetPlaylistsAsync(page, AddToPlaylistDialogPageSize);
            if (response is null)
                return null;

            if (response.Status != 1)
            {
                if (response.ErrorCode == 30227) {
                    ShowToast(NotificationType.Error,"歌单未初始化","请下载并登录酷狗音乐APP以初始化歌单信息。");
                    return [];
                }
                logger.LogError("获取歌单列表失败 err_code={ErrorCode}, page={Page}", response.ErrorCode, page);
                return null;
            }

            if (response.Playlists.Count == 0)
                break;

            allPlaylists.AddRange(response.Playlists.AsValueEnumerable()
                .Where(p => !string.IsNullOrEmpty(p.ListCreateId) && p.Type == 0)
                .ToArray());

            if (response.ListCount > 0 && allPlaylists.Count >= response.ListCount)
                break;

            if (response.Playlists.Count < AddToPlaylistDialogPageSize)
                break;
        }

        return UserPlaylistDisplayHelper.OrderForDisplay(allPlaylists).AsValueEnumerable()
            .Where(item => !string.IsNullOrEmpty(item.ListCreateId) && item.Type == 0)
            .ToArray();
    }

    private async Task AddSongsToMultiplePlaylistsInnerAsync(
        IReadOnlyList<SongItem> songs,
        IReadOnlyList<PlaylistDialogPlaylistItemViewModel> selectedPlaylists)
    {
        if (songs.Count == 0 || selectedPlaylists.Count == 0)
            return;

        var songPayload = BuildSongPayload(songs);
        if (songPayload.Count == 0)
        {
            ShowToast(NotificationType.Warning, "没有可添加的歌曲", "选中的歌曲缺少必要的在线标识。");
            return;
        }

        var successPlaylists = new List<string>();
        var failedPlaylists = new List<string>();
        var likePlaylistUpdated = false;
        var account = CaptureAccount();

        try
        {
            ShowProgressDialog("正在添加", $"准备将 {songPayload.Count} 首歌曲加入 {selectedPlaylists.Count} 个歌单...");

            foreach (var playlist in selectedPlaylists)
            {
                if (CaptureAccount() != account)
                    return;
                var result = await WaitWithTimeoutAsync(
                    playlistClient.AddSongsAsync(playlist.ListId, songPayload),
                    AddSongsToMultiplePlaylistsTimeout,
                    $"添加到「{playlist.Name}」超时，请稍后重试。");

                if (result?.Status == 1)
                {
                    successPlaylists.Add(playlist.Name);
                    if (UpdateLikeCacheAfterBatchAdd(account, playlist.ListId, songs))
                        likePlaylistUpdated = true;
                }
                else
                {
                    failedPlaylists.Add(playlist.Name);
                }
            }
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "批量添加歌曲到歌单超时");
            ShowToast(NotificationType.Error, "添加超时", ex.Message);
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "批量添加歌曲到歌单失败");
            ShowToast(NotificationType.Error, "添加失败", ex.Message);
            return;
        }
        finally
        {
            DismissDialog();
        }

        if (likePlaylistUpdated)
            ScheduleLikeRefresh(account);

        if (successPlaylists.Count == selectedPlaylists.Count)
        {
            ShowToast(NotificationType.Success, "添加成功", $"已添加到 {successPlaylists.Count} 个歌单");
            return;
        }

        if (successPlaylists.Count > 0)
        {
            ShowToast(
                NotificationType.Warning,
                "部分成功",
                $"成功 {successPlaylists.Count} 个，失败 {failedPlaylists.Count} 个");
            return;
        }

        ShowToast(NotificationType.Error, "添加失败", $"未能添加到 {failedPlaylists.Count} 个歌单");
    }

    private void UpsertSongInCache(SongItem song)
    {
        var normalizedHash = NormalizeHash(song.Hash);
        if (normalizedHash.Length == 0)
            return;

        lock (_likeCacheStateLock)
        {
            var cache = EnsureCacheForCurrentUser();
            var existing = cache.Items.AsValueEnumerable()
                .FirstOrDefault(x => NormalizeHash(x.Hash) == normalizedHash);
            if (existing != null)
            {
                existing.Name = string.IsNullOrWhiteSpace(song.Name) ? existing.Name : song.Name;
                existing.Singer = string.IsNullOrWhiteSpace(song.Singer) ? existing.Singer : song.Singer;
                existing.AlbumId = string.IsNullOrWhiteSpace(song.AlbumId) ? existing.AlbumId : song.AlbumId;
                existing.Cover = string.IsNullOrWhiteSpace(song.Cover) ? existing.Cover : song.Cover;
                existing.DurationSeconds = song.DurationSeconds > 0 ? song.DurationSeconds : existing.DurationSeconds;
                existing.Singers = song.Singers?.AsValueEnumerable().ToList() ?? existing.Singers;
                return;
            }

            cache.Items.Add(new LikeSongCacheItem
            {
                Hash = song.Hash.Trim(),
                // FileId 属于来源歌单，喜欢歌单中的 ID 要等刷新后才能确定。
                FileId = 0,
                Name = song.Name,
                Singer = song.Singer,
                AlbumId = song.AlbumId,
                Cover = song.Cover,
                DurationSeconds = song.DurationSeconds,
                Singers = song.Singers.AsValueEnumerable().ToList()
            });
        }
    }

    private void PersistCurrentLikeCacheSnapshot(AccountContext account)
    {
        lock (_likeCacheStateLock)
        {
            var cache = EnsureCacheForCurrentUser();
            cache.UpdatedAt = DateTimeOffset.Now.ToString("O");
            NormalizeCacheItems(cache, "memory");

            var indexedHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in cache.Items)
                indexedHashes.Add(NormalizeHash(item.Hash));

            foreach (var hash in _likedHashes)
                if (indexedHashes.Add(hash))
                    cache.Items.Add(new LikeSongCacheItem
                    {
                        Hash = hash,
                        FileId = _hashToFileId.GetValueOrDefault(hash)
                    });

            var filteredItems = new List<LikeSongCacheItem>(cache.Items.Count);
            var persistedHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in cache.Items)
            {
                var normalizedHash = NormalizeHash(item.Hash);
                if (normalizedHash.Length == 0 ||
                    !_likedHashes.Contains(normalizedHash) ||
                    !persistedHashes.Add(normalizedHash))
                    continue;

                filteredItems.Add(item);
            }

            cache.Items = filteredItems;
            cache.PlaylistCount = filteredItems.Count;
            _latestCache = cache;

            SaveLikeCacheToDisk(account, cache);
        }
    }

    private async Task AddSongToPlaylistInnerAsync(SongItem song, string playlistId, string playlistName)
    {
        try
        {
            ShowProgressDialog("正在添加", $"准备将「{song.Name}」加入「{playlistName}」...");

            var songList = new List<(string Name, string Hash, string AlbumId, string MixSongId)>
                { (song.Name, song.Hash, song.AlbumId, "0") };

            var account = CaptureAccount();
            var result = await WaitWithTimeoutAsync(
                playlistClient.AddSongsAsync(playlistId, songList),
                AddSongToPlaylistTimeout,
                "添加歌曲超时，请检查网络后重试。");

            DismissDialog();

            if (result?.Status == 1)
            {
                if (UpdateLikeCacheAfterBatchAdd(account, playlistId, [song]))
                    ScheduleLikeRefresh(account, NormalizeHash(song.Hash));

                ShowToast(NotificationType.Success, "添加成功", $"已添加到「{playlistName}」");
            }
            else
            {
                ShowToast(NotificationType.Error, "添加失败", $"未能添加到「{playlistName}」");
            }
        }
        catch (TimeoutException ex)
        {
            DismissDialog();
            logger.LogWarning(ex, "添加歌曲到歌单超时");
            ShowToast(NotificationType.Error, "添加超时", ex.Message);
        }
        catch (Exception ex)
        {
            DismissDialog();
            logger.LogError(ex, "添加歌曲到歌单失败");
            ShowToast(NotificationType.Error, "添加失败", ex.Message);
        }
    }

    private List<(string Name, string Hash, string AlbumId, string MixSongId)> BuildSongPayload(IReadOnlyList<SongItem> songs)
    {
        return songs.AsValueEnumerable()
            .Where(song => !string.IsNullOrWhiteSpace(song.Hash))
            .Select(song => (song.Name, song.Hash, song.AlbumId, "0"))
            .ToList();
    }

    private bool UpdateLikeCacheAfterBatchAdd(AccountContext account, string playlistId, IEnumerable<SongItem> songs)
    {
        var validSongs = songs.AsValueEnumerable()
            .Where(song => NormalizeHash(song.Hash).Length > 0)
            .ToList();
        if (validSongs.Count == 0)
            return false;

        lock (_likeCacheStateLock)
        {
            if (EnsureAccountContextLocked() != account)
                return false;
            LoadLocalCacheLocked(account);
            if (EnsureAccountContextLocked() != account || _likeListIdForAction != playlistId)
                return false;

            foreach (var song in validSongs)
            {
                _likedHashes.Add(NormalizeHash(song.Hash));
                UpsertSongInCache(song);
            }

            _likeCacheMutationVersion++;
            PersistCurrentLikeCacheSnapshot(account);
            return true;
        }
    }

    private LikeCacheFileModel BuildCacheModelFromRemote(string userId, UserPlaylistItem likePlaylist, List<PlaylistSong> songs)
    {
        var cache = new LikeCacheFileModel
        {
            SchemaVersion = CacheSchemaVersion,
            UserId = userId,
            UpdatedAt = DateTimeOffset.Now.ToString("O"),
            Source = "remote",
            PlaylistName = likePlaylist.Name,
            PlaylistListId = likePlaylist.ListId,
            PlaylistIsDefault = likePlaylist.IsDefault,
            PlaylistCreateId = likePlaylist.ListCreateId,
            PlaylistCount = likePlaylist.Count,
            Items = songs.AsValueEnumerable().Where(s => !string.IsNullOrWhiteSpace(s.Hash))
                .Select(s => new LikeSongCacheItem
                {
                    Hash = s.Hash,
                    FileId = s.FileId,
                    Name = s.Name,
                    Singer = s.Singers.Count > 0 ? string.Join("、", s.Singers.AsValueEnumerable().Select(x => x.Name).ToArray()) : "未知",
                    Singers = s.Singers,
                    AlbumId = s.AlbumId,
                    Cover = s.Cover,
                    DurationSeconds = s.DurationMs / 1000.0,
                    Privilege = s.Privilege
                })
                .ToList()
        };

        return NormalizeCacheModel(cache, "remote", out _);
    }

    private void ApplyCacheToMemory(LikeCacheFileModel cache, string source)
    {
        lock (_likeCacheStateLock)
        {
            NormalizeCacheModel(cache, source, out _);
            _likedHashes.Clear();
            _hashToFileId.Clear();

            foreach (var item in cache.Items)
            {
                if (string.IsNullOrWhiteSpace(item.Hash))
                    continue;

                var normalized = NormalizeHash(item.Hash);
                _likedHashes.Add(normalized);
                if (item.FileId != 0)
                    _hashToFileId[normalized] = item.FileId;
            }

            if (cache.PlaylistListId > 0)
                _likeListIdForAction = cache.PlaylistListId.ToString();

            cache.Source = source;
            _latestCache = cache;
        }
    }

    private LikeCacheFileModel EnsureCacheForCurrentUser()
    {
        lock (_likeCacheStateLock)
        {
            if (_latestCache != null)
                return _latestCache;

            return _latestCache = new LikeCacheFileModel
            {
                SchemaVersion = CacheSchemaVersion,
                UserId = _activeUserId!,
                UpdatedAt = DateTimeOffset.Now.ToString("O"),
                Source = "local",
                PlaylistName = "我喜欢",
                PlaylistListId = 2,
                PlaylistIsDefault = 2,
                PlaylistCreateId = "",
                PlaylistCount = 0,
                Items = new List<LikeSongCacheItem>()
            };
        }
    }

    private LikePlaylistCacheSnapshot ToSnapshot(LikeCacheFileModel cache)
    {
        var playlist = new PlaylistItem
        {
            Name = string.IsNullOrWhiteSpace(cache.PlaylistName) ? "我喜欢" : cache.PlaylistName,
            Id = cache.PlaylistCreateId ?? "",
            ListId = cache.PlaylistListId == 0 ? 2 : cache.PlaylistListId,
            Count = cache.PlaylistCount > 0 ? cache.PlaylistCount : cache.Items.Count,
            Type = PlaylistType.Online,
            Cover = CoverAssets.Favorites
        };

        var songs = cache.Items.AsValueEnumerable().Where(x => !string.IsNullOrWhiteSpace(x.Hash)).Select(x => new SongItem
        {
            Name = string.IsNullOrWhiteSpace(x.Name) ? "未知" : x.Name,
            Singer = string.IsNullOrWhiteSpace(x.Singer) ? "未知" : x.Singer,
            Hash = x.Hash,
            AlbumId = x.AlbumId ?? "",
            FileId = x.FileId,
            Singers = x.Singers ?? new List<SingerLite>(),
            Cover = string.IsNullOrWhiteSpace(x.Cover)
                ? CoverAssets.Song
                : x.Cover,
            DurationSeconds = x.DurationSeconds > 0 ? x.DurationSeconds : 0
        }).ToList();

        return new LikePlaylistCacheSnapshot
        {
            Playlist = playlist,
            Songs = songs,
            UpdatedAt = cache.UpdatedAt,
            Source = cache.Source,
            IsCompactCache = cache.Items.AsValueEnumerable().Any(x => string.IsNullOrWhiteSpace(x.Name)),
            UserId = cache.UserId
        };
    }

    private bool TryLoadLikeCacheFromDisk(AccountContext account, out LikeCacheFileModel? cache)
    {
        cache = null;
        var filePath = GetLikeCacheFilePath(account.UserId);
        try
        {
            var json = AppSqliteStore.LoadValue(StoreScope, account.UserId);
            var migrate = string.IsNullOrWhiteSpace(json);
            var legacy = false;
            if (migrate)
            {
                if (!File.Exists(filePath))
                {
                    legacy = true;
                    filePath = Path.Combine(AppStoragePaths.DataDirectory, "favorite_like_cache.json");
                    if (!File.Exists(filePath))
                        return false;
                }

                json = File.ReadAllText(filePath);
            }

            var model = JsonSerializer.Deserialize(json!, LikeCacheJsonContext.Default.LikeCacheFileModel);
            if (model?.Items == null || (legacy && string.IsNullOrWhiteSpace(model.UserId)) ||
                (!string.IsNullOrWhiteSpace(model.UserId) && model.UserId != account.UserId))
                return false;

            model.UserId = account.UserId;
            cache = NormalizeCacheModel(model, "local", out var duplicateCount);
            if (migrate || duplicateCount > 0)
            {
                var saved = SaveLikeCacheToDisk(account, cache);
                if (saved && legacy)
                    AppSqliteStore.DeleteFileIfExists(filePath);
            }
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "读取本地“我喜欢”缓存失败。 path={Path}", filePath);
            return false;
        }
    }

    private LikeCacheFileModel NormalizeCacheModel(
        LikeCacheFileModel cache,
        string source,
        out int duplicateCount)
    {
        cache.SchemaVersion = cache.SchemaVersion <= 0 ? 1 : cache.SchemaVersion;
        cache.PlaylistName = string.IsNullOrWhiteSpace(cache.PlaylistName) ? "我喜欢" : cache.PlaylistName;
        cache.PlaylistListId = cache.PlaylistListId == 0 ? 2 : cache.PlaylistListId;
        cache.PlaylistIsDefault = cache.PlaylistIsDefault == 0 ? 2 : cache.PlaylistIsDefault;
        cache.Items ??= new List<LikeSongCacheItem>();
        duplicateCount = NormalizeCacheItems(cache, source);
        cache.UpdatedAt = string.IsNullOrWhiteSpace(cache.UpdatedAt)
            ? DateTimeOffset.Now.ToString("O")
            : cache.UpdatedAt;
        cache.Source = source;
        return cache;
    }

    // 调用方持有 _likeCacheStateLock；只写入发起操作时捕获的账号。
    private bool SaveLikeCacheToDisk(AccountContext account, LikeCacheFileModel cache)
    {
        try
        {
            NormalizeCacheModel(cache, string.IsNullOrWhiteSpace(cache.Source) ? "memory" : cache.Source, out _);
            var json = JsonSerializer.Serialize(cache, LikeCacheJsonContext.Default.LikeCacheFileModel);
            if (EnsureAccountContextLocked() != account || cache.UserId != account.UserId)
                return false;

            AppSqliteStore.SaveValue(StoreScope, account.UserId, json);
            AppSqliteStore.DeleteFileIfExists(GetLikeCacheFilePath(account.UserId));
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "写入本地“我喜欢”缓存失败。 path={Path}", GetLikeCacheFilePath(account.UserId));
            return false;
        }
    }

    private int NormalizeCacheItems(LikeCacheFileModel cache, string source)
    {
        cache.Items = DeduplicateLikeCacheItems(cache.Items, out var duplicateCount);
        if (duplicateCount > 0)
        {
            logger.LogWarning(
                "我喜欢缓存发现并合并重复 Hash: source={Source} duplicate_count={DuplicateCount} item_count={ItemCount}",
                source,
                duplicateCount,
                cache.Items.Count);
        }

        return duplicateCount;
    }

    private static List<LikeSongCacheItem> DeduplicateLikeCacheItems(
        IEnumerable<LikeSongCacheItem> items,
        out int duplicateCount)
    {
        duplicateCount = 0;
        var result = new List<LikeSongCacheItem>();
        var index = new Dictionary<string, LikeSongCacheItem>(StringComparer.Ordinal);

        foreach (var item in items)
        {
            if (item is null)
                continue;

            var normalizedHash = NormalizeHash(item.Hash);
            if (normalizedHash.Length == 0)
                continue;

            item.Hash = item.Hash.Trim();
            if (index.TryGetValue(normalizedHash, out var existing))
            {
                MergeLikeCacheItem(existing, item);
                duplicateCount++;
                continue;
            }

            index.Add(normalizedHash, item);
            result.Add(item);
        }

        return result;
    }

    private static void MergeLikeCacheItem(LikeSongCacheItem target, LikeSongCacheItem source)
    {
        if (target.FileId == 0 && source.FileId != 0)
            target.FileId = source.FileId;
        if (string.IsNullOrWhiteSpace(target.Name) && !string.IsNullOrWhiteSpace(source.Name))
            target.Name = source.Name;
        if (string.IsNullOrWhiteSpace(target.Singer) && !string.IsNullOrWhiteSpace(source.Singer))
            target.Singer = source.Singer;
        if (string.IsNullOrWhiteSpace(target.AlbumId) && !string.IsNullOrWhiteSpace(source.AlbumId))
            target.AlbumId = source.AlbumId;
        if (string.IsNullOrWhiteSpace(target.Cover) && !string.IsNullOrWhiteSpace(source.Cover))
            target.Cover = source.Cover;
        if (target.DurationSeconds <= 0 && source.DurationSeconds > 0)
            target.DurationSeconds = source.DurationSeconds;
        if ((target.Singers?.Count ?? 0) == 0 && source.Singers?.Count > 0)
            target.Singers = source.Singers.AsValueEnumerable().ToList();
        if (target.Privilege == 0 && source.Privilege != 0)
            target.Privilege = source.Privilege;
    }

    private static string NormalizeHash(string? hash)
    {
        return string.IsNullOrWhiteSpace(hash) ? string.Empty : hash.Trim().ToLowerInvariant();
    }

    private bool HasLikeCache()
    {
        lock (_likeCacheStateLock)
            return _latestCache != null;
    }

    private LikeCacheStateCounts GetLikeCacheStateCounts()
    {
        lock (_likeCacheStateLock)
            return new LikeCacheStateCounts(_likedHashes.Count, _hashToFileId.Count);
    }

    private readonly record struct LikeCacheStateCounts(int HashCount, int FileIdCount);

    private static string GetLikeCacheFilePath(string uid)
    {
        return Path.Combine(AppStoragePaths.DataDirectory, $"favorite_like_cache_{uid}.json");
    }

    private string GetCurrentUserId()
    {
        var uid = sessionManager.Session.UserId;
        return string.IsNullOrWhiteSpace(uid) ? "0" : uid;
    }

    private static UserPlaylistItem? ResolveLikePlaylist(List<UserPlaylistItem> playlists)
    {
        return playlists.AsValueEnumerable().FirstOrDefault(x => string.Equals(x.Name, "我喜欢", StringComparison.OrdinalIgnoreCase))
               ?? playlists.AsValueEnumerable().FirstOrDefault(x => x.Name.Contains("我喜欢", StringComparison.OrdinalIgnoreCase))
               ?? playlists.AsValueEnumerable().FirstOrDefault(x => x.IsDefault == 2)
               ?? playlists.AsValueEnumerable().FirstOrDefault(x => x.ListId == 2)
               ?? playlists.AsValueEnumerable().FirstOrDefault(x => x.Name.Contains("喜欢", StringComparison.OrdinalIgnoreCase))
               ;
    }
}

public sealed class LikePlaylistCacheSnapshot
{
    public PlaylistItem Playlist { get; set; } = new();
    public List<SongItem> Songs { get; set; } = new();
    public string UpdatedAt { get; set; } = "";
    public string Source { get; set; } = "";
    public bool IsCompactCache { get; set; }
    public string UserId { get; set; } = "";
}

public sealed class LikeCacheFileModel
{
    public int SchemaVersion { get; set; } = 1;
    public string UserId { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public string Source { get; set; } = "";

    public string PlaylistName { get; set; } = "";
    public long PlaylistListId { get; set; }
    public int PlaylistIsDefault { get; set; }
    public string PlaylistCreateId { get; set; } = "";
    public int PlaylistCount { get; set; }

    public List<LikeSongCacheItem> Items { get; set; } = new();
}

public sealed class LikeSongCacheItem
{
    public string Hash { get; set; } = "";
    public int FileId { get; set; }

    public string Name { get; set; } = "";
    public string Singer { get; set; } = "";
    public List<SingerLite> Singers { get; set; } = new();
    public string AlbumId { get; set; } = "";
    public string? Cover { get; set; }
    public double DurationSeconds { get; set; }
    public int Privilege { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true
)]
[JsonSerializable(typeof(LikeCacheFileModel))]
internal partial class LikeCacheJsonContext : JsonSerializerContext
{
}

partial class FavoritePlaylistService
{
    private static async Task<T> WaitWithTimeoutAsync<T>(Task<T> task, TimeSpan timeout, string message)
    {
        try
        {
            return await task.WaitAsync(timeout);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(message, ex);
        }
    }

    private void ShowDialog(object content)
    {
        void Show()
        {
            dialogManager.CreateDialog()
                .WithContent(content)
                .TryShow();
        }

        uiDispatcher.RunOrPost(Show);
    }

    private void ShowProgressDialog(string title, string message) =>
        ShowDialog(new PlaylistProgress(title, message));

    private void DismissDialog()
    {
        void Dismiss()
        {
            dialogManager.DismissDialog();
        }

        uiDispatcher.RunOrPost(Dismiss);
    }

    private void ShowToast(NotificationType type, string title, string content)
    {
        toastManager.CreateToast()
            .OfType(type)
            .WithTitle(title)
            .WithContent(content)
            .Dismiss().ByClicking()
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Queue();
    }
}
