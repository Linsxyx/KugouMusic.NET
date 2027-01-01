using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Storage;
using KuGou.Net.Abstractions.Models;
using Microsoft.Extensions.Logging;

namespace KaMusic.LocalRec.Matching;

public delegate Task<JsonElement> KugouRawSearchDelegate(string keyword, int pageSize, CancellationToken ct);
public delegate Task<JsonElement> KugouRawAuthorSearchDelegate(string keyword, int pageSize, CancellationToken ct);

/// <summary>
///     High-precision KuGou track matcher powered by KuGou.Net's search transport:
///     - L0: hard instrumental/off-vocal rejection (including dirty 30-day cache self-healing), KuGou Grp[] expansion,
///       Auxiliary translated-title support, delimiter-split artist credits, and strict same-album entity lock.
///     - L1: KuGou native author-graph resolution (type="author" -> canonical AuthorId + AuthorName cached for 90 days)
///       to match cross-script / simplified-traditional / localized artist names by integer AuthorId without fragile tables.
/// </summary>
internal sealed class MatchDiagnosticsCollector
{
    private const int MaxErrorSamples = 3;

    private readonly Lock _sampleLock = new();
    private readonly List<string> _errorSamples = new(MaxErrorSamples);
    private int _cacheHitCount;
    private int _searchErrorCount;
    private int _authorSearchErrorCount;

    public int CacheHitCount => Volatile.Read(ref _cacheHitCount);
    public int SearchErrorCount => Volatile.Read(ref _searchErrorCount);
    public int AuthorSearchErrorCount => Volatile.Read(ref _authorSearchErrorCount);

    public void RecordCacheHit() => Interlocked.Increment(ref _cacheHitCount);

    public void RecordSearchError(string message)
    {
        Interlocked.Increment(ref _searchErrorCount);
        AddSample(message);
    }

    public void RecordAuthorSearchError(string message)
    {
        Interlocked.Increment(ref _authorSearchErrorCount);
        AddSample(message);
    }

    public string? GetSampleErrors()
    {
        lock (_sampleLock)
            return _errorSamples.Count == 0 ? null : string.Join("; ", _errorSamples);
    }

    private void AddSample(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        lock (_sampleLock)
        {
            if (_errorSamples.Count >= MaxErrorSamples)
                return;
            if (!_errorSamples.Contains(message, StringComparer.Ordinal))
                _errorSamples.Add(message);
        }
    }
}

public sealed partial class KugouLocalTrackMatcher(
    KugouRawSearchDelegate searchRawAsync,
    LocalRecStore store,
    KugouRawAuthorSearchDelegate? searchAuthorRawAsync = null,
    ILogger? logger = null)
{
    public const long CacheTtlSeconds = 30L * 86400L;

    internal LocalRecStore Store => store;

    private const int SearchPageSize = 20;
    private const double ExactArtistScore = 30.0;
    private const double StrongAlbumLockArtistScore = 18.0;
    private const double ConfidentScore = 58.0;

    private static readonly string[] BadVersionTokens =
    [
        "dj", "加速", "0.8x", "0.9x", "1.1x", "1.2x",
        "speed up", "sped up", "slowed", "nightcore", "翻唱", "烟嗓", "弹唱", "片段", "铃声",
        "抖音", "吉他版", "钢琴版", "热播版", "女生版", "男生版",
        "live", "现场", "remix", "cover",
        "tv size", "anime size", "short ver", "game ver", "piano ver", "弾き語り"
    ];

    public static bool IsInstrumentalText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return InstrumentalRegex().IsMatch(text);
    }

    public static bool IsSourceCover(SourceTrack src)
    {
        if (string.IsNullOrWhiteSpace(src.Title))
            return false;
        return SourceCoverRegex().IsMatch(src.Title);
    }

    public static string CleanTrackTitle(string title)
    {
        var s = StripNoiseBrackets(title ?? string.Empty);
        s = FeatTailRegex().Replace(s, string.Empty);
        s = CoveredByRegex().Replace(s, string.Empty);
        var cleaned = MultiSpaceRegex().Replace(s, " ").Trim(' ', '-', '–', '—');

        if (TrySplitBilingualTitle(cleaned, out var left, out _))
            return left;

        return string.IsNullOrEmpty(cleaned) ? (title ?? string.Empty).Trim() : cleaned;
    }

    private static string StripNoiseBrackets(string input)
    {
        var current = input;
        for (var pass = 0; pass < 3; pass++)
        {
            var next = NoiseBracketsRegex().Replace(current, string.Empty);
            if (next.Length == current.Length)
                break;
            current = next;
        }
        return current;
    }

    private static bool TrySplitBilingualTitle(string cleaned, out string left, out string right)
    {
        var biMatch = BilingualSplitRegex().Match(cleaned);
        if (biMatch.Success)
        {
            var l = biMatch.Groups[1].Value.Trim();
            var r = biMatch.Groups[2].Value.Trim().Trim('"', '\'', '“', '”', '‘', '’');
            if (l.Any(static c => c > 127) && r.Length > 0)
            {
                left = l;
                right = r;
                return true;
            }
        }

        left = string.Empty;
        right = string.Empty;
        return false;
    }

    private static List<string> ExtractSourceTitleNorms(SourceTrack src)
    {
        var result = new List<string>(2);
        var raw = src.Title ?? string.Empty;
        var stripped = MultiSpaceRegex().Replace(
            CoveredByRegex().Replace(
                FeatTailRegex().Replace(StripNoiseBrackets(raw), string.Empty),
                string.Empty),
            " ").Trim(' ', '-', '–', '—');

        if (TrySplitBilingualTitle(stripped, out var left, out var right))
        {
            var leftNorm = NormalizeText(StripInstrumentalBrackets(left));
            var rightNorm = NormalizeText(StripInstrumentalBrackets(right));
            if (!string.IsNullOrEmpty(leftNorm))
                result.Add(leftNorm);
            if (!string.IsNullOrEmpty(rightNorm) && !result.Contains(rightNorm, StringComparer.Ordinal))
                result.Add(rightNorm);
        }
        else
        {
            var primary = NormalizeText(StripInstrumentalBrackets(CleanTrackTitle(raw)));
            if (!string.IsNullOrEmpty(primary))
                result.Add(primary);
        }

        return result;
    }

    private static string StripInstrumentalBrackets(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var stripped = InstrumentalBracketsRegex().Replace(text, string.Empty);
        return MultiSpaceRegex().Replace(stripped, " ").Trim(' ', '-', '–', '—');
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

    private static IEnumerable<string> ExpandArtistString(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            yield break;

        yield return raw.Trim();

        // Split multi-artist credit strings like "A、B、C" or "A / B & C"
        var parts = ArtistDelimiterRegex().Split(raw);
        if (parts.Length > 1)
        {
            foreach (var part in parts)
            {
                var trimmed = part.Trim();
                if (trimmed.Length > 0)
                    yield return trimmed;
            }
        }

        // Also unpack parenthetical aliases like "黒木ほの香 (黑木穗乃香、くろき ほのか)"
        foreach (Match m in ArtistParenAliasRegex().Matches(raw))
        {
            var outer = ArtistParenAliasRegex().Replace(raw, string.Empty).Trim();
            if (outer.Length > 0)
            {
                foreach (var op in ArtistDelimiterRegex().Split(outer))
                {
                    var ot = op.Trim();
                    if (ot.Length > 0)
                        yield return ot;
                }
            }

            var inner = m.Groups[1].Value;
            foreach (var ip in ArtistDelimiterRegex().Split(inner))
            {
                var it = ip.Trim();
                if (it.Length > 0)
                    yield return it;
            }
        }
    }

    private static IEnumerable<string> CandidateArtists(JsonElement cand)
    {
        var singerName = GetStr(cand, "SingerName");
        foreach (var piece in ExpandArtistString(singerName))
            yield return piece;

        if (cand.TryGetProperty("Singers", out var singers) && singers.ValueKind == JsonValueKind.Array)
        {
            foreach (var singer in singers.EnumerateArray())
            {
                foreach (var piece in ExpandArtistString(GetStr(singer, "name")))
                    yield return piece;
            }
        }
    }

    private static IEnumerable<long> CandidateSingerIds(JsonElement cand)
    {
        if (cand.TryGetProperty("Singers", out var singers) && singers.ValueKind == JsonValueKind.Array)
        {
            foreach (var singer in singers.EnumerateArray())
            {
                var id = GetLong(singer, "id");
                if (id > 0)
                    yield return id;
            }
        }
    }

    private static List<string> ExtractCandidateTitleNorms(JsonElement cand)
    {
        var list = new List<string>(3);
        var primary = NormalizeText(StripInstrumentalBrackets(CleanTrackTitle(ExtractSongName(cand))));
        if (!string.IsNullOrEmpty(primary))
            list.Add(primary);

        var aux = GetStr(cand, "Auxiliary");
        if (!string.IsNullOrEmpty(aux))
        {
            var tm = AuxTranslatedTitleRegex().Match(aux);
            if (tm.Success)
            {
                var transNorm = NormalizeText(CleanTrackTitle(tm.Groups[1].Value));
                if (!string.IsNullOrEmpty(transNorm) && !list.Contains(transNorm, StringComparer.Ordinal))
                    list.Add(transNorm);
            }
        }

        var suffix = GetStr(cand, "Suffix");
        if (!string.IsNullOrEmpty(suffix) && !IsInstrumentalText(suffix))
        {
            var sufInner = suffix.Trim().Trim('(', ')', '[', ']', '（', '）', '【', '】').Trim();
            if (sufInner.Length > 0 && !HasBadVersionToken(sufInner.ToLowerInvariant()))
            {
                var sufNorm = NormalizeText(sufInner);
                if (!string.IsNullOrEmpty(sufNorm) && !list.Contains(sufNorm, StringComparer.Ordinal))
                    list.Add(sufNorm);
            }
        }

        return list;
    }

    private static bool HasBadVersionToken(string lowerText)
    {
        foreach (var tok in BadVersionTokens)
        {
            if (lowerText.Contains(tok, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // null = insufficient credits on either side, 0 = no artist in common.
    private static double? ScoreArtists(
        SourceTrack src,
        IEnumerable<string> candArtists,
        IEnumerable<long>? candSingerIds = null,
        IReadOnlySet<long>? resolvedAuthorIds = null,
        IReadOnlyList<string>? resolvedAuthorNames = null)
    {
        if (resolvedAuthorIds is { Count: > 0 } && candSingerIds != null)
        {
            foreach (var cid in candSingerIds)
            {
                if (cid > 0 && resolvedAuthorIds.Contains(cid))
                    return ExactArtistScore;
            }
        }

        var srcArtistList = new List<string>(src.Artists.Count + (resolvedAuthorNames?.Count ?? 0));
        foreach (var a in src.Artists)
        {
            foreach (var piece in ExpandArtistString(a))
            {
                var norm = NormalizeText(piece);
                if (norm.Length > 0)
                    srcArtistList.Add(norm);
            }
        }

        if (resolvedAuthorNames != null)
        {
            foreach (var rn in resolvedAuthorNames)
            {
                var norm = NormalizeText(rn);
                if (norm.Length > 0)
                    srcArtistList.Add(norm);
            }
        }

        var candArtistNorms = candArtists.Select(NormalizeText).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (srcArtistList.Count == 0 || candArtistNorms.Length == 0)
            return null;

        var bestArtist = 0.0;
        foreach (var sa in srcArtistList)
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

    private static bool HasStrongAlbumMatch(string? srcAlbum, string? candAlbum)
    {
        if (string.IsNullOrWhiteSpace(srcAlbum) || string.IsNullOrWhiteSpace(candAlbum))
            return false;

        var san = NormalizeText(CleanTrackTitle(srcAlbum));
        var can = NormalizeText(CleanTrackTitle(candAlbum));
        if (san.Length < 2 || can.Length < 2)
            return false;

        if (san == can)
            return true;

        if (san.Contains(can, StringComparison.Ordinal) || can.Contains(san, StringComparison.Ordinal))
            return SimilarityRatio(san, can) >= 0.65;

        return false;
    }

    private static bool CanUseStrongAlbumLock(
        SourceTrack src,
        bool exactTitleMatch,
        string? candAlbumName,
        long candDurationSec,
        bool hasBadVersionPenalty)
    {
        if (!exactTitleMatch || hasBadVersionPenalty || IsSourceCover(src))
            return false;

        if (!HasStrongAlbumMatch(src.Album, candAlbumName))
            return false;

        if (src.DurationSec > 0 && candDurationSec > 0)
            return Math.Abs(candDurationSec - src.DurationSec) <= 5;

        // When source lacks duration (e.g. YTMusic Quick Picks), require either a distinct album name
        // or a sufficiently distinctive non-ASCII song title so short generic self-titled tracks don't collide.
        var titleNorm = NormalizeText(CleanTrackTitle(src.Title));
        var albNorm = NormalizeText(CleanTrackTitle(src.Album));
        if (!string.Equals(titleNorm, albNorm, StringComparison.Ordinal))
            return true;

        return titleNorm.Length >= 4 && titleNorm.Any(static c => c > 127);
    }

    public static double ScoreCandidate(SourceTrack src, JsonElement cand) =>
        ScoreCandidate(src, cand, null, null, out _, out _);

    private static double ScoreCandidate(
        SourceTrack src,
        JsonElement cand,
        IReadOnlySet<long>? resolvedAuthorIds,
        IReadOnlyList<string>? resolvedAuthorNames,
        out bool exactArtist,
        out bool strongAlbumLock)
    {
        exactArtist = false;
        strongAlbumLock = false;
        var hash = GetStr(cand, "FileHash");
        if (string.IsNullOrWhiteSpace(hash))
            return -999.0;

        var candName = ExtractSongName(cand);
        var candFileName = GetStr(cand, "FileName");
        var candAlbum = GetStr(cand, "AlbumName");
        var candSuffix = GetStr(cand, "Suffix");
        var candAux = GetStr(cand, "Auxiliary");

        // 0. Hard instrumental / off-vocal / karaoke gate (L0)
        var srcIsInst = IsInstrumentalText($"{src.Title} {src.Album}");
        var candIsInst = IsInstrumentalText($"{candFileName} {candName} {candSuffix} {candAux} {candAlbum}");
        if (!srcIsInst && candIsInst)
            return -999.0;

        var srcTitleNorms = ExtractSourceTitleNorms(src);
        var candTitleNorms = ExtractCandidateTitleNorms(cand);
        var candFullNorm = NormalizeText(candFileName);

        var score = 0.0;
        var exactTitleMatch = false;

        // 1. Title similarity (up to 45) across cleaned primary title, bilingual tail, and KuGou Auxiliary 译名
        if (srcTitleNorms.Count > 0 && candTitleNorms.Count > 0)
        {
            var bestTitleScore = double.NegativeInfinity;
            foreach (var stn in srcTitleNorms)
            {
                foreach (var ctn in candTitleNorms)
                {
                    double ts;
                    if (stn == ctn)
                    {
                        ts = 45.0;
                        exactTitleMatch = true;
                    }
                    else if (stn.Contains(ctn, StringComparison.Ordinal)
                             || ctn.Contains(stn, StringComparison.Ordinal))
                    {
                        var ratio = SimilarityRatio(stn, ctn);
                        ts = 24.0 + 18.0 * ratio;
                    }
                    else
                    {
                        var ratio = SimilarityRatio(stn, ctn);
                        ts = 36.0 * ratio;
                        if (ratio < 0.35)
                            ts -= 20.0;
                    }

                    if (ts > bestTitleScore)
                        bestTitleScore = ts;
                }
            }

            if (bestTitleScore > double.NegativeInfinity)
                score += bestTitleScore;
        }

        // If the source track itself IS an instrumental/off-vocal, prefer instrumental candidates.
        if (srcIsInst)
            score += candIsInst ? 10.0 : -25.0;

        // 4 (pre-evaluated for strong album lock): Anti-cover / Anti-DJ / Anti-Live / Anti-TV-size pollution
        var srcRawLow = $"{src.Title} {src.Album}".ToLowerInvariant();
        var candRawLow = $"{candFileName} {candAlbum} {candSuffix} {candAux}".ToLowerInvariant();
        var hasBadVersionPenalty = false;
        foreach (var tok in BadVersionTokens)
        {
            if (candRawLow.Contains(tok, StringComparison.Ordinal) && !srcRawLow.Contains(tok, StringComparison.Ordinal))
            {
                score -= 35.0;
                hasBadVersionPenalty = true;
                break;
            }
        }

        var candDur = GetLong(cand, "Duration");

        // 2. Artist verification (with KuGou AuthorId resolution + strict Same-Album Entity Lock)
        var artist = ScoreArtists(src, CandidateArtists(cand), CandidateSingerIds(cand), resolvedAuthorIds, resolvedAuthorNames);
        if (artist == 0)
        {
            if (CanUseStrongAlbumLock(src, exactTitleMatch, candAlbum, candDur, hasBadVersionPenalty))
            {
                strongAlbumLock = true;
                score += StrongAlbumLockArtistScore;
            }
            else
            {
                return -999.0;
            }
        }
        else
        {
            exactArtist = artist == ExactArtistScore;
            if (!exactArtist && artist > 0)
                strongAlbumLock = CanUseStrongAlbumLock(src, exactTitleMatch, candAlbum, candDur, hasBadVersionPenalty);
            score += artist ?? (src.Artists.Count > 0 ? -4.0 : 0.0);
        }

        // 3. Duration closeness (up to 28)
        if (src.DurationSec > 0 && candDur > 0)
        {
            var diff = Math.Abs(candDur - src.DurationSec);
            if (diff <= 3) score += 28.0;
            else if (diff <= 8) score += 18.0;
            else if (diff <= 15) score += 8.0;
            else if (diff > 35) score -= 25.0;
            else if (diff > 20) score -= 10.0;
        }

        // 5. Originality + audio quality + album bonus
        var isOrig = GetLong(cand, "IsOriginal", "is_original");
        if (isOrig == 1) score += 10.0;

        var (sqHash, _) = NestedHash(cand, "SQ", "SQFileHash");
        var (hqHash, _) = NestedHash(cand, "HQ", "HQFileHash");
        if (!string.IsNullOrEmpty(sqHash)) score += 5.0;
        else if (!string.IsNullOrEmpty(hqHash)) score += 3.0;

        if (HasStrongAlbumMatch(src.Album, candAlbum))
            score += 8.0;

        var priv = GetLong(cand, "Privilege", "privilege");
        if (priv == 5) score -= 20.0;

        if (srcTitleNorms.Count > 0 && candFullNorm.Contains(srcTitleNorms[0], StringComparison.Ordinal))
            score += 2.0;

        return Math.Round(score, 2);
    }

    public Task<DailyRecommendSong?> MatchOneAsync(
        SourceTrack src,
        bool useCache = true,
        CancellationToken ct = default) =>
        MatchOneAsync(src, useCache, diagnostics: null, ct);

    internal async Task<DailyRecommendSong?> MatchOneAsync(
        SourceTrack src,
        bool useCache,
        MatchDiagnosticsCollector? diagnostics,
        CancellationToken ct)
    {
        var cacheHash = src.CacheKeyHash;
        var srcIsInst = IsInstrumentalText($"{src.Title} {src.Album}");

        if (useCache)
        {
            var cached = store.GetCachedMatch(cacheHash, CacheTtlSeconds);
            if (cached?.Song is { } song && !string.IsNullOrWhiteSpace(song.Hash))
            {
                if (!IsCachedMatchStillValid(src, srcIsInst, song))
                    store.RemoveCachedMatch(cacheHash);
                else
                {
                    diagnostics?.RecordCacheHit();
                    return song with
                    {
                        RecommendReason = string.IsNullOrWhiteSpace(src.Reason) ? song.RecommendReason : src.Reason,
                        SourcePlatform = src.Platform,
                        SourceFeed = src.FeedName,
                        SourceId = src.ExternalId
                    };
                }
            }
        }

        var cleanTitle = CleanTrackTitle(src.Title);
        var queries = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(src.PrimaryArtist))
            queries.Add($"{cleanTitle} {src.PrimaryArtist}");
        if (!queries.Contains(cleanTitle, StringComparer.Ordinal))
            queries.Add(cleanTitle);

        var collectedCandidates = new List<JsonElement>(32);
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        JsonElement? bestCand = null;
        var bestScore = -999.0;
        var bestHasExactArtist = false;
        var bestHasStrongAlbumLock = false;

        void EvaluateBatch(
            List<JsonElement> batch,
            IReadOnlySet<long>? authorIds,
            IReadOnlyList<string>? authorNames)
        {
            foreach (var cand in batch)
            {
                var sc = ScoreCandidate(src, cand, authorIds, authorNames, out var exactArtist, out var albumLock);
                if (sc > bestScore || (sc == bestScore && exactArtist && !bestHasExactArtist))
                {
                    bestScore = sc;
                    bestHasExactArtist = exactArtist;
                    bestHasStrongAlbumLock = albumLock;
                    bestCand = cand.Clone();
                }
            }
        }

        for (var i = 0; i < queries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var raw = await searchRawAsync(queries[i], SearchPageSize, ct);
                var batch = ExtractCandidateList(raw, out var apiError);
                if (apiError != null)
                {
                    if (diagnostics != null)
                        diagnostics.RecordSearchError($"song_api({apiError})");
                    else
                        logger?.LogWarning("酷狗曲目搜索返回非正常状态: platform={Platform}, query={Query}, detail={Detail}", src.Platform, queries[i], apiError);
                }
                foreach (var c in batch)
                {
                    var h = GetStr(c, "FileHash");
                    if (!string.IsNullOrEmpty(h) && seenHashes.Add(h))
                        collectedCandidates.Add(c.Clone());
                }
                EvaluateBatch(batch, null, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var err = DescribeException(ex);
                if (diagnostics != null)
                    diagnostics.RecordSearchError($"song_ex({err})");
                else
                    logger?.LogWarning(ex, "酷狗曲目搜索请求失败: platform={Platform}, query={Query}", src.Platform, queries[i]);
            }

            if (i == 0 && bestHasExactArtist && bestScore >= ConfidentScore)
                break;

            if (i + 1 < queries.Count)
                await Task.Delay(60, ct);
        }

        // L1: KuGou native author-graph resolution (only when L0 did not already find a confident exact-artist match)
        if ((!bestHasExactArtist || bestScore < ConfidentScore)
            && searchAuthorRawAsync != null
            && src.Artists.Count > 0
            && !IsSourceCover(src))
        {
            var resolvedAuthors = await ResolveKuGouAuthorsAsync(src.Artists, src.Platform, diagnostics, ct);
            if (resolvedAuthors.Count > 0)
            {
                var authorIds = new HashSet<long>(resolvedAuthors.Select(static a => a.AuthorId));
                var authorNames = resolvedAuthors.Select(static a => a.AuthorName).ToList();

                // 1. Zero-extra-request re-scoring of already fetched candidates by integer AuthorId
                EvaluateBatch(collectedCandidates, authorIds, authorNames);

                // 2. If still not confident (e.g. Romanized artist returned irrelevant results in Query 1,
                //    such as "midnight Rikako Aida" -> Taylor Swift), re-search once with KuGou's canonical AuthorName!
                if (!bestHasExactArtist || bestScore < ConfidentScore)
                {
                    var primaryNorm = NormalizeText(src.PrimaryArtist);
                    var retryAuthor = resolvedAuthors.FirstOrDefault(a =>
                        !string.IsNullOrWhiteSpace(a.AuthorName)
                        && !string.Equals(NormalizeText(a.AuthorName), primaryNorm, StringComparison.Ordinal));
                    if (retryAuthor != null)
                    {
                        var retryQuery = $"{cleanTitle} {retryAuthor.AuthorName}";
                        if (!queries.Contains(retryQuery, StringComparer.Ordinal))
                        {
                            try
                            {
                                var raw = await searchRawAsync(retryQuery, SearchPageSize, ct);
                                var retryBatch = ExtractCandidateList(raw, out var retryApiError);
                                if (retryApiError != null)
                                {
                                    if (diagnostics != null)
                                        diagnostics.RecordSearchError($"song_retry_api({retryApiError})");
                                    else
                                        logger?.LogWarning("酷狗曲目重试搜索返回非正常状态: platform={Platform}, query={Query}, detail={Detail}", src.Platform, retryQuery, retryApiError);
                                }
                                EvaluateBatch(retryBatch, authorIds, authorNames);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                var err = DescribeException(ex);
                                if (diagnostics != null)
                                    diagnostics.RecordSearchError($"song_retry_ex({err})");
                                else
                                    logger?.LogWarning(ex, "酷狗曲目重试搜索请求失败: platform={Platform}, query={Query}", src.Platform, retryQuery);
                            }
                        }
                    }
                }
            }
        }

        if (bestCand == null || bestScore < 32.0)
            return null;

        var matched = ToDailySong(src, bestCand.Value, bestScore);
        if ((bestHasExactArtist || bestHasStrongAlbumLock) && bestScore >= ConfidentScore)
            store.SaveCachedMatch(cacheHash, matched);
        return matched;
    }

    private bool IsCachedMatchStillValid(SourceTrack src, bool srcIsInst, DailyRecommendSong song)
    {
        // Auto-heal legacy dirty instrumental matches in 30-day cache (e.g. SOS -> OFF VOCAL COLLECTION)
        if (!srcIsInst && IsInstrumentalText($"{song.Name} {song.AlbumName}"))
            return false;

        var cachedArtists = (song.Singers ?? []).Select(static s => s.Name).Prepend(song.SingerName);
        var cachedSingerIds = (song.Singers ?? []).Select(static s => s.Id).Where(static id => id > 0);

        HashSet<long>? cachedAuthorIds = null;
        List<string>? cachedAuthorNames = null;
        foreach (var rawArtist in src.Artists)
        {
            var key = NormalizeText(rawArtist);
            if (!string.IsNullOrEmpty(key) && store.TryGetCachedArtistAlias(key, out var aliases) && aliases.Count > 0)
            {
                cachedAuthorIds ??= new HashSet<long>();
                cachedAuthorNames ??= new List<string>();
                foreach (var a in aliases)
                {
                    if (a.AuthorId > 0)
                        cachedAuthorIds.Add(a.AuthorId);
                    if (!string.IsNullOrWhiteSpace(a.AuthorName))
                        cachedAuthorNames.Add(a.AuthorName);
                }
            }
        }

        if (ScoreArtists(src, cachedArtists, cachedSingerIds, cachedAuthorIds, cachedAuthorNames) == ExactArtistScore)
            return true;

        var srcTitleNorms = ExtractSourceTitleNorms(src);
        var songTitleNorm = NormalizeText(CleanTrackTitle(song.Name));
        var exactTitle = !string.IsNullOrEmpty(songTitleNorm) && srcTitleNorms.Contains(songTitleNorm, StringComparer.Ordinal);
        return CanUseStrongAlbumLock(src, exactTitle, song.AlbumName, song.Duration, hasBadVersionPenalty: false);
    }

    private async Task<List<ResolvedKuGouAuthor>> ResolveKuGouAuthorsAsync(
        IReadOnlyList<string> srcArtists,
        string platform,
        MatchDiagnosticsCollector? diagnostics,
        CancellationToken ct)
    {
        if (searchAuthorRawAsync == null || srcArtists.Count == 0)
            return [];

        var resolved = new List<ResolvedKuGouAuthor>(4);
        var seenIds = new HashSet<long>();
        var queried = 0;

        foreach (var rawArtist in srcArtists)
        {
            if (queried >= 2)
                break;

            var trimmed = (rawArtist ?? string.Empty).Trim();
            var normKey = NormalizeText(trimmed);
            if (normKey.Length < 2)
                continue;

            queried++;
            if (store.TryGetCachedArtistAlias(normKey, out var cachedAuthors))
            {
                foreach (var a in cachedAuthors)
                {
                    if (a.AuthorId > 0 && seenIds.Add(a.AuthorId))
                        resolved.Add(a);
                }
                continue;
            }

            var fetched = new List<ResolvedKuGouAuthor>(2);
            try
            {
                var raw = await searchAuthorRawAsync(trimmed, 5, ct);
                var status = raw.ValueKind == JsonValueKind.Object ? GetLong(raw, "status") : -1;
                if (raw.ValueKind == JsonValueKind.Object
                    && status == 1
                    && raw.TryGetProperty("data", out var data)
                    && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("lists", out var lists)
                    && lists.ValueKind == JsonValueKind.Array)
                {
                    var rank = 0;
                    foreach (var item in lists.EnumerateArray())
                    {
                        var id = GetLong(item, "AuthorId", "author_id", "id");
                        var name = GetStr(item, "AuthorName");
                        if (string.IsNullOrEmpty(name))
                            name = GetStr(item, "name");
                        var audioCount = GetLong(item, "AudioCount", "song_count");

                        if (id > 0 && !string.IsNullOrWhiteSpace(name)
                            && IsPlausibleAuthorAlias(trimmed, name, rank, audioCount))
                        {
                            fetched.Add(new ResolvedKuGouAuthor { AuthorId = id, AuthorName = name });
                            if (fetched.Count >= 2)
                                break;
                        }

                        rank++;
                        if (rank >= 3)
                            break;
                    }

                    store.SaveCachedArtistAlias(normKey, fetched);
                }
                else if (status != 1)
                {
                    var apiDetail = DescribeSearchApiFailure(raw);
                    if (diagnostics != null)
                        diagnostics.RecordAuthorSearchError($"author_api({apiDetail})");
                    else
                        logger?.LogWarning("酷狗歌手搜索返回非正常状态: platform={Platform}, artist={Artist}, detail={Detail}", platform, trimmed, apiDetail);
                }
                else
                {
                    store.SaveCachedArtistAlias(normKey, fetched);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Transient author lookup failure: do not cache empty result, simply continue.
                var err = DescribeException(ex);
                if (diagnostics != null)
                    diagnostics.RecordAuthorSearchError($"author_ex({err})");
                else
                    logger?.LogWarning(ex, "酷狗歌手搜索请求失败: platform={Platform}, artist={Artist}", platform, trimmed);
            }

            foreach (var a in fetched)
            {
                if (a.AuthorId > 0 && seenIds.Add(a.AuthorId))
                    resolved.Add(a);
            }
        }

        return resolved;
    }

    public static bool IsPlausibleAuthorAlias(string queryArtist, string kuGouAuthorName, int rankIndex, long audioCount)
    {
        var nq = NormalizeText(queryArtist);
        var na = NormalizeText(kuGouAuthorName);
        if (nq.Length == 0 || na.Length == 0)
            return false;

        if (nq == na || nq.Contains(na, StringComparison.Ordinal) || na.Contains(nq, StringComparison.Ordinal))
            return true;

        if (SimilarityRatio(nq, na) >= 0.45)
            return true;

        // Cross-script resolution from KuGou's #0 author-graph hit (e.g. "Yorushika" -> "ヨルシカ",
        // "Rikako Aida" -> "逢田梨香子", "Jay Chou" -> "周杰伦"), requiring >=4 chars to block ambiguous short tokens like "ren".
        if (rankIndex == 0 && nq.Length >= 4 && audioCount >= 5)
        {
            var queryIsAscii = nq.All(static c => c <= 127);
            var authorIsAscii = na.All(static c => c <= 127);
            if (queryIsAscii != authorIsAscii)
                return true;
        }

        return false;
    }

    private static List<JsonElement> ExtractCandidateList(JsonElement root, out string? apiError)
    {
        apiError = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            apiError = $"rootKind={root.ValueKind}";
            return [];
        }

        var status = GetLong(root, "status");
        if (status != 1)
        {
            apiError = DescribeSearchApiFailure(root);
            return [];
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return [];

        if (!data.TryGetProperty("lists", out var lists) || lists.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<JsonElement>(lists.GetArrayLength() * 2);
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in lists.EnumerateArray())
        {
            var hash = GetStr(item, "FileHash");
            if (string.IsNullOrEmpty(hash) || seenHashes.Add(hash))
                result.Add(item);

            // Expand KuGou folded sibling versions (Grp[]) so original/single-album tracks hidden under another top item are evaluated.
            if (item.TryGetProperty("Grp", out var grp) && grp.ValueKind == JsonValueKind.Array)
            {
                foreach (var sub in grp.EnumerateArray())
                {
                    var subHash = GetStr(sub, "FileHash");
                    if (!string.IsNullOrEmpty(subHash) && seenHashes.Add(subHash))
                        result.Add(sub);
                }
            }
        }

        return result;
    }

    private static string DescribeSearchApiFailure(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return $"rootKind={root.ValueKind}";

        var status = GetLong(root, "status");
        var errCode = GetLong(root, "error_code", "err_code", "errcode");
        var errMsg = GetStr(root, "error_msg");
        if (string.IsNullOrEmpty(errMsg))
            errMsg = GetStr(root, "error");
        if (string.IsNullOrEmpty(errMsg))
            errMsg = GetStr(root, "errmsg");
        return string.IsNullOrEmpty(errMsg)
            ? $"status={status}, errcode={errCode}"
            : $"status={status}, errcode={errCode}, msg={errMsg}";
    }

    private static string DescribeException(Exception ex)
    {
        return ex.InnerException is null
            ? $"{ex.GetType().Name}: {ex.Message}"
            : $"{ex.GetType().Name}: {ex.Message} (Inner={ex.InnerException.GetType().Name}: {ex.InnerException.Message})";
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

    [GeneratedRegex(@"(?i)(?:伴奏|纯伴奏|和声伴奏|原版伴奏|伴唱|消音|纯音乐|卡拉\s*ok|(?<![a-z0-9])ktv(?![a-z0-9])|off[\s\-_]*vocal|less[\s\-_]*vocal|without[\s\-_]*vocal|no[\s\-_]*vocal|vocal[\s\-_]*off|instrumental|karaoke|カラオケ|minus[\s\-_]*one|backing[\s\-_]*track|(?<![a-z0-9])inst\.(?![a-z0-9])|[\(\[（【]\s*inst\s*[\)\]）】])", RegexOptions.CultureInvariant)]
    private static partial Regex InstrumentalRegex();

    [GeneratedRegex(@"(?i)[\(\[（【][^()\[\]（）【】]*(?:伴奏|纯音乐|消音|伴唱|卡拉\s*ok|ktv|off[\s\-_]*vocal|less[\s\-_]*vocal|without[\s\-_]*vocal|no[\s\-_]*vocal|vocal[\s\-_]*off|instrumental|karaoke|カラオケ|minus[\s\-_]*one|backing[\s\-_]*track|(?<![a-z0-9])inst\.?(?![a-z0-9]))[^()\[\]（）【】]*[\)\]）】]", RegexOptions.CultureInvariant)]
    private static partial Regex InstrumentalBracketsRegex();

    [GeneratedRegex(@"(?i)(?:[\(\[（【]\s*cover\s*[\)\]）】]|(?<![a-z])covered\s+by(?![a-z])|(?<![a-z])cover\s+by(?![a-z])|歌ってみた|翻唱)", RegexOptions.CultureInvariant)]
    private static partial Regex SourceCoverRegex();

    [GeneratedRegex(@"(?i)[\(\[（【][^()\[\]（）【】]*(?:official|video|audio|lyric|mv|pv|visualizer|remaster|hd|4k|hq|feat\.?|ft\.?|explicit|clean|ver\.?|version|edit|合作音乐人|歌ってみた|公式|full)[^()\[\]（）【】]*[\)\]）】]", RegexOptions.CultureInvariant)]
    private static partial Regex NoiseBracketsRegex();

    [GeneratedRegex(@"(?i)\s+(?:feat\.?|ft\.?)\s+.*$", RegexOptions.CultureInvariant)]
    private static partial Regex FeatTailRegex();

    [GeneratedRegex(@"(?i)\s*/\s*(?:covered\s+by|cover\s+by).*$", RegexOptions.CultureInvariant)]
    private static partial Regex CoveredByRegex();

    [GeneratedRegex(@"^(.+?)\s+-\s+[""'“‘]?([A-Za-z0-9\s'.,!?&:+]+)[""'”’]?$", RegexOptions.CultureInvariant)]
    private static partial Regex BilingualSplitRegex();

    [GeneratedRegex(@"(?i)译名\s*[:：]\s*([^|｜/\r\n]+)")]
    private static partial Regex AuxTranslatedTitleRegex();

    [GeneratedRegex(@"(?i)\s*(?:、|/|／|&|,|，|\bfeat\.?\b|\bft\.?\b)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex ArtistDelimiterRegex();

    [GeneratedRegex(@"[\(（]([^()（）]+)[\)）]", RegexOptions.CultureInvariant)]
    private static partial Regex ArtistParenAliasRegex();

    [GeneratedRegex(@"[\s\-_·•,，.。!！?？'""“”‘’「」『』`~()\[\]（）【】/\\]+", RegexOptions.CultureInvariant)]
    private static partial Regex NormStripRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();
}
