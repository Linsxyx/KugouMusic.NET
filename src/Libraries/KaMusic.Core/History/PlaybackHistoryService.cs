using System.Collections.Concurrent;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using KuGou.Net.Protocol.Session;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.History;

/// <summary>
///     听歌记录核心服务，负责本地播放历史采集、查询与云端同步协同。
/// </summary>
public sealed class PlaybackHistoryService : IDisposable
{
    private readonly CoreStorageContext _storage;
    private readonly SqliteKvStore _kvStore;
    private readonly KgSessionManager _sessionManager;
    private readonly CloudListeningSyncService _cloudSync;
    private readonly ILogger<PlaybackHistoryService> _logger;
    private readonly ListeningRecorder _recorder;
    private readonly ListeningStatsQuery _query;
    private readonly ConcurrentDictionary<string, Lazy<Task>> _legacyMigrations = new(StringComparer.Ordinal);
    private int _disposed;

    public PlaybackHistoryService(
        KgSessionManager sessionManager,
        CloudListeningSyncService cloudSync,
        ILogger<PlaybackHistoryService>? logger = null,
        CoreStorageContext? storage = null,
        SqliteKvStore? kvStore = null,
        string? clientName = null)
    {
        _sessionManager = sessionManager;
        _cloudSync = cloudSync;
        _logger = logger ?? NullLogger<PlaybackHistoryService>.Instance;
        _storage = storage ?? CoreStorageContext.Default;
        _kvStore = kvStore ?? new SqliteKvStore(_storage);

        _storage.EnsureDatabaseCreated();
        var store = new ListeningHistoryStore(_storage.CreateConnection);
        _query = new ListeningStatsQuery(store);
        var resolvedClient = !string.IsNullOrWhiteSpace(clientName)
            ? clientName
            : OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()
                ? ListeningClients.Mobile
                : ListeningClients.Desktop;
        _recorder = new ListeningRecorder(
            store,
            resolvedClient,
            ResolveUserId,
            ex => _logger.LogWarning(ex, "写入听歌记录失败。"));
        _recorder.HistoryChanged += (_, _) => HistoryChanged?.Invoke(this, EventArgs.Empty);
        _recorder.ListenTimeCredited += (track, deltaMs) => _cloudSync.OnListenTimeCredited(track, deltaMs);
    }

    /// <summary>历史数据变化（新播放 / 删除 / 导入），在后台线程触发。</summary>
    public event EventHandler? HistoryChanged;

    public string CurrentUserId => _recorder.CurrentUserId;

    private string ResolveUserId()
    {
#if DEBUG
        var overrideUser = Environment.GetEnvironmentVariable("KG_LISTENING_USER");
        if (!string.IsNullOrWhiteSpace(overrideUser))
            return overrideUser;
#endif
        return _sessionManager.Session.UserId;
    }

    /// <summary>一首歌真正开始播放（音频启动成功或自动过渡切入）。</summary>
    public void OnTrackStarted(Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        _cloudSync.OnTrackStarted(track);

        var listeningTrack = TrackListeningMapper.ToListeningTrack(track);
        if (listeningTrack is null)
            return;

        _ = EnsureLegacyMigratedAsync(CurrentUserId);
        _recorder.TrackStarted(listeningTrack);
    }

    /// <summary>播放进度采样，在高频播放计时器里调用，只做内存累加。</summary>
    public void Tick(double positionSeconds, double playbackRate, bool counting)
    {
        _recorder.Tick(positionSeconds, playbackRate, counting);
        if (counting)
            _cloudSync.OnPlaybackProgress(positionSeconds);
    }

    /// <summary>拖动进度 / seek 后丢弃跨越的一段。</summary>
    public void ResetListeningPosition() => _recorder.ResetPosition();

    /// <summary>当前歌曲自然播完或自动过渡到下一首。</summary>
    public void OnTrackCompleted()
    {
        _recorder.TrackCompleted();
        _cloudSync.OnTrackCompleted();
    }

    /// <summary>暂停时把已累计的时长落库。</summary>
    public void FlushListening() => _recorder.Flush();

    /// <summary>停止播放。</summary>
    public void OnPlaybackStopped()
    {
        _cloudSync.OnPlaybackStopped();
        _recorder.Stop();
    }

    public async Task<ListeningDashboard> GetDashboardAsync(
        ListeningRangeKind kind,
        DateOnly heatmapFrom,
        int topAlbumLimit = 4)
    {
        var userId = CurrentUserId;
        await EnsureLegacyMigratedAsync(userId);
        var today = DateOnly.FromDateTime(DateTime.Now);
        return await Task.Run(() => _query.GetDashboard(userId, kind, today, heatmapFrom, topAlbumLimit: topAlbumLimit));
    }

    public async Task<TimelinePage> GetTimelinePageAsync(ListeningRange range, TimelineCursor? cursor, int pageSize = 60)
    {
        var userId = CurrentUserId;
        await EnsureLegacyMigratedAsync(userId);
        return await Task.Run(() => _query.GetTimelinePage(userId, range, cursor, pageSize));
    }

    /// <summary>查询当前账号本地可补传到酷狗云端的在线曲目快照。</summary>
    public async Task<CloudUploadSnapshot> GetCloudUploadSnapshotAsync()
    {
        var userId = CurrentUserId;
        await EnsureLegacyMigratedAsync(userId);
        return await Task.Run(() => _query.GetCloudUploadSnapshot(userId));
    }

    /// <summary>把通过 Hash 反查得到的 mix_song_id 回填到本地历史库。</summary>
    public Task<int> BackfillMixSongIdsAsync(IReadOnlyList<(string SongKey, long MixSongId)> updates) =>
        _recorder.UpdateMixSongIdsAsync(updates);

    public Task<int> DeleteSongAsync(string songKey) => _recorder.DeleteSongAsync(songKey);

    /// <summary>按曲目身份（songKey / mixSongId / 在线 hash）删除本机播放历史。</summary>
    public Task<int> DeleteSongByIdentityAsync(string? songKey, long mixSongId, string? hash) =>
        _recorder.DeleteSongByIdentityAsync(songKey, mixSongId, hash);

    /// <summary>清空范围内历史，null 表示全部。</summary>
    public Task<int> ClearAsync(ListeningRange? range) => _recorder.DeleteRangeAsync(range);

    public Task DrainAsync() => _recorder.DrainAsync();

    private Task EnsureLegacyMigratedAsync(string userId)
    {
        var lazy = _legacyMigrations.GetOrAdd(
            userId,
            id => new Lazy<Task>(
                () => Task.Run(() => LoadAndMigrateLegacyAsync(id)),
                LazyThreadSafetyMode.ExecutionAndPublication));
        return lazy.Value;
    }

    private async Task LoadAndMigrateLegacyAsync(string userId)
    {
        try
        {
            var items = PlaybackHistoryLegacyMigration.Load(_storage, _kvStore, userId, _logger);
            if (items.Count == 0)
                return;

            var imported = await _recorder.ImportLegacyAsync(userId, items).ConfigureAwait(false);
            PlaybackHistoryLegacyMigration.Delete(_storage, _kvStore, userId, _logger);
            _logger.LogInformation("已迁移旧版播放历史 {Count} 条。 userId={UserId}", imported, userId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "迁移旧版播放历史失败。 userId={UserId}", userId);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _recorder.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "关闭听歌记录器失败。");
        }
    }
}
