using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.History;

/// <summary>
///     酷狗概念版云端播放历史的单条归并记录（按曲目去重，保留最新播放时间与元数据）。
/// </summary>
public sealed record CloudHistoryRecord
{
    public string RecordKey { get; init; } = "";
    public long MixSongId { get; init; }
    public long PlayedAtUnixSeconds { get; init; }
    public int PlayCount { get; init; }
    public long Sequence { get; init; }
    public string Name { get; init; } = "";
    public string SingerText { get; init; } = "";
    public List<SingerLite> Singers { get; init; } = [];
    public string Hash { get; init; } = "";
    public string AlbumId { get; init; } = "";
    public string AlbumName { get; init; } = "";
    public string? Cover { get; init; }
    public long DurationMs { get; init; }
    public long AudioId { get; init; }
    public long FileId { get; init; }

    public ListeningSong ToListeningSong()
    {
        var singerInput = Singers.Count > 0
            ? Singers.Select(static s => (s.Id, s.Name, string.IsNullOrWhiteSpace(s.SingerPic) ? null : s.SingerPic)).ToList()
            : null;
        var artists = SongKeyResolver.BuildArtists(singerInput, SingerText);
        var resolvedKey = SongKeyResolver.ResolveSongKey(
                              ListeningSource.Online,
                              MixSongId,
                              Hash,
                              localPath: null,
                              Name,
                              SingerText)
                          ?? (string.IsNullOrWhiteSpace(RecordKey) ? $"cloud:{MixSongId}" : $"cloud:{RecordKey}");

        return new ListeningSong
        {
            SongKey = resolvedKey,
            Source = ListeningSource.Online,
            Name = string.IsNullOrWhiteSpace(Name) ? "未知歌曲" : Name,
            SingerText = string.IsNullOrWhiteSpace(SingerText) ? "未知歌手" : SingerText,
            Artists = artists,
            AlbumId = AlbumId,
            AlbumName = AlbumName,
            Cover = string.IsNullOrWhiteSpace(Cover) ? null : Cover,
            DurationMs = DurationMs,
            Hash = Hash,
            MixSongId = MixSongId,
            AudioId = AudioId,
            FileId = FileId
        };
    }

    public static string BuildRecordKey(long mixSongId, string? hash, string? historyId)
    {
        if (mixSongId > 0)
            return "mxid:" + mixSongId.ToString(CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(hash))
            return "hash:" + hash.Trim().ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(historyId))
            return "id:" + historyId.Trim();

        return "";
    }
}

/// <summary>
///     按账号持久化到 SQLite KV 的云端播放历史快照与删除水位。
/// </summary>
public sealed class CloudHistorySnapshot
{
    public int SchemaVersion { get; set; } = 1;
    public string UserId { get; set; } = "";
    public string? LastCursor { get; set; }
    public long LastSyncedAtUnixSeconds { get; set; }
    public List<CloudHistoryRecord> Records { get; set; } = [];
    public Dictionary<long, long> DeletedAtUnixSeconds { get; set; } = [];
}

/// <summary>
///     云端播放历史当前内存态只读视图。
/// </summary>
public sealed record CloudHistorySyncState(
    string UserId,
    bool IsSyncing,
    bool HasSyncedOnce,
    bool IsFromCache,
    DateTimeOffset? LastSyncedAt,
    string? LastError,
    IReadOnlyList<CloudHistoryRecord> Records);

/// <summary>
///     单次云端播放历史同步结果。
/// </summary>
public sealed record CloudHistorySyncResult(
    bool Success,
    int PagesFetched,
    int TotalRecords,
    string? ErrorMessage,
    IReadOnlyList<CloudHistoryRecord> Records);

/// <summary>
///     按账号隔离的云端播放历史 SQLite KV 缓存存储（不写入 play_events，不污染本地听歌统计）。
/// </summary>
public sealed class CloudPlayHistoryCacheStore(
    SqliteKvStore? kvStore = null,
    ILogger<CloudPlayHistoryCacheStore>? logger = null)
{
    private const int CurrentSchemaVersion = 1;
    private const string StoreScope = "cloud_play_history";

    private readonly SqliteKvStore? _kvStore = kvStore;
    private readonly ILogger<CloudPlayHistoryCacheStore> _logger = logger ?? NullLogger<CloudPlayHistoryCacheStore>.Instance;

    public CloudHistorySnapshot? Load(string userId)
    {
        if (_kvStore is null || string.IsNullOrWhiteSpace(userId) || userId == "0")
            return null;

        try
        {
            var json = _kvStore.LoadValue(StoreScope, BuildKey(userId));
            if (string.IsNullOrWhiteSpace(json))
                return null;

            var snapshot = JsonSerializer.Deserialize(json, CloudPlayHistoryCacheJsonContext.Default.CloudHistorySnapshot);
            if (snapshot is null)
                return null;

            snapshot.SchemaVersion = snapshot.SchemaVersion <= 0 ? CurrentSchemaVersion : snapshot.SchemaVersion;
            snapshot.UserId = string.IsNullOrWhiteSpace(snapshot.UserId) ? userId.Trim() : snapshot.UserId;
            snapshot.Records ??= [];
            snapshot.DeletedAtUnixSeconds ??= [];
            return snapshot;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取云端播放历史缓存失败: userId={UserId}", userId);
            return null;
        }
    }

    public void Save(CloudHistorySnapshot snapshot)
    {
        if (_kvStore is null || string.IsNullOrWhiteSpace(snapshot.UserId) || snapshot.UserId == "0")
            return;

        try
        {
            snapshot.SchemaVersion = CurrentSchemaVersion;
            var json = JsonSerializer.Serialize(snapshot, CloudPlayHistoryCacheJsonContext.Default.CloudHistorySnapshot);
            _kvStore.SaveValue(StoreScope, BuildKey(snapshot.UserId), json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存云端播放历史缓存失败: userId={UserId}", snapshot.UserId);
        }
    }

    public void Clear(string userId)
    {
        if (_kvStore is null || string.IsNullOrWhiteSpace(userId) || userId == "0")
            return;

        try
        {
            _kvStore.DeleteValue(StoreScope, BuildKey(userId));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理云端播放历史缓存失败: userId={UserId}", userId);
        }
    }

    private static string BuildKey(string userId) => $"v1:{userId.Trim()}";
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true
)]
[JsonSerializable(typeof(CloudHistorySnapshot))]
internal partial class CloudPlayHistoryCacheJsonContext : JsonSerializerContext;
