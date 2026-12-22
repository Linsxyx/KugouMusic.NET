using System.Globalization;
using KuGou.Net.Abstractions.Models;
using KugouPlayer.ListeningHistory;

namespace KaMusic.Core.History;

/// <summary>播放记录时间线的来源筛选模式。</summary>
public enum HistorySourceFilter
{
    All = 0,
    LocalOnly = 1,
    CloudOnly = 2
}

/// <summary>本机记录与酷狗官方云端历史融合后的单日单曲条目。</summary>
public sealed record MergedTimelineEntry(
    DateOnly Day,
    string GroupKey,
    string? LocalSongKey,
    long CloudMixSongId,
    ListeningSong Song,
    DateTimeOffset LastPlayedAt,
    int LocalPlays,
    int CloudPlayCount,
    long LocalListenedMs,
    bool HasLocal,
    bool HasCloud)
{
    public bool IsCloudOnly => !HasLocal && HasCloud;
    public bool HasValidTimestamp => LastPlayedAt > DateTimeOffset.MinValue;
}

/// <summary>带本地日期投影的云端历史条目，用于按时间范围筛选和按天归并。</summary>
public readonly record struct DatedCloudHistoryRecord(
    DateOnly Day,
    DateTimeOffset PlayedAt,
    CloudHistoryRecord Record);

/// <summary>
///     酷狗概念版云端播放历史日志重放器：
///     按分页日志顺序重放 op=1 新增/更新 与 op=0 墓碑，同时结合本地删除水位与会话墓碑时间防止过期快照复活。
/// </summary>
public sealed class CloudPlayHistoryReplayEngine
{
    private readonly Dictionary<string, CloudHistoryRecord> _working = new(StringComparer.Ordinal);
    private readonly Dictionary<long, long> _deletedWatermarks;
    private readonly Dictionary<long, long> _sessionTombstoneAt = [];
    private long _sequence;

    public CloudPlayHistoryReplayEngine(IDictionary<long, long>? deletedWatermarks = null)
    {
        _deletedWatermarks = deletedWatermarks is not null
            ? new Dictionary<long, long>(deletedWatermarks)
            : [];
    }

    public IReadOnlyDictionary<long, long> RemainingDeletedWatermarks => _deletedWatermarks;

    public void ApplyPage(IReadOnlyList<CloudPlayHistoryItem> items)
    {
        foreach (var entry in items)
        {
            var mixSongId = entry.MixSongId > 0
                ? entry.MixSongId
                : entry.Info?.MixSongId ?? 0;
            var key = CloudHistoryRecord.BuildRecordKey(mixSongId, entry.Info?.Hash, entry.HistoryId);
            if (string.IsNullOrEmpty(key))
                continue;

            var seq = ++_sequence;

            if (entry.IsTombstone)
            {
                _working.Remove(key);
                if (mixSongId > 0)
                {
                    if (entry.PlayedAtUnixSeconds > 0)
                    {
                        if (!_sessionTombstoneAt.TryGetValue(mixSongId, out var prevTomb) || entry.PlayedAtUnixSeconds >= prevTomb)
                            _sessionTombstoneAt[mixSongId] = entry.PlayedAtUnixSeconds;
                    }

                    // 日志中出现墓碑表示服务端已落盘删除；缺 ot 或不早于删除水位时可释放本地删除水位。
                    if (_deletedWatermarks.TryGetValue(mixSongId, out var deletedAt) &&
                        (entry.PlayedAtUnixSeconds <= 0 || entry.PlayedAtUnixSeconds >= deletedAt))
                    {
                        _deletedWatermarks.Remove(mixSongId);
                    }
                }
                continue;
            }

            if (entry.Info is null)
                continue;

            if (string.IsNullOrWhiteSpace(entry.Info.Hash) && mixSongId <= 0)
                continue;

            var playedAt = entry.PlayedAtUnixSeconds > 0 ? entry.PlayedAtUnixSeconds : 0;

            if (mixSongId > 0)
            {
                // 本地已确认删除的水位：早于等于删除时间的过期快照不得复活。
                if (_deletedWatermarks.TryGetValue(mixSongId, out var deletedAt))
                {
                    if (playedAt <= 0 || playedAt <= deletedAt)
                        continue;

                    _deletedWatermarks.Remove(mixSongId);
                }

                // 同一轮重放里若前面已看到更晚时间的 op=0 墓碑（倒序分页场景），拦截更早的过期 op=1；
                // 同秒或更晚（以及缺 ot 的日志顺序重放）则解除墓碑允许重新出现。
                if (_sessionTombstoneAt.TryGetValue(mixSongId, out var tombAt))
                {
                    if (playedAt > 0 && playedAt < tombAt)
                        continue;

                    _sessionTombstoneAt.Remove(mixSongId);
                }
            }

            if (_working.TryGetValue(key, out var existing))
            {
                // 旧播放记录不得覆盖已暂存的更新播放时间。
                if (existing.PlayedAtUnixSeconds > 0 && playedAt > 0 && playedAt < existing.PlayedAtUnixSeconds)
                    continue;

                if (existing.PlayedAtUnixSeconds > 0 && playedAt <= 0)
                    continue;
            }

            _working[key] = new CloudHistoryRecord
            {
                RecordKey = key,
                MixSongId = mixSongId,
                PlayedAtUnixSeconds = playedAt,
                PlayCount = entry.PlayCount,
                Sequence = seq,
                Name = string.IsNullOrWhiteSpace(entry.Info.Name) ? "未知歌曲" : entry.Info.Name,
                SingerText = string.IsNullOrWhiteSpace(entry.Info.SingerText) ? "未知歌手" : entry.Info.SingerText,
                Singers = entry.Info.Singers is { Count: > 0 } ? [.. entry.Info.Singers] : [],
                Hash = entry.Info.Hash ?? "",
                AlbumId = entry.Info.AlbumId ?? "",
                AlbumName = entry.Info.AlbumName ?? "",
                Cover = string.IsNullOrWhiteSpace(entry.Info.Cover) ? null : entry.Info.Cover,
                DurationMs = entry.Info.DurationMs,
                AudioId = entry.Info.AudioId,
                FileId = entry.Info.FileId
            };
        }
    }

    public List<CloudHistoryRecord> BuildSortedRecords()
    {
        var list = new List<CloudHistoryRecord>(_working.Values);
        list.Sort(static (a, b) =>
        {
            var timeCmp = b.PlayedAtUnixSeconds.CompareTo(a.PlayedAtUnixSeconds);
            if (timeCmp != 0)
                return timeCmp;

            var seqCmp = b.Sequence.CompareTo(a.Sequence);
            if (seqCmp != 0)
                return seqCmp;

            return string.Compare(a.RecordKey, b.RecordKey, StringComparison.Ordinal);
        });
        return list;
    }
}

/// <summary>
///     本机 SQLite 时间线与酷狗云端历史读时合并器（不改写本地 play_events，保持统计纯净）。
/// </summary>
public static class HistoryTimelineMerger
{
    /// <summary>
    ///     将云端记录按本地时区投影到日期，按 <paramref name="range" /> 过滤并按 (Day DESC, PlayedAt DESC, Sequence DESC) 排序。
    /// </summary>
    public static List<DatedCloudHistoryRecord> FilterAndSortCloudRecords(
        IReadOnlyList<CloudHistoryRecord> records,
        ListeningRange range,
        TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        var allowUndated = range.FromDay is null && range.ToDay is null;
        var result = new List<DatedCloudHistoryRecord>(records.Count);

        foreach (var record in records)
        {
            if (record.PlayedAtUnixSeconds <= 0)
            {
                if (allowUndated)
                    result.Add(new DatedCloudHistoryRecord(DateOnly.MinValue, DateTimeOffset.MinValue, record));
                continue;
            }

            var utc = DateTimeOffset.FromUnixTimeSeconds(record.PlayedAtUnixSeconds);
            var local = TimeZoneInfo.ConvertTime(utc, tz);
            var day = DateOnly.FromDateTime(local.DateTime);
            if (range.FromDay is { } from && day < from)
                continue;
            if (range.ToDay is { } to && day > to)
                continue;

            result.Add(new DatedCloudHistoryRecord(day, local, record));
        }

        result.Sort(static (a, b) =>
        {
            var dayCmp = b.Day.CompareTo(a.Day);
            if (dayCmp != 0)
                return dayCmp;

            var timeCmp = b.PlayedAt.CompareTo(a.PlayedAt);
            if (timeCmp != 0)
                return timeCmp;

            var seqCmp = b.Record.Sequence.CompareTo(a.Record.Sequence);
            if (seqCmp != 0)
                return seqCmp;

            return string.Compare(a.Record.RecordKey, b.Record.RecordKey, StringComparison.Ordinal);
        });

        return result;
    }

    /// <summary>
    ///     计算统一归并分组键：在线/曲库曲目按 <c>kg:{mixSongId}</c> 归并，缺 ID 时按 <c>kg:hash:{hash}</c>，本地/网盘保留原 SongKey。
    /// </summary>
    public static string ResolveIdentityKey(ListeningSong song)
    {
        if (song.Source is ListeningSource.Online or ListeningSource.Cloud)
        {
            if (song.MixSongId > 0)
                return "kg:" + song.MixSongId.ToString(CultureInfo.InvariantCulture);

            if (!string.IsNullOrWhiteSpace(song.Hash))
                return "kg:hash:" + song.Hash.Trim().ToLowerInvariant();
        }

        return song.SongKey;
    }

    public static string ResolveIdentityKey(CloudHistoryRecord record)
    {
        if (record.MixSongId > 0)
            return "kg:" + record.MixSongId.ToString(CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(record.Hash))
            return "kg:hash:" + record.Hash.Trim().ToLowerInvariant();

        return "cloud:" + record.RecordKey;
    }

    /// <summary>
    ///     合并同一天的本机时间线条目与云端历史条目：
    ///     同一首歌（按 MixSongId 或在线 Hash 匹配）合为一行，优先保留本机元数据并用云端补全缺项，时间取较新值。
    /// </summary>
    public static List<MergedTimelineEntry> MergeDayEntries(
        DateOnly day,
        IReadOnlyList<TimelineEntry> localEntries,
        IReadOnlyList<DatedCloudHistoryRecord> cloudEntries,
        IReadOnlySet<long>? allCloudMixSongIds = null)
    {
        var merged = new Dictionary<string, MergedTimelineEntry>(StringComparer.Ordinal);
        var hashToGroupKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var local in localEntries)
        {
            var groupKey = ResolveIdentityKey(local.Song);
            var cloudMixId = local.Song.Source == ListeningSource.Online && local.Song.MixSongId > 0
                ? local.Song.MixSongId
                : 0;
            var hasCloud = cloudMixId > 0 && allCloudMixSongIds is not null && allCloudMixSongIds.Contains(cloudMixId);

            if (merged.TryGetValue(groupKey, out var existing))
            {
                var newerLocal = local.LastPlayedAt > existing.LastPlayedAt;
                merged[groupKey] = existing with
                {
                    LocalSongKey = newerLocal ? local.Song.SongKey : existing.LocalSongKey,
                    Song = newerLocal ? local.Song : existing.Song,
                    LastPlayedAt = newerLocal ? local.LastPlayedAt : existing.LastPlayedAt,
                    LocalPlays = existing.LocalPlays + local.Plays,
                    LocalListenedMs = existing.LocalListenedMs + local.ListenedMs,
                    HasCloud = existing.HasCloud || hasCloud,
                    CloudMixSongId = existing.CloudMixSongId > 0 ? existing.CloudMixSongId : cloudMixId
                };
            }
            else
            {
                merged[groupKey] = new MergedTimelineEntry(
                    Day: day,
                    GroupKey: groupKey,
                    LocalSongKey: local.Song.SongKey,
                    CloudMixSongId: cloudMixId,
                    Song: local.Song,
                    LastPlayedAt: local.LastPlayedAt,
                    LocalPlays: local.Plays,
                    CloudPlayCount: 0,
                    LocalListenedMs: local.ListenedMs,
                    HasLocal: true,
                    HasCloud: hasCloud);
            }

            if (local.Song.Source == ListeningSource.Online && !string.IsNullOrWhiteSpace(local.Song.Hash))
                hashToGroupKey.TryAdd(local.Song.Hash.Trim(), groupKey);
        }

        foreach (var datedCloud in cloudEntries)
        {
            var cloud = datedCloud.Record;
            var groupKey = ResolveIdentityKey(cloud);

            if (!merged.ContainsKey(groupKey) &&
                !string.IsNullOrWhiteSpace(cloud.Hash) &&
                hashToGroupKey.TryGetValue(cloud.Hash.Trim(), out var matchedKey) &&
                merged.ContainsKey(matchedKey))
            {
                groupKey = matchedKey;
            }

            if (merged.TryGetValue(groupKey, out var existing))
            {
                var mergedSong = EnrichSongWithCloud(existing.Song, cloud);
                var latestAt = datedCloud.PlayedAt > existing.LastPlayedAt
                    ? datedCloud.PlayedAt
                    : existing.LastPlayedAt;
                var mixId = cloud.MixSongId > 0 ? cloud.MixSongId : existing.CloudMixSongId;

                merged[groupKey] = existing with
                {
                    CloudMixSongId = mixId,
                    Song = mergedSong,
                    LastPlayedAt = latestAt,
                    CloudPlayCount = Math.Max(existing.CloudPlayCount, cloud.PlayCount),
                    HasCloud = true
                };
            }
            else
            {
                merged[groupKey] = new MergedTimelineEntry(
                    Day: day,
                    GroupKey: groupKey,
                    LocalSongKey: null,
                    CloudMixSongId: cloud.MixSongId,
                    Song: cloud.ToListeningSong(),
                    LastPlayedAt: datedCloud.PlayedAt,
                    LocalPlays: 0,
                    CloudPlayCount: cloud.PlayCount,
                    LocalListenedMs: 0,
                    HasLocal: false,
                    HasCloud: true);

                if (!string.IsNullOrWhiteSpace(cloud.Hash))
                    hashToGroupKey.TryAdd(cloud.Hash.Trim(), groupKey);
            }
        }

        var result = new List<MergedTimelineEntry>(merged.Values);
        result.Sort(static (a, b) =>
        {
            var timeCmp = b.LastPlayedAt.CompareTo(a.LastPlayedAt);
            if (timeCmp != 0)
                return timeCmp;

            return string.Compare(a.GroupKey, b.GroupKey, StringComparison.Ordinal);
        });
        return result;
    }

    private static ListeningSong EnrichSongWithCloud(ListeningSong local, CloudHistoryRecord cloud)
    {
        var cover = string.IsNullOrWhiteSpace(local.Cover) ? cloud.Cover : local.Cover;
        var albumId = string.IsNullOrWhiteSpace(local.AlbumId) ? cloud.AlbumId : local.AlbumId;
        var albumName = string.IsNullOrWhiteSpace(local.AlbumName) ? cloud.AlbumName : local.AlbumName;
        var hash = string.IsNullOrWhiteSpace(local.Hash) ? cloud.Hash : local.Hash;
        var mixSongId = local.MixSongId > 0 ? local.MixSongId : cloud.MixSongId;
        var audioId = local.AudioId > 0 ? local.AudioId : cloud.AudioId;
        var fileId = local.FileId > 0 ? local.FileId : cloud.FileId;
        var durationMs = local.DurationMs > 0 ? local.DurationMs : cloud.DurationMs;

        var artists = local.Artists;
        if (artists.Count == 0 && (cloud.Singers.Count > 0 || !string.IsNullOrWhiteSpace(cloud.SingerText)))
        {
            var singerInput = cloud.Singers.Count > 0
                ? cloud.Singers.Select(static s => (s.Id, s.Name, string.IsNullOrWhiteSpace(s.SingerPic) ? null : s.SingerPic)).ToList()
                : null;
            artists = SongKeyResolver.BuildArtists(singerInput, cloud.SingerText);
        }

        if (ReferenceEquals(cover, local.Cover) &&
            ReferenceEquals(albumId, local.AlbumId) &&
            ReferenceEquals(albumName, local.AlbumName) &&
            ReferenceEquals(hash, local.Hash) &&
            mixSongId == local.MixSongId &&
            audioId == local.AudioId &&
            fileId == local.FileId &&
            durationMs == local.DurationMs &&
            ReferenceEquals(artists, local.Artists))
        {
            return local;
        }

        return local with
        {
            Cover = cover,
            AlbumId = albumId,
            AlbumName = albumName,
            Hash = hash,
            MixSongId = mixSongId,
            AudioId = audioId,
            FileId = fileId,
            DurationMs = durationMs,
            Artists = artists
        };
    }
}

/// <summary>
///     支持分页懒加载的本机 + 云端两路归并时间线会话：
///     按天归并两路倒序流，保证同一天跨页与跨端曲目精确去重、无漏项且只按需查询本地 SQLite。
/// </summary>
public sealed class MergedHistoryTimelineSession
{
    private readonly Func<TimelineCursor?, int, Task<TimelinePage>> _fetchLocalPage;
    private readonly HistorySourceFilter _filter;
    private readonly int _localChunkSize;
    private readonly HashSet<long> _allCloudMixSongIds;
    private readonly List<DatedCloudHistoryRecord> _cloudEntries;
    private readonly Queue<TimelineEntry> _localBuffer = new();
    private readonly Queue<MergedTimelineEntry> _pendingMerged = new();

    private TimelineCursor? _localCursor;
    private bool _localExhausted;
    private int _cloudIndex;

    public MergedHistoryTimelineSession(
        Func<TimelineCursor?, int, Task<TimelinePage>> fetchLocalPage,
        IReadOnlyList<CloudHistoryRecord> cloudRecords,
        ListeningRange range,
        HistorySourceFilter filter,
        int localChunkSize = 60,
        TimeZoneInfo? timeZone = null)
    {
        _fetchLocalPage = fetchLocalPage;
        _filter = filter;
        _localChunkSize = Math.Clamp(localChunkSize, 1, 500);
        _localExhausted = filter == HistorySourceFilter.CloudOnly;

        _allCloudMixSongIds = [];
        foreach (var record in cloudRecords)
        {
            if (record.MixSongId > 0)
                _allCloudMixSongIds.Add(record.MixSongId);
        }

        _cloudEntries = filter == HistorySourceFilter.LocalOnly
            ? []
            : HistoryTimelineMerger.FilterAndSortCloudRecords(cloudRecords, range, timeZone);
    }

    public bool HasMore =>
        _pendingMerged.Count > 0 ||
        (_filter != HistorySourceFilter.LocalOnly && _cloudIndex < _cloudEntries.Count) ||
        (_filter != HistorySourceFilter.CloudOnly && (_localBuffer.Count > 0 || !_localExhausted));

    public async Task<IReadOnlyList<MergedTimelineEntry>> LoadNextPageAsync(int pageSize = 60)
    {
        pageSize = Math.Clamp(pageSize, 1, 500);
        var output = new List<MergedTimelineEntry>(pageSize);

        while (output.Count < pageSize && _pendingMerged.Count > 0)
            output.Add(_pendingMerged.Dequeue());

        while (output.Count < pageSize)
        {
            if (!_localExhausted && _localBuffer.Count == 0)
                await RefillLocalAsync().ConfigureAwait(false);

            DateOnly? localDay = _localBuffer.Count > 0 ? _localBuffer.Peek().Day : null;
            DateOnly? cloudDay = _cloudIndex < _cloudEntries.Count ? _cloudEntries[_cloudIndex].Day : null;

            if (localDay is null && cloudDay is null)
                break;

            var targetDay = (localDay, cloudDay) switch
            {
                ({ } l, { } c) => l >= c ? l : c,
                ({ } l, null) => l,
                (null, { } c) => c,
                _ => DateOnly.MinValue
            };

            var dayLocal = new List<TimelineEntry>();
            if (localDay == targetDay)
            {
                while (_localBuffer.Count > 0 && _localBuffer.Peek().Day == targetDay)
                {
                    dayLocal.Add(_localBuffer.Dequeue());
                    if (_localBuffer.Count == 0 && !_localExhausted)
                        await RefillLocalAsync().ConfigureAwait(false);
                }
            }

            var dayCloud = new List<DatedCloudHistoryRecord>();
            while (_cloudIndex < _cloudEntries.Count && _cloudEntries[_cloudIndex].Day == targetDay)
                dayCloud.Add(_cloudEntries[_cloudIndex++]);

            var mergedDay = HistoryTimelineMerger.MergeDayEntries(targetDay, dayLocal, dayCloud, _allCloudMixSongIds);
            foreach (var entry in mergedDay)
            {
                if (output.Count < pageSize)
                    output.Add(entry);
                else
                    _pendingMerged.Enqueue(entry);
            }
        }

        return output;
    }

    private async Task RefillLocalAsync()
    {
        if (_localExhausted)
            return;

        var previousCursor = _localCursor;
        var page = await _fetchLocalPage(previousCursor, _localChunkSize).ConfigureAwait(false);
        foreach (var item in page.Items)
            _localBuffer.Enqueue(item);

        if (page.Next is null || page.Items.Count == 0 || page.Next.Equals(previousCursor))
        {
            _localCursor = null;
            _localExhausted = true;
        }
        else
        {
            _localCursor = page.Next;
        }
    }
}
