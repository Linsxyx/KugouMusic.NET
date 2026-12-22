using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.Recommendations;

public interface IDailyRecommendCacheStore
{
    bool TryGetFresh(string cacheKey, out DailyRecommendCacheEntry? entry);
    void Save(string cacheKey, string subtitle, DailyRecommendResponse response);
    void Remove(string cacheKey);
}

/// <summary>
///     每日推荐本地双层缓存（内存热缓存 + 实例化 SQLite 持久化），按本地日期与来源键隔离。
/// </summary>
public sealed class DailyRecommendCacheService : IDailyRecommendCacheStore
{
    private const string StoreScope = "daily_recommend_cache";

    private readonly SqliteKvStore _kvStore;
    private readonly ILogger<DailyRecommendCacheService> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, DailyRecommendCacheEntry> _memory = new(StringComparer.Ordinal);

    public DailyRecommendCacheService()
        : this(SqliteKvStore.Default, null)
    {
    }

    public DailyRecommendCacheService(
        SqliteKvStore kvStore,
        ILogger<DailyRecommendCacheService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(kvStore);
        _kvStore = kvStore;
        _logger = logger ?? NullLogger<DailyRecommendCacheService>.Instance;
    }

    public bool TryGetFresh(string cacheKey, out DailyRecommendCacheEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(cacheKey))
            return false;

        lock (_gate)
        {
            if (_memory.TryGetValue(cacheKey, out var memEntry))
            {
                if (DailyRecommendCachePolicy.IsFresh(memEntry))
                {
                    entry = memEntry;
                    return true;
                }

                _memory.Remove(cacheKey);
            }
        }

        try
        {
            var json = _kvStore.LoadValue(StoreScope, cacheKey);
            var diskEntry = DailyRecommendCachePolicy.DeserializeEntry(json);
            if (DailyRecommendCachePolicy.IsFresh(diskEntry))
            {
                lock (_gate)
                {
                    _memory[cacheKey] = diskEntry!;
                }

                entry = diskEntry;
                return true;
            }

            if (json != null)
                _kvStore.DeleteValue(StoreScope, cacheKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取每日推荐缓存失败。key={CacheKey}", cacheKey);
        }

        return false;
    }

    public void Save(string cacheKey, string subtitle, DailyRecommendResponse response)
    {
        if (string.IsNullOrWhiteSpace(cacheKey) || response?.Songs is not { Count: > 0 })
            return;

        var entry = DailyRecommendCachePolicy.CreateEntry(subtitle, response);
        lock (_gate)
        {
            _memory[cacheKey] = entry;
        }

        try
        {
            var json = DailyRecommendCachePolicy.SerializeEntry(entry);
            _kvStore.SaveValue(StoreScope, cacheKey, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入每日推荐缓存失败。key={CacheKey}", cacheKey);
        }
    }

    public void Remove(string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(cacheKey))
            return;

        lock (_gate)
        {
            _memory.Remove(cacheKey);
        }

        try
        {
            _kvStore.DeleteValue(StoreScope, cacheKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理每日推荐缓存失败。key={CacheKey}", cacheKey);
        }
    }
}
