using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KaMusic.LocalRec;
using KaMusic.LocalRec.Matching;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Pipeline;
using KaMusic.LocalRec.Qr;
using KaMusic.LocalRec.Sources;
using KaMusic.LocalRec.Storage;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using KaMusic.Core.Recommendations;
using KaMusic.Core.Radio;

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
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "Test vector verifies SHA-1 SAPISIDHASH required by YouTube Music protocol.")]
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

    [Fact]
    public void CooldownAndMixer_ApplyHashCooldown_DeduplicatesDuplicateHashesEvenInStaleFallback()
    {
        var songs = new List<DailyRecommendSong>
        {
            new() { Hash = "hash_dup", Name = "Song A (Single)", SingerName = "Artist" },
            new() { Hash = "HASH_MID", Name = "Song B", SingerName = "Artist" },
            new() { Hash = "HASH_DUP", Name = "Song A (Album)", SingerName = "Artist" },
            new() { Hash = "HASH_FRESH", Name = "Song C", SingerName = "Artist" }
        };
        var recent = new HashSet<string>(StringComparer.Ordinal) { "HASH_DUP", "HASH_MID" };

        var (output, _) = CooldownAndMixer.ApplyHashCooldown(songs, recent, targetCount: 10);

        Assert.Equal(["HASH_FRESH", "hash_dup", "HASH_MID"], output.Select(s => s.Hash));
        Assert.Equal(output.Count, output.Select(s => s.Hash.ToUpperInvariant()).Distinct().Count());
    }

    [Fact]
    public async Task LocalDailyRecommendEngine_SinglePlatformDeduplicatesMatchedKugouHashes()
    {
        var store = new LocalRecStore(new InMemoryKvStore());
        store.SaveCredential(new PlatformCredential { Platform = LocalRecPlatforms.Netease, RawSecret = "MUSIC_U=ok" });

        // 两个不同的原平台 ExternalId，匹配到同一个酷狗 FileHash
        var tracks = new List<SourceTrack>
        {
            new() { Platform = LocalRecPlatforms.Netease, ExternalId = "ne-1", Title = "DupSong", Artists = ["Singer"], DurationSec = 200 },
            new() { Platform = LocalRecPlatforms.Netease, ExternalId = "ne-2", Title = "OtherSong", Artists = ["Singer"], DurationSec = 210 },
            new() { Platform = LocalRecPlatforms.Netease, ExternalId = "ne-3", Title = "DupSong", Artists = ["Singer"], DurationSec = 200 }
        };

        var neteaseSrc = new StubRecommendSource(LocalRecPlatforms.Netease, _ =>
            Task.FromResult(new SourceFetchResult(LocalRecPlatforms.Netease, "网易云音乐", tracks, "daily", ["每日推荐"], 0)));

        var matcher = new KugouLocalTrackMatcher((kw, _, _) =>
        {
            var isDup = kw.StartsWith("DupSong", StringComparison.Ordinal);
            var hash = isDup ? "HASH_SAME_KUGOU" : "HASH_OTHER_KUGOU";
            var title = isDup ? "DupSong" : "OtherSong";
            var json = $$"""
            {
              "status": 1,
              "data": {
                "lists": [{
                  "FileHash": "{{hash}}",
                  "OriSongName": "{{title}}",
                  "FileName": "Singer - {{title}}",
                  "SingerName": "Singer",
                  "Duration": 200,
                  "IsOriginal": 1
                }]
              }
            }
            """;
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(doc.RootElement.Clone());
        }, store);

        var engine = new LocalDailyRecommendEngine(store, [neteaseSrc], matcher, maxTracksPerSource: 10);
        var progressSnapshots = new List<LocalRecProgress>();
        var result = await engine.SyncAsync(p => progressSnapshots.Add(p), useMatchCache: false);

        var neteaseSongs = result.Responses[LocalRecPlatforms.Netease].Songs;
        Assert.Equal(["HASH_SAME_KUGOU", "HASH_OTHER_KUGOU"], neteaseSongs.Select(s => s.Hash));

        // 确认所有流式中间快照也都不含重复 Hash
        foreach (var snapshot in progressSnapshots)
        {
            if (snapshot.PartialResponses.TryGetValue(LocalRecPlatforms.Netease, out var partial))
                Assert.Equal(partial.Songs.Count, partial.Songs.Select(s => s.Hash.ToUpperInvariant()).Distinct().Count());
        }
    }

    [Fact]
    public void DailyRecommendViewModel_MapSongs_DeduplicatesByHashAndMixSongId()
    {
        var response = new DailyRecommendResponse
        {
            Songs =
            [
                new DailyRecommendSong { Hash = "abc", MixSongId = 1, Name = "First" },
                new DailyRecommendSong { Hash = "DEF", MixSongId = 2, Name = "Middle" },
                new DailyRecommendSong { Hash = "ABC", MixSongId = 3, Name = "DupHash" },
                new DailyRecommendSong { Hash = "", MixSongId = 99, Name = "MixOnly1" },
                new DailyRecommendSong { Hash = "", MixSongId = 99, Name = "MixOnlyDup" }
            ]
        };

        var mapped = DailyRecommendViewModel.MapSongs(response);
        Assert.Equal(["First", "Middle", "MixOnly1"], mapped.Select(s => s.Name));
    }

    private sealed class StubNeteaseHeartbeatClient(
        NeteaseHeartbeatProfile profile,
        Func<long, string, List<NeteaseHeartbeatTrack>> intelligenceFactory,
        Func<List<NeteaseHeartbeatTrack>>? radioFallbackFactory = null,
        Func<IReadOnlyList<string>, List<SourceTrack>>? songDetailsFactory = null) : INeteaseHeartbeatClient
    {
        public int ProfileCalls { get; private set; }
        public List<string> RequestedSeeds { get; } = [];
        public int RadioFallbackCalls { get; private set; }
        public int SongDetailCalls { get; private set; }

        public Task<NeteaseHeartbeatProfile> FetchHeartbeatProfileAsync(PlatformCredential credential, CancellationToken ct = default)
        {
            ProfileCalls++;
            return Task.FromResult(profile);
        }

        public Task<List<NeteaseHeartbeatTrack>> FetchIntelligenceListAsync(
            PlatformCredential credential,
            long playlistId,
            string seedSongId,
            CancellationToken ct = default)
        {
            RequestedSeeds.Add(seedSongId);
            return Task.FromResult(intelligenceFactory(playlistId, seedSongId));
        }

        public Task<List<NeteaseHeartbeatTrack>> FetchPersonalRadioFallbackAsync(PlatformCredential credential, CancellationToken ct = default)
        {
            RadioFallbackCalls++;
            return Task.FromResult(radioFallbackFactory?.Invoke() ?? []);
        }

        public Task<List<SourceTrack>> FetchSongDetailsByIdsAsync(
            PlatformCredential credential,
            IReadOnlyList<string> songIds,
            CancellationToken ct = default)
        {
            SongDetailCalls++;
            return Task.FromResult(songDetailsFactory?.Invoke(songIds) ?? []);
        }
    }

    private sealed class ThrowingTransport : IKgTransport
    {
        public Task<JsonElement> SendAsync(KuGou.Net.Protocol.Transport.KgRequest request) =>
            throw new InvalidOperationException($"Unexpected KuGou API call: {request}");
    }

    private static KugouLocalTrackMatcher CreateTitleEchoMatcher(LocalRecStore store, Action<string>? onSearch = null)
    {
        return new KugouLocalTrackMatcher(
            (kw, _, _) =>
            {
                onSearch?.Invoke(kw);
                var parts = kw.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var title = parts.Length > 0 ? parts[0] : kw;
                var artist = parts.Length > 1 ? parts[1] : "Artist";
                var hash = $"HASH_{title.ToUpperInvariant()}";
                var json = $$"""
                {
                  "status": 1,
                  "data": {
                    "lists": [{
                      "FileHash": "{{hash}}",
                      "OriSongName": "{{title}}",
                      "FileName": "{{artist}} - {{title}}",
                      "SingerName": "{{artist}}",
                      "Duration": 210,
                      "IsOriginal": 1
                    }]
                  }
                }
                """;
                using var doc = JsonDocument.Parse(json);
                return Task.FromResult(doc.RootElement.Clone());
            },
            store);
    }

    [Fact]
    public async Task NeteaseHeartbeatBuffer_MixedAndFreshOnlyFilterAndRotateSeeds()
    {
        var likedIds = new List<string> { "liked-1", "liked-2", "liked-3" };
        var profile = new NeteaseHeartbeatProfile(
            UserId: 1001,
            LikePlaylistId: 8888,
            LikedSongIds: likedIds,
            LikedSongIdSet: new HashSet<string>(likedIds, StringComparer.Ordinal));

        var stubClient = new StubNeteaseHeartbeatClient(
            profile,
            (pid, seed) =>
            {
                Assert.Equal(8888, pid);
                var list = new List<NeteaseHeartbeatTrack>();
                // 3 liked songs (not recommended) + 9 recommended songs (fresh discoveries) per seed
                for (var i = 1; i <= 3; i++)
                {
                    list.Add(new NeteaseHeartbeatTrack(
                        new SourceTrack
                        {
                            Platform = LocalRecPlatforms.Netease,
                            ExternalId = $"liked-{i}",
                            Title = $"LikedSong{i}",
                            Artists = ["LikedArtist"],
                            DurationSec = 210
                        },
                        IsRecommended: false));
                }

                for (var i = 1; i <= 9; i++)
                {
                    list.Add(new NeteaseHeartbeatTrack(
                        new SourceTrack
                        {
                            Platform = LocalRecPlatforms.Netease,
                            ExternalId = $"{seed}-rec-{i}",
                            Title = $"Rec_{seed}_{i}",
                            Artists = ["RecArtist"],
                            DurationSec = 210
                        },
                        IsRecommended: true));
                }

                return list;
            });

        var store = new LocalRecStore(new InMemoryKvStore());
        var searchCount = 0;
        var matcher = CreateTitleEchoMatcher(store, _ => Interlocked.Increment(ref searchCount));
        var buffer = new NeteaseHeartbeatSessionBuffer(stubClient, matcher, randomIndexProvider: _ => 0);
        var cred = new PlatformCredential { Platform = LocalRecPlatforms.Netease, RawSecret = "MUSIC_U=ok", UpdatedAtUnix = 100 };

        // 1. Mixed batch 1: fetches profile + 1 intelligence list (12 raw tracks), matches on demand (~8 candidates) and returns 5 (1:2 cadence: 2 liked + 3 rec)
        var mixed1 = await buffer.NextMatchedBatchAsync(cred, freshOnly: false, desiredCount: 5);
        Assert.Equal(5, mixed1.Count);
        Assert.Equal(1, stubClient.ProfileCalls);
        Assert.Single(stubClient.RequestedSeeds);
        Assert.Equal("liked-1", stubClient.RequestedSeeds[0]);
        Assert.Equal(2, mixed1.Count(s => profile.LikedSongIdSet.Contains(s.SourceId)));
        Assert.Equal(3, mixed1.Count(s => s.SourceId.StartsWith("liked-1-rec-")));
        Assert.InRange(searchCount, 5, 8);

        // 2. Mixed batch 2: drains buffer without refetching profile; zero overlap with batch 1
        var mixed2 = await buffer.NextMatchedBatchAsync(cred, freshOnly: false, desiredCount: 5);
        Assert.Equal(5, mixed2.Count);
        Assert.Equal(1, stubClient.ProfileCalls);
        var batch1Hashes = mixed1.Select(s => s.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(mixed2, s => Assert.DoesNotContain(s.Hash, batch1Hashes));

        // 3. Dislike a specific future track and switch to FreshOnly -> rotates to next unused seed ("liked-2")
        buffer.MarkDisliked("liked-2-rec-1", "HASH_REC_LIKED-2_1");
        var fresh1 = await buffer.NextMatchedBatchAsync(cred, freshOnly: true, desiredCount: 5);
        Assert.Equal(5, fresh1.Count);
        Assert.Equal(2, stubClient.RequestedSeeds.Count);
        Assert.Equal("liked-2", stubClient.RequestedSeeds[1]);
        // Must strictly exclude liked songs and the disliked track
        Assert.All(fresh1, s =>
        {
            Assert.DoesNotContain(s.SourceId, profile.LikedSongIdSet);
            Assert.NotEqual("liked-2-rec-1", s.SourceId);
            Assert.StartsWith("liked-2-rec-", s.SourceId);
        });
    }

    [Fact]
    public async Task NeteaseHeartbeatBuffer_EmptyLikeListFallsBackToPersonalRadio()
    {
        var emptyProfile = new NeteaseHeartbeatProfile(
            UserId: 2002,
            LikePlaylistId: 0,
            LikedSongIds: [],
            LikedSongIdSet: new HashSet<string>(StringComparer.Ordinal));

        var radioIndex = 0;
        var stubClient = new StubNeteaseHeartbeatClient(
            emptyProfile,
            (_, _) => throw new InvalidOperationException("Intelligence list must not be called when liked list is empty"),
            radioFallbackFactory: () =>
            {
                var list = new List<NeteaseHeartbeatTrack>(3);
                for (var i = 0; i < 3; i++)
                {
                    var id = ++radioIndex;
                    list.Add(new NeteaseHeartbeatTrack(
                        new SourceTrack
                        {
                            Platform = LocalRecPlatforms.Netease,
                            ExternalId = $"radio-{id}",
                            Title = $"RadioSong{id}",
                            Artists = ["RadioArtist"],
                            DurationSec = 200
                        },
                        IsRecommended: true));
                }
                return list;
            });

        var store = new LocalRecStore(new InMemoryKvStore());
        var matcher = CreateTitleEchoMatcher(store);
        var buffer = new NeteaseHeartbeatSessionBuffer(stubClient, matcher);
        var cred = new PlatformCredential { Platform = LocalRecPlatforms.Netease, RawSecret = "MUSIC_U=empty", UpdatedAtUnix = 200 };

        var batch = await buffer.NextMatchedBatchAsync(cred, freshOnly: true, desiredCount: 5);
        Assert.Equal(5, batch.Count);
        Assert.Empty(stubClient.RequestedSeeds);
        Assert.True(stubClient.RadioFallbackCalls >= 2);
        Assert.All(batch, s => Assert.StartsWith("radio-", s.SourceId));
    }

    [Fact]
    public async Task PersonalFmService_NeteaseHeartbeatReplenishesWhenLowAndDislikeSkips()
    {
        var kv = new InMemoryKvStore();
        var likedIds = new List<string> { "seed-a", "seed-b" };
        var profile = new NeteaseHeartbeatProfile(
            UserId: 3003,
            LikePlaylistId: 7777,
            LikedSongIds: likedIds,
            LikedSongIdSet: new HashSet<string>(likedIds, StringComparer.Ordinal));

        var seq = 0;
        var stubClient = new StubNeteaseHeartbeatClient(
            profile,
            (_, seed) =>
            {
                var list = new List<NeteaseHeartbeatTrack>(12);
                for (var i = 1; i <= 12; i++)
                {
                    var n = ++seq;
                    list.Add(new NeteaseHeartbeatTrack(
                        new SourceTrack
                        {
                            Platform = LocalRecPlatforms.Netease,
                            ExternalId = $"hb-{seed}-{n}",
                            Title = $"HbSong{n}",
                            Artists = ["HbArtist"],
                            DurationSec = 205
                        },
                        IsRecommended: true));
                }
                return list;
            });

        var localRec = new LocalDailyRecommendService(
            kv,
            (kw, _, _) =>
            {
                var title = kw.Split(' ')[0];
                var json = $$"""
                {
                  "status": 1,
                  "data": {
                    "lists": [{
                      "FileHash": "HASH_{{title.ToUpperInvariant()}}",
                      "OriSongName": "{{title}}",
                      "FileName": "HbArtist - {{title}}",
                      "SingerName": "HbArtist",
                      "Duration": 205,
                      "IsOriginal": 1
                    }]
                  }
                }
                """;
                using var doc = JsonDocument.Parse(json);
                return Task.FromResult(doc.RootElement.Clone());
            },
            () => new HttpClient(),
            new DailyRecommendCacheService(),
            NullLogger<LocalDailyRecommendService>.Instance,
            heartbeatClient: stubClient);

        localRec.Store.SaveCredential(new PlatformCredential
        {
            Platform = LocalRecPlatforms.Netease,
            RawSecret = "MUSIC_U=hb_test",
            AccountName = "测试网易云",
            UpdatedAtUnix = 300
        });

        Assert.True(localRec.IsNeteaseBound());

        // RecommendClient uses ThrowingTransport: ANY accidental KuGou FM API call fails the test!
        var recommendClient = new RecommendClient(
            new ThrowingTransport(),
            new KgSessionManager(new System.Net.CookieContainer()));
        using var fmService = new PersonalFmService(recommendClient, localRec, NullLogger<PersonalFmService>.Instance);

        var replenishedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fmService.StateChanged += () =>
        {
            if (fmService.GetQueueSongs().Count >= 6)
                replenishedSignal.TrySetResult();
        };

        var preview = await fmService.FetchPreviewAsync(PersonalFmMode.NeteaseHeartbeat, PersonalFmSongPoolId.Taste);
        Assert.Equal(5, preview.Count);
        Assert.All(preview, s => Assert.Equal(SongPlaybackSource.PersonalFm, s.PlaybackSource));

        var startReq = await fmService.StartAsync(preview, PersonalFmMode.NeteaseHeartbeat, PersonalFmSongPoolId.Taste);
        Assert.NotNull(startReq);
        Assert.Equal(PersonalFmMode.NeteaseHeartbeat, fmService.CurrentMode);
        Assert.Equal(preview[0].Hash, startReq!.Song.Hash);

        // Dislike skips immediately to preview[1], drops upcoming to 3 (<= low watermark) and triggers background replenish
        var dislikeResult = await fmService.DislikeCurrentAsync();
        Assert.True(dislikeResult.Success);
        Assert.Equal(preview[1].Hash, dislikeResult.PlaybackRequest!.Song.Hash);

        var completed = await Task.WhenAny(replenishedSignal.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(replenishedSignal.Task, completed);
        Assert.True(fmService.GetQueueSongs().Count >= 6);

        // PlayNext advances cleanly without touching KuGou API
        var nextResult = await fmService.PlayNextAsync(playtimeSeconds: 30, isOverplay: false, trackFinished: false);
        Assert.True(nextResult.Success);
        Assert.Equal(preview[2].Hash, nextResult.PlaybackRequest!.Song.Hash);

        // Auto-transition advances cleanly too
        var upcoming = fmService.UpcomingSong;
        Assert.NotNull(upcoming);
        Assert.True(fmService.AdvanceForAutoTransition(upcoming));
        Assert.Equal(upcoming!.Hash, fmService.GetDisplaySongs(1)[0].Hash);

        // Dislike must NOT nuke the buffered seed pool when plenty of tracks remain
        Assert.Single(stubClient.RequestedSeeds);
    }

    [Fact]
    public async Task NeteaseHeartbeatBuffer_MixedSamplesFullLikedListInOneToTwoRatioAndPersistsCooldownAcrossRestarts()
    {
        var likedIds = Enumerable.Range(1, 60).Select(i => i.ToString()).ToList();
        var profile = new NeteaseHeartbeatProfile(
            UserId: 9009,
            LikePlaylistId: 5555,
            LikedSongIds: likedIds,
            LikedSongIdSet: new HashSet<string>(likedIds, StringComparer.Ordinal));

        // Simulate NetEase's real sticky bias: intelligence/list ALWAYS returns only top 3 liked + same 24 rec tracks in fixed order
        var stubClient = new StubNeteaseHeartbeatClient(
            profile,
            (_, _) =>
            {
                var list = new List<NeteaseHeartbeatTrack>(27);
                for (var i = 1; i <= 3; i++)
                {
                    list.Add(new NeteaseHeartbeatTrack(
                        new SourceTrack
                        {
                            Platform = LocalRecPlatforms.Netease,
                            ExternalId = i.ToString(),
                            Title = $"StickyTopLiked{i}",
                            Artists = ["LikedArtist"],
                            DurationSec = 200
                        },
                        IsRecommended: false));
                }

                for (var i = 1; i <= 24; i++)
                {
                    list.Add(new NeteaseHeartbeatTrack(
                        new SourceTrack
                        {
                            Platform = LocalRecPlatforms.Netease,
                            ExternalId = $"rec-{i}",
                            Title = $"StickyRec{i}",
                            Artists = ["RecArtist"],
                            DurationSec = 200
                        },
                        IsRecommended: true));
                }

                return list;
            },
            songDetailsFactory: ids => ids.Select(id => new SourceTrack
            {
                Platform = LocalRecPlatforms.Netease,
                ExternalId = id,
                Title = $"FullLiked{id}",
                Artists = ["LikedArtist"],
                DurationSec = 200
            }).ToList());

        var sharedKv = new InMemoryKvStore();
        var store1 = new LocalRecStore(sharedKv);
        var matcher1 = CreateTitleEchoMatcher(store1);
        var rng1 = new Random(42);
        var nowUnix = 1_750_000_000L;
        var buffer1 = new NeteaseHeartbeatSessionBuffer(stubClient, matcher1, max => rng1.Next(max), () => nowUnix);
        var cred = new PlatformCredential { Platform = LocalRecPlatforms.Netease, RawSecret = "MUSIC_U=sticky", UpdatedAtUnix = 500 };

        // Session 1: draw 12 tracks (2 batches of 6) in Mixed mode
        var session1 = new List<DailyRecommendSong>();
        session1.AddRange(await buffer1.NextMatchedBatchAsync(cred, freshOnly: false, desiredCount: 6));
        session1.AddRange(await buffer1.NextMatchedBatchAsync(cred, freshOnly: false, desiredCount: 6));
        Assert.Equal(12, session1.Count);
        Assert.True(stubClient.SongDetailCalls >= 1);

        // Verify strict 1:2 cadence: slot 0,3,6,9 are Liked; all others are Recommended
        for (var i = 0; i < session1.Count; i++)
        {
            var isLiked = profile.LikedSongIdSet.Contains(session1[i].SourceId);
            Assert.Equal(i % 3 == 0, isLiked);
        }

        // Must sample middle/tail liked tracks (id > 10) that intelligence/list NEVER returned!
        var session1LikedNumericIds = session1
            .Where(s => profile.LikedSongIdSet.Contains(s.SourceId))
            .Select(s => int.Parse(s.SourceId))
            .ToList();
        Assert.Equal(4, session1LikedNumericIds.Count);
        Assert.Contains(session1LikedNumericIds, id => id > 10);

        // Session 2 (simulating App Restart with brand-new buffer on same persisted LocalRecStore):
        var store2 = new LocalRecStore(sharedKv);
        var matcher2 = CreateTitleEchoMatcher(store2);
        var rng2 = new Random(42); // even with identical RNG seed!
        var buffer2 = new NeteaseHeartbeatSessionBuffer(stubClient, matcher2, max => rng2.Next(max), () => nowUnix + 3600);

        var session2Mixed = await buffer2.NextMatchedBatchAsync(cred, freshOnly: false, desiredCount: 6);
        Assert.Equal(6, session2Mixed.Count);
        var session1Ids = session1.Select(s => s.SourceId).ToHashSet(StringComparer.Ordinal);
        // Zero repeats across restart thanks to persisted 7-day cooldown!
        Assert.All(session2Mixed, s => Assert.DoesNotContain(s.SourceId, session1Ids));

        // FreshOnly mode in Session 2 also avoids Session 1's emitted recommended tracks and excludes all liked tracks
        var session2Fresh = await buffer2.NextMatchedBatchAsync(cred, freshOnly: true, desiredCount: 6);
        Assert.Equal(6, session2Fresh.Count);
        Assert.All(session2Fresh, s =>
        {
            Assert.DoesNotContain(s.SourceId, profile.LikedSongIdSet);
            Assert.DoesNotContain(s.SourceId, session1Ids);
        });
    }

    [Fact]
    public async Task KugouLocalTrackMatcher_HardRejectsInstrumentalsHealsDirtyCacheAndExpandsGrp()
    {
        // Guard normal English words containing "inst" against false positive instrumental detection
        Assert.False(KugouLocalTrackMatcher.IsInstrumentalText("Instant Crush - Daft Punk"));
        Assert.False(KugouLocalTrackMatcher.IsInstrumentalText("Against the Wind"));
        Assert.False(KugouLocalTrackMatcher.IsInstrumentalText("Instrument of Surrender"));

        Assert.True(KugouLocalTrackMatcher.IsInstrumentalText("幸村恵理 - SOS (Off Vocal)"));
        Assert.True(KugouLocalTrackMatcher.IsInstrumentalText("THE IDOLM@STER OFF VOCAL COLLECTION 02"));
        Assert.True(KugouLocalTrackMatcher.IsInstrumentalText("夜に駆ける (Inst.)"));
        Assert.True(KugouLocalTrackMatcher.IsInstrumentalText("群青 [inst]"));
        Assert.True(KugouLocalTrackMatcher.IsInstrumentalText("晴天 (オリジナル・カラオケ)"));
        Assert.True(KugouLocalTrackMatcher.IsInstrumentalText("花海 (原版伴奏)"));

        var src = new SourceTrack
        {
            Platform = LocalRecPlatforms.Netease,
            ExternalId = "ne-sos",
            Title = "SOS",
            Artists = ["幸村恵理"],
            Album = "COLORFUL FE@THERS -Sol-",
            DurationSec = 241
        };

        var store = new LocalRecStore(new InMemoryKvStore());
        // Seed dirty legacy 30-day cached instrumental match (exact real-world bug!)
        store.SaveCachedMatch(src.CacheKeyHash, new DailyRecommendSong
        {
            Hash = "DIRTY_OFF_VOCAL_HASH",
            Name = "SOS",
            SingerName = "幸村恵理",
            AlbumName = "THE IDOLM@STER SHINY COLORS OFF VOCAL COLLECTION 02",
            Duration = 241
        });

        var searchJson = JsonSerializer.SerializeToElement(new
        {
            status = 1,
            data = new
            {
                lists = new object[]
                {
                    new
                    {
                        FileHash = "OFF_VOCAL_TOP",
                        OriSongName = "SOS",
                        FileName = "幸村恵理 - SOS (Off Vocal)",
                        Suffix = "(Off Vocal)",
                        SingerName = "幸村恵理",
                        AlbumName = "THE IDOLM@STER SHINY COLORS OFF VOCAL COLLECTION 02",
                        Duration = 241,
                        IsOriginal = 1,
                        Singers = new[] { new { id = 18293771, name = "幸村恵理" } }
                    },
                    new
                    {
                        FileHash = "GRP_PARENT_LIVE",
                        OriSongName = "SOS",
                        FileName = "幸村恵理 - SOS (Live)",
                        Suffix = "(Live)",
                        SingerName = "幸村恵理",
                        AlbumName = "LIVE",
                        Duration = 245,
                        IsOriginal = 0,
                        Singers = new[] { new { id = 18293771, name = "幸村恵理" } },
                        Grp = new[]
                        {
                            new
                            {
                                FileHash = "REAL_VOCAL_IN_GRP",
                                OriSongName = "SOS",
                                FileName = "幸村恵理 - SOS",
                                Suffix = "",
                                SingerName = "幸村恵理",
                                AlbumName = "COLORFUL FE@THERS -Sol-",
                                Duration = 241,
                                IsOriginal = 1,
                                Singers = new[] { new { id = 18293771, name = "幸村恵理" } }
                            }
                        }
                    }
                }
            }
        });

        var matcher = new KugouLocalTrackMatcher((_, _, _) => Task.FromResult(searchJson), store);
        var matched = await matcher.MatchOneAsync(src, useCache: true);

        Assert.NotNull(matched);
        Assert.Equal("REAL_VOCAL_IN_GRP", matched!.Hash);
        // Dirty cache entry must have been replaced by the true vocal track
        var healed = store.GetCachedMatch(src.CacheKeyHash, KugouLocalTrackMatcher.CacheTtlSeconds);
        Assert.NotNull(healed);
        Assert.Equal("REAL_VOCAL_IN_GRP", healed!.Song.Hash);
    }

    [Fact]
    public async Task KugouLocalTrackMatcher_ResolvesKuGouAuthorIdCachesAndRetriesCanonicalName()
    {
        // Plausibility guard: allows cross-script & variant, blocks ambiguous short tokens and unrelated same-script
        Assert.True(KugouLocalTrackMatcher.IsPlausibleAuthorAlias("前島亜美", "前岛亚美", rankIndex: 0, audioCount: 84));
        Assert.True(KugouLocalTrackMatcher.IsPlausibleAuthorAlias("Yorushika", "ヨルシカ", rankIndex: 0, audioCount: 183));
        Assert.True(KugouLocalTrackMatcher.IsPlausibleAuthorAlias("Rikako Aida", "逢田梨香子", rankIndex: 0, audioCount: 176));
        Assert.False(KugouLocalTrackMatcher.IsPlausibleAuthorAlias("ren", "任然", rankIndex: 0, audioCount: 408));
        Assert.False(KugouLocalTrackMatcher.IsPlausibleAuthorAlias("甲", "乙", rankIndex: 0, audioCount: 100));

        var store = new LocalRecStore(new InMemoryKvStore());
        var authorQueries = new List<string>();
        var songQueries = new List<string>();

        var matcher = new KugouLocalTrackMatcher(
            (kw, _, _) =>
            {
                songQueries.Add(kw);
                if (kw.Contains("斜陽", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new
                        {
                            lists = new[]
                            {
                                new
                                {
                                    FileHash = "YORUSHIKA_SHAYOU",
                                    OriSongName = "斜陽",
                                    FileName = "ヨルシカ - 斜陽 (Setting Sun)",
                                    Suffix = "(Setting Sun)",
                                    SingerName = "ヨルシカ",
                                    AlbumName = "斜陽",
                                    Duration = 200,
                                    IsOriginal = 1,
                                    Singers = new[] { new { id = 793304, name = "ヨルシカ" } }
                                }
                            }
                        }
                    }));
                }

                if (kw == "midnight 逢田梨香子")
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new
                        {
                            lists = new[]
                            {
                                new
                                {
                                    FileHash = "AIDA_MIDNIGHT",
                                    OriSongName = "midnight",
                                    FileName = "逢田梨香子 - midnight",
                                    Suffix = "",
                                    SingerName = "逢田梨香子",
                                    AlbumName = "midnight",
                                    Duration = 228,
                                    IsOriginal = 1,
                                    Singers = new[] { new { id = 560078, name = "逢田梨香子" } }
                                }
                            }
                        }
                    }));
                }

                // "midnight Rikako Aida" and "midnight" return unrelated Taylor Swift
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        lists = new[]
                        {
                            new
                            {
                                FileHash = "TAYLOR_WRONG",
                                OriSongName = "Anti-Hero",
                                FileName = "Taylor Swift - Anti-Hero",
                                SingerName = "Taylor Swift",
                                AlbumName = "Midnights",
                                Duration = 200,
                                Singers = new[] { new { id = 999, name = "Taylor Swift" } }
                            }
                        }
                    }
                }));
            },
            store,
            searchAuthorRawAsync: (artist, _, _) =>
            {
                authorQueries.Add(artist);
                var list = artist switch
                {
                    "Yorushika" => new[] { new { AuthorId = 793304L, AuthorName = "ヨルシカ", AudioCount = 183L } },
                    "Rikako Aida" => new[] { new { AuthorId = 560078L, AuthorName = "逢田梨香子", AudioCount = 176L } },
                    _ => []
                };
                return Task.FromResult(JsonSerializer.SerializeToElement(new { status = 1, data = new { lists = list } }));
            });

        // 1. Yorushika -> AuthorId 793304 matches already-fetched ヨルシカ song and caches BOTH song and author alias
        var yorushikaTrack = new SourceTrack
        {
            Platform = LocalRecPlatforms.YtMusic,
            ExternalId = "yt-shayou",
            Title = "斜陽 - Setting Sun",
            Artists = ["Yorushika"],
            Album = "Setting Sun",
            DurationSec = 201
        };
        var m1 = await matcher.MatchOneAsync(yorushikaTrack, useCache: true);
        Assert.NotNull(m1);
        Assert.Equal("YORUSHIKA_SHAYOU", m1!.Hash);
        Assert.Single(authorQueries);

        // Cache hit on second call must NOT invalidate or re-query KuGou
        var songsBeforeCacheHit = songQueries.Count;
        var m1Cached = await matcher.MatchOneAsync(yorushikaTrack, useCache: true);
        Assert.Equal("YORUSHIKA_SHAYOU", m1Cached?.Hash);
        Assert.Equal(songsBeforeCacheHit, songQueries.Count);

        // 2. Rikako Aida -> Query 1/2 return Taylor Swift; L1 resolves 逢田梨香子 and retries "midnight 逢田梨香子"
        var aidaTrack = new SourceTrack
        {
            Platform = LocalRecPlatforms.YtMusic,
            ExternalId = "yt-midnight",
            Title = "midnight",
            Artists = ["Rikako Aida"],
            Album = "midnight",
            DurationSec = 229
        };
        var m2 = await matcher.MatchOneAsync(aidaTrack, useCache: true);
        Assert.NotNull(m2);
        Assert.Equal("AIDA_MIDNIGHT", m2!.Hash);
        Assert.Contains("midnight 逢田梨香子", songQueries);
    }

    [Fact]
    public async Task KugouLocalTrackMatcher_SameAlbumLockAuxTranslationAndCoverGuard()
    {
        // Quoted bilingual title splitting
        Assert.Equal("「私の最後の日」", KugouLocalTrackMatcher.CleanTrackTitle("「私の最後の日」 - \"My last day\""));

        var store = new LocalRecStore(new InMemoryKvStore());

        // 1. Unit name vs CV names locked cleanly by identical album + exact title + duration <= 5s
        //    AND when source itself IS Off Vocal, picks Off Vocal over vocal version!
        var unitTrack = new SourceTrack
        {
            Platform = LocalRecPlatforms.Netease,
            ExternalId = "ne-alstro",
            Title = "Give me some more... (Off Vocal)",
            Artists = ["アルストロメリア"],
            Album = "THE IDOLM@STER SHINY COLORS PANOR@MA WING 05",
            DurationSec = 225
        };

        var matcher = new KugouLocalTrackMatcher(
            (kw, _, _) =>
            {
                if (kw.Contains("Give me some more", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new
                        {
                            lists = new[]
                            {
                                new
                                {
                                    FileHash = "VOCAL_VER",
                                    OriSongName = "Give me some more...",
                                    FileName = "黒木ほの香、前川涼子、芝崎典子 - Give me some more...",
                                    Suffix = "",
                                    SingerName = "黒木ほの香、前川涼子、芝崎典子",
                                    AlbumName = "THE IDOLM@STER SHINY COLORS PANOR@MA WING 05",
                                    Duration = 226
                                },
                                new
                                {
                                    FileHash = "OFF_VOCAL_VER",
                                    OriSongName = "Give me some more...",
                                    FileName = "黒木ほの香、前川涼子、芝崎典子 - Give me some more... (Off Vocal)",
                                    Suffix = "(Off Vocal)",
                                    SingerName = "黒木ほの香、前川涼子、芝崎典子",
                                    AlbumName = "THE IDOLM@STER SHINY COLORS PANOR@MA WING 05",
                                    Duration = 226
                                }
                            }
                        }
                    }));
                }

                if (kw.Contains("Can't Doubt This Love", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new
                        {
                            lists = new[]
                            {
                                new
                                {
                                    FileHash = "KOREAN_AUX_MATCH",
                                    OriSongName = "너만이 날 가리면",
                                    FileName = "해로이키 - 너만이 날 가리면",
                                    Auxiliary = "译名 : Can't Doubt This Love",
                                    SingerName = "해로이키",
                                    AlbumName = "너만이 날 가리면",
                                    Duration = 218,
                                    Singers = new[] { new { id = 17020221, name = "해로이키" } }
                                }
                            }
                        }
                    }));
                }

                // VTuber cover query returns original GUMI track
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        lists = new[]
                        {
                            new
                            {
                                FileHash = "GUMI_ORIG",
                                OriSongName = "天ノ弱",
                                FileName = "GUMI - 天ノ弱",
                                SingerName = "GUMI",
                                AlbumName = "Vocalodream",
                                Duration = 189,
                                IsOriginal = 1,
                                Singers = new[] { new { id = 100, name = "GUMI" } }
                            }
                        }
                    }
                }));
            },
            store,
            searchAuthorRawAsync: (artist, _, _) =>
            {
                var list = artist == "Haeroiki"
                    ? new[] { new { AuthorId = 17020221L, AuthorName = "해로이키", AudioCount = 10L } }
                    : [];
                return Task.FromResult(JsonSerializer.SerializeToElement(new { status = 1, data = new { lists = list } }));
            });

        var unitMatched = await matcher.MatchOneAsync(unitTrack, useCache: true);
        Assert.NotNull(unitMatched);
        Assert.Equal("OFF_VOCAL_VER", unitMatched!.Hash);

        // 2. Korean song matched by KuGou Auxiliary "译名 : Can't Doubt This Love" + AuthorId
        var koTrack = new SourceTrack
        {
            Platform = LocalRecPlatforms.YtMusic,
            ExternalId = "yt-ko",
            Title = "Can't Doubt This Love",
            Artists = ["Haeroiki"],
            Album = "",
            DurationSec = 218
        };
        var koMatched = await matcher.MatchOneAsync(koTrack, useCache: true);
        Assert.NotNull(koMatched);
        Assert.Equal("KOREAN_AUX_MATCH", koMatched!.Hash);

        // 3. VTuber cover must NOT falsely match original GUMI track
        var coverTrack = new SourceTrack
        {
            Platform = LocalRecPlatforms.YtMusic,
            ExternalId = "yt-cover",
            Title = "天ノ弱 / 海琳あおい (cover)",
            Artists = ["海琳あおい / Mitama Aoi"],
            Album = "",
            DurationSec = 192
        };
        Assert.Null(await matcher.MatchOneAsync(coverTrack, useCache: false));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception), exception));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    [Fact]
    public async Task LocalDailyRecommendService_LogsWarningWhenNeteaseReturnsEmptyDailySongsWithoutLeakingSecret()
    {
        const string secretToken = "SUPER_SECRET_MUSIC_U_TOKEN_987654321";
        var kv = new InMemoryKvStore();
        var logger = new CapturingLogger<LocalDailyRecommendService>();

        using var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? string.Empty;
            if (url.Contains("v3/discovery/recommend/songs", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"code":200,"data":{"dailySongs":[],"fromCache":false}}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });
        using var httpClient = new HttpClient(handler);

        var service = new LocalDailyRecommendService(
            kv,
            (_, _, _) => throw new InvalidOperationException("Should not search KuGou when fetch returns 0 tracks"),
            () => httpClient,
            new DailyRecommendCacheService(),
            logger);

        service.Store.SaveCredential(new PlatformCredential
        {
            Platform = LocalRecPlatforms.Netease,
            RawSecret = $"MUSIC_U={secretToken}; __csrf=abc123; os=pc; appver=8.9.70",
            AccountName = "测试号",
            UpdatedAtUnix = 1000
        });

        var result = await service.SyncAsync(useMatchCache: false);

        Assert.Empty(result.ActivePlatforms);
        Assert.NotNull(result.Diagnostics);
        Assert.True(result.Diagnostics!.TryGetValue(LocalRecPlatforms.Netease, out var diag));
        Assert.Equal(0, diag!.FetchedCount);
        Assert.Equal(0, diag.MatchedCount);
        Assert.Contains("hasMusicU=True", diag.FetchDiagnostic);
        Assert.Contains("rawCount=0", diag.FetchDiagnostic);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("本地日推平台拉取结果为空", StringComparison.Ordinal)
            && e.Message.Contains("platform=netease", StringComparison.Ordinal)
            && e.Message.Contains("rawCount=0", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information
            && e.Message.Contains("bound=netease", StringComparison.Ordinal)
            && e.Message.Contains("netease:fetched=0/matched=0/final=0", StringComparison.Ordinal));
        Assert.All(logger.Entries, e => Assert.DoesNotContain(secretToken, e.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalDailyRecommendService_LogsWarningWhenAllTracksFailKugouMatchingWithSearchErrors()
    {
        var kv = new InMemoryKvStore();
        var logger = new CapturingLogger<LocalDailyRecommendService>();

        using var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? string.Empty;
            if (url.Contains("v3/discovery/recommend/songs", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "code": 200,
                          "data": {
                            "dailySongs": [
                              {"id": 101, "name": "晴天", "ar": [{"name": "周杰伦"}], "al": {"name": "叶惠美"}, "dt": 269000},
                              {"id": 102, "name": "夜曲", "ar": [{"name": "周杰伦"}], "al": {"name": "十一月的萧邦"}, "dt": 226000}
                            ]
                          }
                        }
                        """,
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });
        using var httpClient = new HttpClient(handler);

        var service = new LocalDailyRecommendService(
            kv,
            (_, _, _) => Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                status = 0,
                error_code = 429,
                error_msg = "rate limited"
            })),
            () => httpClient,
            new DailyRecommendCacheService(),
            logger,
            searchAuthorRawAsync: (_, _, _) => throw new HttpRequestException("author endpoint premature EOF"));

        service.Store.SaveCredential(new PlatformCredential
        {
            Platform = LocalRecPlatforms.Netease,
            RawSecret = "MUSIC_U=valid_token; os=pc; appver=8.9.70",
            AccountName = "测试号",
            UpdatedAtUnix = 1001
        });

        var result = await service.SyncAsync(useMatchCache: false);

        Assert.Empty(result.ActivePlatforms);
        Assert.NotNull(result.Diagnostics);
        var diag = result.Diagnostics![LocalRecPlatforms.Netease];
        Assert.Equal(2, diag.FetchedCount);
        Assert.Equal(0, diag.MatchedCount);
        Assert.True(diag.SearchErrorCount >= 2);
        Assert.True(diag.AuthorSearchErrorCount >= 1);
        Assert.Contains("rate limited", diag.SampleMatchError);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("本地日推平台曲库匹配全部失败", StringComparison.Ordinal)
            && e.Message.Contains("platform=netease", StringComparison.Ordinal)
            && e.Message.Contains("rate limited", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalDailyRecommendService_LogsWarningWhenQrConfirmMissingMusicUAndHeartbeatMatchesZero()
    {
        var kv = new InMemoryKvStore();
        var logger = new CapturingLogger<LocalDailyRecommendService>();

        using var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? string.Empty;
            if (url.Contains("login/qrcode/client/login", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"code":803,"nickname":"扫码用户"}""", Encoding.UTF8, "application/json")
                };
                resp.Headers.Add("Set-Cookie", "NMTID=secret_nmtid_value; Path=/");
                resp.Headers.Add("Set-Cookie", "__csrf=secret_csrf_value; Path=/");
                return resp;
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });
        using var httpClient = new HttpClient(handler);

        var emptyProfile = new NeteaseHeartbeatProfile(123, 456, ["1"], ["1"]);
        var stubHeartbeat = new StubNeteaseHeartbeatClient(
            emptyProfile,
            (_, _) =>
            [
                new NeteaseHeartbeatTrack(
                    new SourceTrack
                    {
                        Platform = LocalRecPlatforms.Netease,
                        ExternalId = "999",
                        Title = "Unmatchable",
                        Artists = ["Nobody"],
                        DurationSec = 200
                    },
                    IsRecommended: true)
            ]);

        var service = new LocalDailyRecommendService(
            kv,
            (_, _, _) => Task.FromResult(JsonSerializer.SerializeToElement(new { status = 1, data = new { lists = Array.Empty<object>() } })),
            () => httpClient,
            new DailyRecommendCacheService(),
            logger,
            heartbeatClient: stubHeartbeat);

        var session = new QrLoginSession(LocalRecPlatforms.Netease, "netease_qr", "key-1", "https://music.163.com/login?codekey=key-1", [], "DEV1", 1000);
        var poll = await service.PollNeteaseQrAsync(session);

        Assert.Equal(QrPollState.Confirmed, poll.State);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("网易云扫码登录确认后二次校验未通过", StringComparison.Ordinal)
            && e.Message.Contains("hasMusicU=False", StringComparison.Ordinal)
            && e.Message.Contains("NMTID", StringComparison.Ordinal));
        Assert.All(logger.Entries, e =>
        {
            Assert.DoesNotContain("secret_nmtid_value", e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret_csrf_value", e.Message, StringComparison.Ordinal);
        });

        var batch = await service.FetchNeteaseHeartbeatBatchAsync(freshOnly: true, count: 5);
        Assert.Empty(batch);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("网易云心动模式本批次未匹配到可用歌曲", StringComparison.Ordinal));
    }
}
