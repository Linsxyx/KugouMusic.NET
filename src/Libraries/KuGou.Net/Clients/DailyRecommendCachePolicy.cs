using System.Text.Json;
using System.Text.Json.Serialization;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

/// <summary>
///     单条每日推荐缓存快照（按本地日期与来源键隔离）。
/// </summary>
public sealed record DailyRecommendCacheEntry(
    [property: JsonPropertyName("local_date")] string LocalDate,
    [property: JsonPropertyName("cached_at")] long CachedAtUnixSeconds,
    [property: JsonPropertyName("subtitle")] string Subtitle,
    [property: JsonPropertyName("response")] DailyRecommendResponse Response);

/// <summary>
///     每日推荐缓存键生成、时效判定与 AOT 安全序列化工具。
/// </summary>
public static class DailyRecommendCachePolicy
{
    /// <summary>
    ///     每日自动换日刷新分界时刻（本地 06:20，略晚于服务端 06:15 定时同步与酷狗每日刷新）。
    ///     凌晨 06:20 前缓存的数据在 06:20 后自动视为过期并拉取当日新日推。
    /// </summary>
    public static readonly TimeOnly DailyRefreshCutoff = new(6, 20);

    public static string BuildNativeKey(string? userId)
    {
        var uid = string.IsNullOrWhiteSpace(userId) ? "0" : userId.Trim();
        return $"kugou:{uid}";
    }

    public static string BuildCustomKey(string rawUrl, string? source)
    {
        var uri = CustomDailyRecommendClient.BuildRequestUri(rawUrl, source);
        return $"custom:{uri}";
    }

    public static DailyRecommendCacheEntry CreateEntry(
        string subtitle,
        DailyRecommendResponse response,
        DateTimeOffset? now = null)
    {
        var localNow = (now ?? DateTimeOffset.Now).ToLocalTime();
        return new DailyRecommendCacheEntry(
            FormatLocalDate(localNow),
            localNow.ToUnixTimeSeconds(),
            subtitle ?? string.Empty,
            response);
    }

    public static bool IsFresh(DailyRecommendCacheEntry? entry, DateTimeOffset? now = null)
    {
        if (entry?.Response?.Songs is not { Count: > 0 })
            return false;

        var localNow = (now ?? DateTimeOffset.Now).ToLocalTime();
        if (!string.Equals(entry.LocalDate, FormatLocalDate(localNow), StringComparison.Ordinal))
            return false;

        if (entry.CachedAtUnixSeconds <= 0)
            return false;

        var cachedLocal = DateTimeOffset.FromUnixTimeSeconds(entry.CachedAtUnixSeconds).ToOffset(localNow.Offset);
        var todayCutoff = new DateTimeOffset(
            localNow.Year,
            localNow.Month,
            localNow.Day,
            DailyRefreshCutoff.Hour,
            DailyRefreshCutoff.Minute,
            0,
            localNow.Offset);

        if (cachedLocal < todayCutoff && localNow >= todayCutoff)
            return false;

        return true;
    }

    public static string SerializeEntry(DailyRecommendCacheEntry entry)
    {
        return JsonSerializer.Serialize(entry, AppJsonContext.Default.DailyRecommendCacheEntry);
    }

    public static DailyRecommendCacheEntry? DeserializeEntry(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize(json, AppJsonContext.Default.DailyRecommendCacheEntry);
        }
        catch
        {
            return null;
        }
    }

    public static string SerializeMap(Dictionary<string, DailyRecommendCacheEntry> entries)
    {
        return JsonSerializer.Serialize(entries, AppJsonContext.Default.DictionaryStringDailyRecommendCacheEntry);
    }

    public static Dictionary<string, DailyRecommendCacheEntry> DeserializeMap(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, DailyRecommendCacheEntry>(StringComparer.Ordinal);

        try
        {
            var map = JsonSerializer.Deserialize(json, AppJsonContext.Default.DictionaryStringDailyRecommendCacheEntry);
            return map is null
                ? new Dictionary<string, DailyRecommendCacheEntry>(StringComparer.Ordinal)
                : new Dictionary<string, DailyRecommendCacheEntry>(map, StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, DailyRecommendCacheEntry>(StringComparer.Ordinal);
        }
    }

    private static string FormatLocalDate(DateTimeOffset localTime)
    {
        return localTime.ToString("yyyyMMdd");
    }
}
