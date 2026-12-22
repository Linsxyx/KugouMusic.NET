using System.Net;
using System.Text;
using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KaMusic.Core.Recommendations;

namespace KaMusic.Cli.Tests;

public sealed class CustomDailyRecommendClientTests
{
    [Fact]
    public void BuildRequestUri_AppendsDefaultPathAndAppliesSourceQuery()
    {
        var rootUri = CustomDailyRecommendClient.BuildRequestUri("http://136.110.98.133", "ytmusic");
        Assert.Equal("http://136.110.98.133/api/v1/daily-recommend?source=ytmusic", rootUri.ToString());

        var overrideUri = CustomDailyRecommendClient.BuildRequestUri(
            "https://example.com/custom/feed?source=all&date=20261211",
            "netease");
        Assert.Equal("https://example.com/custom/feed?source=netease&date=20261211", overrideUri.ToString());

        Assert.Throws<ArgumentException>(() => CustomDailyRecommendClient.BuildRequestUri("ftp://example.com"));
        Assert.Throws<ArgumentException>(() => CustomDailyRecommendClient.BuildRequestUri("   "));
    }

    [Fact]
    public void BuildRequestUri_RewritesSingleUrlSubscriptionAndSupportsQqMusic()
    {
        var qqUri = CustomDailyRecommendClient.BuildRequestUri(
            "http://34.146.19.83:8765/sub/secretToken123/all.json",
            "qqmusic");
        Assert.Equal("http://34.146.19.83:8765/sub/secretToken123/qqmusic.json", qqUri.ToString());

        var ytUri = CustomDailyRecommendClient.BuildRequestUri(
            "http://34.146.19.83:8765/sub/secretToken123/netease.json",
            "ytmusic");
        Assert.Equal("http://34.146.19.83:8765/sub/secretToken123/ytmusic.json", ytUri.ToString());

        var bareSub = CustomDailyRecommendClient.BuildRequestUri(
            "http://34.146.19.83:8765/sub/secretToken123",
            "qqmusic");
        Assert.Equal("http://34.146.19.83:8765/sub/secretToken123/qqmusic.json", bareSub.ToString());

        var staticJson = CustomDailyRecommendClient.BuildRequestUri(
            "https://user.github.io/kamusic-rec/sub/abcd1234/api/all.json",
            "netease");
        Assert.Equal("https://user.github.io/kamusic-rec/sub/abcd1234/api/netease.json", staticJson.ToString());

        Assert.Equal("qqmusic", CustomDailyRecommendClient.NormalizeSource("QQMusic"));
    }

    [Fact]
    public async Task FetchAsync_ParsesEnvelopeAppliesBearerTokenAndFiltersInvalidSongs()
    {
        HttpRequestMessage? captured = null;
        const string payload = """
        {
          "status": 1,
          "error_code": 0,
          "data": {
            "creation_date": "20261211",
            "cover_img_url": "http://example.com/cover.jpg",
            "sub_title": "由 YTMusic + 网易云 聚合 · 共 2 首",
            "song_list": [
              {
                "songname": "星降る海",
                "author_name": "aqu3ra、早見沙織",
                "hash": "AABBCCDD11223344",
                "time_length": 215,
                "album_id": "12345",
                "album_name": "Starry Sea",
                "songid": 998877,
                "mixsongid": 665544,
                "sizable_cover": "http://imge.kugou.com/stdmusic/{size}/cover.jpg",
                "rec_copy_write": "跨平台共识推荐 (ytmusic & netease)",
                "is_original": 1,
                "source_platform": "ytmusic",
                "source_feed": "歌曲合辑",
                "singerinfo": [{ "id": 1001, "name": "aqu3ra", "avatar": "" }]
              },
              {
                "songname": "无效条目",
                "author_name": "Nobody",
                "hash": ""
              }
            ]
          }
        }
        """;

        using var http = new HttpClient(new StubHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        }));

        var client = new CustomDailyRecommendClient(http, disposeClient: false);
        var result = await client.FetchAsync(new CustomDailyRecommendOptions(
            "http://136.110.98.133",
            "Bearer secret-token-123",
            "all"));

        Assert.NotNull(captured);
        Assert.Equal("Bearer", captured!.Headers.Authorization?.Scheme);
        Assert.Equal("secret-token-123", captured.Headers.Authorization?.Parameter);
        Assert.Equal("http://136.110.98.133/api/v1/daily-recommend?source=all", captured.RequestUri?.ToString());

        Assert.NotNull(result);
        Assert.Equal("20261211", result!.Date);
        Assert.Equal("由 YTMusic + 网易云 聚合 · 共 2 首", result.SubTitle);
        Assert.Single(result.Songs);

        var song = result.Songs[0];
        Assert.Equal("星降る海", song.Name);
        Assert.Equal("AABBCCDD11223344", song.Hash);
        Assert.Equal(665544, song.MixSongId);
        Assert.Equal("ytmusic", song.SourcePlatform);
        Assert.Equal("歌曲合辑", song.SourceFeed);
        Assert.Equal("http://imge.kugou.com/stdmusic/400/cover.jpg", song.SizableCover);
        Assert.Single(song.Singers);
    }

    [Fact]
    public async Task FetchAsync_ThrowsDescriptiveErrorOnUnauthorized()
    {
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var client = new CustomDailyRecommendClient(http, disposeClient: false);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.FetchAsync(new CustomDailyRecommendOptions("http://136.110.98.133", "wrong")));

        Assert.Contains("401", ex.Message);
    }

    [Fact]
    public void TerminalSettingsStore_RoundTripsCustomDailyRecommendSettings()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"kamusic-settings-{Guid.NewGuid():N}.json");
        try
        {
            var store = new TerminalSettingsStore(tempPath);
            store.Save(new TerminalAppSettings
            {
                CustomDailyRecommendEnabled = true,
                CustomDailyRecommendUrl = "  http://136.110.98.133  ",
                CustomDailyRecommendToken = "  my-token  ",
                CustomDailyRecommendSource = "INVALID_SOURCE"
            });

            var loaded = store.Load();
            Assert.True(loaded.CustomDailyRecommendEnabled);
            Assert.Equal("http://136.110.98.133", loaded.CustomDailyRecommendUrl);
            Assert.Equal("my-token", loaded.CustomDailyRecommendToken);
            Assert.Equal("all", loaded.CustomDailyRecommendSource);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(0)]
    [InlineData(-5)]
    public void DailyRecommendCachePolicy_RespectsLocalDateAndDailyRefreshCutoff(int utcOffsetHours)
    {
        var offset = TimeSpan.FromHours(utcOffsetHours);
        var response = new DailyRecommendResponse
        {
            Date = "20261211",
            SubTitle = "YTMusic + 网易云",
            Songs = [new DailyRecommendSong { Name = "星降る海", Hash = "HASH123" }]
        };

        var earlyMorning = new DateTimeOffset(2026, 12, 11, 2, 0, 0, offset);
        var beforeCutoff = new DateTimeOffset(2026, 12, 11, 6, 10, 0, offset);
        var afterCutoff = new DateTimeOffset(2026, 12, 11, 6, 25, 0, offset);
        var evening = new DateTimeOffset(2026, 12, 11, 22, 0, 0, offset);
        var nextDay = new DateTimeOffset(2026, 12, 12, 9, 0, 0, offset);

        var earlyEntry = DailyRecommendCachePolicy.CreateEntry("凌晨缓存", response, earlyMorning);
        Assert.True(DailyRecommendCachePolicy.IsFresh(earlyEntry, beforeCutoff));
        Assert.False(DailyRecommendCachePolicy.IsFresh(earlyEntry, afterCutoff));

        var morningEntry = DailyRecommendCachePolicy.CreateEntry("早间缓存", response, afterCutoff);
        Assert.True(DailyRecommendCachePolicy.IsFresh(morningEntry, evening));
        Assert.False(DailyRecommendCachePolicy.IsFresh(morningEntry, nextDay));

        var emptyEntry = DailyRecommendCachePolicy.CreateEntry("空列表", new DailyRecommendResponse(), afterCutoff);
        Assert.False(DailyRecommendCachePolicy.IsFresh(emptyEntry, evening));
    }

    [Fact]
    public void TerminalDailyRecommendCache_PersistsAcrossInstancesAndIsolatesSources()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"kamusic-daily-cache-{Guid.NewGuid():N}.json");
        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.FromHours(8));
        var nextDay = now.AddDays(1);

        try
        {
            var ytKey = DailyRecommendCachePolicy.BuildCustomKey("http://136.110.98.133", "ytmusic");
            var nativeKey = DailyRecommendCachePolicy.BuildNativeKey("123456");

            var writer = new TerminalDailyRecommendCache(tempPath);
            writer.Save(ytKey, "YTMusic 精选", new DailyRecommendResponse
            {
                Date = "20261211",
                Songs = [new DailyRecommendSong { Name = "アイドル", SingerName = "YOASOBI", Hash = "YTHASH" }]
            }, now);
            writer.Save(nativeKey, "酷狗原生", new DailyRecommendResponse
            {
                Date = "20261211",
                Songs = [new DailyRecommendSong { Name = "NativeSong", Hash = "KGHASH" }]
            }, now);

            var reader = new TerminalDailyRecommendCache(tempPath);
            Assert.True(reader.TryGetFresh(ytKey, out var ytEntry, now.AddHours(3)));
            Assert.Equal("YTMusic 精选", ytEntry!.Subtitle);
            Assert.Equal("YTHASH", ytEntry.Response.Songs[0].Hash);

            Assert.True(reader.TryGetFresh(nativeKey, out var nativeEntry, now.AddHours(3)));
            Assert.Equal("KGHASH", nativeEntry!.Response.Songs[0].Hash);

            Assert.False(reader.TryGetFresh(ytKey, out _, nextDay));
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
