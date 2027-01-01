using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KaMusic.LocalRec.Json;
using KaMusic.LocalRec.Models;

namespace KaMusic.LocalRec.Sources;

/// <summary>
///     YouTube Music InnerTube WEB_REMIX direct client: forgiving Header/cURL/Cookie parser, SAPISIDHASH auth,
///     stale-shelf filtering (blocks Replay/Archive/Listen Again/Holiday), playlist caps, and daily 3-seed RDAMVM Radio expansion.
/// </summary>
public sealed partial class YtMusicLocalSource(Func<HttpClient> httpClientFactory, string hl = "zh-CN", string gl = "HK")
    : ILocalRecommendSource
{
    private const string YtmOrigin = "https://music.youtube.com";
    private const string DefaultUa =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly string[] SkipShelfKeywords =
    [
        "listen again", "再次收听", "replay", "重放", "archive", "回忆",
        "podcasts", "播客", "videos", "视频", "一起听", "节日", "圣诞",
        "holiday", "christmas", "moods", "心情", "社区", "community",
        "专辑", "albums", "翻唱与混音", "covers", "长音乐"
    ];

    private static readonly string[] SkipPlaylistKeywords =
    [
        "圣诞", "christmas", "holiday", "节日", "重放", "replay",
        "archive", "回忆", "再次收听", "listen again"
    ];

    public string Name => LocalRecPlatforms.YtMusic;
    public string DisplayName => LocalRecPlatforms.GetDisplayName(LocalRecPlatforms.YtMusic);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "SHA-1 is mandated by the upstream YouTube Music SAPISIDHASH authorization protocol.")]
    public static string ComputeSapisidHash(string cookie, long? unixSeconds = null)
    {
        var match = SapisidRegex().Match(cookie ?? string.Empty);
        if (!match.Success)
            throw new ArgumentException("Cookie 中缺少 __Secure-3PAPISID 或 SAPISID。", nameof(cookie));

        var sapisid = match.Groups[1].Value;
        var ts = unixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var digest = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{ts} {sapisid} {YtmOrigin}")));
        return $"SAPISIDHASH {ts}_{digest}";
    }

    public static Dictionary<string, string> ParseRawHeaders(string rawText)
    {
        var text = (rawText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
            throw new ArgumentException("请求头 / Cookie 不能为空。", nameof(rawText));

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (text.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        headers[prop.Name.Trim().ToLowerInvariant()] = (prop.Value.GetString() ?? string.Empty).Trim();
                }
            }
        }
        else if (text.StartsWith("curl ", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in CurlHeaderRegex().Matches(text))
            {
                var line = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                var colon = line.IndexOf(':');
                if (colon > 0)
                    headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
            }

            foreach (Match m in CurlCookieRegex().Matches(text))
            {
                var c = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                if (!string.IsNullOrWhiteSpace(c))
                    headers["cookie"] = c.Trim();
            }
        }
        else if (!text.Contains('\n')
                 && (text.Contains("SAPISID=", StringComparison.Ordinal) || text.Contains("__Secure-3PAPISID=", StringComparison.Ordinal))
                 && !text.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
        {
            headers["cookie"] = text;
        }
        else
        {
            foreach (var rawLine in text.Split('\n'))
            {
                var trimmed = rawLine.Trim();
                if (string.IsNullOrEmpty(trimmed)
                    || trimmed.StartsWith(':')
                    || trimmed.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("POST ", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var colon = trimmed.IndexOf(':');
                if (colon > 0)
                {
                    var key = trimmed[..colon].Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(key) && !key.StartsWith(':'))
                        headers[key] = trimmed[(colon + 1)..].Trim();
                }
            }
        }

        if (!headers.TryGetValue("cookie", out var cookie) || string.IsNullOrWhiteSpace(cookie))
            throw new ArgumentException("未找到 Cookie 字段，请确认复制的是登录后的 music.youtube.com 请求头或 cURL。");

        var sapisidHash = ComputeSapisidHash(cookie);

        var normalized = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["user-agent"] = headers.TryGetValue("user-agent", out var ua) && !string.IsNullOrWhiteSpace(ua) ? ua : DefaultUa,
            ["accept"] = "*/*",
            ["accept-language"] = headers.TryGetValue("accept-language", out var al) && !string.IsNullOrWhiteSpace(al) ? al : "zh-CN,zh;q=0.9,en;q=0.8",
            ["content-type"] = "application/json",
            ["authorization"] = sapisidHash,
            ["x-goog-authuser"] = headers.TryGetValue("x-goog-authuser", out var au) && !string.IsNullOrWhiteSpace(au) ? au : "0",
            ["x-origin"] = YtmOrigin,
            ["origin"] = YtmOrigin,
            ["cookie"] = cookie
        };

        if (headers.TryGetValue("x-goog-visitor-id", out var vid) && !string.IsNullOrWhiteSpace(vid))
            normalized["x-goog-visitor-id"] = vid;

        return normalized;
    }

    public static bool IsBlockedShelfTitle(string title)
    {
        var low = (title ?? string.Empty).ToLowerInvariant();
        return SkipShelfKeywords.Any(k => low.Contains(k, StringComparison.Ordinal));
    }

    public async Task<CredentialVerifyResult> VerifyCredentialAsync(string rawInput, CancellationToken ct = default)
    {
        Dictionary<string, string> parsed;
        try
        {
            parsed = ParseRawHeaders(rawInput);
        }
        catch (Exception ex)
        {
            return new CredentialVerifyResult(false, string.Empty, ex.Message, null);
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

            var shelves = await FetchHomeShelvesAsync(parsed, targetShelves: 6, timeoutCts.Token);
            if (shelves.Count == 0)
            {
                return new CredentialVerifyResult(
                    false,
                    string.Empty,
                    "未能拉取到 YTMusic 首页货架，请检查 Cookie 是否有效或当前网络地区是否受支持。",
                    null);
            }

            var preview = string.Join(" / ", shelves.Take(3).Select(static s => s.Title));
            var json = JsonSerializer.Serialize(parsed, LocalRecJsonContext.Default.DictionaryStringString);
            var cred = new PlatformCredential
            {
                Platform = LocalRecPlatforms.YtMusic,
                RawSecret = json,
                AccountName = $"已验证 ({shelves.Count} 个货架)",
                UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };

            return new CredentialVerifyResult(true, cred.AccountName, $"验证成功，已读取货架：{preview}", cred);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new CredentialVerifyResult(false, string.Empty, "连接 YouTube Music 超时，请检查系统代理或网络环境。", null);
        }
        catch (Exception ex)
        {
            return new CredentialVerifyResult(false, string.Empty, $"连接 YouTube Music 失败（请确认网络可访问 Google）：{ex.Message}", null);
        }
    }

    public async Task<SourceFetchResult> FetchAsync(
        PlatformCredential credential,
        SourceFetchContext ctx,
        CancellationToken ct = default)
    {
        var auth = LoadHeadersFromCredential(credential);
        if (auth == null)
            throw new InvalidOperationException("YouTube Music 凭证无效，请重新粘贴请求头或 cURL。");

        var shelves = await FetchHomeShelvesAsync(auth, targetShelves: 15, ct);

        var discoverPlaylists = new List<(string Title, string PlaylistId)>();
        var discoverSongs = new List<SourceTrack>();
        var newReleasePlaylists = new List<(string Title, string PlaylistId)>();
        var personalMixes = new List<(string Title, string PlaylistId)>();
        var quickPickSongs = new List<SourceTrack>();
        var hotRecSongs = new List<SourceTrack>();

        foreach (var shelf in shelves)
        {
            if (IsBlockedShelfTitle(shelf.Title))
                continue;

            var titleLow = shelf.Title.ToLowerInvariant();
            var isDiscover = ContainsAny(titleLow, "每日发现", "discover", "mixed for you", "为你打造");
            var isNewRelease = ContainsAny(titleLow, "新曲上线", "new release", "新歌");
            var isPersonal = ContainsAny(titleLow, "个性化合辑", "mixed for you", "your mixes", "my mix");
            var isQuick = ContainsAny(titleLow, "歌曲合辑", "quick pick", "快速精选", "挑选");
            var isHot = ContainsAny(titleLow, "为你推荐的热门歌曲", "forgotten", "遗忘", "recommended songs");

            foreach (var item in shelf.Items)
            {
                if (item.Track != null)
                {
                    var tr = item.Track;
                    if (tr.Title.Contains("24/7", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (isDiscover)
                    {
                        discoverSongs.Add(tr with { FeedName = shelf.Title, Reason = $"来自 YTMusic · {shelf.Title}" });
                    }
                    else if (isQuick)
                    {
                        quickPickSongs.Add(tr with { FeedName = shelf.Title, Reason = $"来自 YTMusic · {shelf.Title}" });
                    }
                    else if (isHot)
                    {
                        hotRecSongs.Add(tr with { FeedName = shelf.Title, Reason = $"来自 YTMusic · {shelf.Title}" });
                    }
                }
                else if (!string.IsNullOrEmpty(item.PlaylistId))
                {
                    var plTitle = item.PlaylistTitle ?? string.Empty;
                    var plLow = plTitle.ToLowerInvariant();
                    if (SkipPlaylistKeywords.Any(k => plLow.Contains(k, StringComparison.Ordinal)))
                        continue;

                    if (isDiscover || ContainsAny(plLow, "发现合辑", "discover mix", "supermix", "超级合辑"))
                        discoverPlaylists.Add((plTitle, item.PlaylistId));
                    else if (isNewRelease || ContainsAny(plLow, "新歌合辑", "new release mix"))
                        newReleasePlaylists.Add((plTitle, item.PlaylistId));
                    else if (isPersonal || item.PlaylistId.StartsWith("RDTMAK", StringComparison.Ordinal))
                        personalMixes.Add((plTitle, item.PlaylistId));
                }
            }
        }

        var buckets = new List<List<SourceTrack>>();
        var stale = new List<SourceTrack>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var feeds = new List<string>();
        var filteredRecent = 0;
        var radioSeedPool = new List<(string VideoId, string Title)>();
        var seedSeen = new HashSet<string>(StringComparer.Ordinal);

        void RecordSeed(SourceTrack tr)
        {
            if (!string.IsNullOrEmpty(tr.ExternalId) && seedSeen.Add(tr.ExternalId))
                radioSeedPool.Add((tr.ExternalId, tr.Title));
        }

        bool PushTrack(SourceTrack tr, List<SourceTrack> bucket)
        {
            if (!seen.Add(tr.ExternalId))
                return false;
            if (ctx.RecentSourceIds.Contains(tr.ExternalId))
            {
                filteredRecent++;
                stale.Add(tr);
                return false;
            }
            bucket.Add(tr);
            return true;
        }

        // 1. Discover shelf direct picks (up to 5)
        if (discoverSongs.Count > 0)
        {
            var bucket = new List<SourceTrack>();
            foreach (var tr in discoverSongs)
            {
                RecordSeed(tr);
                if (PushTrack(tr, bucket) && bucket.Count >= 5)
                    break;
            }
            if (bucket.Count > 0)
            {
                feeds.Add("每日发现");
                buckets.Add(bucket);
            }
        }

        // 2. Discover Mix (cap 7/day)
        var seenPl = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (plTitle, plId) in discoverPlaylists.Take(1))
        {
            if (!seenPl.Add(plId))
                continue;
            var items = await FetchPlaylistTracksAsync(auth, plId, plTitle, 40, ct);
            var bucket = new List<SourceTrack>();
            foreach (var tr in items)
            {
                RecordSeed(tr);
                if (PushTrack(tr, bucket) && bucket.Count >= 7)
                    break;
            }
            if (bucket.Count > 0)
            {
                feeds.Add(plTitle);
                buckets.Add(bucket);
            }
        }

        // 3. New Release Mix (cap 5/day)
        foreach (var (plTitle, plId) in newReleasePlaylists.Take(1))
        {
            if (!seenPl.Add(plId))
                continue;
            var items = await FetchPlaylistTracksAsync(auth, plId, plTitle, 30, ct);
            var bucket = new List<SourceTrack>();
            foreach (var tr in items)
            {
                RecordSeed(tr);
                if (PushTrack(tr, bucket) && bucket.Count >= 5)
                    break;
            }
            if (bucket.Count > 0)
            {
                feeds.Add(plTitle);
                buckets.Add(bucket);
            }
        }

        // 4. Quick Picks (up to 5)
        if (quickPickSongs.Count > 0)
        {
            var bucket = new List<SourceTrack>();
            foreach (var tr in quickPickSongs)
            {
                RecordSeed(tr);
                if (PushTrack(tr, bucket) && bucket.Count >= 5)
                    break;
            }
            if (bucket.Count > 0)
            {
                feeds.Add("歌曲合辑");
                buckets.Add(bucket);
            }
        }

        // 5. Daily-rotated Personal Mix (up to 6)
        if (personalMixes.Count > 0)
        {
            var dedup = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (title, pid) in personalMixes)
                dedup.TryAdd(pid, title);

            var sorted = dedup.OrderBy(static kv => kv.Value, StringComparer.Ordinal).ToList();
            var idx = Math.Abs(ctx.DayOfYear) % sorted.Count;
            var (plId, plTitle) = (sorted[idx].Key, sorted[idx].Value);
            if (seenPl.Add(plId))
            {
                var items = await FetchPlaylistTracksAsync(auth, plId, plTitle, 30, ct);
                var bucket = new List<SourceTrack>();
                foreach (var tr in items)
                {
                    RecordSeed(tr);
                    if (PushTrack(tr, bucket) && bucket.Count >= 6)
                        break;
                }
                if (bucket.Count > 0)
                {
                    feeds.Add(plTitle);
                    buckets.Add(bucket);
                }
            }
        }

        foreach (var tr in hotRecSongs)
            RecordSeed(tr);

        // 6. Dynamic Radio Expansion (RDAMVM<vid> x 3 daily-rotated seeds -> ~18 fresh tracks/day)
        if (radioSeedPool.Count > 0)
        {
            radioSeedPool.Sort(static (a, b) => string.CompareOrdinal(a.VideoId, b.VideoId));
            var poolLen = radioSeedPool.Count;
            var numSeeds = Math.Min(3, poolLen);
            var pickedIndices = new HashSet<int>();
            var radioBucket = new List<SourceTrack>();

            for (var k = 0; k < numSeeds; k++)
            {
                var idx = (Math.Abs(ctx.DayOfYear) * 5 + k * 7) % poolLen;
                while (!pickedIndices.Add(idx) && pickedIndices.Count < poolLen)
                    idx = (idx + 1) % poolLen;

                var (seedVid, seedTitle) = radioSeedPool[idx];
                var items = await FetchRadioForVideoAsync(auth, seedVid, seedTitle, 20, ct);
                var added = 0;
                foreach (var tr in items)
                {
                    if (PushTrack(tr, radioBucket))
                    {
                        added++;
                        if (added >= 6) break;
                    }
                }
                if (added > 0)
                {
                    var shortSeed = seedTitle.Length > 14 ? seedTitle[..14] : seedTitle;
                    feeds.Add($"相似电台:{shortSeed}");
                }
            }

            if (radioBucket.Count > 0)
            {
                var insertPos = buckets.Count == 0 ? 0 : 1;
                buckets.Insert(insertPos, radioBucket);
            }
        }

        // Round-robin interleave all buckets
        var fresh = new List<SourceTrack>();
        var queues = buckets.Select(static b => new Queue<SourceTrack>(b)).ToList();
        while (true)
        {
            var progressed = false;
            foreach (var q in queues)
            {
                if (q.Count > 0)
                {
                    fresh.Add(q.Dequeue());
                    progressed = true;
                }
            }
            if (!progressed)
                break;
        }

        // 7. Backup hot recommended songs
        if (fresh.Count < ctx.MaxTracks && hotRecSongs.Count > 0)
        {
            var added = 0;
            foreach (var tr in hotRecSongs)
            {
                if (PushTrack(tr, fresh))
                    added++;
                if (fresh.Count >= ctx.MaxTracks)
                    break;
            }
            if (added > 0)
                feeds.Add("为你推荐的热门歌曲");
        }

        var target = ctx.MaxTracks + 5;
        if (fresh.Count < target)
            fresh.AddRange(stale.Take(target - fresh.Count));
        if (fresh.Count > target)
            fresh.RemoveRange(target, fresh.Count - target);

        var diagNote = fresh.Count == 0
            ? $"shelves={shelves.Count}, discover={discoverSongs.Count}, quick={quickPickSongs.Count}, hot={hotRecSongs.Count}, radioSeeds={radioSeedPool.Count}"
            : null;
        return new SourceFetchResult(Name, DisplayName, fresh, "authenticated_home_radio", feeds, filteredRecent, diagNote);
    }

    private JsonObject BuildClientContext()
    {
        var ver = $"1.{DateTimeOffset.UtcNow:yyyyMMdd}.01.00";
        return new JsonObject
        {
            ["client"] = new JsonObject
            {
                ["clientName"] = "WEB_REMIX",
                ["clientVersion"] = ver,
                ["hl"] = hl,
                ["gl"] = gl
            }
        };
    }

    private async Task<JsonDocument> PostInnerTubeAsync(
        string endpoint,
        JsonObject body,
        Dictionary<string, string>? auth,
        (string Key, string Value)[]? query,
        CancellationToken ct)
    {
        var sb = new StringBuilder($"{YtmOrigin}/youtubei/v1/{endpoint}?prettyPrint=false");
        if (query != null)
        {
            foreach (var (k, v) in query)
                sb.Append('&').Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v));
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, sb.ToString());
        var ua = auth != null && auth.TryGetValue("user-agent", out var customUa) && !string.IsNullOrWhiteSpace(customUa)
            ? customUa
            : DefaultUa;
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
        req.Headers.TryAddWithoutValidation("Origin", YtmOrigin);
        req.Headers.TryAddWithoutValidation("Referer", $"{YtmOrigin}/");
        req.Headers.TryAddWithoutValidation("X-Origin", YtmOrigin);

        if (auth != null)
        {
            if (auth.TryGetValue("cookie", out var cookie) && !string.IsNullOrWhiteSpace(cookie))
            {
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
                req.Headers.TryAddWithoutValidation("Authorization", ComputeSapisidHash(cookie));
            }
            var authUser = auth.TryGetValue("x-goog-authuser", out var au) && !string.IsNullOrWhiteSpace(au) ? au : "0";
            req.Headers.TryAddWithoutValidation("X-Goog-AuthUser", authUser);
            if (auth.TryGetValue("x-goog-visitor-id", out var vid) && !string.IsNullOrWhiteSpace(vid))
                req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", vid);
        }

        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        var client = httpClientFactory();
        using var resp = await client.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"YTMusic InnerTube /{endpoint} HTTP {(int)resp.StatusCode}", null, resp.StatusCode);

        return JsonDocument.Parse(text);
    }

    private async Task<List<HomeShelf>> FetchHomeShelvesAsync(
        Dictionary<string, string>? auth,
        int targetShelves,
        CancellationToken ct)
    {
        var allShelves = new List<HomeShelf>();
        var body = new JsonObject
        {
            ["context"] = BuildClientContext(),
            ["browseId"] = "FEmusic_home"
        };

        string? nextCont;
        using (var first = await PostInnerTubeAsync("browse", body, auth, null, ct))
        {
            var (shelves, cont) = ExtractShelvesAndContinuation(first.RootElement);
            allShelves.AddRange(shelves);
            nextCont = cont;
        }

        var pages = 0;
        while (allShelves.Count < targetShelves && pages < 5 && !string.IsNullOrEmpty(nextCont))
        {
            pages++;
            var contBody = new JsonObject { ["context"] = BuildClientContext() };
            try
            {
                using var pageDoc = await PostInnerTubeAsync(
                    "browse",
                    contBody,
                    auth,
                    [("ctoken", nextCont), ("continuation", nextCont), ("type", "next")],
                    ct);
                var (more, cont2) = ExtractShelvesAndContinuation(pageDoc.RootElement);
                allShelves.AddRange(more);
                nextCont = cont2;
            }
            catch
            {
                break;
            }
        }

        return allShelves;
    }

    private async Task<List<SourceTrack>> FetchPlaylistTracksAsync(
        Dictionary<string, string>? auth,
        string playlistId,
        string feedName,
        int limit,
        CancellationToken ct)
    {
        var browseId = playlistId.StartsWith("VL", StringComparison.Ordinal) ? playlistId : $"VL{playlistId}";
        try
        {
            var body = new JsonObject
            {
                ["context"] = BuildClientContext(),
                ["browseId"] = browseId
            };
            using var doc = await PostInnerTubeAsync("browse", body, auth, null, ct);
            var list = new List<SourceTrack>();
            CollectResponsiveTracks(doc.RootElement, feedName, $"来自 YTMusic · {feedName}", list);
            if (list.Count > 0)
                return list.Take(limit).ToList();
        }
        catch
        {
        }

        try
        {
            var nextBody = new JsonObject
            {
                ["context"] = BuildClientContext(),
                ["playlistId"] = playlistId,
                ["isAudioOnly"] = true
            };
            using var doc = await PostInnerTubeAsync("next", nextBody, auth, null, ct);
            var list = new List<SourceTrack>();
            CollectWatchPanelTracks(doc.RootElement, feedName, $"来自 YTMusic · {feedName}", list);
            return list.Take(limit).ToList();
        }
        catch
        {
            return [];
        }
    }

    private async Task<List<SourceTrack>> FetchRadioForVideoAsync(
        Dictionary<string, string>? auth,
        string videoId,
        string seedTitle,
        int limit,
        CancellationToken ct)
    {
        try
        {
            var nextBody = new JsonObject
            {
                ["context"] = BuildClientContext(),
                ["videoId"] = videoId,
                ["playlistId"] = $"RDAMVM{videoId}",
                ["isAudioOnly"] = true
            };
            using var doc = await PostInnerTubeAsync("next", nextBody, auth, null, ct);
            var list = new List<SourceTrack>();
            var shortSeed = seedTitle.Length > 18 ? seedTitle[..18] : seedTitle;
            var feedName = $"相似电台 · {shortSeed}";
            var reason = $"YTMusic 实时相似电台 · 基于《{shortSeed}》";
            CollectWatchPanelTracks(doc.RootElement, feedName, reason, list);
            return list.Where(tr => !string.Equals(tr.ExternalId, videoId, StringComparison.Ordinal)).Take(limit).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static Dictionary<string, string>? LoadHeadersFromCredential(PlatformCredential cred)
    {
        var raw = (cred.RawSecret ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
            return null;

        try
        {
            if (raw.StartsWith('{'))
            {
                var map = JsonSerializer.Deserialize(raw, LocalRecJsonContext.Default.DictionaryStringString);
                if (map != null && map.Count > 0)
                    return new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
            }
            return ParseRawHeaders(raw);
        }
        catch
        {
            return null;
        }
    }

    private sealed record HomeShelf(string Title, List<ShelfEntry> Items);
    private sealed record ShelfEntry(SourceTrack? Track, string? PlaylistTitle, string? PlaylistId);

    private static (List<HomeShelf> Shelves, string? Continuation) ExtractShelvesAndContinuation(JsonElement root)
    {
        var shelves = new List<HomeShelf>();
        string? continuation = null;

        if (!TryGetPath(root, out var section, "contents", "singleColumnBrowseResultsRenderer", "tabs", "0", "tabRenderer", "content", "sectionListRenderer"))
            TryGetPath(root, out section, "continuationContents", "sectionListContinuation");

        if (section.ValueKind != JsonValueKind.Object)
            return (shelves, null);

        if (TryGetPath(section, out var contEl, "continuations", "0", "nextContinuationData", "continuation")
            && contEl.ValueKind == JsonValueKind.String)
        {
            continuation = contEl.GetString();
        }

        if (section.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in contents.EnumerateArray())
            {
                if (!entry.TryGetProperty("musicCarouselShelfRenderer", out var carousel))
                    continue;

                var title = TryGetPath(carousel, out var tEl, "header", "musicCarouselShelfBasicHeaderRenderer", "title", "runs", "0", "text")
                            && tEl.ValueKind == JsonValueKind.String
                    ? (tEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                if (string.IsNullOrEmpty(title))
                    continue;

                var items = new List<ShelfEntry>();
                if (carousel.TryGetProperty("contents", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rawItem in arr.EnumerateArray())
                    {
                        if (rawItem.TryGetProperty("musicResponsiveListItemRenderer", out var resp))
                        {
                            var tr = ParseResponsiveTrack(resp, title, string.Empty);
                            if (tr != null) items.Add(new ShelfEntry(tr, null, null));
                        }
                        else if (rawItem.TryGetProperty("musicTwoRowItemRenderer", out var two))
                        {
                            var parsed = ParseTwoRowItem(two, title);
                            if (parsed != null) items.Add(parsed);
                        }
                    }
                }

                if (items.Count > 0)
                    shelves.Add(new HomeShelf(title, items));
            }
        }

        return (shelves, continuation);
    }

    private static ShelfEntry? ParseTwoRowItem(JsonElement node, string shelfTitle)
    {
        if (!node.TryGetProperty("title", out var titleEl))
            return null;
        var title = RunsText(titleEl);
        if (string.IsNullOrWhiteSpace(title))
            return null;

        if (TryGetPath(node, out var vidEl, "navigationEndpoint", "watchEndpoint", "videoId")
            && vidEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(vidEl.GetString()))
        {
            var artists = TryGetPath(node, out var subRuns, "subtitle", "runs")
                ? ExtractArtistsFromRuns(subRuns)
                : [];
            var cover = TryGetPath(node, out var thumbs, "thumbnailRenderer", "musicThumbnailRenderer", "thumbnail", "thumbnails")
                ? BestThumbnail(thumbs)
                : string.Empty;

            return new ShelfEntry(
                new SourceTrack
                {
                    Platform = LocalRecPlatforms.YtMusic,
                    ExternalId = vidEl.GetString()!.Trim(),
                    Title = title,
                    Artists = artists,
                    CoverUrl = cover,
                    FeedName = shelfTitle,
                    Reason = $"来自 YTMusic · {shelfTitle}"
                },
                null,
                null);
        }

        string? plId = null;
        if (TryGetPath(node, out var bidEl, "navigationEndpoint", "browseEndpoint", "browseId")
            && bidEl.ValueKind == JsonValueKind.String)
        {
            var bid = bidEl.GetString() ?? string.Empty;
            if (bid.StartsWith("VL", StringComparison.Ordinal))
                plId = bid[2..];
            else if (bid.StartsWith("RD", StringComparison.Ordinal) || bid.StartsWith("PL", StringComparison.Ordinal))
                plId = bid;
        }

        if (string.IsNullOrEmpty(plId)
            && TryGetPath(node, out var wp1, "navigationEndpoint", "watchPlaylistEndpoint", "playlistId")
            && wp1.ValueKind == JsonValueKind.String)
        {
            plId = wp1.GetString();
        }

        if (string.IsNullOrEmpty(plId)
            && TryGetPath(node, out var wp2, "thumbnailOverlay", "musicItemThumbnailOverlayRenderer", "content", "musicPlayButtonRenderer", "playNavigationEndpoint", "watchPlaylistEndpoint", "playlistId")
            && wp2.ValueKind == JsonValueKind.String)
        {
            plId = wp2.GetString();
        }

        return string.IsNullOrWhiteSpace(plId) ? null : new ShelfEntry(null, title, plId.Trim());
    }

    private static SourceTrack? ParseResponsiveTrack(JsonElement node, string feedName, string reason)
    {
        string? videoId = null;
        if (TryGetPath(node, out var v1, "playlistItemData", "videoId") && v1.ValueKind == JsonValueKind.String)
            videoId = v1.GetString();
        else if (TryGetPath(node, out var v2, "overlay", "musicItemThumbnailOverlayRenderer", "content", "musicPlayButtonRenderer", "playNavigationEndpoint", "watchEndpoint", "videoId") && v2.ValueKind == JsonValueKind.String)
            videoId = v2.GetString();
        else if (TryGetPath(node, out var v3, "flexColumns", "0", "musicResponsiveListItemFlexColumnRenderer", "text", "runs", "0", "navigationEndpoint", "watchEndpoint", "videoId") && v3.ValueKind == JsonValueKind.String)
            videoId = v3.GetString();

        videoId = videoId?.Trim();
        if (string.IsNullOrEmpty(videoId))
            return null;

        if (!TryGetPath(node, out var titleEl, "flexColumns", "0", "musicResponsiveListItemFlexColumnRenderer", "text"))
            return null;
        var title = RunsText(titleEl);
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var artists = new List<string>();
        var album = string.Empty;
        var durationSec = 0;

        if (node.TryGetProperty("flexColumns", out var cols) && cols.ValueKind == JsonValueKind.Array)
        {
            var colIdx = 0;
            foreach (var col in cols.EnumerateArray())
            {
                if (colIdx++ == 0)
                    continue;

                if (!TryGetPath(col, out var runs, "musicResponsiveListItemFlexColumnRenderer", "text", "runs")
                    || runs.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var run in runs.EnumerateArray())
                {
                    var txt = run.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                        ? (t.GetString() ?? string.Empty).Trim()
                        : string.Empty;
                    if (string.IsNullOrEmpty(txt) || txt is "•" or "、" or "&" or "," or "和")
                        continue;

                    if (TryGetPath(run, out var bidEl, "navigationEndpoint", "browseEndpoint", "browseId")
                        && bidEl.ValueKind == JsonValueKind.String)
                    {
                        var bid = bidEl.GetString() ?? string.Empty;
                        if (bid.StartsWith("UC", StringComparison.Ordinal))
                            artists.Add(txt);
                        else if (bid.StartsWith("MPREb_", StringComparison.Ordinal) && string.IsNullOrEmpty(album))
                            album = txt;
                    }
                    else if (durationSec == 0)
                    {
                        var d = ParseDurationText(txt);
                        if (d > 0) durationSec = d;
                    }
                }

                if (artists.Count == 0)
                    artists = ExtractArtistsFromRuns(runs);
            }
        }

        if (durationSec == 0 && node.TryGetProperty("fixedColumns", out var fixedCols) && fixedCols.ValueKind == JsonValueKind.Array)
        {
            foreach (var fc in fixedCols.EnumerateArray())
            {
                if (TryGetPath(fc, out var txtEl, "musicResponsiveListItemFixedColumnRenderer", "text"))
                {
                    var d = ParseDurationText(RunsText(txtEl) ?? string.Empty);
                    if (d > 0)
                    {
                        durationSec = d;
                        break;
                    }
                }
            }
        }

        var cover = TryGetPath(node, out var thumbs, "thumbnail", "musicThumbnailRenderer", "thumbnail", "thumbnails")
            ? BestThumbnail(thumbs)
            : string.Empty;

        return new SourceTrack
        {
            Platform = LocalRecPlatforms.YtMusic,
            ExternalId = videoId,
            Title = title,
            Artists = artists,
            Album = album,
            DurationSec = durationSec,
            CoverUrl = cover,
            FeedName = feedName,
            Reason = string.IsNullOrWhiteSpace(reason) ? $"来自 YTMusic · {feedName}" : reason
        };
    }

    private static void CollectResponsiveTracks(JsonElement node, string feedName, string reason, List<SourceTrack> output)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                if (node.TryGetProperty("musicResponsiveListItemRenderer", out var resp))
                {
                    var tr = ParseResponsiveTrack(resp, feedName, reason);
                    if (tr != null) output.Add(tr);
                    return;
                }
                foreach (var prop in node.EnumerateObject())
                    CollectResponsiveTracks(prop.Value, feedName, reason, output);
                break;

            case JsonValueKind.Array:
                foreach (var el in node.EnumerateArray())
                    CollectResponsiveTracks(el, feedName, reason, output);
                break;
        }
    }

    private static void CollectWatchPanelTracks(JsonElement node, string feedName, string reason, List<SourceTrack> output)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                if (node.TryGetProperty("playlistPanelVideoRenderer", out var panel))
                {
                    if (panel.TryGetProperty("videoId", out var vidEl) && vidEl.ValueKind == JsonValueKind.String
                        && panel.TryGetProperty("title", out var titleEl))
                    {
                        var vid = (vidEl.GetString() ?? string.Empty).Trim();
                        var title = RunsText(titleEl);
                        if (!string.IsNullOrEmpty(vid) && !string.IsNullOrWhiteSpace(title))
                        {
                            var artists = TryGetPath(panel, out var runs, "longBylineText", "runs")
                                          || TryGetPath(panel, out runs, "shortBylineText", "runs")
                                ? ExtractArtistsFromRuns(runs)
                                : [];
                            var dur = panel.TryGetProperty("lengthText", out var lenEl)
                                ? ParseDurationText(RunsText(lenEl) ?? string.Empty)
                                : 0;
                            var cover = TryGetPath(panel, out var thumbs, "thumbnail", "thumbnails")
                                ? BestThumbnail(thumbs)
                                : string.Empty;

                            output.Add(new SourceTrack
                            {
                                Platform = LocalRecPlatforms.YtMusic,
                                ExternalId = vid,
                                Title = title,
                                Artists = artists,
                                DurationSec = dur,
                                CoverUrl = cover,
                                FeedName = feedName,
                                Reason = reason
                            });
                        }
                    }
                    return;
                }
                foreach (var prop in node.EnumerateObject())
                    CollectWatchPanelTracks(prop.Value, feedName, reason, output);
                break;

            case JsonValueKind.Array:
                foreach (var el in node.EnumerateArray())
                    CollectWatchPanelTracks(el, feedName, reason, output);
                break;
        }
    }

    private static string? RunsText(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object)
            return null;

        if (node.TryGetProperty("simpleText", out var st) && st.ValueKind == JsonValueKind.String)
        {
            var s = (st.GetString() ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(s))
                return s;
        }

        if (!node.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            return null;

        var sb = new StringBuilder();
        foreach (var r in runs.EnumerateArray())
        {
            if (r.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                sb.Append(t.GetString());
        }
        var result = sb.ToString().Trim();
        return string.IsNullOrEmpty(result) ? null : result;
    }

    private static List<string> ExtractArtistsFromRuns(JsonElement runs)
    {
        var list = new List<string>();
        if (runs.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var r in runs.EnumerateArray())
        {
            var txt = r.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                ? (t.GetString() ?? string.Empty).Trim()
                : string.Empty;
            if (string.IsNullOrEmpty(txt))
                continue;

            if (txt == "•" || txt.Contains("播放次数", StringComparison.Ordinal) || txt.Contains("views", StringComparison.OrdinalIgnoreCase) || txt.Contains("plays", StringComparison.OrdinalIgnoreCase))
            {
                if (list.Count > 0) break;
                continue;
            }

            if (txt is "、" or "&" or "," or "和" or "歌曲" or "Song" or "视频" or "Video")
                continue;

            if (ParseDurationText(txt) > 0)
                continue;

            list.Add(txt);
        }

        return list;
    }

    private static string BestThumbnail(JsonElement thumbs)
    {
        if (thumbs.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var bestWidth = -1;
        var bestUrl = string.Empty;
        foreach (var t in thumbs.EnumerateArray())
        {
            var w = t.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wi) ? wi : 0;
            var u = t.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() ?? string.Empty : string.Empty;
            if (w >= bestWidth && !string.IsNullOrEmpty(u))
            {
                bestWidth = w;
                bestUrl = u;
            }
        }
        return bestUrl;
    }

    public static int ParseDurationText(string text)
    {
        var parts = (text ?? string.Empty).Trim().Split(':');
        if (parts.Length is < 2 or > 3)
            return 0;

        foreach (var p in parts)
        {
            if (string.IsNullOrEmpty(p) || !p.All(char.IsAsciiDigit))
                return 0;
        }

        return parts.Length switch
        {
            2 => int.Parse(parts[0], CultureInfo.InvariantCulture) * 60 + int.Parse(parts[1], CultureInfo.InvariantCulture),
            3 => int.Parse(parts[0], CultureInfo.InvariantCulture) * 3600 + int.Parse(parts[1], CultureInfo.InvariantCulture) * 60 + int.Parse(parts[2], CultureInfo.InvariantCulture),
            _ => 0
        };
    }

    private static bool TryGetPath(JsonElement root, out JsonElement target, params string[] segments)
    {
        var cur = root;
        foreach (var seg in segments)
        {
            if (cur.ValueKind == JsonValueKind.Object)
            {
                if (!cur.TryGetProperty(seg, out cur))
                {
                    target = default;
                    return false;
                }
            }
            else if (cur.ValueKind == JsonValueKind.Array
                     && int.TryParse(seg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                     && idx >= 0 && idx < cur.GetArrayLength())
            {
                cur = cur[idx];
            }
            else
            {
                target = default;
                return false;
            }
        }

        target = cur;
        return true;
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var n in needles)
        {
            if (text.Contains(n, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"(?:__Secure-3PAPISID|SAPISID)=([^;\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SapisidRegex();

    [GeneratedRegex(@"(?s)(?:-H|--header)\s+(?:'([^']*)'|""([^""]*)"")", RegexOptions.CultureInvariant)]
    private static partial Regex CurlHeaderRegex();

    [GeneratedRegex(@"(?s)(?:-b|--cookie)\s+(?:'([^']*)'|""([^""]*)"")", RegexOptions.CultureInvariant)]
    private static partial Regex CurlCookieRegex();
}
