using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;

namespace KaMusic.Core.History;

// 旧版播放历史（kv_store 里的 100 条 JSON / 更早的 playback_history_{uid}.json）一次性迁移成听歌事件。
internal static class PlaybackHistoryLegacyMigration
{
    private const string StoreScope = "playback_history";

    public static IReadOnlyList<(ListeningTrack Track, DateTimeOffset PlayedAt)> Load(
        CoreStorageContext storage,
        SqliteKvStore kvStore,
        string userId,
        ILogger logger)
    {
        try
        {
            var json = kvStore.LoadValue(StoreScope, userId);
            if (string.IsNullOrWhiteSpace(json))
            {
                var filePath = GetLegacyFilePath(storage, userId);
                if (!File.Exists(filePath))
                    return [];
                json = File.ReadAllText(filePath);
            }

            var model = JsonSerializer.Deserialize(json, PlaybackHistoryJsonContext.Default.PlaybackHistoryFileModel);
            if (model?.Items is not { Count: > 0 })
                return [];

            var fallback = DateTimeOffset.Now;
            var result = new List<(ListeningTrack, DateTimeOffset)>(model.Items.Count);
            for (var i = 0; i < model.Items.Count; i++)
            {
                var item = model.Items[i];
                var track = TrackListeningMapper.ToListeningTrack(ToTrack(item));
                if (track is null)
                    continue;

                var playedAt = DateTimeOffset.TryParse(item.PlayedAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var parsed)
                    ? parsed
                    : fallback.AddSeconds(-i);
                result.Add((track, playedAt));
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "读取旧版播放历史失败，跳过迁移。 userId={UserId}", userId);
            return [];
        }
    }

    public static void Delete(
        CoreStorageContext storage,
        SqliteKvStore kvStore,
        string userId,
        ILogger logger)
    {
        try
        {
            kvStore.DeleteValue(StoreScope, userId);
            SqliteKvStore.DeleteFileIfExists(GetLegacyFilePath(storage, userId));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "删除旧版播放历史失败。 userId={UserId}", userId);
        }
    }

    private static string GetLegacyFilePath(CoreStorageContext storage, string userId)
    {
        return Path.Combine(storage.DataDirectory, $"playback_history_{userId}.json");
    }

    private static Track ToTrack(PlaybackHistoryItem item)
    {
        return new Track
        {
            Name = item.Name,
            Singer = item.Singer,
            Hash = item.Hash,
            AlbumId = item.AlbumId,
            AlbumAudioId = item.AlbumAudioId,
            AlbumName = item.AlbumName,
            AudioId = item.AudioId,
            FileId = item.FileId,
            Singers = item.Singers ?? [],
            CoverUrl = item.Cover,
            DurationSeconds = item.DurationSeconds,
            LocalFilePath = item.LocalFilePath,
            LocalSourceType = item.LocalSourceType,
            RemoteUrl = item.RemoteUrl,
            PlaybackSource = item.PlaybackSource
        };
    }
}

public sealed class PlaybackHistoryFileModel
{
    public int SchemaVersion { get; set; } = 1;
    public string UserId { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public List<PlaybackHistoryItem> Items { get; set; } = new();
}

public sealed class PlaybackHistoryItem
{
    public string Hash { get; set; } = "";
    public long FileId { get; set; }
    public string Name { get; set; } = "";
    public string Singer { get; set; } = "";
    public List<SingerLite> Singers { get; set; } = new();
    public string AlbumId { get; set; } = "";
    public long AlbumAudioId { get; set; }
    public string AlbumName { get; set; } = "";
    public long AudioId { get; set; }
    public string? Cover { get; set; }
    public double DurationSeconds { get; set; }
    public string? LocalFilePath { get; set; }
    public string? LocalSourceType { get; set; }
    public string? RemoteUrl { get; set; }
    public TrackPlaybackSource PlaybackSource { get; set; } = TrackPlaybackSource.Default;
    public string PlayedAt { get; set; } = "";
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true
)]
[JsonSerializable(typeof(PlaybackHistoryFileModel))]
internal partial class PlaybackHistoryJsonContext : JsonSerializerContext;
