using System;
using System.Collections.Generic;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using Serilog;
using KaMusic.Core.Recommendations;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     每日推荐本地双层缓存（内存热缓存 + SQLite 持久化），按本地日期与来源键隔离。
/// </summary>
public sealed class DailyRecommendCacheService
{
    private const string StoreScope = "daily_recommend_cache";

    private readonly object _gate = new();
    private readonly Dictionary<string, DailyRecommendCacheEntry> _memory = new(StringComparer.Ordinal);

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
            var json = AppSqliteStore.LoadValue(StoreScope, cacheKey);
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
                AppSqliteStore.DeleteValue(StoreScope, cacheKey);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "读取每日推荐缓存失败。key={CacheKey}", cacheKey);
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
            AppSqliteStore.SaveValue(StoreScope, cacheKey, json);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "写入每日推荐缓存失败。key={CacheKey}", cacheKey);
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
            AppSqliteStore.DeleteValue(StoreScope, cacheKey);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "清理每日推荐缓存失败。key={CacheKey}", cacheKey);
        }
    }
}
