using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KaMusic.LocalRec;
using KaMusic.LocalRec.Matching;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Qr;
using KaMusic.LocalRec.Sources;
using KaMusic.LocalRec.Storage;
using SkiaSharp;

namespace KaMusic.Tests;

public sealed class LocalRecTests
{
    private sealed class InMemoryKvStore : ILocalRecKeyValueStore
    {
        private readonly ConcurrentDictionary<(string Scope, string Key), string> _data = new();

        public string? Load(string scope, string key) =>
            _data.TryGetValue((scope, key), out var val) ? val : null;

        public void Save(string scope, string key, string value) =>
            _data[(scope, key)] = value;

        public void Delete(string scope, string key) =>
            _data.TryRemove((scope, key), out _);
    }

    private sealed class StubRecommendSource(
        string name,
        Func<SourceFetchContext, Task<SourceFetchResult>> fetchImpl) : ILocalRecommendSource
    {
        public string Name => name;
        public string DisplayName => LocalRecPlatforms.GetDisplayName(name);

        public Task<CredentialVerifyResult> VerifyCredentialAsync(string rawInput, CancellationToken ct = default) =>
            Task.FromResult(new CredentialVerifyResult(true, "stub", "ok", new PlatformCredential
            {
                Platform = name,
                RawSecret = rawInput,
                AccountName = "stub"
            }));

        public Task<SourceFetchResult> FetchAsync(PlatformCredential credential, SourceFetchContext ctx, CancellationToken ct = default) =>
            fetchImpl(ctx);
    }

    [Fact]
    public void QrPngEncoder_ProducesValidDecodablePngAndCorrectFinderPatterns()
    {
        const string url = "https://music.163.com/login?codekey=3d8e1f0a-7b4c-4c22-91a1-5b9a22cc8811";
        var matrix = QrPngEncoder.EncodeMatrix(url);
        var size = matrix.GetLength(0);
        Assert.Equal(size, matrix.GetLength(1));
        Assert.InRange(size, 21, 57);

        // Verify top-left, top-right, bottom-left 7x7 finder cores (center 3x3 dark, ring 1 light, outer ring dark)
        AssertFinder(matrix, 0, 0);
        AssertFinder(matrix, size - 7, 0);
        AssertFinder(matrix, 0, size - 7);

        var png = QrPngEncoder.EncodeToPng(url, pixelsPerModule: 6, quietZoneModules: 4);
        Assert.True(png.Length > 200);
        // PNG magic header
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        // Decode with SkiaSharp to guarantee image validity on all platforms
        using var bmp = SKBitmap.Decode(png);
        Assert.NotNull(bmp);
        var expectedPx = (size + 8) * 6;
        Assert.Equal(expectedPx, bmp!.Width);
        Assert.Equal(expectedPx, bmp.Height);
    }

    private static void AssertFinder(bool[,] m, int x0, int y0)
    {
        for (var dy = 0; dy < 7; dy++)
        {
            for (var dx = 0; dx < 7; dx++)
            {
                var isBorder = dx is 0 or 6 || dy is 0 or 6;
                var isCore = dx is >= 2 and <= 4 && dy is >= 2 and <= 4;
                Assert.Equal(isBorder || isCore, m[y0 + dy, x0 + dx]);
            }
        }
    }

    [Fact]
    public void NeteaseWeapiEncrypt_ProducesValidBase64And256HexRsa()
    {
        var (p1, k1) = NeteaseLocalSource.WeapiEncrypt("{\"type\":1}", "0123456789abcdef");
        var (p2, k2) = NeteaseLocalSource.WeapiEncrypt("{\"type\":1}", "0123456789abcdef");

        Assert.Equal(p1, p2);
        Assert.Equal(k1, k2);
        Assert.Equal(256, k1.Length);
        Assert.All(k1, c => Assert.True(char.IsAsciiHexDigitLower(c)));
        var decoded = Convert.FromBase64String(p1);
        Assert.True(decoded.Length >= 16);

        var (_, kRandom) = NeteaseLocalSource.WeapiEncrypt("{\"type\":1}");
        Assert.Equal(256, kRandom.Length);
        Assert.NotEqual(k1, kRandom);

        var bare = NeteaseLocalSource.NormalizeCookieInput("abcdef0123456789abcdef0123456789abcdef");
        Assert.Contains("MUSIC_U=abcdef0123456789abcdef0123456789abcdef", bare);
        Assert.Contains("os=pc", bare);
        Assert.Contains("appver=8.9.70", bare);

        // EAPI encrypt/decrypt round-trip
        var eapiHex = NeteaseLocalSource.EapiEncrypt("/api/login/qrcode/unikey", "{\"type\":3}");
        Assert.NotEmpty(eapiHex);
        Assert.All(eapiHex, c => Assert.True(char.IsAsciiHexDigitUpper(c)));
        var decrypted = NeteaseLocalSource.EapiDecrypt(Convert.FromHexString(eapiHex));
        Assert.StartsWith("/api/login/qrcode/unikey-36cd479b6b5-{\"type\":3}-36cd479b6b5-", decrypted);
    }

    [Fact]
    public void QqMusicProtocol_ZzcSignHash33AndCookieParser()
    {
        const string payload = """{"req_1":{"module":"musicToplist.ToplistInfoServer","method":"GetDetail","param":{"topid":4,"offset":0,"num":20}}}""";
        var sign = QqMusicLocalSource.ZzcSign(payload);
        Assert.StartsWith("zzc", sign);
        Assert.DoesNotContain('/', sign);
        Assert.DoesNotContain('+', sign);
        Assert.DoesNotContain('=', sign);
        Assert.Equal(sign.ToLowerInvariant(), sign);

        Assert.Equal(5381, QqMusicLocalSource.Hash33("", 5381));
        Assert.True(QqMusicLocalSource.Hash33("Q_H_L_testkey", 5381) > 0);
        Assert.Equal("12345678", QqMusicLocalSource.NormalizeUin("o012345678"));

        var fromCurl = QqMusicLocalSource.ParseCookieMap(
            "curl 'https://u.y.qq.com/cgi-bin/musicu.fcg' -H 'referer: https://y.qq.com/' -b 'uin=o0987654; qm_keyst=Q_H_L_abc123; tmeLoginType=2'");
        Assert.Equal("o0987654", fromCurl["uin"]);
        Assert.Equal("Q_H_L_abc123", fromCurl["qm_keyst"]);
        Assert.Equal("2", fromCurl["tmeLoginType"]);

        var fromHeaders = QqMusicLocalSource.ParseCookieMap(
            "Host: u.y.qq.com\nCookie: wxuin=1152921504; qqmusic_key=W_X_testkey\nReferer: https://y.qq.com/");
        Assert.Equal("1152921504", fromHeaders["wxuin"]);
        Assert.Equal("W_X_testkey", fromHeaders["qqmusic_key"]);
    }

    [Fact]
    public void YtMusicProtocol_ForgivingHeaderParserSapisidHashAndShelfFilter()
    {
        const long ts = 1700000000;
        var expectedDigest = Convert.ToHexStringLower(
            SHA1.HashData(Encoding.UTF8.GetBytes($"{ts} my_sapisid_val https://music.youtube.com")));
        Assert.Equal(
            $"SAPISIDHASH {ts}_{expectedDigest}",
            YtMusicLocalSource.ComputeSapisidHash("SID=1; __Secure-3PAPISID=my_sapisid_val; PREF=x", ts));

        var fromCurl = YtMusicLocalSource.ParseRawHeaders(
            "curl 'https://music.youtube.com/youtubei/v1/browse' -H 'x-goog-authuser: 1' -b 'SAPISID=abc999; SID=xyz'");
        Assert.Equal("1", fromCurl["x-goog-authuser"]);
        Assert.Contains("SAPISID=abc999", fromCurl["cookie"]);
        Assert.StartsWith("SAPISIDHASH ", fromCurl["authorization"]);

        var fromRawHeaders = YtMusicLocalSource.ParseRawHeaders(
            ":authority: music.youtube.com\nPOST /youtubei/v1/browse HTTP/2\nUser-Agent: CustomUA/1.0\nCookie: __Secure-3PAPISID=tok123\nX-Goog-Visitor-Id: Cgt123");
        Assert.Equal("CustomUA/1.0", fromRawHeaders["user-agent"]);
        Assert.Equal("Cgt123", fromRawHeaders["x-goog-visitor-id"]);

        Assert.True(YtMusicLocalSource.IsBlockedShelfTitle("再次收听"));
        Assert.True(YtMusicLocalSource.IsBlockedShelfTitle("Listen again"));
        Assert.True(YtMusicLocalSource.IsBlockedShelfTitle("2025 重放"));
        Assert.True(YtMusicLocalSource.IsBlockedShelfTitle("圣诞节日精选"));
        Assert.False(YtMusicLocalSource.IsBlockedShelfTitle("每日发现"));
        Assert.False(YtMusicLocalSource.IsBlockedShelfTitle("歌曲合辑"));
        Assert.Equal(225, YtMusicLocalSource.ParseDurationText("3:45"));
        Assert.Equal(3723, YtMusicLocalSource.ParseDurationText("1:02:03"));
    }

    [Fact]
    public async Task KugouLocalTrackMatcher_CleansTitlesScoresOriginalOverDjAndCachesMatches()
    {
        Assert.Equal("青のすみか", KugouLocalTrackMatcher.CleanTrackTitle("青のすみか - Where Our Blue Is"));
        Assert.Equal("メタモルフォーゼ", KugouLocalTrackMatcher.CleanTrackTitle("メタモルフォーゼ - Metamorphose"));
        Assert.Equal("1% Battery Girl", KugouLocalTrackMatcher.CleanTrackTitle("1% Battery Girl（合作音乐人：ChiliChill）"));
        Assert.Equal("分かっちゃいないね", KugouLocalTrackMatcher.CleanTrackTitle("【歌ってみた】分かっちゃいないね / covered by ヰ世界情緒"));

        var src = new SourceTrack
        {
            Platform = LocalRecPlatforms.Netease,
            ExternalId = "ne-1001",
            Title = "夜曲",
            Artists = ["周杰伦"],
            Album = "十一月的萧邦",
            DurationSec = 226,
            Reason = "网易云每日推荐",
            FeedName = "网易云每日推荐"
        };

        const string searchJson = """
        {
          "status": 1,
          "data": {
            "lists": [
              {
                "FileHash": "BAD_DJ_HASH",
                "OriSongName": "夜曲",
                "FileName": "DJ小王 - 夜曲 (DJ加速版)",
                "SingerName": "DJ小王",
                "AlbumName": "抖音热歌DJ",
                "Duration": 180,
                "IsOriginal": 0,
                "Privilege": 0
              },
              {
                "FileHash": "GOOD_ORIG_HASH",
                "OriSongName": "夜曲",
                "FileName": "周杰伦 - 夜曲",
                "SingerName": "周杰伦",
                "AlbumID": "999",
                "AlbumName": "十一月的萧邦",
                "Duration": 226,
                "Audioid": 123456,
                "MixSongID": 654321,
                "IsOriginal": 1,
                "Privilege": 8,
                "SQ": { "Hash": "GOOD_FLAC_HASH", "FileSize": 32000000 },
                "Singers": [{ "id": 1, "name": "周杰伦", "avatar": "https://img/jay_{size}.jpg" }]
              }
            ]
          }
        }
        """;

        var searchCalls = 0;
        var store = new LocalRecStore(new InMemoryKvStore());
        var matcher = new KugouLocalTrackMatcher(
            (kw, ps, ct) =>
            {
                Interlocked.Increment(ref searchCalls);
                using var doc = JsonDocument.Parse(searchJson);
                return Task.FromResult(doc.RootElement.Clone());
            },
            store);

        var matched1 = await matcher.MatchOneAsync(src, useCache: true);
        Assert.NotNull(matched1);
        Assert.Equal("GOOD_ORIG_HASH", matched1!.Hash);
        Assert.Equal("GOOD_FLAC_HASH", matched1.HashFlac);
        Assert.Equal("周杰伦", matched1.SingerName);
        Assert.Single(matched1.Singers);
        Assert.Equal("https://img/jay_400.jpg", matched1.Singers[0].SingerPic);
        Assert.Equal(1, searchCalls);

        // Second match must hit persistent match cache with zero additional KuGou search calls
        var matched2 = await matcher.MatchOneAsync(src, useCache: true);
        Assert.NotNull(matched2);
        Assert.Equal("GOOD_ORIG_HASH", matched2!.Hash);
        Assert.Equal(1, searchCalls);
    }

    private static SourceTrack SameTitleTrack() => new()
    {
        Platform = LocalRecPlatforms.Netease, ExternalId = "same-title",
        Title = "晴天", Artists = ["甲"], DurationSec = 240
    };

    private static JsonElement SearchResult(string artist, string hash, params string[] singers) =>
        JsonSerializer.SerializeToElement(new
        {
            status = 1,
            data = new
            {
                lists = new[]
                {
                    new
                    {
                        FileHash = hash, OriSongName = "晴天", SingerName = artist, Duration = 240,
                        Singers = singers.Select(name => new { name }).ToArray()
                    }
                }
            }
        });

    [Theory]
    [InlineData("乙")]
    [InlineData("甲乙")]
    [InlineData("")]
    public async Task SameTitleAndDurationCannotShortCircuitArtistFallback(string firstArtist)
    {
        var queries = new List<string>();
        var store = new LocalRecStore(new InMemoryKvStore());
        var matcher = new KugouLocalTrackMatcher((query, _, _) =>
        {
            queries.Add(query);
            return Task.FromResult(queries.Count == 1
                ? SearchResult(firstArtist, "WRONG")
                : SearchResult("甲", "RIGHT"));
        }, store);

        var track = SameTitleTrack();
        Assert.Equal("RIGHT", (await matcher.MatchOneAsync(track))?.Hash);
        Assert.Equal("RIGHT", (await matcher.MatchOneAsync(track))?.Hash);
        Assert.Equal(["晴天 甲", "晴天"], queries);
    }

    [Fact]
    public async Task ConflictingArtistsAreRejectedEvenFromOldCache()
    {
        var track = SameTitleTrack();
        var store = new LocalRecStore(new InMemoryKvStore());
        store.SaveCachedMatch(track.CacheKeyHash, new() { Hash = "OLD", Name = "晴天", SingerName = "乙" });
        var calls = 0;
        var matcher = new KugouLocalTrackMatcher((_, _, _) =>
        {
            calls++;
            return Task.FromResult(SearchResult("丙", "WRONG"));
        }, store);

        Assert.Null(await matcher.MatchOneAsync(track));
        Assert.Equal(2, calls);
        Assert.Null(store.GetCachedMatch(track.CacheKeyHash, KugouLocalTrackMatcher.CacheTtlSeconds));
    }

    [Fact]
    public async Task MissingArtistIsAnUncachedFallbackButListedCollaboratorIsTrusted()
    {
        var track = SameTitleTrack();
        var store = new LocalRecStore(new InMemoryKvStore());
        var calls = 0;
        var matcher = new KugouLocalTrackMatcher((_, _, _) => Task.FromResult(++calls <= 2
            ? SearchResult("", "UNKNOWN")
            : SearchResult("乙", "DUET", "乙", "甲")), store);

        Assert.Equal("UNKNOWN", (await matcher.MatchOneAsync(track))?.Hash);
        Assert.Equal("DUET", (await matcher.MatchOneAsync(track))?.Hash);
        Assert.Equal("DUET", (await matcher.MatchOneAsync(track))?.Hash);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task LocalDailyRecommendEngine_StreamsWave1PromotesConsensusIsolatesErrorsAndAppliesCooldown()
    {
        var kv = new InMemoryKvStore();
        var store = new LocalRecStore(kv);
        store.SaveCredential(new PlatformCredential { Platform = LocalRecPlatforms.Netease, RawSecret = "MUSIC_U=ok" });
        store.SaveCredential(new PlatformCredential { Platform = LocalRecPlatforms.QqMusic, RawSecret = "uin=1; qqmusic_key=ok" });
        store.SaveCredential(new PlatformCredential { Platform = LocalRecPlatforms.YtMusic, RawSecret = "SAPISID=ok" });

        // Build 10 NetEase tracks + 10 QQ tracks sharing "ConsensusTrack" -> total 20 raw tracks (> Wave 1 = 8)
        var neteaseTracks = new List<SourceTrack>
        {
            new() { Platform = LocalRecPlatforms.Netease, ExternalId = "ne-shared", Title = "ConsensusTrack", Artists = ["ArtistShared"], DurationSec = 200 }
        };
        var qqTracks = new List<SourceTrack>
        {
            new() { Platform = LocalRecPlatforms.QqMusic, ExternalId = "qq-shared", Title = "ConsensusTrack", Artists = ["ArtistShared"], DurationSec = 200 }
        };
        for (var i = 1; i <= 9; i++)
        {
            neteaseTracks.Add(new SourceTrack
            {
                Platform = LocalRecPlatforms.Netease,
                ExternalId = $"ne-{i}",
                Title = $"NeteaseSong{i}",
                Artists = [$"SingerN{i}"],
                DurationSec = 210
            });
            qqTracks.Add(new SourceTrack
            {
                Platform = LocalRecPlatforms.QqMusic,
                ExternalId = $"qq-{i}",
                Title = $"QqSong{i}",
                Artists = [$"SingerQ{i}"],
                DurationSec = 215
            });
        }

        var day2ExtraTrack = new SourceTrack
        {
            Platform = LocalRecPlatforms.Netease,
            ExternalId = "ne-day2-fresh",
            Title = "Day2FreshSong",
            Artists = ["FreshSinger"],
            DurationSec = 195
        };

        var currentDay = 1;
        var neteaseSrc = new StubRecommendSource(LocalRecPlatforms.Netease, ctx =>
        {
            var list = currentDay == 1 ? neteaseTracks : [.. neteaseTracks.Take(2), day2ExtraTrack];
            var fresh = list.Where(t => !ctx.RecentSourceIds.Contains(t.ExternalId)).ToList();
            var stale = list.Where(t => ctx.RecentSourceIds.Contains(t.ExternalId)).ToList();
            fresh.AddRange(stale);
            return Task.FromResult(new SourceFetchResult(LocalRecPlatforms.Netease, "网易云音乐", fresh, "daily", ["每日推荐"], stale.Count));
        });

        var qqSrc = new StubRecommendSource(LocalRecPlatforms.QqMusic, _ =>
            Task.FromResult(new SourceFetchResult(LocalRecPlatforms.QqMusic, "QQ 音乐", qqTracks, "daily", ["每日30首"], 0)));

        var ytFailingSrc = new StubRecommendSource(LocalRecPlatforms.YtMusic, _ =>
            throw new HttpRequestException("Simulated Google proxy blocked"));

        var matcher = new KugouLocalTrackMatcher(
            (kw, ps, ct) =>
            {
                var title = kw.Split(' ')[0];
                var artist = neteaseTracks.Concat(qqTracks).Append(day2ExtraTrack).First(t => t.Title == title).PrimaryArtist;
                var hash = title == "ConsensusTrack" ? "HASH_CONSENSUS" : $"HASH_{title.ToUpperInvariant()}";
                var json = $$"""
                {
                  "status": 1,
                  "data": {
                    "lists": [{
                      "FileHash": "{{hash}}",
                      "OriSongName": "{{title}}",
                      "FileName": "{{artist}} - {{title}}",
                      "SingerName": "{{artist}}",
                      "Duration": 205,
                      "IsOriginal": 1
                    }]
                  }
                }
                """;
                using var doc = JsonDocument.Parse(json);
                return Task.FromResult(doc.RootElement.Clone());
            },
            store);

        var engine = new LocalDailyRecommendEngine(store, [neteaseSrc, qqSrc, ytFailingSrc], matcher, maxTracksPerSource: 10);

        var progressEvents = new List<LocalRecProgress>();
        var day1 = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.FromHours(8));
        var result1 = await engine.SyncAsync(p => progressEvents.Add(p), useMatchCache: true, nowOverride: day1);

        // 1. Progressive streaming emitted Wave 1 (8 tracks) before final completion
        Assert.Contains(progressEvents, p => !p.IsFinal && p.MatchedCount == LocalDailyRecommendEngine.PriorityWaveCount && p.PartialResponses.ContainsKey("all"));
        Assert.Contains(progressEvents, p => p.IsFinal);

        // 2. YTMusic failure was isolated; NetEase & QQ succeeded cleanly
        Assert.True(result1.Errors.ContainsKey(LocalRecPlatforms.YtMusic));
        Assert.Equal([LocalRecPlatforms.Netease, LocalRecPlatforms.QqMusic], result1.ActivePlatforms);
        Assert.Equal(10, result1.Responses[LocalRecPlatforms.Netease].Songs.Count);
        Assert.Equal(10, result1.Responses[LocalRecPlatforms.QqMusic].Songs.Count);
        // 10 + 10 - 1 duplicate consensus = 19
        Assert.Equal(19, result1.Responses["all"].Songs.Count);

        // 3. Cross-platform consensus song promoted to top of "all"
        Assert.Equal("HASH_CONSENSUS", result1.Responses["all"].Songs[0].Hash);
        Assert.Contains("跨平台共识推荐", result1.Responses["all"].Songs[0].RecommendReason);

        // 4. Next day cooldown puts fresh Day2FreshSong ahead of Day1 tracks
        currentDay = 2;
        var day2 = day1.AddDays(1);
        var result2 = await engine.SyncAsync(onProgress: null, useMatchCache: true, nowOverride: day2);
        var day2Netease = result2.Responses[LocalRecPlatforms.Netease].Songs;
        Assert.Equal("HASH_DAY2FRESHSONG", day2Netease[0].Hash);
    }
}
