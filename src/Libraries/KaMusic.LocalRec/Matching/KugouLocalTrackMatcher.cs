using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Storage;
using KuGou.Net.Abstractions.Models;

namespace KaMusic.LocalRec.Matching;

public delegate Task<JsonElement> KugouRawSearchDelegate(string keyword, int pageSize, CancellationToken ct);

/// <summary>
///     High-precision KuGou track matcher ported from kamusic-rec/src/matchers/kugou.rs,
///     powered by KuGou.Net's authenticated search transport and backed by persistent 30-day match cache.
/// </summary>
public sealed partial class KugouLocalTrackMatcher(
    KugouRawSearchDelegate searchRawAsync,
    LocalRecStore store)
{
    public const long CacheTtlSeconds = 30L * 86400L;

    internal LocalRecStore Store => store;

    private const double ExactArtistScore = 30.0;
    private const double ConfidentScore = 58.0;

    private static readonly string[] BadVersionTokens =
    [
        "dj", "加速", "0.8x", "0.9x", "1.1x", "1.2x",
        "speed up", "sped up", "nightcore", "翻唱", "伴奏", "纯音乐",
        "instrumental", "karaoke", "烟嗓", "弹唱", "片段", "铃声",
        "抖音", "吉他版", "钢琴版", "热播版", "女生版", "男生版",
        "live", "现场", "remix", "cover"
    ];

    public static string CleanTrackTitle(string title)
    {
        var s = NoiseBracketsRegex().Replace(title ?? string.Empty, string.Empty);
        s = FeatTailRegex().Replace(s, string.Empty);
        s = CoveredByRegex().Replace(s, string.Empty);
        var cleaned = MultiSpaceRegex().Replace(s, " ").Trim(' ', '-', '–', '—');

        var biMatch = BilingualSplitRegex().Match(cleaned);
        if (biMatch.Success)
        {
            var left = biMatch.Groups[1].Value.Trim();
            if (left.Any(static c => c > 127))
                return left;
        }

        return string.IsNullOrEmpty(cleaned) ? (title ?? string.Empty).Trim() : cleaned;
    }

    public static string NormalizeText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var nfkc = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        return NormStripRegex().Replace(nfkc, string.Empty);
    }

    public static double SimilarityRatio(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return 0.0;
        if (string.Equals(a, b, StringComparison.Ordinal))
            return 1.0;

        var m = a.Length;
        var n = b.Length;
        var prev = new int[n + 1];
        var curr = new int[n + 1];

        for (var i = 1; i <= m; i++)
        {
            var ca = a[i - 1];
            for (var j = 1; j <= n; j++)
            {
                curr[j] = ca == b[j - 1]
                    ? prev[j - 1] + 1
                    : Math.Max(prev[j], curr[j - 1]);
            }
            (prev, curr) = (curr, prev);
            Array.Clear(curr);
        }

        return (2.0 * prev[n]) / (m + n);
    }

    private static IEnumerable<string> CandidateArtists(JsonElement cand)
    {
        yield return GetStr(cand, "SingerName");
        if (cand.TryGetProperty("Singers", out var singers) && singers.ValueKind == JsonValueKind.Array)
        {
            foreach (var singer in singers.EnumerateArray())
                yield return GetStr(singer, "name");
        }
    }

    // null = insufficient credits on either side, 0 = no artist in common.
    private static double? ScoreArtists(SourceTrack src, IEnumerable<string> artists)
    {
        var srcArtistNorms = src.Artists.Select(NormalizeText).Where(a => a.Length > 0).ToArray();
        var candArtistNorms = artists.Select(NormalizeText).Where(a => a.Length > 0).ToArray();
        if (srcArtistNorms.Length == 0 || candArtistNorms.Length == 0)
            return null;

        var bestArtist = 0.0;
        foreach (var sa in srcArtistNorms)
        {
            foreach (var ca in candArtistNorms)
            {
                if (sa == ca)
                    return ExactArtistScore;
                if (sa.Contains(ca, StringComparison.Ordinal) || ca.Contains(sa, StringComparison.Ordinal))
                {
                    bestArtist = Math.Max(bestArtist, 24.0);
                }
                else
                {
                    var r = SimilarityRatio(sa, ca);
                    if (r >= 0.6)
                        bestArtist = Math.Max(bestArtist, 22.0 * r);
                }
            }
        }

        return bestArtist;
    }

    public static double ScoreCandidate(SourceTrack src, JsonElement cand) => ScoreCandidate(src, cand, out _);

    private static double ScoreCandidate(SourceTrack src, JsonElement cand, out bool exactArtist)
    {
        exactArtist = false;
        var hash = GetStr(cand, "FileHash");
        if (string.IsNullOrWhiteSpace(hash))
            return -999.0;

        var srcTitleNorm = NormalizeText(CleanTrackTitle(src.Title));
        var candName = ExtractSongName(cand);
        var candFileName = GetStr(cand, "FileName");
        var candNameNorm = NormalizeText(CleanTrackTitle(candName));
        var candFullNorm = NormalizeText(candFileName);

        var score = 0.0;

        // 1. Title similarity (up to 45)
        if (!string.IsNullOrEmpty(srcTitleNorm) && !string.IsNullOrEmpty(candNameNorm))
        {
            if (srcTitleNorm == candNameNorm)
            {
                score += 45.0;
            }
            else if (srcTitleNorm.Contains(candNameNorm, StringComparison.Ordinal)
                     || candNameNorm.Contains(srcTitleNorm, StringComparison.Ordinal))
            {
                var ratio = SimilarityRatio(srcTitleNorm, candNameNorm);
                score += 24.0 + 18.0 * ratio;
            }
            else
            {
                var ratio = SimilarityRatio(srcTitleNorm, candNameNorm);
                score += 36.0 * ratio;
                if (ratio < 0.35)
                    score -= 20.0;
            }
        }

        // 2. A matching title and duration alone can exceed the early-exit threshold.
        // Missing credits can be a fallback, but conflicting credits cannot.
        var artist = ScoreArtists(src, CandidateArtists(cand));
        if (artist == 0)
            return -999.0;
        exactArtist = artist == ExactArtistScore;
        score += artist ?? (src.Artists.Count > 0 ? -4.0 : 0.0);

        // 3. Duration closeness (up to 28)
        var candDur = GetLong(cand, "Duration");
        if (src.DurationSec > 0 && candDur > 0)
        {
            var diff = Math.Abs(candDur - src.DurationSec);
            if (diff <= 3) score += 28.0;
            else if (diff <= 8) score += 18.0;
            else if (diff <= 15) score += 8.0;
            else if (diff > 35) score -= 25.0;
            else if (diff > 20) score -= 10.0;
        }

        // 4. Anti-cover / Anti-DJ / Anti-sped-up pollution
        var srcRawLow = $"{src.Title} {src.Album}".ToLowerInvariant();
        var candRawLow = $"{candFileName} {GetStr(cand, "AlbumName")} {GetStr(cand, "Suffix")}".ToLowerInvariant();
        foreach (var tok in BadVersionTokens)
        {
            if (candRawLow.Contains(tok, StringComparison.Ordinal) && !srcRawLow.Contains(tok, StringComparison.Ordinal))
            {
                score -= 35.0;
                break;
            }
        }

        // 5. Originality + audio quality + album bonus
        var isOrig = GetLong(cand, "IsOriginal", "is_original");
        if (isOrig == 1) score += 10.0;

        var (sqHash, _) = NestedHash(cand, "SQ", "SQFileHash");
        var (hqHash, _) = NestedHash(cand, "HQ", "HQFileHash");
        if (!string.IsNullOrEmpty(sqHash)) score += 5.0;
        else if (!string.IsNullOrEmpty(hqHash)) score += 3.0;

        if (!string.IsNullOrWhiteSpace(src.Album))
        {
            var ca = GetStr(cand, "AlbumName");
            if (!string.IsNullOrEmpty(ca))
            {
                var san = NormalizeText(src.Album);
                var can = NormalizeText(ca);
                if (!string.IsNullOrEmpty(san) && !string.IsNullOrEmpty(can)
                    && (san == can || san.Contains(can, StringComparison.Ordinal) || can.Contains(san, StringComparison.Ordinal)))
                {
                    score += 8.0;
                }
            }
        }

        var priv = GetLong(cand, "Privilege", "privilege");
        if (priv == 5) score -= 20.0;

        if (!string.IsNullOrEmpty(srcTitleNorm) && candFullNorm.Contains(srcTitleNorm, StringComparison.Ordinal))
            score += 2.0;

        return Math.Round(score, 2);
    }

    public async Task<DailyRecommendSong?> MatchOneAsync(
        SourceTrack src,
        bool useCache = true,
        CancellationToken ct = default)
    {
        var cacheHash = src.CacheKeyHash;
        if (useCache)
        {
            var cached = store.GetCachedMatch(cacheHash, CacheTtlSeconds);
            if (cached?.Song is { } song && !string.IsNullOrWhiteSpace(song.Hash))
            {
                var artists = (song.Singers ?? []).Select(s => s.Name).Prepend(song.SingerName);
                if (ScoreArtists(src, artists) != ExactArtistScore)
                    store.RemoveCachedMatch(cacheHash);
                else
                    return song with
                    {
                        RecommendReason = string.IsNullOrWhiteSpace(src.Reason) ? song.RecommendReason : src.Reason,
                        SourcePlatform = src.Platform,
                        SourceFeed = src.FeedName,
                        SourceId = src.ExternalId
                    };
            }
        }

        var cleanTitle = CleanTrackTitle(src.Title);
        var queries = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(src.PrimaryArtist))
            queries.Add($"{cleanTitle} {src.PrimaryArtist}");
        if (!queries.Contains(cleanTitle, StringComparer.Ordinal))
            queries.Add(cleanTitle);

        JsonElement? bestCand = null;
        var bestScore = -999.0;
        var bestHasExactArtist = false;

        for (var i = 0; i < queries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var raw = await searchRawAsync(queries[i], 12, ct);
                var candidates = ExtractCandidateList(raw);
                foreach (var cand in candidates)
                {
                    var sc = ScoreCandidate(src, cand, out var exactArtist);
                    if (sc > bestScore || (sc == bestScore && exactArtist && !bestHasExactArtist))
                    {
                        bestScore = sc;
                        bestHasExactArtist = exactArtist;
                        bestCand = cand.Clone();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Ignore individual search failure and try fallback query
            }

            // Partial artist names and aliases may still be useful as a fallback.
            if (i == 0 && bestHasExactArtist && bestScore >= ConfidentScore)
                break;

            if (i + 1 < queries.Count)
                await Task.Delay(60, ct);
        }

        if (bestCand == null || bestScore < 32.0)
            return null;

        var matched = ToDailySong(src, bestCand.Value, bestScore);
        if (bestHasExactArtist && bestScore >= ConfidentScore)
            store.SaveCachedMatch(cacheHash, matched);
        return matched;
    }

    private static List<JsonElement> ExtractCandidateList(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return [];

        var status = GetLong(root, "status");
        if (status != 1)
            return [];

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return [];

        if (!data.TryGetProperty("lists", out var lists) || lists.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<JsonElement>(lists.GetArrayLength());
        foreach (var item in lists.EnumerateArray())
            result.Add(item);
        return result;
    }

    private static DailyRecommendSong ToDailySong(SourceTrack src, JsonElement cand, double score)
    {
        var (hash320, size320) = NestedHash(cand, "HQ", "HQFileHash");
        var (hashFlac, sizeFlac) = NestedHash(cand, "SQ", "SQFileHash");
        var (hash192, _) = NestedHash(cand, "Res", "ResFileHash");

        var singers = new List<SingerLite>();
        if (cand.TryGetProperty("Singers", out var singersEl) && singersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in singersEl.EnumerateArray())
            {
                var name = GetStr(s, "name");
                if (string.IsNullOrEmpty(name))
                    continue;
                singers.Add(new SingerLite
                {
                    Id = GetLong(s, "id"),
                    Name = name,
                    SingerPic = GetStr(s, "avatar")
                });
            }
        }

        var cover = GetStr(cand, "Image");
        if (string.IsNullOrEmpty(cover))
            cover = src.CoverUrl;

        var pct = (int)Math.Clamp(Math.Round(score), 0, 100);
        var songName = ExtractSongName(cand);
        if (string.IsNullOrEmpty(songName)) songName = src.Title;

        var singerName = GetStr(cand, "SingerName");
        if (string.IsNullOrEmpty(singerName)) singerName = src.ArtistText;

        var albumId = GetIdStr(cand, "AlbumID");
        var albumName = GetStr(cand, "AlbumName");
        if (string.IsNullOrEmpty(albumName)) albumName = src.Album;

        var dur = (int)GetLong(cand, "Duration");
        var mixSongId = (int)Math.Clamp(GetLong(cand, "MixSongID", "mixsongid"), 0, int.MaxValue);

        return new DailyRecommendSong
        {
            Name = songName,
            SingerName = singerName,
            Hash = GetStr(cand, "FileHash"),
            Duration = dur > 0 ? dur : src.DurationSec,
            AlbumId = albumId,
            AlbumName = albumName,
            AudioId = GetLong(cand, "Audioid", "audio_id"),
            MixSongId = mixSongId,
            SizableCover = cover,
            RecommendReason = string.IsNullOrWhiteSpace(src.Reason) ? $"来自 {src.Platform}" : src.Reason,
            RecommendSubReason = string.IsNullOrWhiteSpace(src.FeedName) ? $"匹配 {pct}%" : $"{src.FeedName} · 匹配 {pct}%",
            Hash320 = hash320,
            FileSize320 = size320,
            HashFlac = hashFlac,
            FileSizeFlac = sizeFlac,
            HashHiRes = hash192,
            Privilege = (int)GetLong(cand, "Privilege", "privilege"),
            IsOriginal = (int)GetLong(cand, "IsOriginal", "is_original"),
            Singers = singers,
            SourcePlatform = src.Platform,
            SourceFeed = src.FeedName,
            SourceId = src.ExternalId
        };
    }

    private static string ExtractSongName(JsonElement raw)
    {
        var ori = GetStr(raw, "OriSongName");
        if (!string.IsNullOrEmpty(ori)) return ori;

        var sn = GetStr(raw, "SongName");
        if (!string.IsNullOrEmpty(sn)) return sn;

        var fn = GetStr(raw, "FileName");
        var singer = GetStr(raw, "SingerName");
        if (!string.IsNullOrEmpty(singer) && fn.StartsWith($"{singer} - ", StringComparison.Ordinal))
            return fn[(singer.Length + 3)..].Trim();

        var sep = fn.IndexOf(" - ", StringComparison.Ordinal);
        return sep >= 0 ? fn[(sep + 3)..].Trim() : fn;
    }

    private static (string Hash, long FileSize) NestedHash(JsonElement raw, string objKey, string flatKey)
    {
        if (raw.TryGetProperty(objKey, out var obj) && obj.ValueKind == JsonValueKind.Object)
        {
            var h = GetStr(obj, "Hash");
            if (!string.IsNullOrEmpty(h))
                return (h, GetLong(obj, "FileSize"));
        }

        var flatHash = GetStr(raw, flatKey);
        var sizeKey = flatKey.Replace("FileHash", "FileSize", StringComparison.Ordinal);
        return (flatHash, GetLong(raw, sizeKey));
    }

    private static string GetStr(JsonElement obj, string prop)
    {
        return obj.ValueKind == JsonValueKind.Object
               && obj.TryGetProperty(prop, out var v)
               && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? string.Empty).Trim()
            : string.Empty;
    }

    private static string GetIdStr(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var v))
            return string.Empty;
        return v.ValueKind switch
        {
            JsonValueKind.String => (v.GetString() ?? string.Empty).Trim(),
            JsonValueKind.Number => v.GetRawText(),
            _ => string.Empty
        };
    }

    private static long GetLong(JsonElement obj, params string[] keys)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return 0;

        foreach (var k in keys)
        {
            if (!obj.TryGetProperty(k, out var v))
                continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
                return n;
            if (v.ValueKind == JsonValueKind.String
                && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
                return s;
        }
        return 0;
    }

    [GeneratedRegex(@"(?i)[\(\[（【][^)\]）】]*(?:official|video|audio|lyric|mv|pv|visualizer|remaster|hd|4k|hq|feat\.?|ft\.?|explicit|clean|ver\.?|version|edit|合作音乐人|歌ってみた|公式|full)[^)\]）】]*[\)\]）】]", RegexOptions.CultureInvariant)]
    private static partial Regex NoiseBracketsRegex();

    [GeneratedRegex(@"(?i)\s+(?:feat\.?|ft\.?)\s+.*$", RegexOptions.CultureInvariant)]
    private static partial Regex FeatTailRegex();

    [GeneratedRegex(@"(?i)\s*/\s*(?:covered\s+by|cover\s+by).*$", RegexOptions.CultureInvariant)]
    private static partial Regex CoveredByRegex();

    [GeneratedRegex(@"^(.+?)\s+-\s+([A-Za-z0-9\s'.,!?&:+]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex BilingualSplitRegex();

    [GeneratedRegex(@"[\s\-_·•,，.。!！?？'""`~()\[\]（）【】/\\]+", RegexOptions.CultureInvariant)]
    private static partial Regex NormStripRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();
}
