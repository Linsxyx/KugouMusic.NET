using System.Text;
using System.Text.Json;
using KaMusic.Core.Contracts;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Lyrics.Parsers;
using KaMusic.Core.Recommendations;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Tests;

/// <summary>
///     KaMusic.Core 纯核心层并发单测（不加 App storage 串行集合，验证多实例隔离与零 UI 依赖）。
/// </summary>
public sealed class KaMusicCoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"kamusic-core-{Guid.NewGuid():N}");

    public KaMusicCoreTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void CoreAssemblyHasZeroUiDependencies()
    {
        var referenced = typeof(Track).Assembly
            .GetReferencedAssemblies()
            .Select(static name => name.Name ?? string.Empty)
            .ToArray();

        string[] forbiddenPrefixes = ["Avalonia", "SkiaSharp", "CommunityToolkit.Mvvm", "Vela"];
        foreach (var prefix in forbiddenPrefixes)
        {
            Assert.DoesNotContain(
                referenced,
                name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task CoreStorageAndKvStoreAreIsolatedPerInstance()
    {
        var storageA = new CoreStorageContext(Path.Combine(_root, "data-a"), Path.Combine(_root, "cache-a"));
        var storageB = new CoreStorageContext(Path.Combine(_root, "data-b"), Path.Combine(_root, "cache-b"));
        var storeA = new SqliteKvStore(storageA);
        var storeB = new SqliteKvStore(storageB);

        try
        {
            await Task.WhenAll(
                Task.Run(() => storeA.SaveValue("settings", "theme", "dark")),
                Task.Run(() => storeB.SaveValue("settings", "theme", "light")));

            Assert.Equal("dark", storeA.LoadValue("settings", "theme"));
            Assert.Equal("light", storeB.LoadValue("settings", "theme"));

            storeA.DeleteValue("settings", "theme");
            Assert.Null(storeA.LoadValue("settings", "theme"));
            Assert.Equal("light", storeB.LoadValue("settings", "theme"));
        }
        finally
        {
            storageA.CloseAllPools();
            storageB.CloseAllPools();
        }
    }

    [Fact]
    public void LyricClockFindsActiveLineAcrossBoundaries()
    {
        IReadOnlyList<ParsedLyricLine> lines =
        [
            new() { Content = "L1", StartTime = 1000, Duration = 2000 },
            new() { Content = "L2", StartTime = 3000, Duration = 2000 },
            new() { Content = "L3", StartTime = 6000, Duration = 1500 }
        ];

        Assert.Equal(-1, LyricClock.FindActiveLineIndex(Array.Empty<ParsedLyricLine>(), 0));
        Assert.Equal(0, LyricClock.FindActiveLineIndex(lines, 0));
        Assert.Equal(0, LyricClock.FindActiveLineIndex(lines, 2999));
        Assert.Equal(1, LyricClock.FindActiveLineIndex(lines, 3000));
        Assert.Equal(1, LyricClock.FindActiveLineIndex(lines, 5999));
        Assert.Equal(2, LyricClock.FindActiveLineIndex(lines, 6000));
        Assert.Equal(2, LyricClock.FindActiveLineIndex(lines, 99999));
    }

    [Fact]
    public void LyricParserRegistryParsesMultipleFormatsWithoutUiTypes()
    {
        var lrc = LyricParserRegistry.Parse("[00:01.00]Hello\n[00:03.50]World", ".lrc");
        Assert.Equal(2, lrc.Count);
        Assert.Equal("Hello", lrc[0].Content);
        Assert.Equal(1000, lrc[0].StartTime);

        var krc = LyricParserRegistry.Parse("[1000,2000]<0,500,0>你<500,500,0>好", ".krc");
        Assert.Single(krc);
        Assert.Equal("你好", krc[0].Content);
        Assert.True(krc[0].IsKrcWordLevel);
        Assert.Equal(2, krc[0].Words.Count);

        var vtt = LyricParserRegistry.Parse("WEBVTT\n\n00:00:01.000 --> 00:00:02.500\nLine A", ".vtt");
        Assert.Single(vtt);
        Assert.Equal("Line A", vtt[0].Content);
    }

    [Fact]
    public async Task LyricRepositoryUsesIsolatedParseCacheForOnlineAndLocalLyrics()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "lyric-data"), Path.Combine(_root, "lyric-cache"));
        var cache = new LyricParseCache(storage);
        var transport = new CountingLyricTransport();
        var repository = new LyricRepository(new LyricClient(transport), cache);

        var first = await repository.LoadOnlineAsync("HASH1", "Demo Song");
        var second = await repository.LoadOnlineAsync("HASH1", "Demo Song");

        Assert.Single(first.Lines);
        Assert.Equal("Cached Line", first.Lines[0].Content);
        Assert.Single(second.Lines);
        Assert.Equal("Cached Line", second.Lines[0].Content);
        Assert.Equal(1, transport.DownloadCount);
        Assert.Single(Directory.EnumerateFiles(storage.LyricParseCacheDirectory, "*.mpack"));

        var audioDir = Path.Combine(_root, "audio");
        Directory.CreateDirectory(audioDir);
        var audioFile = Path.Combine(audioDir, "demo.flac");
        var lrcFile = Path.Combine(audioDir, "demo.lrc");
        File.WriteAllText(audioFile, "stub");
        File.WriteAllText(lrcFile, "[00:02.00]Local Lyric");

        var local = await repository.LoadLocalAsync(audioFile);
        Assert.Single(local.Lines);
        Assert.Equal("Local Lyric", local.Lines[0].Content);
    }

    [Fact]
    public async Task LyricRepositoryParsesOnlineLrcAndPlainTextWhenDownloadContentTypeIsNonKrc()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "lrc-data"), Path.Combine(_root, "lrc-cache"));
        var cache = new LyricParseCache(storage);
        var transport = new ContentTypeLyricTransport();
        var repository = new LyricRepository(new LyricClient(transport), cache);

        // 还原酷狗真实响应：候选无 fmt、/download 回显 fmt="krc" 但 contenttype=1 且内容为明文 LRC。
        var lrcFirst = await repository.LoadOnlineAsync("LRC_HASH", "绣归期");
        var lrcSecond = await repository.LoadOnlineAsync("LRC_HASH", "绣归期");
        Assert.Equal(2, lrcFirst.Lines.Count);
        Assert.Equal("作词：王相如 风别云", lrcFirst.Lines[0].Content);
        Assert.Equal(3750, lrcFirst.Lines[0].StartTime);
        Assert.Equal("信来自远方", lrcFirst.Lines[1].Content);
        Assert.Equal(2, lrcSecond.Lines.Count);
        Assert.Equal("作词：王相如 风别云", lrcSecond.Lines[0].Content);
        Assert.Equal(3750, lrcSecond.Lines[0].StartTime);
        Assert.Equal(1, transport.DownloadCounts["LRC_ID"]);

        var downloadedLrc = await repository.DownloadOnlineAsync("LRC_HASH", "绣归期");
        Assert.NotNull(downloadedLrc);
        Assert.Equal(".lrc", downloadedLrc.Extension);
        Assert.Contains("[00:03.75]", downloadedLrc.Content);

        // 字符串形式 contenttype="1" 且带 UTF-8 BOM 的明文 LRC 也应正确解析且不残留 BOM。
        var bomLrc = await repository.LoadOnlineAsync("BOM_LRC_HASH", "带BOM歌词");
        Assert.Single(bomLrc.Lines);
        Assert.Equal("首行带BOM", bomLrc.Lines[0].Content);
        Assert.Equal(1500, bomLrc.Lines[0].StartTime);

        // 无时间轴纯文本歌词（contenttype=2），即使正文含行内 [03:45] 字面量与 BOM，也不应误判为 .lrc。
        var plainDoc = await repository.LoadOnlineAsync("TXT_HASH", "纯文本歌");
        Assert.Equal(2, plainDoc.Lines.Count);
        Assert.Equal("第一行纯文本 [03:45]", plainDoc.Lines[0].Content);
        Assert.Equal("第二行纯文本", plainDoc.Lines[1].Content);

        var downloadedPlain = await repository.DownloadOnlineAsync("TXT_HASH", "纯文本歌");
        Assert.NotNull(downloadedPlain);
        Assert.Equal(".txt", downloadedPlain.Extension);

        // 仅含元信息标签的空 LRC（contenttype=1）不应降级为 .txt 把标签当歌词渲染。
        var metadataOnlyDoc = await repository.LoadOnlineAsync("META_ONLY_HASH", "纯音乐");
        Assert.Empty(metadataOnlyDoc.Lines);
        var downloadedMetaOnly = await repository.DownloadOnlineAsync("META_ONLY_HASH", "纯音乐");
        Assert.NotNull(downloadedMetaOnly);
        Assert.Equal(".lrc", downloadedMetaOnly.Extension);

        // /v1/search 返回空候选时应回退到携带 lrctxt=1 的 /search 接口。
        var fallbackDoc = await repository.LoadOnlineAsync("FALLBACK_HASH", "绣归期");
        Assert.Equal(2, fallbackDoc.Lines.Count);
        Assert.Equal("1", transport.LastLegacySearchLrctxt);

        // 非 Object JSON、缺失 content 及非法 trans Base64 不应抛异常。
        var client = new LyricClient(transport);
        var nonObject = await client.GetLyricAsync("NON_OBJ_ID", "KEY");
        Assert.Null(nonObject.RawContent);
        Assert.Null(nonObject.DecodedContent);

        var badTrans = await client.GetLyricAsync("BAD_TRANS_ID", "KEY");
        Assert.Equal("[00:01.00]主歌词正常", badTrans.DecodedContent);
        Assert.Null(badTrans.DecodedTranslation);
    }

    [Fact]
    public void TrackIdentityDisplayTitleAndSongItemBridgeRoundTrip()
    {
        var original = new SongItem
        {
            Hash = "ABCDEF",
            Name = "Artist - Song Title",
            Singer = "Artist",
            Singers = [new SingerLite { Id = 7, Name = "Artist" }],
            AlbumId = "AL1",
            AlbumAudioId = 101,
            AlbumName = "Album",
            AudioId = 202,
            FileId = 303,
            DurationSeconds = 215.5,
            Cover = "https://img.example.com/cover.jpg",
            PlaybackSource = SongPlaybackSource.PersonalFm,
            TemporaryLyricHash = "TEMP_H",
            TemporaryLyricName = "TEMP_N"
        };

        var track = original.ToTrack();
        Assert.Equal("hash:ABCDEF", track.IdentityKey);
        Assert.Equal("Song Title", track.DisplayTitle);
        Assert.Equal(TrackPlaybackSource.PersonalFm, track.PlaybackSource);
        Assert.True(track.HasSameIdentity(track with { Name = "Other" }));

        var restored = SongItem.FromTrack(track);
        Assert.Equal(original.Hash, restored.Hash);
        Assert.Equal(original.DisplayTitle, restored.DisplayTitle);
        Assert.Equal(original.Cover, restored.Cover);
        Assert.Equal(original.PlaybackSource, restored.PlaybackSource);
        Assert.Equal(original.TemporaryLyricHash, restored.TemporaryLyricHash);
        Assert.Single(restored.Singers);

        var fallbackSong = SongItem.FromTrack(new Track { Hash = "H2", Name = "NoCover" });
        Assert.Equal(CoverAssets.Song, fallbackSong.Cover);
        Assert.Equal(
            CoverAssets.Song,
            CoverAssets.NormalizeLegacyUri("avares://KaMusic.AppCore/Assets/default_song.webp"));
    }

    [Fact]
    public void OperationResultAndDailyRecommendCacheRoundTrip()
    {
        var ok = OperationResult<int>.Ok(42, "完成");
        Assert.True(ok.Succeeded);
        Assert.Equal(42, ok.Value);
        Assert.Equal("完成", ok.Message);
        Assert.Equal(OperationSeverity.Success, ok.Severity);

        var fail = OperationResult.Fail("ERR_DEMO", "操作失败", OperationSeverity.Error);
        Assert.False(fail.Succeeded);
        Assert.Equal("ERR_DEMO", fail.ErrorCode);
        Assert.Equal("操作失败", fail.Message);
        Assert.Equal(OperationSeverity.Error, fail.Severity);

        var response = new DailyRecommendResponse
        {
            SubTitle = "今日精选",
            Songs = [new DailyRecommendSong { Hash = "H1", Name = "Track 1" }]
        };
        var entry = DailyRecommendCachePolicy.CreateEntry("测试来源", response);
        var json = DailyRecommendCachePolicy.SerializeEntry(entry);
        var restored = DailyRecommendCachePolicy.DeserializeEntry(json);

        Assert.NotNull(restored);
        Assert.Equal("测试来源", restored.Subtitle);
        Assert.Equal("H1", Assert.Single(restored.Response.Songs).Hash);
        Assert.True(DailyRecommendCachePolicy.IsFresh(restored));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class CountingLyricTransport : IKgTransport
    {
        public int DownloadCount { get; private set; }

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            if (request.Path == "/v1/search")
            {
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    candidates = new[] { new { id = "L1", accesskey = "K1", fmt = "lrc" } }
                }));
            }

            DownloadCount++;
            var content = Convert.ToBase64String(Encoding.UTF8.GetBytes("[00:01.00]Cached Line"));
            return Task.FromResult(JsonSerializer.SerializeToElement(new { content }));
        }
    }

    private sealed class ContentTypeLyricTransport : IKgTransport
    {
        public Dictionary<string, int> DownloadCounts { get; } = new(StringComparer.Ordinal);
        public string? LastLegacySearchLrctxt { get; private set; }

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            if (request.Path == "/v1/search")
            {
                var hash = request.Params["hash"];
                if (hash == "FALLBACK_HASH")
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { candidates = Array.Empty<object>() }));

                var (id, contentType) = hash switch
                {
                    "TXT_HASH" => ("TXT_ID", 2),
                    "BOM_LRC_HASH" => ("BOM_LRC_ID", 1),
                    "META_ONLY_HASH" => ("META_ONLY_ID", 1),
                    _ => ("LRC_ID", 1)
                };
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    candidates = new[] { new { id, accesskey = "KEY1", contenttype = contentType } }
                }));
            }

            if (request.Path == "/search")
            {
                LastLegacySearchLrctxt = request.Params.GetValueOrDefault("lrctxt");
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    candidates = new[] { new { id = "FALLBACK_ID", accesskey = "KEY2", contenttype = 1 } }
                }));
            }

            var downloadId = request.Params["id"];
            DownloadCounts[downloadId] = DownloadCounts.GetValueOrDefault(downloadId) + 1;
            if (downloadId == "NON_OBJ_ID")
                return Task.FromResult(JsonSerializer.SerializeToElement<object?>(null));

            if (downloadId == "BAD_TRANS_ID")
            {
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    fmt = "krc",
                    contenttype = 1,
                    content = Convert.ToBase64String(Encoding.UTF8.GetBytes("[00:01.00]主歌词正常")),
                    trans = "not-valid-base64!!!"
                }));
            }

            if (downloadId == "BOM_LRC_ID")
            {
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    fmt = "krc",
                    contenttype = "1",
                    content = Convert.ToBase64String(Encoding.UTF8.GetBytes("\uFEFF[00:01.50]首行带BOM"))
                }));
            }

            if (downloadId == "META_ONLY_ID")
            {
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    fmt = "krc",
                    contenttype = 1,
                    content = Convert.ToBase64String(Encoding.UTF8.GetBytes("[ti:纯音乐]\n[ar:测试]\n[offset:0]"))
                }));
            }

            if (downloadId == "TXT_ID")
            {
                var plainBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("\uFEFF第一行纯文本 [03:45]\n第二行纯文本"));
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    fmt = "krc",
                    contenttype = 2,
                    content = plainBase64
                }));
            }

            var lrcBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("[00:03.75]作词：王相如 风别云\n[00:27.60]信来自远方"));
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                fmt = "krc",
                contenttype = 1,
                content = lrcBase64
            }));
        }
    }
}
