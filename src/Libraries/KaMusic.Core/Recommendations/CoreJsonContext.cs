using System.Text.Json.Serialization;
using KuGou.Net.Abstractions.Models;

namespace KaMusic.Core.Recommendations;

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString
)]
[JsonSerializable(typeof(DailyRecommendResponse))]
[JsonSerializable(typeof(List<DailyRecommendSong>))]
[JsonSerializable(typeof(DailyRecommendCacheEntry))]
[JsonSerializable(typeof(Dictionary<string, DailyRecommendCacheEntry>))]
internal partial class CoreJsonContext : JsonSerializerContext;
