using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.History;

public readonly record struct CloudBatchUploadResult(int UploadedCount, int FailedCount, int SkippedCount);

/// <summary>
///     云端播放历史拉取/缓存/上传/删除（概念版 /playhistory/youth/v1/*）、CSCC 真实播放事件上报（d.kugou.com）
///     与听歌等级时长周期同步（Lite v2 /v2/get_grade_info）统一协调服务。
/// </summary>
public sealed class CloudListeningSyncService : IDisposable
{
    public const int MaxCloudHistoryPages = 100;
    private const int ResolveHashChunkSize = 30;
    private const int BatchUploadChunkSize = 100;
    private static readonly TimeSpan BatchUploadDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan GradeRefreshMinInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CloudHistorySyncMinInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ShutdownCsccFlushTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly ReportClient _reportClient;
    private readonly UserClient _userClient;
    private readonly SongClient _songClient;
    private readonly KgSessionManager _sessionManager;
    private readonly CloudPlayHistoryCacheStore _historyCache;
    private readonly ILogger<CloudListeningSyncService> _logger;
    private readonly CloudPlayHistoryUploadGate _uploadGate = new();
    private readonly CsccListeningSessionCoordinator _csccCoordinator;
    private readonly CloudGradeSyncCoordinator _gradeCoordinator;
    private readonly Lock _stateGate = new();

    private long _activeOnlineMixSongId;
    private Track? _activeOnlineTrack;
    private GradeInfoModel? _currentGrade;
    private string _gradeAccountKey = "";
    private DateTimeOffset _lastGradeRefreshAt = DateTimeOffset.MinValue;
    private string _cloudHistoryUserId = "";
    private List<CloudHistoryRecord> _cloudHistoryRecords = [];
    private Dictionary<long, long> _cloudDeletedWatermarks = [];
    private string? _cloudHistoryCursor;
    private bool _cloudHistoryLoadedFromCache;
    private bool _cloudHistorySyncedOnce;
    private bool _cloudHistorySyncing;
    private DateTimeOffset? _lastCloudHistorySyncedAt;
    private string? _lastCloudHistoryError;
    private int _cloudHistoryEpoch;
    private int _authRevision;
    private int _isRefreshingGrade;
    private int _disposed;

    public CloudListeningSyncService(
        ReportClient reportClient,
        UserClient userClient,
        SongClient songClient,
        KgSessionManager sessionManager,
        ILogger<CloudListeningSyncService>? logger = null,
        Func<double>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        SqliteKvStore? kvStore = null)
    {
        _reportClient = reportClient;
        _userClient = userClient;
        _songClient = songClient;
        _sessionManager = sessionManager;
        _historyCache = new CloudPlayHistoryCacheStore(kvStore);
        _logger = logger ?? NullLogger<CloudListeningSyncService>.Instance;

        _csccCoordinator = new CsccListeningSessionCoordinator(
            accountKeyProvider: ResolveAccountKey,
            sendStartAsync: SendCsccStartAsync,
            sendEndAsync: SendCsccEndAsync,
            onWarning: LogWarning,
            clock: clock,
            delayAsync: delayAsync);

        _gradeCoordinator = new CloudGradeSyncCoordinator(
            accountKeyProvider: ResolveAccountKey,
            fetchServerTotalSecondsAsync: FetchServerTotalSecondsAsync,
            reportProgressAsync: ReportGradeProgressAsync,
            onLedgerUpdated: HandleLedgerUpdated,
            onWarning: LogWarning,
            clock: clock);
    }

    public event EventHandler? GradeInfoChanged;
    public event EventHandler? CloudHistoryUploaded;
    public event EventHandler? CloudHistoryChanged;

    public bool IsLoggedIn => !string.IsNullOrEmpty(ResolveAccountKey());

    public GradeInfoModel? CurrentGrade
    {
        get
        {
            lock (_stateGate)
                return _currentGrade;
        }
    }

    /// <summary>切歌/起播时登记当前在线歌曲，立即触发概念版云端历史上传并开启 CSCC 播放段。</summary>
    public void OnTrackStarted(Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        var isOnline = TrackListeningMapper.ResolveSource(track) == ListeningSource.Online && track.AlbumAudioId > 0;
        var mixSongId = isOnline ? track.AlbumAudioId : 0;

        lock (_stateGate)
        {
            _activeOnlineMixSongId = mixSongId;
            _activeOnlineTrack = isOnline ? track : null;
        }

        _uploadGate.Reset(mixSongId);
        _ = _csccCoordinator.BeginTrack(mixSongId);

        if (mixSongId > 0)
            TryTriggerImmediateCloudHistoryUpload(mixSongId, track);
    }

    /// <summary>播放进度回调：若起播时未登录而中途登录，补触发一次当前起播的云端播放历史上传。</summary>
    public void OnPlaybackProgress(double positionSeconds)
    {
        _ = positionSeconds;
        if (!IsLoggedIn)
            return;

        long mixSongId;
        Track? track;
        lock (_stateGate)
        {
            mixSongId = _activeOnlineMixSongId;
            track = _activeOnlineTrack;
        }

        if (mixSongId > 0)
            TryTriggerImmediateCloudHistoryUpload(mixSongId, track);
    }

    /// <summary>接收来自 ListeningRecorder 的有效实听时长，分别驱动 CSCC 播放段时长与 60s 等级同步桶。</summary>
    public void OnListenTimeCredited(ListeningTrack track, double deltaMs)
    {
        if (track.Source != ListeningSource.Online || track.MixSongId <= 0)
            return;

        _csccCoordinator.RecordCreditedMs(track.MixSongId, deltaMs);
        _ = _gradeCoordinator.RecordCreditedMs(deltaMs);
    }

    /// <summary>当前歌曲自然播完或无缝过渡完成：以「完整播放」结算 CSCC 播放段。</summary>
    public void OnTrackCompleted()
    {
        _ = _csccCoordinator.Flush(CsccListeningSessionCoordinator.StateCompleted);
    }

    internal long GradeLedgerSeconds => _gradeCoordinator.GradeLedgerSeconds;

    internal Task FlushCsccAsync(string state = CsccListeningSessionCoordinator.StateInterrupted) =>
        _csccCoordinator.Flush(state);

    /// <summary>停止播放时清空当前曲目上下文并以「中断播放」结算未完成的 CSCC 播放段。</summary>
    public void OnPlaybackStopped()
    {
        lock (_stateGate)
        {
            _activeOnlineMixSongId = 0;
            _activeOnlineTrack = null;
        }

        _uploadGate.Reset(0);
        _ = _csccCoordinator.Flush(CsccListeningSessionCoordinator.StateInterrupted);
    }

    /// <summary>宿主在登录/登出状态变化时递增账号修订号、作废在途上报并按需刷新等级与云端历史缓存。</summary>
    public void NotifyAuthStateChanged(bool isLoggedIn)
    {
        Interlocked.Increment(ref _authRevision);
        _ = _csccCoordinator.Flush(CsccListeningSessionCoordinator.StateInterrupted);
        _gradeCoordinator.Reset();
        _uploadGate.Reset(0);
        ClearCachedGrade();
        ResetCloudHistoryMemoryState();

        if (isLoggedIn)
        {
            var userId = ResolveUserId();
            if (!string.IsNullOrEmpty(userId))
            {
                lock (_stateGate)
                    EnsureCloudHistoryCacheLoadedLocked(userId);
            }

            CloudHistoryChanged?.Invoke(this, EventArgs.Empty);
            _ = RefreshGradeInfoAsync(force: true);
        }
        else
        {
            CloudHistoryChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>主动查询当前账号的酷狗云端听歌等级与累计听歌时长。</summary>
    public async Task<GradeInfoModel?> RefreshGradeInfoAsync(bool force = false)
    {
        var accountKey = ResolveAccountKey();
        if (string.IsNullOrEmpty(accountKey))
        {
            ClearCachedGrade();
            return null;
        }

        lock (_stateGate)
        {
            if (!force &&
                _currentGrade is not null &&
                string.Equals(_gradeAccountKey, accountKey, StringComparison.Ordinal) &&
                DateTimeOffset.UtcNow - _lastGradeRefreshAt < GradeRefreshMinInterval)
            {
                return _currentGrade;
            }
        }

        if (Interlocked.CompareExchange(ref _isRefreshingGrade, 1, 0) != 0)
            return CurrentGrade;

        try
        {
            var grade = await _reportClient.GetGradeInfoAsync().ConfigureAwait(false);
            if (!string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
                return null;

            if (grade is { IsSuccess: true })
            {
                var effectiveSeconds = grade.EffectiveListenSeconds;
                if (effectiveSeconds is >= 0)
                {
                    _gradeCoordinator.AlignLedgerFromServer(accountKey, effectiveSeconds.Value);
                    grade.TotalListenSeconds = effectiveSeconds.Value;
                }

                lock (_stateGate)
                {
                    _currentGrade = grade;
                    _gradeAccountKey = accountKey;
                    _lastGradeRefreshAt = DateTimeOffset.UtcNow;
                }

                _logger.LogDebug(
                    "云端听歌等级刷新完成: effectiveSec={EffectiveSec}, ledgerSec={LedgerSec}, grade={Grade}, point={CurrentPoint}/{NextPoint}",
                    effectiveSeconds,
                    _gradeCoordinator.GradeLedgerSeconds,
                    grade.Grade,
                    grade.CurrentPoint,
                    grade.NextGradePoint);

                GradeInfoChanged?.Invoke(this, EventArgs.Empty);
                return grade;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "刷新云端听歌等级信息失败。");
        }
        finally
        {
            Interlocked.Exchange(ref _isRefreshingGrade, 0);
        }

        return CurrentGrade;
    }

    /// <summary>分页拉取概念版酷狗云端播放历史（含 op=0 墓碑记录）。</summary>
    public Task<CloudPlayHistoryResponse?> GetCloudHistoryPageAsync(string? cursor = null)
    {
        return _userClient.GetPlayHistoryPageAsync(cursor);
    }

    /// <summary>获取当前登录账号的云端播放历史内存态只读快照（首次访问会自动加载本地持久化缓存）。</summary>
    public CloudHistorySyncState GetCloudHistoryState()
    {
        var userId = ResolveUserId();
        if (string.IsNullOrEmpty(userId))
            return new CloudHistorySyncState("", false, false, false, null, null, []);

        lock (_stateGate)
        {
            EnsureCloudHistoryCacheLoadedLocked(userId);
            return BuildCloudHistoryStateLocked();
        }
    }

    /// <summary>
    ///     按游标全量重放概念版云端播放历史并持久化到本地缓存（带 100 页上限、重复游标拦截、冷启动首屏预览与防复活删除水位）。
    /// </summary>
    public async Task<CloudHistorySyncResult> SyncCloudHistoryAsync(
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var accountKey = ResolveAccountKey();
        var userId = ResolveUserId();
        if (string.IsNullOrEmpty(accountKey) || string.IsNullOrEmpty(userId))
        {
            ResetCloudHistoryMemoryState();
            return new CloudHistorySyncResult(false, 0, 0, "未登录酷狗账号。", []);
        }

        int epoch;
        bool hadExistingRecords;
        CloudPlayHistoryReplayEngine replay;
        IReadOnlyList<CloudHistoryRecord> cachedBeforeSync;

        lock (_stateGate)
        {
            EnsureCloudHistoryCacheLoadedLocked(userId);
            cachedBeforeSync = [.. _cloudHistoryRecords];

            if (!force && _cloudHistorySyncing)
            {
                return new CloudHistorySyncResult(true, 0, cachedBeforeSync.Count, null, cachedBeforeSync);
            }

            if (!force &&
                _cloudHistorySyncedOnce &&
                _lastCloudHistorySyncedAt.HasValue &&
                DateTimeOffset.UtcNow - _lastCloudHistorySyncedAt.Value < CloudHistorySyncMinInterval)
            {
                return new CloudHistorySyncResult(true, 0, cachedBeforeSync.Count, null, cachedBeforeSync);
            }

            epoch = ++_cloudHistoryEpoch;
            _cloudHistorySyncing = true;
            _lastCloudHistoryError = null;
            hadExistingRecords = _cloudHistoryRecords.Count > 0;
            replay = new CloudPlayHistoryReplayEngine(_cloudDeletedWatermarks);
        }

        CloudHistoryChanged?.Invoke(this, EventArgs.Empty);

        string? cursor = null;
        var pagesFetched = 0;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await _userClient.GetPlayHistoryPageAsync(cursor).ConfigureAwait(false);

                if (!IsSyncStillValid(accountKey, epoch))
                    return BuildCurrentSyncResult(success: false, pagesFetched, errorMessage: null);

                if (page is null)
                {
                    return CompleteSyncWithError(accountKey, epoch, pagesFetched, "读取云端播放历史失败。");
                }

                pagesFetched++;
                replay.ApplyPage(page.Items);

                if (page.HasMore)
                {
                    if (string.IsNullOrWhiteSpace(page.Cursor) ||
                        string.Equals(page.Cursor, cursor, StringComparison.Ordinal))
                    {
                        return CompleteSyncWithError(accountKey, epoch, pagesFetched, "云端历史分页未前进，请刷新后重试。");
                    }

                    if (pagesFetched >= MaxCloudHistoryPages)
                    {
                        return CompleteSyncWithError(accountKey, epoch, pagesFetched, "云端历史分页过多，请稍后重试。");
                    }

                    // 冷启动缓存为空时先发布第一页预览，避免长历史整段同步期间列表空白。
                    if (!hadExistingRecords && pagesFetched == 1)
                    {
                        var preview = replay.BuildSortedRecords();
                        if (preview.Count > 0)
                        {
                            var published = false;
                            lock (_stateGate)
                            {
                                if (IsSyncStillValidLocked(accountKey, epoch))
                                {
                                    _cloudHistoryRecords = preview;
                                    published = true;
                                }
                            }

                            if (published)
                                CloudHistoryChanged?.Invoke(this, EventArgs.Empty);
                        }
                    }

                    cursor = page.Cursor;
                    continue;
                }

                var finalRecords = replay.BuildSortedRecords();
                var now = DateTimeOffset.UtcNow;
                CloudHistorySnapshot? snapshotToSave = null;

                lock (_stateGate)
                {
                    if (!IsSyncStillValidLocked(accountKey, epoch))
                        return new CloudHistorySyncResult(false, pagesFetched, _cloudHistoryRecords.Count, null, [.. _cloudHistoryRecords]);

                    _cloudHistoryRecords = finalRecords;
                    _cloudDeletedWatermarks = new Dictionary<long, long>(replay.RemainingDeletedWatermarks);
                    if (!string.IsNullOrWhiteSpace(page.Cursor))
                        _cloudHistoryCursor = page.Cursor;
                    _cloudHistorySyncedOnce = true;
                    _cloudHistoryLoadedFromCache = false;
                    _cloudHistorySyncing = false;
                    _lastCloudHistorySyncedAt = now;
                    _lastCloudHistoryError = null;
                    snapshotToSave = BuildSnapshotLocked(userId, now.ToUnixTimeSeconds());
                }

                if (snapshotToSave is not null)
                    _historyCache.Save(snapshotToSave);

                CloudHistoryChanged?.Invoke(this, EventArgs.Empty);
                return new CloudHistorySyncResult(true, pagesFetched, finalRecords.Count, null, finalRecords);
            }
        }
        catch (OperationCanceledException)
        {
            lock (_stateGate)
            {
                if (IsSyncStillValidLocked(accountKey, epoch))
                    _cloudHistorySyncing = false;
            }
            CloudHistoryChanged?.Invoke(this, EventArgs.Empty);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "同步概念版云端播放历史失败。");
            return CompleteSyncWithError(accountKey, epoch, pagesFetched, "读取云端播放历史失败，请检查网络连接。");
        }
    }

    /// <summary>从酷狗云端播放历史中移除指定曲目（发送 op=0 墓碑日志并逐条确认）。</summary>
    public async Task<YouthPlayHistoryUploadResult> RemoveCloudHistoryAsync(
        IReadOnlyList<long> mixSongIds,
        long? operatedAtUnixSeconds = null)
    {
        var accountKey = ResolveAccountKey();
        var userId = ResolveUserId();
        if (string.IsNullOrEmpty(accountKey) || string.IsNullOrEmpty(userId))
            return new YouthPlayHistoryUploadResult(false, null, [], mixSongIds, "未登录酷狗账号。");

        var effectiveOperatedAt = operatedAtUnixSeconds is > 0
            ? operatedAtUnixSeconds.Value
            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var result = await _reportClient.RemoveYouthPlayHistoryAsync(mixSongIds, effectiveOperatedAt).ConfigureAwait(false);
        if (result.Accepted && string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
        {
            CloudHistorySnapshot? snapshotToSave = null;
            var removeSet = new HashSet<long>(result.UploadedMixSongIds.Count > 0 ? result.UploadedMixSongIds : mixSongIds);

            lock (_stateGate)
            {
                if (string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
                {
                    EnsureCloudHistoryCacheLoadedLocked(userId);
                    // 作废在途云端拉取，防止旧快照覆盖刚确认的删除操作。
                    _cloudHistoryEpoch++;
                    _cloudHistorySyncing = false;

                    foreach (var id in removeSet)
                    {
                        if (id > 0)
                            _cloudDeletedWatermarks[id] = effectiveOperatedAt;
                    }

                    _cloudHistoryRecords.RemoveAll(r => r.MixSongId > 0 && removeSet.Contains(r.MixSongId));
                    snapshotToSave = BuildSnapshotLocked(userId, _lastCloudHistorySyncedAt?.ToUnixTimeSeconds() ?? effectiveOperatedAt);
                }
            }

            if (snapshotToSave is not null)
                _historyCache.Save(snapshotToSave);

            CloudHistoryChanged?.Invoke(this, EventArgs.Empty);
            CloudHistoryUploaded?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    /// <summary>将本地在线听歌记录补全缺失的 mix_song_id 后，按每批 100 首分批补传到概念版酷狗云端播放历史。</summary>
    public async Task<CloudBatchUploadResult> UploadLocalHistoryBatchAsync(
        CloudUploadSnapshot snapshot,
        Func<IReadOnlyList<(string SongKey, long MixSongId)>, Task>? onResolvedMixSongIds = null,
        Action<string>? onStageProgress = null,
        CancellationToken cancellationToken = default)
    {
        var accountKey = ResolveAccountKey();
        if (string.IsNullOrEmpty(accountKey) ||
            (snapshot.Uploadable.Count == 0 && snapshot.ResolvableByHash.Count == 0))
        {
            return new CloudBatchUploadResult(0, 0, snapshot.SkippedSongCount);
        }

        var merged = new Dictionary<long, (long LastPlayedSec, int PlayCount)>();
        foreach (var item in snapshot.Uploadable)
            MergeCandidate(merged, item.MixSongId, item.LastPlayedAtUnixSeconds, item.PlayCount);

        var unresolvedCount = 0;
        var resolvedPairs = new List<(string SongKey, long MixSongId)>();

        if (snapshot.ResolvableByHash.Count > 0)
        {
            var resolveTotal = snapshot.ResolvableByHash.Count;
            var resolvedProcessed = 0;
            onStageProgress?.Invoke($"补全曲目 ID 0/{resolveTotal}");

            for (var offset = 0; offset < resolveTotal; offset += ResolveHashChunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
                    return new CloudBatchUploadResult(0, resolveTotal - resolvedProcessed, snapshot.SkippedSongCount);

                var count = Math.Min(ResolveHashChunkSize, resolveTotal - offset);
                var hashes = new string[count];
                var albumIds = new string[count];
                for (var i = 0; i < count; i++)
                {
                    var item = snapshot.ResolvableByHash[offset + i];
                    hashes[i] = item.Hash;
                    albumIds[i] = string.IsNullOrWhiteSpace(item.AlbumId) ? "0" : item.AlbumId;
                }

                try
                {
                    var privileges = await _songClient.GetPrivilegeLiteAsync(
                        string.Join(',', hashes),
                        string.Join(',', albumIds)).ConfigureAwait(false);
                    var hashToMxid = BuildHashToAlbumAudioIdMap(privileges);

                    for (var i = 0; i < count; i++)
                    {
                        var item = snapshot.ResolvableByHash[offset + i];
                        if (!hashToMxid.TryGetValue(item.Hash, out var mxid) &&
                            privileges is not null &&
                            privileges.Count == count)
                        {
                            mxid = ExtractAlbumAudioId(privileges[i]);
                        }

                        if (mxid > 0)
                        {
                            resolvedPairs.Add((item.SongKey, mxid));
                            MergeCandidate(merged, mxid, item.LastPlayedAtUnixSeconds, item.PlayCount);
                        }
                        else
                        {
                            unresolvedCount++;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "反查历史曲目 album_audio_id 失败: offset={Offset}, count={Count}", offset, count);
                    unresolvedCount += count;
                }

                resolvedProcessed += count;
                onStageProgress?.Invoke($"补全曲目 ID {resolvedProcessed}/{resolveTotal}");

                if (offset + count < resolveTotal)
                    await Task.Delay(BatchUploadDelay, cancellationToken).ConfigureAwait(false);
            }

            if (resolvedPairs.Count > 0 && onResolvedMixSongIds is not null)
            {
                try
                {
                    await onResolvedMixSongIds(resolvedPairs).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "回填本地历史 mix_song_id 失败。");
                }
            }
        }

        var skippedTotal = snapshot.SkippedSongCount + unresolvedCount;
        if (merged.Count == 0)
            return new CloudBatchUploadResult(0, 0, skippedTotal);

        var uploadList = new List<PlayHistoryUploadEntry>(merged.Count);
        foreach (var (mixSongId, (lastPlayedSec, playCount)) in merged)
            uploadList.Add(new PlayHistoryUploadEntry(mixSongId, lastPlayedSec, playCount, Operation: 1));
        uploadList.Sort(static (a, b) => b.PlayedAtUnixSeconds.CompareTo(a.PlayedAtUnixSeconds));

        var total = uploadList.Count;
        var uploaded = 0;
        var failed = 0;
        var processed = 0;
        onStageProgress?.Invoke($"上传中 0/{total}");

        for (var offset = 0; offset < total; offset += BatchUploadChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
            {
                failed += total - processed;
                break;
            }

            var count = Math.Min(BatchUploadChunkSize, total - offset);
            var batch = uploadList.GetRange(offset, count);

            try
            {
                var result = await _reportClient.UploadYouthPlayHistoryBatchAsync(batch).ConfigureAwait(false);
                uploaded += result.UploadedMixSongIds.Count;
                failed += result.FailedMixSongIds.Count;
                if (!result.Accepted && result.UploadedMixSongIds.Count == 0 && result.FailedMixSongIds.Count == 0)
                    failed += count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "批量补传概念版云端播放历史失败: offset={Offset}, count={Count}", offset, count);
                failed += count;
            }

            processed += count;
            onStageProgress?.Invoke($"上传中 {processed}/{total}");

            if (offset + count < total)
                await Task.Delay(BatchUploadDelay, cancellationToken).ConfigureAwait(false);
        }

        if (uploaded > 0)
            CloudHistoryUploaded?.Invoke(this, EventArgs.Empty);

        return new CloudBatchUploadResult(uploaded, failed, skippedTotal);
    }

    private static void MergeCandidate(
        Dictionary<long, (long LastPlayedSec, int PlayCount)> target,
        long mixSongId,
        long lastPlayedSec,
        int playCount)
    {
        if (mixSongId <= 0)
            return;

        if (target.TryGetValue(mixSongId, out var existing))
        {
            target[mixSongId] = (
                Math.Max(existing.LastPlayedSec, lastPlayedSec),
                existing.PlayCount + Math.Max(1, playCount));
        }
        else
        {
            target[mixSongId] = (lastPlayedSec, Math.Max(1, playCount));
        }
    }

    private static Dictionary<string, long> BuildHashToAlbumAudioIdMap(IReadOnlyList<PrivilegeLiteData>? privileges)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (privileges is null || privileges.Count == 0)
            return map;

        foreach (var item in privileges)
        {
            var mxid = ExtractAlbumAudioId(item);
            if (mxid <= 0)
                continue;

            if (!string.IsNullOrWhiteSpace(item.Hash))
                map.TryAdd(item.Hash, mxid);

            foreach (var good in item.RelateGoods)
            {
                if (!string.IsNullOrWhiteSpace(good.Hash))
                    map.TryAdd(good.Hash, good.AlbumAudioId > 0 ? good.AlbumAudioId : mxid);
            }
        }

        return map;
    }

    private static long ExtractAlbumAudioId(PrivilegeLiteData item)
    {
        if (item.AlbumAudioId > 0)
            return item.AlbumAudioId;

        foreach (var good in item.RelateGoods)
        {
            if (good.AlbumAudioId > 0)
                return good.AlbumAudioId;
        }

        return 0;
    }

    private string ResolveAccountKey()
    {
        var session = _sessionManager.Session;
        if (string.IsNullOrWhiteSpace(session.Token) ||
            string.IsNullOrWhiteSpace(session.UserId) ||
            session.UserId == "0")
        {
            return "";
        }

        return $"{session.UserId}:{session.Token}:{Volatile.Read(ref _authRevision)}";
    }

    private string ResolveUserId()
    {
        var session = _sessionManager.Session;
        if (string.IsNullOrWhiteSpace(session.Token) ||
            string.IsNullOrWhiteSpace(session.UserId) ||
            session.UserId == "0")
        {
            return "";
        }

        return session.UserId.Trim();
    }

    private void TryTriggerImmediateCloudHistoryUpload(long mixSongId, Track? track)
    {
        var accountKey = ResolveAccountKey();
        var userId = ResolveUserId();
        if (string.IsNullOrEmpty(accountKey) || string.IsNullOrEmpty(userId) || !_uploadGate.TryAcquireImmediateUpload(mixSongId))
            return;

        var playedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _ = UploadHistoryInBackgroundAsync(mixSongId, playedAt, accountKey, userId, track);
    }

    private async Task UploadHistoryInBackgroundAsync(
        long mixSongId,
        long playedAtUnixSeconds,
        string accountKey,
        string userId,
        Track? track)
    {
        try
        {
            if (!string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
                return;

            var result = await _reportClient.UploadYouthPlayHistoryAsync(
                mixSongId,
                playedAtUnixSeconds,
                playCount: 1,
                operation: 1,
                requirePerItemConfirmation: false).ConfigureAwait(false);
            if (result.Accepted && string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
            {
                _logger.LogDebug("已上传概念版云端播放历史: mixSongId={MixSongId}, playedAt={PlayedAt}", mixSongId, playedAtUnixSeconds);
                ApplyOptimisticCloudUpload(userId, accountKey, mixSongId, playedAtUnixSeconds, track);
                CloudHistoryUploaded?.Invoke(this, EventArgs.Empty);
            }
            else if (!result.Accepted)
            {
                _logger.LogWarning("上传概念版云端播放历史被拒绝: mixSongId={MixSongId}, error={Error}", mixSongId, result.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "上传概念版云端播放历史失败（不自动重放）: mixSongId={MixSongId}", mixSongId);
        }
    }

    private void ApplyOptimisticCloudUpload(
        string userId,
        string accountKey,
        long mixSongId,
        long playedAtUnixSeconds,
        Track? track)
    {
        CloudHistorySnapshot? snapshotToSave = null;

        lock (_stateGate)
        {
            if (!string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
                return;

            EnsureCloudHistoryCacheLoadedLocked(userId);
            if (_cloudDeletedWatermarks.TryGetValue(mixSongId, out var deletedAt) && playedAtUnixSeconds >= deletedAt)
                _cloudDeletedWatermarks.Remove(mixSongId);

            var key = CloudHistoryRecord.BuildRecordKey(mixSongId, track?.Hash, null);
            var existingIdx = _cloudHistoryRecords.FindIndex(r => r.MixSongId == mixSongId || string.Equals(r.RecordKey, key, StringComparison.Ordinal));
            var existing = existingIdx >= 0 ? _cloudHistoryRecords[existingIdx] : null;

            if (existing is null && track is null)
                return;

            var updated = new CloudHistoryRecord
            {
                RecordKey = existing?.RecordKey is { Length: > 0 } existingKey ? existingKey : key,
                MixSongId = mixSongId,
                PlayedAtUnixSeconds = Math.Max(playedAtUnixSeconds, existing?.PlayedAtUnixSeconds ?? 0),
                PlayCount = Math.Max(1, (existing?.PlayCount ?? 0) + 1),
                Sequence = (_cloudHistoryRecords.Count > 0 ? _cloudHistoryRecords.Max(static r => r.Sequence) : 0) + 1,
                Name = !string.IsNullOrWhiteSpace(track?.Name) ? track.Name : existing?.Name ?? "未知歌曲",
                SingerText = !string.IsNullOrWhiteSpace(track?.Singer) ? track.Singer : existing?.SingerText ?? "未知歌手",
                Singers = track?.Singers is { Count: > 0 } ? [.. track.Singers] : existing?.Singers ?? [],
                Hash = !string.IsNullOrWhiteSpace(track?.Hash) ? track.Hash : existing?.Hash ?? "",
                AlbumId = !string.IsNullOrWhiteSpace(track?.AlbumId) ? track.AlbumId : existing?.AlbumId ?? "",
                AlbumName = !string.IsNullOrWhiteSpace(track?.AlbumName) ? track.AlbumName : existing?.AlbumName ?? "",
                Cover = !string.IsNullOrWhiteSpace(track?.CoverUrl) &&
                        !track.CoverUrl.StartsWith("avares://", StringComparison.OrdinalIgnoreCase)
                    ? track.CoverUrl
                    : existing?.Cover,
                DurationMs = track is { DurationSeconds: > 0 }
                    ? (long)Math.Round(track.DurationSeconds * 1000)
                    : existing?.DurationMs ?? 0,
                AudioId = track is { AudioId: > 0 } ? track.AudioId : existing?.AudioId ?? 0,
                FileId = track is { FileId: > 0 } ? track.FileId : existing?.FileId ?? 0
            };

            if (existingIdx >= 0)
                _cloudHistoryRecords.RemoveAt(existingIdx);

            _cloudHistoryRecords.Insert(0, updated);
            snapshotToSave = BuildSnapshotLocked(userId, _lastCloudHistorySyncedAt?.ToUnixTimeSeconds() ?? playedAtUnixSeconds);
        }

        if (snapshotToSave is not null)
            _historyCache.Save(snapshotToSave);

        CloudHistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool IsSyncStillValid(string accountKey, int epoch)
    {
        lock (_stateGate)
            return IsSyncStillValidLocked(accountKey, epoch);
    }

    private bool IsSyncStillValidLocked(string accountKey, int epoch) =>
        _cloudHistoryEpoch == epoch && string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal);

    private CloudHistorySyncResult BuildCurrentSyncResult(bool success, int pagesFetched, string? errorMessage)
    {
        lock (_stateGate)
            return new CloudHistorySyncResult(success, pagesFetched, _cloudHistoryRecords.Count, errorMessage, [.. _cloudHistoryRecords]);
    }

    private CloudHistorySyncResult CompleteSyncWithError(string accountKey, int epoch, int pagesFetched, string errorMessage)
    {
        IReadOnlyList<CloudHistoryRecord> snapshot;
        var changed = false;

        lock (_stateGate)
        {
            snapshot = [.. _cloudHistoryRecords];
            if (IsSyncStillValidLocked(accountKey, epoch))
            {
                _cloudHistorySyncing = false;
                _lastCloudHistoryError = errorMessage;
                changed = true;
            }
        }

        if (changed)
            CloudHistoryChanged?.Invoke(this, EventArgs.Empty);

        return new CloudHistorySyncResult(false, pagesFetched, snapshot.Count, errorMessage, snapshot);
    }

    private void EnsureCloudHistoryCacheLoadedLocked(string userId)
    {
        if (string.Equals(_cloudHistoryUserId, userId, StringComparison.Ordinal))
            return;

        _cloudHistoryUserId = userId;
        var cached = _historyCache.Load(userId);
        if (cached is not null)
        {
            _cloudHistoryRecords = [.. cached.Records];
            _cloudDeletedWatermarks = new Dictionary<long, long>(cached.DeletedAtUnixSeconds);
            _cloudHistoryCursor = cached.LastCursor;
            _cloudHistoryLoadedFromCache = true;
            _cloudHistorySyncedOnce = false;
            _lastCloudHistorySyncedAt = cached.LastSyncedAtUnixSeconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds(cached.LastSyncedAtUnixSeconds)
                : null;
            _lastCloudHistoryError = null;
        }
        else
        {
            _cloudHistoryRecords = [];
            _cloudDeletedWatermarks = [];
            _cloudHistoryCursor = null;
            _cloudHistoryLoadedFromCache = false;
            _cloudHistorySyncedOnce = false;
            _lastCloudHistorySyncedAt = null;
            _lastCloudHistoryError = null;
        }
    }

    private CloudHistorySyncState BuildCloudHistoryStateLocked() =>
        new(
            _cloudHistoryUserId,
            _cloudHistorySyncing,
            _cloudHistorySyncedOnce,
            _cloudHistoryLoadedFromCache,
            _lastCloudHistorySyncedAt,
            _lastCloudHistoryError,
            [.. _cloudHistoryRecords]);

    private CloudHistorySnapshot BuildSnapshotLocked(string userId, long syncedAtUnixSeconds) =>
        new()
        {
            SchemaVersion = 1,
            UserId = userId,
            LastCursor = _cloudHistoryCursor,
            LastSyncedAtUnixSeconds = syncedAtUnixSeconds,
            Records = [.. _cloudHistoryRecords],
            DeletedAtUnixSeconds = new Dictionary<long, long>(_cloudDeletedWatermarks)
        };

    private void ResetCloudHistoryMemoryState()
    {
        lock (_stateGate)
        {
            _cloudHistoryEpoch++;
            _cloudHistoryUserId = "";
            _cloudHistoryRecords = [];
            _cloudDeletedWatermarks = [];
            _cloudHistoryCursor = null;
            _cloudHistoryLoadedFromCache = false;
            _cloudHistorySyncedOnce = false;
            _cloudHistorySyncing = false;
            _lastCloudHistorySyncedAt = null;
            _lastCloudHistoryError = null;
        }
    }

    private async Task<bool> SendCsccStartAsync(long mixSongId)
    {
        var result = await _reportClient.ReportListenEventAsync("start", mixSongId).ConfigureAwait(false);
        if (result.Accepted)
        {
            _logger.LogDebug("CSCC start 上报成功: mixSongId={MixSongId}", mixSongId);
        }
        else
        {
            _logger.LogWarning("CSCC start 上报失败: mixSongId={MixSongId}, stage={Stage}, status={Status}, errorCode={ErrorCode}, message={Message}",
                mixSongId, result.Stage, result.Status, result.ErrorCode, result.Message);
        }
        return result.Accepted;
    }

    private async Task<bool> SendCsccEndAsync(long mixSongId, long durationMs, string state)
    {
        var result = await _reportClient.ReportListenEventAsync("end", mixSongId, durationMs, state).ConfigureAwait(false);
        if (result.Accepted)
        {
            _logger.LogDebug("CSCC end 上报成功: mixSongId={MixSongId}, durationMs={DurationMs}, state={State}",
                mixSongId, durationMs, state);
        }
        else
        {
            _logger.LogWarning("CSCC end 上报失败: mixSongId={MixSongId}, durationMs={DurationMs}, state={State}, stage={Stage}, status={Status}, errorCode={ErrorCode}, message={Message}",
                mixSongId, durationMs, state, result.Stage, result.Status, result.ErrorCode, result.Message);
        }
        return result.Accepted;
    }

    private async Task<long?> FetchServerTotalSecondsAsync()
    {
        var grade = await _reportClient.GetGradeInfoAsync().ConfigureAwait(false);
        var effectiveSeconds = grade?.EffectiveListenSeconds;
        if (grade is not { IsSuccess: true } || effectiveSeconds is not >= 0)
        {
            _logger.LogWarning(
                "查询听歌等级基线返回异常: status={Status}, errorCode={ErrorCode}, dSec={DSec}, durationMin={DurationMin}",
                grade?.Status, grade?.ErrorCode, grade?.TotalListenSeconds, grade?.DurationSeconds);
            return null;
        }

        var accountKey = ResolveAccountKey();
        if (!string.IsNullOrEmpty(accountKey))
        {
            var updatedGrade = grade with { TotalListenSeconds = effectiveSeconds.Value };
            bool changed;
            lock (_stateGate)
            {
                changed = _currentGrade is null ||
                          _currentGrade.TotalListenSeconds != updatedGrade.TotalListenSeconds ||
                          _currentGrade.Grade != updatedGrade.Grade ||
                          _currentGrade.CurrentPoint != updatedGrade.CurrentPoint;
                _currentGrade = updatedGrade;
                _gradeAccountKey = accountKey;
                _lastGradeRefreshAt = DateTimeOffset.UtcNow;
            }

            if (changed)
                GradeInfoChanged?.Invoke(this, EventArgs.Empty);
        }

        return effectiveSeconds.Value;
    }

    private async Task<bool> ReportGradeProgressAsync(long dSec, int diffSec)
    {
        var result = await _reportClient.ReportGradeProgressAsync(dSec, diffSec).ConfigureAwait(false);
        _logger.LogDebug(
            "云端听歌时长上报回执: requestDSec={RequestDSec}, diffSec={DiffSec}, accepted={Accepted}, status={Status}, errorCode={ErrorCode}, responseEffectiveSec={ResponseEffectiveSec}",
            dSec,
            diffSec,
            result.Accepted,
            result.Status,
            result.ErrorCode,
            result.ServerEffectiveSeconds);
        return result.Accepted;
    }

    private void LogWarning(string message, Exception? ex)
    {
        if (ex is not null)
            _logger.LogWarning(ex, "{Message}", message);
        else
            _logger.LogWarning("{Message}", message);
    }

    private void HandleLedgerUpdated(long updatedTotalSeconds)
    {
        // UI 保持展示服务端确认值（由 FetchServerTotalSecondsAsync / RefreshGradeInfoAsync 驱动），
        // 此处仅记录后台单调上报账本推进，不在前端叠加乐观值。
        _logger.LogDebug("云端听歌等级上报账本推进: ledgerSeconds={TotalSeconds}", updatedTotalSeconds);
    }

    private void ClearCachedGrade()
    {
        bool hadGrade;
        lock (_stateGate)
        {
            hadGrade = _currentGrade is not null;
            _currentGrade = null;
            _gradeAccountKey = "";
            _lastGradeRefreshAt = DateTimeOffset.MinValue;
        }

        if (hadGrade)
            GradeInfoChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            // 退出前先把在途/当前曲目的 CSCC end 结算送出（在 ThreadPool 等待避免 UI 同步上下文死锁，限时防止阻塞关闭）。
            Task.Run(() => _csccCoordinator.Flush(CsccListeningSessionCoordinator.StateInterrupted))
                .Wait(ShutdownCsccFlushTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "退出时等待 CSCC 结算完成超时或异常。");
        }

        _csccCoordinator.Dispose();
    }
}
