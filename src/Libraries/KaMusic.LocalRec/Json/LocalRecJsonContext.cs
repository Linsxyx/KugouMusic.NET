using System.Text.Json;
using System.Text.Json.Serialization;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Sources;
using KuGou.Net.Abstractions.Models;

namespace KaMusic.LocalRec.Json;

[JsonSerializable(typeof(PlatformCredential))]
[JsonSerializable(typeof(QqMusicCredentialData))]
[JsonSerializable(typeof(TrackMatchCacheEntry))]
[JsonSerializable(typeof(CooldownDayRecord))]
[JsonSerializable(typeof(List<CooldownDayRecord>))]
[JsonSerializable(typeof(HeartbeatRecentEntry))]
[JsonSerializable(typeof(List<HeartbeatRecentEntry>))]
[JsonSerializable(typeof(ResolvedKuGouAuthor))]
[JsonSerializable(typeof(List<ResolvedKuGouAuthor>))]
[JsonSerializable(typeof(ArtistAliasCacheEntry))]
[JsonSerializable(typeof(DailyRecommendSong))]
[JsonSerializable(typeof(DailyRecommendResponse))]
[JsonSerializable(typeof(SingerLite))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public partial class LocalRecJsonContext : JsonSerializerContext
{
}
