using KuGou.Net.Abstractions.Models;

namespace KaMusic.LocalRec.Pipeline;

public static class CooldownAndMixer
{
    /// <summary>
    ///     Deduplicates matched songs by normalized KuGou hash (or mixsongid fallback), preserving first occurrence order.
    /// </summary>
    public static List<DailyRecommendSong> DeduplicateByHash(IReadOnlyList<DailyRecommendSong> songs)
    {
        if (songs.Count == 0)
            return [];

        if (songs.Count == 1)
            return [songs[0]];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<DailyRecommendSong>(songs.Count);
        foreach (var song in songs)
        {
            var key = BuildDedupKey(song);
            if (key is not null && !seen.Add(key))
                continue;

            result.Add(song);
        }

        return result;
    }

    /// <summary>
    ///     Filters out tracks whose target KuGou hash appeared within the cooldown window,
    ///     falling back to stale tracks only if fewer than targetCount fresh tracks remain.
    /// </summary>
    public static (List<DailyRecommendSong> Songs, int DroppedRecent) ApplyHashCooldown(
        IReadOnlyList<DailyRecommendSong> songs,
        IReadOnlySet<string> recentHashes,
        int targetCount)
    {
        var uniqueSongs = DeduplicateByHash(songs);
        var fresh = new List<DailyRecommendSong>(uniqueSongs.Count);
        var stale = new List<DailyRecommendSong>();

        foreach (var s in uniqueSongs)
        {
            if (!string.IsNullOrWhiteSpace(s.Hash) && recentHashes.Contains(s.Hash.Trim().ToUpperInvariant()))
                stale.Add(s);
            else
                fresh.Add(s);
        }

        var freshLen = fresh.Count;
        var output = fresh;
        if (output.Count < targetCount)
        {
            var need = targetCount - output.Count;
            output.AddRange(stale.Take(need));
        }

        if (output.Count > targetCount)
            output.RemoveRange(targetCount, output.Count - targetCount);

        var dropped = Math.Max(0, stale.Count - Math.Max(0, targetCount - freshLen));
        return (output, dropped);
    }

    /// <summary>
    ///     Round-robin interleaves songs across active platforms, deduplicates by KuGou hash / mixsongid,
    ///     and promotes cross-platform consensus tracks to the top.
    /// </summary>
    public static List<DailyRecommendSong> InterleaveAndDedupe(
        IReadOnlyList<(string Platform, List<DailyRecommendSong> Songs)> perSource)
    {
        var active = perSource
            .Where(static item => item.Songs.Count > 0)
            .Select(static item => item.Songs)
            .ToList();

        if (active.Count == 0)
            return [];

        var maxLen = active.Max(static l => l.Count);
        var byKey = new Dictionary<string, DailyRecommendSong>(StringComparer.Ordinal);
        var hits = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();

        for (var idx = 0; idx < maxLen; idx++)
        {
            foreach (var list in active)
            {
                if (idx >= list.Count)
                    continue;

                var song = list[idx];
                var key = !string.IsNullOrWhiteSpace(song.Hash)
                    ? song.Hash.Trim().ToUpperInvariant()
                    : $"mix:{song.MixSongId}";
                var plat = song.SourcePlatform ?? string.Empty;

                if (!byKey.ContainsKey(key))
                {
                    byKey[key] = song;
                    hits[key] = [plat];
                    order.Add(key);
                }
                else if (hits.TryGetValue(key, out var listHits) && !listHits.Contains(plat, StringComparer.Ordinal))
                {
                    listHits.Add(plat);
                }
            }
        }

        var consensus = new List<DailyRecommendSong>();
        var regular = new List<DailyRecommendSong>();

        foreach (var key in order)
        {
            if (!byKey.Remove(key, out var song))
                continue;

            var platHits = hits.TryGetValue(key, out var h) ? h : [];
            if (platHits.Count > 1)
            {
                consensus.Add(song with
                {
                    RecommendReason = $"跨平台共识推荐 ({string.Join(" & ", platHits)})"
                });
            }
            else
            {
                regular.Add(song);
            }
        }

        consensus.AddRange(regular);
        return consensus;
    }

    private static string? BuildDedupKey(DailyRecommendSong song)
    {
        if (!string.IsNullOrWhiteSpace(song.Hash))
            return $"hash:{song.Hash.Trim().ToUpperInvariant()}";

        if (song.MixSongId > 0)
            return $"mix:{song.MixSongId}";

        return null;
    }
}
