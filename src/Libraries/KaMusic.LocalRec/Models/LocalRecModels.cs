using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using KuGou.Net.Abstractions.Models;

namespace KaMusic.LocalRec.Models;

public static class LocalRecPlatforms
{
    public const string Netease = "netease";
    public const string QqMusic = "qqmusic";
    public const string YtMusic = "ytmusic";

    public static readonly string[] All = [Netease, QqMusic, YtMusic];

    public static string Normalize(string? platform)
    {
        return (platform ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "netease" or "ncm" or "163" => Netease,
            "qqmusic" or "qq" => QqMusic,
            "ytmusic" or "ytm" or "youtube" => YtMusic,
            _ => string.Empty
        };
    }

    public static string GetDisplayName(string platform)
    {
        return Normalize(platform) switch
        {
            Netease => "网易云音乐",
            QqMusic => "QQ 音乐",
            YtMusic => "YouTube Music",
            _ => platform
        };
    }
}

public sealed record SourceTrack
{
    public string Platform { get; init; } = string.Empty;
    public string ExternalId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public List<string> Artists { get; init; } = [];
    public string Album { get; init; } = string.Empty;
    public int DurationSec { get; init; }
    public string CoverUrl { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public string FeedName { get; init; } = string.Empty;

    public string PrimaryArtist => Artists.Count > 0 ? Artists[0] : string.Empty;

    public string ArtistText => Artists.Count > 0 ? string.Join(" / ", Artists) : string.Empty;

    public string CacheKey
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ExternalId))
                return $"{Platform}:{ExternalId.Trim()}";
            return $"{Platform}:{Title.Trim().ToLowerInvariant()}|{ArtistText.Trim().ToLowerInvariant()}";
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "Non-cryptographic cache key digest preserved as SHA-1 for compatibility with existing LocalRecStore rows.")]
    public string CacheKeyHash => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(CacheKey)));
}

public sealed record SourceFetchContext(
    string DateStr,
    int DayOfYear,
    int MaxTracks,
    IReadOnlySet<string> RecentSourceIds);

public sealed record SourceFetchResult(
    string Platform,
    string DisplayName,
    List<SourceTrack> Tracks,
    string Mode,
    List<string> Feeds,
    int FilteredRecent,
    string? DiagnosticNote = null);

public sealed class PlatformCredential
{
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("raw_secret")]
    public string RawSecret { get; set; } = string.Empty;

    [JsonPropertyName("account_name")]
    public string AccountName { get; set; } = string.Empty;

    [JsonPropertyName("updated_at")]
    public long UpdatedAtUnix { get; set; }

    [JsonPropertyName("last_refresh_at")]
    public long LastRefreshUnix { get; set; }
}

public sealed record PlatformAuthStatus(
    string Platform,
    string DisplayName,
    bool IsBound,
    string AccountName,
    long UpdatedAtUnix);

public sealed record CredentialVerifyResult(
    bool Ok,
    string AccountName,
    string Message,
    PlatformCredential? NormalizedCredential);

public sealed record QrLoginSession(
    string Platform,
    string LoginMethod,
    string SessionId,
    string QrUrl,
    byte[] QrImageBytes,
    string ExtraToken,
    long CreatedAtUnix);

public enum QrPollState
{
    Pending,
    Scanned,
    Confirmed,
    Expired,
    Error
}

public sealed record QrPollResult(
    QrPollState State,
    string Message,
    PlatformCredential? Credential = null,
    string? AccountName = null);

public sealed class TrackMatchCacheEntry
{
    [JsonPropertyName("cached_at")]
    public long CachedAtUnix { get; set; }

    [JsonPropertyName("song")]
    public DailyRecommendSong Song { get; set; } = new();
}

public sealed class CooldownDayRecord
{
    [JsonPropertyName("date")]
    public string DateStr { get; set; } = string.Empty;

    [JsonPropertyName("source_ids")]
    public List<string> SourceIds { get; set; } = [];

    [JsonPropertyName("hashes")]
    public List<string> Hashes { get; set; } = [];
}

public sealed class HeartbeatRecentEntry
{
    [JsonPropertyName("id")]
    public string SourceId { get; set; } = string.Empty;

    [JsonPropertyName("ts")]
    public long LastEmittedUnix { get; set; }
}

public sealed class ResolvedKuGouAuthor
{
    [JsonPropertyName("id")]
    public long AuthorId { get; set; }

    [JsonPropertyName("name")]
    public string AuthorName { get; set; } = string.Empty;
}

public sealed class ArtistAliasCacheEntry
{
    [JsonPropertyName("cached_at")]
    public long CachedAtUnix { get; set; }

    [JsonPropertyName("authors")]
    public List<ResolvedKuGouAuthor> Authors { get; set; } = [];
}

public sealed record LocalRecProgress(
    string Phase,
    int MatchedCount,
    int TotalCount,
    Dictionary<string, DailyRecommendResponse> PartialResponses,
    Dictionary<string, string> PartialSubtitles,
    bool IsFinal);

public sealed record PlatformSyncDiagnostics(
    string Platform,
    int FetchedCount,
    int MatchedCount,
    int FinalCount,
    int CacheHitCount,
    int SearchErrorCount,
    int AuthorSearchErrorCount,
    string? FetchMode,
    string? FetchDiagnostic,
    string? Error,
    string? SampleMatchError);

public sealed record LocalRecSyncResult(
    string DateStr,
    Dictionary<string, DailyRecommendResponse> Responses,
    Dictionary<string, string> Subtitles,
    List<string> ActivePlatforms,
    Dictionary<string, string> Errors,
    double ElapsedSeconds,
    Dictionary<string, PlatformSyncDiagnostics>? Diagnostics = null);
