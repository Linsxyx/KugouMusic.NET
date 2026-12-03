using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;

// 桌面端云端播放历史上传、云端历史分页拉取与听歌等级时长周期同步服务。

namespace KugouAvaloniaPlayer.Services;

public readonly record struct CloudBatchUploadResult(int UploadedCount, int FailedCount, int SkippedCount);

public sealed class CloudListeningSyncService : IDisposable
{
    private const int BatchUploadChunkSize = 30;
    private static readonly TimeSpan BatchUploadDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan GradeRefreshMinInterval = TimeSpan.FromSeconds(15);

    private readonly ReportClient _reportClient;
    private readonly UserClient _userClient;
    private readonly SongClient _songClient;
    private readonly KgSessionManager _sessionManager;
    private readonly IMessenger _messenger;
    private readonly ILogger<CloudListeningSyncService> _logger;
    private readonly CloudPlayHistoryUploadGate _uploadGate = new();
    private readonly CloudGradeSyncCoordinator _gradeCoordinator;
    private readonly Lock _stateGate = new();

    private long _activeOnlineMixSongId;
    private double _activeTrackDurationSeconds;
    private GradeInfoModel? _currentGrade;
    private string _gradeAccountKey = "";
    private DateTimeOffset _lastGradeRefreshAt = DateTimeOffset.MinValue;
    private int _isRefreshingGrade;
    private int _disposed;

    public CloudListeningSyncService(
        ReportClient reportClient,
        UserClient userClient,
        SongClient songClient,
        KgSessionManager sessionManager,
        IMessenger messenger,
        ILogger<CloudListeningSyncService> logger)
    {
        _reportClient = reportClient;
        _userClient = userClient;
        _songClient = songClient;
        _sessionManager = sessionManager;
        _messenger = messenger;
        _logger = logger;

        _gradeCoordinator = new CloudGradeSyncCoordinator(
            accountKeyProvider: ResolveAccountKey,
            fetchServerTotalSecondsAsync: FetchServerTotalSecondsAsync,
            reportProgressAsync: ReportGradeProgressAsync,
            onLedgerUpdated: HandleLedgerUpdated,
            onWarning: (msg, ex) =>
            {
                if (ex is not null)
                    _logger.LogWarning(ex, "{Message}", msg);
                else
                    _logger.LogWarning("{Message}", msg);
            });

        _messenger.Register<AuthStateChangedEvent>(this, static (recipient, message) =>
        {
            ((CloudListeningSyncService)recipient).OnAuthStateChanged(message.IsLoggedIn);
        });
    }

    public event EventHandler? GradeInfoChanged;
    public event EventHandler? CloudHistoryUploaded;

    public bool IsLoggedIn => !string.IsNullOrEmpty(ResolveAccountKey());

    public GradeInfoModel? CurrentGrade
    {
        get
        {
            lock (_stateGate)
                return _currentGrade;
        }
    }

    /// <summary>切歌时登记当前在线歌曲并重置本次云端历史上传门控。</summary>
    public void OnTrackStarted(SongItem song)
    {
        var isOnline = ListeningTrackMapper.ResolveSource(song) == ListeningSource.Online && song.AlbumAudioId > 0;
        var mixSongId = isOnline ? song.AlbumAudioId : 0;

        lock (_stateGate)
        {
            _activeOnlineMixSongId = mixSongId;
            _activeTrackDurationSeconds = song.DurationSeconds;
        }

        _uploadGate.Reset(mixSongId);
    }

    /// <summary>播放进度回调：达到上传门槛后单次上报云端播放历史。</summary>
    public void OnPlaybackProgress(double positionSeconds)
    {
        if (!IsLoggedIn)
            return;

        long mixSongId;
        double durationSeconds;
        lock (_stateGate)
        {
            mixSongId = _activeOnlineMixSongId;
            durationSeconds = _activeTrackDurationSeconds;
        }

        if (mixSongId <= 0 || !_uploadGate.TryAcquireUpload(mixSongId, positionSeconds, durationSeconds))
            return;

        var accountKey = ResolveAccountKey();
        _ = UploadHistoryInBackgroundAsync(mixSongId, accountKey);
    }

    /// <summary>接收来自 ListeningRecorder 的有效实听时长，仅对在线曲库曲目累计到云端等级同步桶。</summary>
    public void OnListenTimeCredited(ListeningTrack track, double deltaMs)
    {
        if (track.Source != ListeningSource.Online || track.MixSongId <= 0)
            return;

        _ = _gradeCoordinator.RecordCreditedMs(deltaMs);
    }

    /// <summary>停止播放时清空当前曲目上下文。</summary>
    public void OnPlaybackStopped()
    {
        lock (_stateGate)
        {
            _activeOnlineMixSongId = 0;
            _activeTrackDurationSeconds = 0;
        }

        _uploadGate.Reset(0);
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
                if (grade.TotalListenSeconds is >= 0)
                    _gradeCoordinator.AlignLedgerFromServer(accountKey, grade.TotalListenSeconds.Value);

                var alignedSeconds = Math.Max(grade.TotalListenSeconds ?? 0, _gradeCoordinator.GradeLedgerSeconds);
                if (alignedSeconds > 0 || grade.TotalListenSeconds.HasValue)
                    grade.TotalListenSeconds = alignedSeconds;

                lock (_stateGate)
                {
                    _currentGrade = grade;
                    _gradeAccountKey = accountKey;
                    _lastGradeRefreshAt = DateTimeOffset.UtcNow;
                }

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

    /// <summary>分页拉取酷狗云端播放历史。</summary>
    public Task<CloudPlayHistoryResponse?> GetCloudHistoryPageAsync(string? cursor = null)
    {
        return _userClient.GetPlayHistoryPageAsync(cursor);
    }

    /// <summary>将本地在线听歌记录补全缺失的 mix_song_id 后，按每批 30 首分批补传到酷狗云端播放历史。</summary>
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

        // 先合并已有 mix_song_id 的曲目（按 mix_song_id 去重，保留最近时间戳与累加播放次数）
        var merged = new Dictionary<long, (long LastPlayedSec, int PlayCount)>();
        foreach (var item in snapshot.Uploadable)
            MergeCandidate(merged, item.MixSongId, item.LastPlayedAtUnixSeconds, item.PlayCount);

        var unresolvedCount = 0;
        var resolvedPairs = new List<(string SongKey, long MixSongId)>();

        // 1. 针对早期缺失 mix_song_id 的在线歌曲，按每批 30 首调用权限接口反查 album_audio_id
        if (snapshot.ResolvableByHash.Count > 0)
        {
            var resolveTotal = snapshot.ResolvableByHash.Count;
            var resolvedProcessed = 0;
            onStageProgress?.Invoke($"补全曲目 ID 0/{resolveTotal}");

            for (var offset = 0; offset < resolveTotal; offset += BatchUploadChunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
                    return new CloudBatchUploadResult(0, resolveTotal - resolvedProcessed, snapshot.SkippedSongCount);

                var count = Math.Min(BatchUploadChunkSize, resolveTotal - offset);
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

        // 2. 按最近播放时间倒序分批上传（每批 30 首）
        var uploadList = new List<PlayHistoryUploadEntry>(merged.Count);
        foreach (var (mixSongId, (lastPlayedSec, playCount)) in merged)
            uploadList.Add(new PlayHistoryUploadEntry(mixSongId, lastPlayedSec, playCount));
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
                var response = await _reportClient.UploadPlayHistoryBatchAsync(batch).ConfigureAwait(false);
                var ok = response is { } json &&
                         json.TryGetProperty("status", out var statusProp) &&
                         statusProp.TryGetInt32(out var status) &&
                         status == 1;
                if (ok)
                    uploaded += count;
                else
                    failed += count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "批量补传云端播放历史失败: offset={Offset}, count={Count}", offset, count);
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

        return $"{session.UserId}:{session.Token}";
    }

    private async Task UploadHistoryInBackgroundAsync(long mixSongId, string accountKey)
    {
        try
        {
            if (!string.Equals(ResolveAccountKey(), accountKey, StringComparison.Ordinal))
                return;

            var response = await _reportClient.UploadPlayHistoryAsync(mixSongId).ConfigureAwait(false);
            if (response is { } json &&
                json.TryGetProperty("status", out var statusProp) &&
                statusProp.TryGetInt32(out var status) &&
                status == 1)
            {
                _logger.LogDebug("已上传云端播放历史: mixSongId={MixSongId}", mixSongId);
                CloudHistoryUploaded?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "上传云端播放历史失败: mixSongId={MixSongId}", mixSongId);
        }
    }

    private async Task<long?> FetchServerTotalSecondsAsync()
    {
        var grade = await _reportClient.GetGradeInfoAsync().ConfigureAwait(false);
        if (grade is not { IsSuccess: true } || grade.TotalListenSeconds is not >= 0)
            return null;

        var accountKey = ResolveAccountKey();
        if (!string.IsNullOrEmpty(accountKey))
        {
            lock (_stateGate)
            {
                _currentGrade = grade;
                _gradeAccountKey = accountKey;
                _lastGradeRefreshAt = DateTimeOffset.UtcNow;
            }
        }

        return grade.TotalListenSeconds.Value;
    }

    private async Task<bool> ReportGradeProgressAsync(long dSec, int diffSec)
    {
        var result = await _reportClient.ReportGradeProgressAsync(dSec, diffSec).ConfigureAwait(false);
        return result.Accepted;
    }

    private void HandleLedgerUpdated(long updatedTotalSeconds)
    {
        lock (_stateGate)
        {
            if (_currentGrade is not null)
            {
                _currentGrade = _currentGrade with { TotalListenSeconds = updatedTotalSeconds };
            }
            else
            {
                _currentGrade = new GradeInfoModel
                {
                    Status = 1,
                    ErrorCode = 0,
                    TotalListenSeconds = updatedTotalSeconds
                };
            }
        }

        _logger.LogDebug("云端听歌等级时长同步成功: totalSeconds={TotalSeconds}", updatedTotalSeconds);
        GradeInfoChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnAuthStateChanged(bool isLoggedIn)
    {
        _gradeCoordinator.Reset();
        _uploadGate.Reset(0);
        ClearCachedGrade();

        if (isLoggedIn)
            _ = RefreshGradeInfoAsync(force: true);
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

        _messenger.UnregisterAll(this);
    }
}
