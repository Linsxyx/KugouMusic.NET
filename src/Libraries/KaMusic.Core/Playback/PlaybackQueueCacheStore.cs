using System.Text.Json;
using System.Text.Json.Serialization;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZLinq;

namespace KaMusic.Core.Playback;

public sealed class PlaybackQueueTrackSnapshot
{
    public string CurrentTrackKey { get; init; } = "";
    public int CurrentIndex { get; init; } = -1;
    public IReadOnlyList<Track> Tracks { get; init; } = [];
}

/// <summary>
///     实例化播放队列 SQLite KV 持久化（100% 兼容历史 playback_queue/app JSON 格式）。
/// </summary>
public sealed class PlaybackQueueCacheStore(
    SqliteKvStore? kvStore = null,
    ILogger<PlaybackQueueCacheStore>? logger = null)
{
    private const int CacheSchemaVersion = 1;
    private const string StoreScope = "playback_queue";
    private const string StoreKey = "app";

    private readonly SqliteKvStore _kvStore = kvStore ?? SqliteKvStore.Default;
    private readonly ILogger<PlaybackQueueCacheStore> _logger = logger ?? NullLogger<PlaybackQueueCacheStore>.Instance;

    public PlaybackQueueTrackSnapshot? Load()
    {
        try
        {
            var json = _kvStore.LoadValue(StoreScope, StoreKey);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            var model = JsonSerializer.Deserialize(json, PlaybackQueueCacheJsonContext.Default.PlaybackQueueCacheFileModel);
            if (model?.Items == null || model.Items.Count == 0)
                return null;

            model.SchemaVersion = model.SchemaVersion <= 0 ? CacheSchemaVersion : model.SchemaVersion;
            model.UpdatedAt = string.IsNullOrWhiteSpace(model.UpdatedAt)
                ? DateTimeOffset.Now.ToString("O")
                : model.UpdatedAt;
            var rawCurrentIndex = model.CurrentIndex ?? -1;
            var validItems = new List<PlaybackQueueCacheItem>(model.Items.Count);
            var mappedCurrentIndex = -1;
            for (var i = 0; i < model.Items.Count; i++)
            {
                var item = model.Items[i];
                if (!IsValidCacheItem(item))
                    continue;

                if (i == rawCurrentIndex)
                    mappedCurrentIndex = validItems.Count;

                validItems.Add(item);
            }

            model.Items = validItems;

            if (model.Items.Count == 0)
                return null;

            return new PlaybackQueueTrackSnapshot
            {
                CurrentTrackKey = model.CurrentSongKey ?? "",
                CurrentIndex = mappedCurrentIndex,
                Tracks = model.Items.AsValueEnumerable().Select(ToTrack).ToList()
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取播放队列缓存失败。");
            return null;
        }
    }

    public void Save(IReadOnlyList<Track> tracks, Track? currentTrack, int currentIndex = -1)
    {
        try
        {
            if (tracks.Count == 0)
            {
                _kvStore.DeleteValue(StoreScope, StoreKey);
                return;
            }

            var model = new PlaybackQueueCacheFileModel
            {
                SchemaVersion = CacheSchemaVersion,
                UpdatedAt = DateTimeOffset.Now.ToString("O"),
                CurrentSongKey = BuildTrackKey(currentTrack),
                CurrentIndex = currentIndex >= 0 && currentIndex < tracks.Count ? currentIndex : null,
                Items = tracks.AsValueEnumerable().Select(ToCacheItem).ToList()
            };

            var json = JsonSerializer.Serialize(model, PlaybackQueueCacheJsonContext.Default.PlaybackQueueCacheFileModel);
            _kvStore.SaveValue(StoreScope, StoreKey, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入播放队列缓存失败。");
        }
    }

    public static string BuildTrackKey(Track? track)
    {
        if (track == null)
            return "";

        if (!string.IsNullOrWhiteSpace(track.Hash))
            return $"hash:{track.Hash.Trim().ToLowerInvariant()}";

        if (!string.IsNullOrWhiteSpace(track.LocalFilePath))
        {
            return LocalMediaAccess.IsContentUri(track.LocalFilePath) ||
                   track.LocalFilePath.StartsWith("jellyfin://", StringComparison.OrdinalIgnoreCase)
                ? $"local:{track.LocalFilePath}"
                : $"local:{Path.GetFullPath(track.LocalFilePath).ToLowerInvariant()}";
        }

        if (track.FileId > 0)
            return $"file:{track.FileId}";

        return $"song:{track.Name.Trim().ToLowerInvariant()}:{track.Singer.Trim().ToLowerInvariant()}";
    }

    public static int ResolveCurrentIndex(
        IReadOnlyList<Track> tracks,
        string? currentTrackKey,
        int cachedCurrentIndex)
    {
        if (tracks.Count == 0)
            return -1;

        if (cachedCurrentIndex >= 0 && cachedCurrentIndex < tracks.Count &&
            (string.IsNullOrWhiteSpace(currentTrackKey) ||
             string.Equals(BuildTrackKey(tracks[cachedCurrentIndex]), currentTrackKey, StringComparison.Ordinal)))
        {
            return cachedCurrentIndex;
        }

        if (!string.IsNullOrWhiteSpace(currentTrackKey))
        {
            for (var i = 0; i < tracks.Count; i++)
            {
                if (string.Equals(BuildTrackKey(tracks[i]), currentTrackKey, StringComparison.Ordinal))
                    return i;
            }
        }

        return 0;
    }

    private static bool IsValidCacheItem(PlaybackQueueCacheItem item) =>
        !string.IsNullOrWhiteSpace(item.Hash) ||
        !string.IsNullOrWhiteSpace(item.LocalFilePath) ||
        item.FileId > 0 ||
        !string.IsNullOrWhiteSpace(item.Name);

    private static PlaybackQueueCacheItem ToCacheItem(Track track) => new()
    {
        Hash = track.Hash,
        FileId = track.FileId,
        Name = track.Name,
        Singer = track.Singer,
        Singers = track.Singers.Count > 0 ? [.. track.Singers] : [],
        AlbumId = track.AlbumId,
        AlbumAudioId = track.AlbumAudioId,
        AlbumName = track.AlbumName,
        AudioId = track.AudioId,
        Cover = track.CoverUrl,
        DurationSeconds = track.DurationSeconds,
        LocalFilePath = track.LocalFilePath,
        LocalSourceType = track.LocalSourceType,
        LocalTrackId = track.LocalTrackId,
        RemoteUrl = track.RemoteUrl,
        PlaybackSource = track.PlaybackSource
    };

    private static Track ToTrack(PlaybackQueueCacheItem item) => new()
    {
        Name = string.IsNullOrWhiteSpace(item.Name) ? "未知" : item.Name,
        Singer = string.IsNullOrWhiteSpace(item.Singer) ? "未知" : item.Singer,
        Hash = item.Hash,
        AlbumId = item.AlbumId,
        AlbumAudioId = item.AlbumAudioId,
        AlbumName = item.AlbumName,
        AudioId = item.AudioId,
        FileId = item.FileId,
        Singers = item.Singers ?? [],
        CoverUrl = string.IsNullOrWhiteSpace(item.Cover) ? null : item.Cover,
        DurationSeconds = item.DurationSeconds,
        LocalFilePath = item.LocalFilePath,
        LocalSourceType = item.LocalSourceType,
        LocalTrackId = item.LocalTrackId,
        RemoteUrl = item.RemoteUrl,
        PlaybackSource = item.PlaybackSource
    };
}

public sealed class PlaybackQueueCacheFileModel
{
    public int SchemaVersion { get; set; } = 1;
    public string UpdatedAt { get; set; } = "";
    public string? CurrentSongKey { get; set; }
    public int? CurrentIndex { get; set; }
    public List<PlaybackQueueCacheItem> Items { get; set; } = new();
}

public sealed class PlaybackQueueCacheItem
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
    public long LocalTrackId { get; set; }
    public string? RemoteUrl { get; set; }
    public TrackPlaybackSource PlaybackSource { get; set; } = TrackPlaybackSource.Default;
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true
)]
[JsonSerializable(typeof(PlaybackQueueCacheFileModel))]
internal partial class PlaybackQueueCacheJsonContext : JsonSerializerContext;
