using System.Text.Json;
using KaMusic.LocalRec.Json;
using KaMusic.LocalRec.Models;

namespace KaMusic.LocalRec.Storage;

/// <summary>
///     Minimal AOT-safe key-value storage abstraction (backed by AppSqliteStore in production or in-memory dictionary in tests).
/// </summary>
public interface ILocalRecKeyValueStore
{
    string? Load(string scope, string key);
    void Save(string scope, string key, string value);
    void Delete(string scope, string key);
}

public sealed class LocalRecStore(ILocalRecKeyValueStore backend)
{
    public const string CredentialScope = "local_rec_cred";
    public const string MatchCacheScope = "local_rec_match";
    public const string CooldownScope = "local_rec_cooldown";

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
            return JsonSerializer.Deserialize(json, LocalRecJsonContext.Default.PlatformCredential);
        }
        catch
        {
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

        var json = JsonSerializer.Serialize(credential, LocalRecJsonContext.Default.PlatformCredential);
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

    public TrackMatchCacheEntry? GetCachedMatch(string cacheKeyHash, long ttlSeconds)
    {
        if (string.IsNullOrWhiteSpace(cacheKeyHash))
            return null;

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
        catch
        {
            return null;
        }
    }

    internal void RemoveCachedMatch(string cacheKeyHash) => backend.Delete(MatchCacheScope, cacheKeyHash);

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
        backend.Save(MatchCacheScope, cacheKeyHash, json);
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
        catch
        {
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
