using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KaMusic.Core.Recommendations;

namespace KaMusic.Cli.Services;

/// <summary>
///     终端版每日推荐本地双层缓存（内存 + JSON 文件），按本地日期与来源键隔离。
/// </summary>
internal sealed class TerminalDailyRecommendCache : IDailyRecommendCacheStore
{
    private static readonly string DefaultCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "kugou",
        "DailyRecommendCache.json");

    private readonly object _gate = new();
    private readonly string _cachePath;
    private Dictionary<string, DailyRecommendCacheEntry>? _entries;

    public TerminalDailyRecommendCache(string? cachePath = null)
    {
        _cachePath = cachePath ?? DefaultCachePath;
    }

    bool IDailyRecommendCacheStore.TryGetFresh(string cacheKey, out DailyRecommendCacheEntry? entry) =>
        TryGetFresh(cacheKey, out entry, now: null);

    void IDailyRecommendCacheStore.Save(string cacheKey, string subtitle, DailyRecommendResponse response) =>
        Save(cacheKey, subtitle, response, now: null);

    public void Remove(string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(cacheKey))
            return;

        lock (_gate)
        {
            var map = EnsureLoadedLocked();
            if (map.Remove(cacheKey))
                PersistLocked(map);
        }
    }

    public bool TryGetFresh(string cacheKey, out DailyRecommendCacheEntry? entry, DateTimeOffset? now = null)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(cacheKey))
            return false;

        lock (_gate)
        {
            var map = EnsureLoadedLocked();
            if (!map.TryGetValue(cacheKey, out var candidate))
                return false;

            if (DailyRecommendCachePolicy.IsFresh(candidate, now))
            {
                entry = candidate;
                return true;
            }

            map.Remove(cacheKey);
            PersistLocked(map);
            return false;
        }
    }

    public void Save(string cacheKey, string subtitle, DailyRecommendResponse response, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(cacheKey) || response?.Songs is not { Count: > 0 })
            return;

        lock (_gate)
        {
            var map = EnsureLoadedLocked();
            PruneStaleLocked(map, now);
            map[cacheKey] = DailyRecommendCachePolicy.CreateEntry(subtitle, response, now);
            PersistLocked(map);
        }
    }

    private Dictionary<string, DailyRecommendCacheEntry> EnsureLoadedLocked()
    {
        if (_entries != null)
            return _entries;

        try
        {
            if (File.Exists(_cachePath))
            {
                var json = File.ReadAllText(_cachePath);
                _entries = DailyRecommendCachePolicy.DeserializeMap(json);
                return _entries;
            }
        }
        catch
        {
            // Corrupted cache file should never block playback.
        }

        _entries = new Dictionary<string, DailyRecommendCacheEntry>(StringComparer.Ordinal);
        return _entries;
    }

    private static void PruneStaleLocked(Dictionary<string, DailyRecommendCacheEntry> map, DateTimeOffset? now)
    {
        var staleKeys = map
            .Where(kv => !DailyRecommendCachePolicy.IsFresh(kv.Value, now))
            .Select(static kv => kv.Key)
            .ToArray();

        foreach (var key in staleKeys)
            map.Remove(key);
    }

    private void PersistLocked(Dictionary<string, DailyRecommendCacheEntry> map)
    {
        try
        {
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var json = DailyRecommendCachePolicy.SerializeMap(map);
            File.WriteAllText(_cachePath, json);
        }
        catch
        {
            // Cache persistence is best-effort.
        }
    }
}
