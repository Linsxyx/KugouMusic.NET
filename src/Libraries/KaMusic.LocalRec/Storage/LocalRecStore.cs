using System.Text.Json;
using KaMusic.LocalRec.Json;
using KaMusic.LocalRec.Models;
using Microsoft.Extensions.Logging;

namespace KaMusic.LocalRec.Storage;

/// <summary>
///     Minimal AOT-safe key-value storage abstraction (backed by AppSqliteStore in production or in-memory dictionary in tests).
/// </summary>
public interface ILocalRecKeyValueStore
{
    string? Load(string scope, string key);
    void Save(string scope, string key, string value);
    void Delete(string scope, string key);

    /// <summary>
    ///     批量写入同一作用域下的多条键值记录（SQLite 后端可在单事务内提交，降低写锁抖动）。
    /// </summary>
    void SaveBatch(string scope, IReadOnlyList<KeyValuePair<string, string>> entries)
    {
        foreach (var entry in entries)
            Save(scope, entry.Key, entry.Value);
    }

    /// <summary>
    ///     清理指定作用域中早于 <paramref name="olderThanUtc" /> 的过期记录，返回删除行数。
    /// </summary>
    int DeleteExpiredByUpdatedAt(string scope, DateTime olderThanUtc) => 0;
}

/// <summary>
///     本地推荐平台凭据加解密适配接口（由宿主层桥接至 ISessionProtector / ProtectedSecretCodec）。
/// </summary>
public interface ILocalRecSecretProtector
{
    string Protect(string rawSecret);
    string Unprotect(string storedSecret);
}

public sealed class LocalRecStore(
    ILocalRecKeyValueStore backend,
    ILocalRecSecretProtector? secretProtector = null,
    ILogger? logger = null)
{
    public const string CredentialScope = "local_rec_cred";
    public const string MatchCacheScope = "local_rec_match";
    public const string CooldownScope = "local_rec_cooldown";
    public const string ArtistAliasScope = "local_rec_artist";
    public const string HeartbeatRecentKey = "netease_heartbeat_recent";
    public const long DefaultHeartbeatCooldownSeconds = 7L * 86400L;
    public const int DefaultHeartbeatMaxRecentEntries = 300;
    public const long DefaultArtistAliasPositiveTtlSeconds = 90L * 86400L;
    public const long DefaultArtistAliasNegativeTtlSeconds = 7L * 86400L;

    internal const int MatchPurgeWriteThreshold = 64;
    internal const long MatchPurgeCooldownMs = 300_000;
    private const long DefaultMatchCacheTtlSeconds = 30L * 86400L;

    private readonly Lock _matchBatchLock = new();
    private readonly Dictionary<string, (TrackMatchCacheEntry Entry, string SerializedJson)> _pendingMatchWrites = new(StringComparer.Ordinal);
    private int _activeMatchBatchDepth;
    private int _matchWritesSincePurge;
    private long _lastMatchPurgeTickMs;

    public PlatformCredential? GetCredential(string platform)
    {
        var norm = LocalRecPlatforms.Normalize(platform);
        if (string.IsNullOrEmpty(norm))
            return null;

        var json = backend.Load(CredentialScope, norm);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var cred = JsonSerializer.Deserialize(json, LocalRecJsonContext.Default.PlatformCredential);
            if (cred != null && secretProtector != null && !string.IsNullOrEmpty(cred.RawSecret))
                cred.RawSecret = secretProtector.Unprotect(cred.RawSecret);
            return cred;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "读取本地推荐平台凭据失败，已忽略损坏记录。platform={Platform}", norm);
            return null;
        }
    }

    public void SaveCredential(PlatformCredential credential)
    {
        var norm = LocalRecPlatforms.Normalize(credential.Platform);
        if (string.IsNullOrEmpty(norm))
            return;

        credential.Platform = norm;
        if (credential.UpdatedAtUnix <= 0)
            credential.UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var toPersist = new PlatformCredential
        {
            Platform = norm,
            RawSecret = secretProtector != null && !string.IsNullOrEmpty(credential.RawSecret)
                ? secretProtector.Protect(credential.RawSecret)
                : credential.RawSecret,
            AccountName = credential.AccountName,
            UpdatedAtUnix = credential.UpdatedAtUnix,
            LastRefreshUnix = credential.LastRefreshUnix
        };

        var json = JsonSerializer.Serialize(toPersist, LocalRecJsonContext.Default.PlatformCredential);
        backend.Save(CredentialScope, norm, json);
    }

    public void DeleteCredential(string platform)
    {
        var norm = LocalRecPlatforms.Normalize(platform);
        if (string.IsNullOrEmpty(norm))
            return;

        backend.Delete(CredentialScope, norm);
    }

    public List<PlatformAuthStatus> GetAllStatuses()
    {
        var list = new List<PlatformAuthStatus>(LocalRecPlatforms.All.Length);
        foreach (var platform in LocalRecPlatforms.All)
        {
            var cred = GetCredential(platform);
            var isBound = cred != null && !string.IsNullOrWhiteSpace(cred.RawSecret);
            list.Add(new PlatformAuthStatus(
                platform,
                LocalRecPlatforms.GetDisplayName(platform),
                isBound,
                isBound ? (cred!.AccountName ?? string.Empty) : string.Empty,
                isBound ? cred!.UpdatedAtUnix : 0));
        }

        return list;
    }

    /// <summary>
    ///     开启匹配缓存批量写作用域：作用域内的 <see cref="SaveCachedMatch" /> 暂存至内存，最外层释放时单事务批量落盘。
    /// </summary>
    public IDisposable BeginMatchCacheBatch()
    {
        lock (_matchBatchLock)
            _activeMatchBatchDepth++;

        return new MatchCacheBatchScope(this);
    }

    public TrackMatchCacheEntry? GetCachedMatch(string cacheKeyHash, long ttlSeconds)
    {
        if (string.IsNullOrWhiteSpace(cacheKeyHash))
            return null;

        lock (_matchBatchLock)
        {
            if (_pendingMatchWrites.TryGetValue(cacheKeyHash, out var pending))
            {
                var pendingNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (pendingNow - pending.Entry.CachedAtUnix <= ttlSeconds)
                    return pending.Entry;
                _pendingMatchWrites.Remove(cacheKeyHash);
            }
        }

        var json = backend.Load(MatchCacheScope, cacheKeyHash);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var entry = JsonSerializer.Deserialize(json, LocalRecJsonContext.Default.TrackMatchCacheEntry);
            if (entry?.Song == null || string.IsNullOrWhiteSpace(entry.Song.Hash))
                return null;

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (now - entry.CachedAtUnix > ttlSeconds)
            {
                backend.Delete(MatchCacheScope, cacheKeyHash);
                return null;
            }

            return entry;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "读取曲目匹配缓存失败，已忽略损坏记录。key={CacheKey}", cacheKeyHash);
            return null;
        }
    }

    internal void RemoveCachedMatch(string cacheKeyHash)
    {
        lock (_matchBatchLock)
            _pendingMatchWrites.Remove(cacheKeyHash);

        backend.Delete(MatchCacheScope, cacheKeyHash);
    }

    public void SaveCachedMatch(string cacheKeyHash, KuGou.Net.Abstractions.Models.DailyRecommendSong song)
    {
        if (string.IsNullOrWhiteSpace(cacheKeyHash) || string.IsNullOrWhiteSpace(song.Hash))
            return;

        var entry = new TrackMatchCacheEntry
        {
            CachedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Song = song
        };
        var json = JsonSerializer.Serialize(entry, LocalRecJsonContext.Default.TrackMatchCacheEntry);

        lock (_matchBatchLock)
        {
            if (_activeMatchBatchDepth > 0)
            {
                _pendingMatchWrites[cacheKeyHash] = (entry, json);
                return;
            }
        }

        backend.Save(MatchCacheScope, cacheKeyHash, json);
        MaybePurgeExpiredMatches(1, DefaultMatchCacheTtlSeconds);
    }

    public void SaveCachedMatchesBatch(
        IEnumerable<(string CacheKeyHash, KuGou.Net.Abstractions.Models.DailyRecommendSong Song)> matches)
    {
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var batch = new List<KeyValuePair<string, string>>();
        foreach (var (cacheKeyHash, song) in matches)
        {
            if (string.IsNullOrWhiteSpace(cacheKeyHash) || string.IsNullOrWhiteSpace(song.Hash))
                continue;

            var entry = new TrackMatchCacheEntry
            {
                CachedAtUnix = nowUnix,
                Song = song
            };
            var json = JsonSerializer.Serialize(entry, LocalRecJsonContext.Default.TrackMatchCacheEntry);
            batch.Add(new KeyValuePair<string, string>(cacheKeyHash, json));
        }

        if (batch.Count == 0)
            return;

        backend.SaveBatch(MatchCacheScope, batch);
        MaybePurgeExpiredMatches(batch.Count, DefaultMatchCacheTtlSeconds);
    }

    /// <summary>主动清理过期匹配缓存行，返回删除行数。</summary>
    public int PurgeExpiredMatches(long ttlSeconds = DefaultMatchCacheTtlSeconds)
    {
        if (ttlSeconds <= 0)
            return 0;

        var cutoffUtc = DateTime.UtcNow.AddSeconds(-ttlSeconds);
        Volatile.Write(ref _lastMatchPurgeTickMs, Environment.TickCount64);
        Interlocked.Exchange(ref _matchWritesSincePurge, 0);
        return backend.DeleteExpiredByUpdatedAt(MatchCacheScope, cutoffUtc);
    }

    private void EndMatchCacheBatch()
    {
        List<KeyValuePair<string, string>>? toFlush = null;
        lock (_matchBatchLock)
        {
            if (_activeMatchBatchDepth > 0)
                _activeMatchBatchDepth--;

            if (_activeMatchBatchDepth == 0 && _pendingMatchWrites.Count > 0)
            {
                toFlush = new List<KeyValuePair<string, string>>(_pendingMatchWrites.Count);
                foreach (var (key, value) in _pendingMatchWrites)
                    toFlush.Add(new KeyValuePair<string, string>(key, value.SerializedJson));
                _pendingMatchWrites.Clear();
            }
        }

        if (toFlush != null)
        {
            backend.SaveBatch(MatchCacheScope, toFlush);
            MaybePurgeExpiredMatches(toFlush.Count, DefaultMatchCacheTtlSeconds);
        }
    }

    private void MaybePurgeExpiredMatches(int writtenCount, long ttlSeconds)
    {
        var total = Interlocked.Add(ref _matchWritesSincePurge, Math.Max(1, writtenCount));
        if (total < MatchPurgeWriteThreshold)
            return;

        var nowMs = Environment.TickCount64;
        var lastMs = Volatile.Read(ref _lastMatchPurgeTickMs);
        if (lastMs != 0 && nowMs - lastMs < MatchPurgeCooldownMs)
            return;

        if (Interlocked.CompareExchange(ref _lastMatchPurgeTickMs, nowMs, lastMs) != lastMs)
            return;

        Interlocked.Exchange(ref _matchWritesSincePurge, 0);
        try
        {
            backend.DeleteExpiredByUpdatedAt(MatchCacheScope, DateTime.UtcNow.AddSeconds(-ttlSeconds));
        }
        catch
        {
            // Periodic TTL purge is best-effort cleanup.
        }
    }

    private sealed class MatchCacheBatchScope(LocalRecStore owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.EndMatchCacheBatch();
        }
    }

    public (HashSet<string> RecentSourceIds, HashSet<string> RecentHashes) GetRecentCooldown(
        string platform,
        string todayDateStr,
        int cooldownDays = 14)
    {
        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (cooldownDays <= 0)
            return (sourceIds, hashes);

        var records = LoadCooldownRecords(platform);
        var minDate = ComputeMinDate(todayDateStr, cooldownDays);

        foreach (var rec in records)
        {
            // Exclude today (allows manual re-sync same day) and entries older than window
            if (string.CompareOrdinal(rec.DateStr, todayDateStr) >= 0)
                continue;
            if (string.CompareOrdinal(rec.DateStr, minDate) < 0)
                continue;

            foreach (var sid in rec.SourceIds)
            {
                if (!string.IsNullOrWhiteSpace(sid))
                    sourceIds.Add(sid);
            }

            foreach (var h in rec.Hashes)
            {
                if (!string.IsNullOrWhiteSpace(h))
                    hashes.Add(h.ToUpperInvariant());
            }
        }

        return (sourceIds, hashes);
    }

    public void RecordCooldown(
        string platform,
        string dateStr,
        IEnumerable<string> sourceIds,
        IEnumerable<string> hashes,
        int retainDays = 21)
    {
        var norm = LocalRecPlatforms.Normalize(platform);
        if (string.IsNullOrEmpty(norm) || string.IsNullOrWhiteSpace(dateStr))
            return;

        var records = LoadCooldownRecords(norm);
        var minDate = ComputeMinDate(dateStr, retainDays);
        records.RemoveAll(r =>
            string.Equals(r.DateStr, dateStr, StringComparison.Ordinal)
            || string.CompareOrdinal(r.DateStr, minDate) < 0);

        records.Add(new CooldownDayRecord
        {
            DateStr = dateStr,
            SourceIds = sourceIds.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList(),
            Hashes = hashes.Where(static h => !string.IsNullOrWhiteSpace(h)).Select(static h => h.ToUpperInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        });

        var json = JsonSerializer.Serialize(records, LocalRecJsonContext.Default.ListCooldownDayRecord);
        backend.Save(CooldownScope, norm, json);
    }

    public Dictionary<string, long> LoadHeartbeatRecent(
        long maxAgeSeconds = DefaultHeartbeatCooldownSeconds,
        long? nowUnixOverride = null)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        var json = backend.Load(CooldownScope, HeartbeatRecentKey);
        if (string.IsNullOrWhiteSpace(json))
            return result;

        try
        {
            var entries = JsonSerializer.Deserialize(json, LocalRecJsonContext.Default.ListHeartbeatRecentEntry);
            if (entries == null || entries.Count == 0)
                return result;

            var nowUnix = nowUnixOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.SourceId) || entry.LastEmittedUnix <= 0)
                    continue;
                if (maxAgeSeconds > 0 && nowUnix - entry.LastEmittedUnix > maxAgeSeconds)
                    continue;

                var sid = entry.SourceId.Trim();
                if (!result.TryGetValue(sid, out var existing) || entry.LastEmittedUnix > existing)
                    result[sid] = entry.LastEmittedUnix;
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "读取心动模式冷却历史失败，已忽略损坏记录。");
        }

        return result;
    }

    public void RecordHeartbeatRecent(
        IEnumerable<string> sourceIds,
        int maxEntries = DefaultHeartbeatMaxRecentEntries,
        long maxAgeSeconds = DefaultHeartbeatCooldownSeconds,
        long? nowUnixOverride = null)
    {
        var nowUnix = nowUnixOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var merged = LoadHeartbeatRecent(maxAgeSeconds, nowUnix);
        var changed = false;

        foreach (var rawId in sourceIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
                continue;
            merged[rawId.Trim()] = nowUnix;
            changed = true;
        }

        if (!changed)
            return;

        var list = new List<HeartbeatRecentEntry>(merged.Count);
        foreach (var kv in merged)
            list.Add(new HeartbeatRecentEntry { SourceId = kv.Key, LastEmittedUnix = kv.Value });

        list.Sort(static (a, b) => b.LastEmittedUnix.CompareTo(a.LastEmittedUnix));
        if (maxEntries > 0 && list.Count > maxEntries)
            list.RemoveRange(maxEntries, list.Count - maxEntries);

        var json = JsonSerializer.Serialize(list, LocalRecJsonContext.Default.ListHeartbeatRecentEntry);
        backend.Save(CooldownScope, HeartbeatRecentKey, json);
    }

    public void ClearHeartbeatRecent()
    {
        backend.Delete(CooldownScope, HeartbeatRecentKey);
    }

    public bool TryGetCachedArtistAlias(
        string normalizedArtistKey,
        out List<ResolvedKuGouAuthor> authors,
        long positiveTtlSeconds = DefaultArtistAliasPositiveTtlSeconds,
        long negativeTtlSeconds = DefaultArtistAliasNegativeTtlSeconds)
    {
        authors = [];
        if (string.IsNullOrWhiteSpace(normalizedArtistKey))
            return false;

        var json = backend.Load(ArtistAliasScope, normalizedArtistKey);
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            var entry = JsonSerializer.Deserialize(json, LocalRecJsonContext.Default.ArtistAliasCacheEntry);
            if (entry == null)
                return false;

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var ttl = entry.Authors.Count > 0 ? positiveTtlSeconds : negativeTtlSeconds;
            if (ttl > 0 && now - entry.CachedAtUnix > ttl)
            {
                backend.Delete(ArtistAliasScope, normalizedArtistKey);
                return false;
            }

            authors = entry.Authors;
            return true;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "读取歌手别名缓存失败，已忽略损坏记录。artist={ArtistKey}", normalizedArtistKey);
            return false;
        }
    }

    public void SaveCachedArtistAlias(string normalizedArtistKey, IReadOnlyList<ResolvedKuGouAuthor> authors)
    {
        if (string.IsNullOrWhiteSpace(normalizedArtistKey))
            return;

        var entry = new ArtistAliasCacheEntry
        {
            CachedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Authors = authors is List<ResolvedKuGouAuthor> list ? list : [.. authors]
        };
        var json = JsonSerializer.Serialize(entry, LocalRecJsonContext.Default.ArtistAliasCacheEntry);
        backend.Save(ArtistAliasScope, normalizedArtistKey, json);
    }

    private List<CooldownDayRecord> LoadCooldownRecords(string platform)
    {
        var norm = LocalRecPlatforms.Normalize(platform);
        if (string.IsNullOrEmpty(norm))
            return [];

        var json = backend.Load(CooldownScope, norm);
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize(json, LocalRecJsonContext.Default.ListCooldownDayRecord) ?? [];
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "读取日推冷却历史失败，已忽略损坏记录。platform={Platform}", norm);
            return [];
        }
    }

    private static string ComputeMinDate(string todayDateStr, int daysBack)
    {
        if (todayDateStr.Length == 8
            && int.TryParse(todayDateStr[..4], out var y)
            && int.TryParse(todayDateStr[4..6], out var m)
            && int.TryParse(todayDateStr[6..8], out var d))
        {
            try
            {
                return new DateOnly(y, m, d).AddDays(-daysBack).ToString("yyyyMMdd");
            }
            catch
            {
            }
        }

        return DateOnly.FromDateTime(DateTime.Now).AddDays(-daysBack).ToString("yyyyMMdd");
    }
}
