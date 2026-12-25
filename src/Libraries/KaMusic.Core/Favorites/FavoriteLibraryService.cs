using System.Text.Json;
using System.Text.Json.Serialization;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZLinq;

namespace KaMusic.Core.Favorites;

public sealed record PlaylistTarget(string ListId, string Name);

public sealed record BatchAddToPlaylistsResult(
    IReadOnlyList<string> SucceededPlaylists,
    IReadOnlyList<string> FailedPlaylists);

public sealed class LikePlaylistTrackSnapshot
{
    public Playlist Playlist { get; init; } = new();
    public IReadOnlyList<Track> Tracks { get; init; } = [];
    public string UpdatedAt { get; init; } = "";
    public string Source { get; init; } = "";
    public bool IsCompactCache { get; init; }
    public string UserId { get; init; } = "";
}

/// <summary>
///     收藏与歌单写入服务：管理“我喜欢”双层缓存、账号代次防串号、单曲串行 ToggleGate 与歌单加歌，
///     所有外部交互错误与提示以结构化 <see cref="OperationResult" /> 返回，不直接依赖任何弹窗或 Toast。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
public sealed class FavoriteLibraryService(
    UserClient userClient,
    PlaylistClient playlistClient,
    KgSessionManager sessionManager,
    UserCreatedPlaylistCacheService? userCreatedPlaylistCacheService = null,
    CoreStorageContext? storage = null,
    SqliteKvStore? kvStore = null,
    ILogger<FavoriteLibraryService>? logger = null)
{
    public const string ErrorCodePlaylistNotInitialized = "PLAYLIST_NOT_INITIALIZED";
    public const string ErrorCodeTimeout = "TIMEOUT";
    public const string ErrorCodeNoValidTracks = "NO_VALID_TRACKS";
    public const string ErrorCodeFailed = "FAILED";

    private const string LikeListIdForAction = "2";
    private const int CacheSchemaVersion = 2;
    private const string StoreScope = "favorite_like_cache";
    private const int LikePlaylistPageSize = 300;
    private const int MaxLikePlaylistPages = 200;
    private const int AddToPlaylistDialogPageSize = 100;
    private const int MaxUserPlaylistPages = 200;

    private static readonly TimeSpan DefaultLoadPlaylistTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultAddSongTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan DefaultBatchAddTimeout = TimeSpan.FromSeconds(20);

    private readonly CoreStorageContext _storage = storage ?? CoreStorageContext.Default;
    private readonly SqliteKvStore _kvStore = kvStore ?? new SqliteKvStore(storage ?? CoreStorageContext.Default);
    private readonly ILogger<FavoriteLibraryService> _logger = logger ?? NullLogger<FavoriteLibraryService>.Instance;

    private readonly Dictionary<string, int> _hashToFileId = new();
    private readonly SemaphoreSlim _likeCacheLoadLock = new(1, 1);
    private readonly Lock _likeCacheStateLock = new();
    private readonly HashSet<string> _likedHashes = [];
    private bool _hasLoggedFirstLikeCacheSuccess;
    private string _likeListIdForAction = LikeListIdForAction;

    private LikeCacheFileModel? _latestCache;
    private int _likeCacheLoadAttemptCount;
    private long _likeCacheMutationVersion;
    private bool _loadedFromLocalCache;
    private bool _hasRemoteSyncForAccount;

    private string? _activeUserId;
    private long _accountGeneration;
    private readonly Dictionary<string, ToggleGate> _toggleGates = new();
    internal TimeSpan UnlikeRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly record struct AccountContext(string UserId, long Generation);

    private sealed class ToggleGate : IDisposable
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int References;
        public (long Generation, bool Liked)? LastChange;

        public void Dispose() => Semaphore.Dispose();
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
            _hasRemoteSyncForAccount = false;
            _likeListIdForAction = LikeListIdForAction;
            _accountGeneration++;
            _likeCacheMutationVersion++;
            _activeUserId = userId;
            userCreatedPlaylistCacheService?.Clear();
        }

        return new AccountContext(userId, _accountGeneration);
    }

    private AccountContext CaptureAccount()
    {
        lock (_likeCacheStateLock)
            return EnsureAccountContextLocked();
    }

    public Task LoadLikeListAsync() => LoadLikeListAsync(CaptureAccount());

    public Task<bool> EnsureLikeListLoadedAsync(bool force = false)
    {
        var account = CaptureAccount();
        if (!force)
        {
            lock (_likeCacheStateLock)
            {
                if (EnsureAccountContextLocked() == account && _hasRemoteSyncForAccount)
                    return Task.FromResult(true);
            }
        }

        return LoadLikeListAsync(account);
    }

    private async Task<bool> LoadLikeListAsync(AccountContext account, string? addedHash = null)
    {
        var attempt = Interlocked.Increment(ref _likeCacheLoadAttemptCount);
        var isFirstAttempt = attempt == 1;
        if (isFirstAttempt)
            _logger.LogInformation("开始首次加载“我喜欢”缓存。");

        await _likeCacheLoadLock.WaitAsync();
        try
        {
            long refreshStartVersion;
            lock (_likeCacheStateLock)
            {
                if (EnsureAccountContextLocked() != account ||
                    (addedHash != null && !_likedHashes.Contains(addedHash)))
                    return false;

                if (LoadLocalCacheLocked(account) && isFirstAttempt)
                {
                    _hasLoggedFirstLikeCacheSuccess = true;
                    _logger.LogInformation(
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
                _logger.LogWarning(
                    "我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=playlist_list_error remote_err_code={ErrorCode}",
                    HasLikeCache(),
                    playlists?.ErrorCode);
                return false;
            }

            if (playlists.Playlists.Count < 1)
            {
                _logger.LogWarning("我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=no_playlists",
                    HasLikeCache());
                return false;
            }

            var likePlaylist = ResolveLikePlaylist(playlists.Playlists);
            if (likePlaylist == null)
            {
                _logger.LogWarning(
                    "我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=like_playlist_not_found",
                    HasLikeCache());
                return false;
            }

            if (CaptureAccount() != account)
                return false;

            if (string.IsNullOrWhiteSpace(likePlaylist.ListCreateId))
            {
                _logger.LogWarning(
                    "我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=like_playlist_missing_create_id",
                    HasLikeCache());
                return false;
            }

            var data = await playlistClient.GetSongsAsync(likePlaylist.ListCreateId, page: 1, pageSize: LikePlaylistPageSize);
            if (data is null)
            {
                _logger.LogWarning("我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=response_null",
                    HasLikeCache());
                return false;
            }

            if (data.Status != 1)
            {
                _logger.LogWarning(
                    "我喜欢远端刷新失败: source=remote cache_hit={CacheHit} fallback_reason=remote_error remote_err_code={ErrorCode} status={Status}",
                    HasLikeCache(),
                    data.ErrorCode,
                    data.Status);
                return false;
            }

            var songs = data.Songs ?? new List<PlaylistSong>();
            var expectedTotal = data.Count;
            for (var page = 2; page <= MaxLikePlaylistPages && songs.Count < expectedTotal; page++)
            {
                if (CaptureAccount() != account)
                    return false;
                var next = await playlistClient.GetSongsAsync(likePlaylist.ListCreateId, page, LikePlaylistPageSize);
                if (next?.Status != 1 || next.Songs is not { Count: > 0 } pageSongs)
                    return false;
                songs.AddRange(pageSongs);
                if (next.Count > expectedTotal)
                    expectedTotal = next.Count;
            }

            var remoteCache = BuildCacheModelFromRemote(account.UserId, likePlaylist, songs);
            LikeCacheStateCounts remoteCounts;
            lock (_likeCacheStateLock)
            {
                if (EnsureAccountContextLocked() != account)
                    return false;
                if (_likeCacheMutationVersion != refreshStartVersion)
                {
                    _logger.LogInformation(
                        "跳过过期的我喜欢远端刷新: source=remote refresh_version={RefreshVersion} current_version={CurrentVersion}",
                        refreshStartVersion,
                        _likeCacheMutationVersion);
                    return false;
                }

                ApplyCacheToMemory(remoteCache, "remote");
                SaveLikeCacheToDisk(account, remoteCache);
                _hasRemoteSyncForAccount = true;
                remoteCounts = GetLikeCacheStateCounts();
            }

            if (isFirstAttempt || !_hasLoggedFirstLikeCacheSuccess)
            {
                _hasLoggedFirstLikeCacheSuccess = true;
                _logger.LogInformation(
                    "我喜欢远端刷新成功: source=remote songs={SongCount} hashes={HashCount} fileIds={FileIdCount}",
                    songs.Count, remoteCounts.HashCount, remoteCounts.FileIdCount);
            }
            else
            {
                _logger.LogDebug("我喜欢远端刷新成功: source=remote songs={SongCount} hashes={HashCount} fileIds={FileIdCount}",
                    songs.Count, remoteCounts.HashCount, remoteCounts.FileIdCount);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载我喜欢缓存异常。");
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

    public bool TryGetLikePlaylistSnapshot(out LikePlaylistTrackSnapshot snapshot)
    {
        lock (_likeCacheStateLock)
        {
            LoadLocalCacheLocked(EnsureAccountContextLocked());
            snapshot = _latestCache == null ? new LikePlaylistTrackSnapshot() : ToTrackSnapshot(_latestCache);
            return snapshot.Tracks.Count > 0;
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

    public async Task<bool> ToggleLikeAsync(Track track, bool currentIsLiked)
    {
        ArgumentNullException.ThrowIfNull(track);
        var hash = NormalizeHash(track.Hash);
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
                            return !refreshed;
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
                (track.Name, track.Hash, track.AlbumId, "0")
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
                UpsertTrackInCache(track);
                _likeCacheMutationVersion++;
                PersistCurrentLikeCacheSnapshot(account);
            }

            ScheduleLikeRefresh(account, hash);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "操作收藏失败");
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
                    gate.Dispose();
                }
            }
        }
    }

    public async Task<OperationResult<IReadOnlyList<UserPlaylistItem>>> EnsureCreatedPlaylistsLoadedAsync(
        TimeSpan? timeout = null)
    {
        if (userCreatedPlaylistCacheService is not null)
        {
            var cached = userCreatedPlaylistCacheService.GetSnapshot();
            if (cached.Count > 0)
                return OperationResult<IReadOnlyList<UserPlaylistItem>>.Ok(cached);
        }

        try
        {
            var loadResult = await WaitWithTimeoutAsync(
                LoadAllCreatedPlaylistsAsync(),
                timeout ?? DefaultLoadPlaylistTimeout,
                "加载歌单超时，请检查网络后重试。");

            if (!loadResult.Succeeded || loadResult.Value is null)
                return loadResult;

            userCreatedPlaylistCacheService?.Update(loadResult.Value);
            return loadResult;
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "获取歌单列表超时");
            return OperationResult<IReadOnlyList<UserPlaylistItem>>.Fail(
                ErrorCodeTimeout,
                ex.Message,
                OperationSeverity.Error);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取歌单列表失败");
            return OperationResult<IReadOnlyList<UserPlaylistItem>>.Fail(
                ErrorCodeFailed,
                ex.Message,
                OperationSeverity.Error);
        }
    }

    public async Task<OperationResult> AddTrackToPlaylistAsync(
        Track track,
        string playlistId,
        string playlistName,
        TimeSpan? timeout = null,
        string? mixSongId = null)
    {
        ArgumentNullException.ThrowIfNull(track);
        try
        {
            var resolvedMixSongId = string.IsNullOrWhiteSpace(mixSongId) ? "0" : mixSongId.Trim();
            var songList = new List<(string Name, string Hash, string AlbumId, string MixSongId)>
                { (track.Name, track.Hash, track.AlbumId, resolvedMixSongId) };

            var account = CaptureAccount();
            var result = await WaitWithTimeoutAsync(
                playlistClient.AddSongsAsync(playlistId, songList),
                timeout ?? DefaultAddSongTimeout,
                "添加歌曲超时，请检查网络后重试。");

            if (result?.Status == 1)
            {
                if (UpdateLikeCacheAfterBatchAdd(account, playlistId, [track]))
                    ScheduleLikeRefresh(account, NormalizeHash(track.Hash));

                return OperationResult.Ok($"已添加到「{playlistName}」");
            }

            return OperationResult.Fail(ErrorCodeFailed, $"未能添加到「{playlistName}」", OperationSeverity.Error);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "添加歌曲到歌单超时");
            return OperationResult.Fail(ErrorCodeTimeout, ex.Message, OperationSeverity.Error);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "添加歌曲到歌单失败");
            return OperationResult.Fail(ErrorCodeFailed, ex.Message, OperationSeverity.Error);
        }
    }

    public async Task<OperationResult<BatchAddToPlaylistsResult>> AddTracksToPlaylistsAsync(
        IReadOnlyList<Track> tracks,
        IReadOnlyList<PlaylistTarget> playlists,
        TimeSpan? perPlaylistTimeout = null)
    {
        if (tracks.Count == 0 || playlists.Count == 0)
            return OperationResult<BatchAddToPlaylistsResult>.Ok(new BatchAddToPlaylistsResult([], []));

        var songPayload = tracks.AsValueEnumerable()
            .Where(static song => !string.IsNullOrWhiteSpace(song.Hash))
            .Select(static song => (song.Name, song.Hash, song.AlbumId, "0"))
            .ToList();
        if (songPayload.Count == 0)
        {
            return OperationResult<BatchAddToPlaylistsResult>.Fail(
                ErrorCodeNoValidTracks,
                "选中的歌曲缺少必要的在线标识。",
                OperationSeverity.Warning);
        }

        var successPlaylists = new List<string>();
        var failedPlaylists = new List<string>();
        var likePlaylistUpdated = false;
        var account = CaptureAccount();
        var timeout = perPlaylistTimeout ?? DefaultBatchAddTimeout;

        try
        {
            foreach (var playlist in playlists)
            {
                if (CaptureAccount() != account)
                    break;

                var result = await WaitWithTimeoutAsync(
                    playlistClient.AddSongsAsync(playlist.ListId, songPayload),
                    timeout,
                    $"添加到「{playlist.Name}」超时，请稍后重试。");

                if (result?.Status == 1)
                {
                    successPlaylists.Add(playlist.Name);
                    if (UpdateLikeCacheAfterBatchAdd(account, playlist.ListId, tracks))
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
            _logger.LogWarning(ex, "批量添加歌曲到歌单超时");
            return OperationResult<BatchAddToPlaylistsResult>.Fail(
                ErrorCodeTimeout,
                ex.Message,
                OperationSeverity.Error);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "批量添加歌曲到歌单失败");
            return OperationResult<BatchAddToPlaylistsResult>.Fail(
                ErrorCodeFailed,
                ex.Message,
                OperationSeverity.Error);
        }

        if (likePlaylistUpdated)
            ScheduleLikeRefresh(account);

        var summary = new BatchAddToPlaylistsResult(successPlaylists, failedPlaylists);
        if (successPlaylists.Count == playlists.Count)
            return OperationResult<BatchAddToPlaylistsResult>.Ok(summary, $"已添加到 {successPlaylists.Count} 个歌单");

        if (successPlaylists.Count > 0)
        {
            return new OperationResult<BatchAddToPlaylistsResult>(
                true,
                summary,
                null,
                $"成功 {successPlaylists.Count} 个，失败 {failedPlaylists.Count} 个",
                OperationSeverity.Warning);
        }

        return new OperationResult<BatchAddToPlaylistsResult>(
            false,
            summary,
            ErrorCodeFailed,
            $"未能添加到 {failedPlaylists.Count} 个歌单",
            OperationSeverity.Error);
    }

    private async Task<OperationResult<IReadOnlyList<UserPlaylistItem>>> LoadAllCreatedPlaylistsAsync()
    {
        var allPlaylists = new List<UserPlaylistItem>();

        for (var page = 1; page <= MaxUserPlaylistPages; page++)
        {
            var response = await userClient.GetPlaylistsAsync(page, AddToPlaylistDialogPageSize);
            if (response is null)
            {
                _logger.LogError("获取歌单列表失败");
                return OperationResult<IReadOnlyList<UserPlaylistItem>>.Fail(
                    ErrorCodeFailed,
                    "歌单列表获取失败，请稍后再试。",
                    OperationSeverity.Error);
            }

            if (response.Status != 1)
            {
                if (response.ErrorCode == 30227)
                {
                    return OperationResult<IReadOnlyList<UserPlaylistItem>>.Fail(
                        ErrorCodePlaylistNotInitialized,
                        "请下载并登录酷狗音乐APP以初始化歌单信息。",
                        OperationSeverity.Error);
                }

                _logger.LogError("获取歌单列表失败 err_code={ErrorCode}, page={Page}", response.ErrorCode, page);
                return OperationResult<IReadOnlyList<UserPlaylistItem>>.Fail(
                    ErrorCodeFailed,
                    "歌单列表获取失败，请稍后再试。",
                    OperationSeverity.Error);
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

        IReadOnlyList<UserPlaylistItem> ordered = UserPlaylistDisplayHelper.OrderForDisplay(allPlaylists)
            .AsValueEnumerable()
            .Where(item => !string.IsNullOrEmpty(item.ListCreateId) && item.Type == 0)
            .ToArray();
        return OperationResult<IReadOnlyList<UserPlaylistItem>>.Ok(ordered);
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
                _logger.LogWarning(ex, "收藏成功后刷新喜欢列表失败");
            }
        });
    }

    private void UpsertTrackInCache(Track track)
    {
        var normalizedHash = NormalizeHash(track.Hash);
        if (normalizedHash.Length == 0)
            return;

        lock (_likeCacheStateLock)
        {
            var cache = EnsureCacheForCurrentUser();
            var existing = cache.Items.AsValueEnumerable()
                .FirstOrDefault(x => NormalizeHash(x.Hash) == normalizedHash);
            if (existing != null)
            {
                existing.Name = string.IsNullOrWhiteSpace(track.Name) ? existing.Name : track.Name;
                existing.Singer = string.IsNullOrWhiteSpace(track.Singer) ? existing.Singer : track.Singer;
                existing.AlbumId = string.IsNullOrWhiteSpace(track.AlbumId) ? existing.AlbumId : track.AlbumId;
                existing.Cover = string.IsNullOrWhiteSpace(track.CoverUrl) ? existing.Cover : track.CoverUrl;
                existing.DurationSeconds = track.DurationSeconds > 0 ? track.DurationSeconds : existing.DurationSeconds;
                existing.Singers = track.Singers.Count > 0 ? [.. track.Singers] : existing.Singers;
                return;
            }

            cache.Items.Add(new LikeSongCacheItem
            {
                Hash = track.Hash.Trim(),
                FileId = 0,
                Name = track.Name,
                Singer = track.Singer,
                AlbumId = track.AlbumId,
                Cover = track.CoverUrl,
                DurationSeconds = track.DurationSeconds,
                Singers = [.. track.Singers]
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
            {
                if (indexedHashes.Add(hash))
                {
                    cache.Items.Add(new LikeSongCacheItem
                    {
                        Hash = hash,
                        FileId = _hashToFileId.GetValueOrDefault(hash)
                    });
                }
            }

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

    private bool UpdateLikeCacheAfterBatchAdd(AccountContext account, string playlistId, IEnumerable<Track> tracks)
    {
        var validTracks = tracks.AsValueEnumerable()
            .Where(track => NormalizeHash(track.Hash).Length > 0)
            .ToList();
        if (validTracks.Count == 0)
            return false;

        lock (_likeCacheStateLock)
        {
            if (EnsureAccountContextLocked() != account)
                return false;
            LoadLocalCacheLocked(account);
            if (EnsureAccountContextLocked() != account || _likeListIdForAction != playlistId)
                return false;

            foreach (var track in validTracks)
            {
                _likedHashes.Add(NormalizeHash(track.Hash));
                UpsertTrackInCache(track);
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

    private static LikePlaylistTrackSnapshot ToTrackSnapshot(LikeCacheFileModel cache)
    {
        var playlist = new Playlist
        {
            Name = string.IsNullOrWhiteSpace(cache.PlaylistName) ? "我喜欢" : cache.PlaylistName,
            Id = cache.PlaylistCreateId ?? "",
            ListId = cache.PlaylistListId == 0 ? 2 : cache.PlaylistListId,
            TrackCount = cache.PlaylistCount > 0 ? cache.PlaylistCount : cache.Items.Count,
            Origin = PlaylistOrigin.Online,
            IsLikePlaylist = true
        };

        var tracks = cache.Items.AsValueEnumerable()
            .Where(x => !string.IsNullOrWhiteSpace(x.Hash))
            .Select(x => new Track
            {
                Name = string.IsNullOrWhiteSpace(x.Name) ? "未知" : x.Name,
                Singer = string.IsNullOrWhiteSpace(x.Singer) ? "未知" : x.Singer,
                Hash = x.Hash,
                AlbumId = x.AlbumId ?? "",
                FileId = x.FileId,
                Singers = x.Singers ?? [],
                CoverUrl = string.IsNullOrWhiteSpace(x.Cover) ? null : x.Cover,
                DurationSeconds = x.DurationSeconds > 0 ? x.DurationSeconds : 0
            })
            .ToList();

        return new LikePlaylistTrackSnapshot
        {
            Playlist = playlist,
            Tracks = tracks,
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
            var json = _kvStore.LoadValue(StoreScope, account.UserId);
            var migrate = string.IsNullOrWhiteSpace(json);
            var legacy = false;
            if (migrate)
            {
                if (!File.Exists(filePath))
                {
                    legacy = true;
                    filePath = Path.Combine(_storage.DataDirectory, "favorite_like_cache.json");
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
                    SqliteKvStore.DeleteFileIfExists(filePath);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取本地“我喜欢”缓存失败。 path={Path}", filePath);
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

    private bool SaveLikeCacheToDisk(AccountContext account, LikeCacheFileModel cache)
    {
        try
        {
            NormalizeCacheModel(cache, string.IsNullOrWhiteSpace(cache.Source) ? "memory" : cache.Source, out _);
            var json = JsonSerializer.Serialize(cache, LikeCacheJsonContext.Default.LikeCacheFileModel);
            if (EnsureAccountContextLocked() != account || cache.UserId != account.UserId)
                return false;

            _kvStore.SaveValue(StoreScope, account.UserId, json);
            SqliteKvStore.DeleteFileIfExists(GetLikeCacheFilePath(account.UserId));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入本地“我喜欢”缓存失败。 path={Path}", GetLikeCacheFilePath(account.UserId));
            return false;
        }
    }

    private int NormalizeCacheItems(LikeCacheFileModel cache, string source)
    {
        cache.Items = DeduplicateLikeCacheItems(cache.Items, out var duplicateCount);
        if (duplicateCount > 0)
        {
            _logger.LogWarning(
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

    private static string NormalizeHash(string? hash) =>
        string.IsNullOrWhiteSpace(hash) ? string.Empty : hash.Trim().ToLowerInvariant();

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

    private string GetLikeCacheFilePath(string uid) =>
        Path.Combine(_storage.DataDirectory, $"favorite_like_cache_{uid}.json");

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
               ?? playlists.AsValueEnumerable().FirstOrDefault(x => x.Name.Contains("喜欢", StringComparison.OrdinalIgnoreCase));
    }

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
internal partial class LikeCacheJsonContext : JsonSerializerContext;
