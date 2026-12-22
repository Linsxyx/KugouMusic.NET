using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;

// 听歌记录入口：把播放器事件转交给共享的 ListeningRecorder，并为历史页提供统计查询。

namespace KugouAvaloniaPlayer.Services;

public sealed class PlaybackHistoryService : IDisposable
{
    private readonly KgSessionManager _sessionManager;
    private readonly CloudListeningSyncService _cloudSync;
    private readonly ILogger<PlaybackHistoryService> _logger;
    private readonly ListeningRecorder _recorder;
    private readonly ListeningStatsQuery _query;
    private readonly ConcurrentDictionary<string, Task> _legacyMigrations = new(StringComparer.Ordinal);
    private int _disposed;

    public PlaybackHistoryService(
        KgSessionManager sessionManager,
        CloudListeningSyncService cloudSync,
        ILogger<PlaybackHistoryService> logger)
    {
        _sessionManager = sessionManager;
        _cloudSync = cloudSync;
        _logger = logger;
        AppDatabase.EnsureDatabaseCreated();
        var store = new ListeningHistoryStore(AppDatabase.CreateConnection);
        _query = new ListeningStatsQuery(store);
        _recorder = new ListeningRecorder(
            store,
            OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? ListeningClients.Mobile : ListeningClients.Desktop,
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
        // 调试截图用：把听歌记录切到独立测试用户，避免读写真实数据。
        var overrideUser = Environment.GetEnvironmentVariable("KG_LISTENING_USER");
        if (!string.IsNullOrWhiteSpace(overrideUser))
            return overrideUser;
#endif
        return _sessionManager.Session.UserId;
    }

    /// <summary>一首歌真正开始播放（音频启动成功或自动过渡切入）。</summary>
    public void OnTrackStarted(SongItem song)
    {
        _cloudSync.OnTrackStarted(song);

        var track = ListeningTrackMapper.ToTrack(song);
        if (track is null)
            return;

        // 旧数据导入与本次事件同在记录器的串行队列里，导入一定先于新事件落库。
        _ = EnsureLegacyMigratedAsync(CurrentUserId);
        _recorder.TrackStarted(track);
    }

    /// <summary>播放进度采样，在 16ms 播放计时器里调用，只做内存累加。</summary>
    public void Tick(double positionSeconds, double playbackRate, bool counting)
    {
        _recorder.Tick(positionSeconds, playbackRate, counting);
        if (counting)
            _cloudSync.OnPlaybackProgress(positionSeconds);
    }

    /// <summary>拖动进度 / seek 后丢弃跨越的一段。</summary>
    public void ResetListeningPosition() => _recorder.ResetPosition();

    /// <summary>当前歌曲自然播完或自动过渡到下一首。</summary>
    public void OnTrackCompleted() => _recorder.TrackCompleted();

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

    /// <summary>清空范围内历史，null 表示全部。</summary>
    public Task<int> ClearAsync(ListeningRange? range) => _recorder.DeleteRangeAsync(range);

    private Task EnsureLegacyMigratedAsync(string userId)
    {
        return _legacyMigrations.GetOrAdd(userId, id =>
        {
            var items = PlaybackHistoryLegacyMigration.Load(id, _logger);
            if (items.Count == 0)
                return Task.CompletedTask;

            return MigrateAsync(id, items);
        });
    }

    private async Task MigrateAsync(string userId, System.Collections.Generic.IReadOnlyList<(ListeningTrack, DateTimeOffset)> items)
    {
        try
        {
            var imported = await _recorder.ImportLegacyAsync(userId, items);
            PlaybackHistoryLegacyMigration.Delete(userId, _logger);
            _logger.LogInformation("已迁移旧版播放历史 {Count} 条。 userId={UserId}", imported, userId);
        }
        catch (Exception ex)
        {
            // 失败时保留旧数据，下次启动重试。
            _logger.LogWarning(ex, "迁移旧版播放历史失败。 userId={UserId}", userId);
        }
    }

    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            // 退出时尽量把最后一段时长写完，最多等 2 秒。
            _recorder.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "关闭听歌记录器失败。");
        }
    }
}
