using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core.Library;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KaMusic.Tests;

public sealed class AlbumNavigationTests
{
    [Fact]
    public async Task AlbumClient_GetDetailAsync_ParsesStandardArrayResponse()
    {
        var transport = new StubTransport(request =>
        {
            Assert.Equal("/kmr/v2/albums", request.Path);
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                status = 1,
                error_code = 0,
                data = new[]
                {
                    new
                    {
                        album_id = 961234L,
                        album_name = "七里香",
                        author_name = "周杰伦",
                        publish_date = "2004-08-03 00:00:00",
                        sizable_cover = "https://imge.kugou.com/stdmusic/{size}/20240101/cover.jpg",
                        intro = "经典专辑",
                        language = "国语",
                        type = "录音室专辑",
                        authors = new[]
                        {
                            new { author_id = 3520L, author_name = "周杰伦" }
                        }
                    }
                }
            }));
        });

        var client = new AlbumClient(transport);
        var detail = await client.GetDetailAsync("961234");

        Assert.NotNull(detail);
        Assert.Equal(961234L, detail.AlbumId);
        Assert.Equal("七里香", detail.AlbumName);
        Assert.Equal("周杰伦", detail.DisplayArtist);
        Assert.Equal("2004-08-03", detail.NormalizedPublishDate);
        Assert.Equal("https://imge.kugou.com/stdmusic/400/20240101/cover.jpg", detail.Cover);
        Assert.Equal(3520L, detail.PrimaryAuthorId);
    }

    [Fact]
    public async Task AlbumClient_GetDetailAsync_FallsBackToAuthorsAndFiltersZeroDate()
    {
        var transport = new StubTransport(_ => Task.FromResult(JsonSerializer.SerializeToElement(new
        {
            status = 1,
            data = new
            {
                album_id = 12345L,
                album_name = "精选集",
                author_name = "",
                publish_date = "0000-00-00 00:00:00",
                authors = new[]
                {
                    new { author_id = 101L, author_name = "歌手甲" },
                    new { author_id = 102L, author_name = "歌手乙" }
                }
            }
        })));

        var client = new AlbumClient(transport);
        var detail = await client.GetDetailAsync("12345");

        Assert.NotNull(detail);
        Assert.Equal("歌手甲、歌手乙", detail.DisplayArtist);
        Assert.Equal(string.Empty, detail.NormalizedPublishDate);
        Assert.Equal(101L, detail.PrimaryAuthorId);
    }

    [Theory]
    [InlineData(0, 0, "[]")]
    [InlineData(1, 20010, "[]")]
    [InlineData(1, 0, "[]")]
    [InlineData(1, 0, "null")]
    public async Task AlbumClient_GetDetailAsync_ReturnsNullOnErrorOrEmptyData(int status, int errorCode, string dataJson)
    {
        var payload = $"{{\"status\":{status},\"error_code\":{errorCode},\"data\":{dataJson}}}";
        using var doc = JsonDocument.Parse(payload);
        var cloned = doc.RootElement.Clone();

        var client = new AlbumClient(new StubTransport(_ => Task.FromResult(cloned)));
        var detail = await client.GetDetailAsync("12345");

        Assert.Null(detail);
    }

    [Fact]
    public async Task OnlineCollectionDetailViewModel_HydratesAlbumMetadataConcurrently()
    {
        var detailGate = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new StubTransport(request =>
        {
            if (request.Path == "/kmr/v2/albums")
                return detailGate.Task;

            if (request.Path == "/v1/album_audio/lite")
            {
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    error_code = 0,
                    data = new
                    {
                        total = 1,
                        songs = new[]
                        {
                            new
                            {
                                @base = new { audio_name = "七里香", author_name = "周杰伦", album_id = 961234L },
                                audio_info = new { hash = "HASH1", duration = 299000 },
                                album_info = new { album_name = "七里香", cover = "https://imge.kugou.com/{size}/song.jpg" },
                                authors = new[] { new { author_id = 3520L, author_name = "周杰伦" } }
                            }
                        }
                    }
                }));
            }

            throw new InvalidOperationException($"Unexpected path: {request.Path}");
        });

        using var vm = OnlineCollectionDetailViewModel.CreateForAlbum(
            new SearchAlbumItem
            {
                AlbumId = 961234,
                Name = "初始专辑名",
                SingerName = "单曲歌手",
                Cover = "https://seed/cover.jpg"
            },
            new PlaylistClient(transport, new KgSessionManager(new CookieContainer())),
            new AlbumClient(transport),
            new RecordingNavigationService(),
            new WeakReferenceMessenger(),
            new NoOpToastManager(),
            NullLogger<OnlineCollectionDetailViewModel>.Instance);

        // 秒开阶段立即可见初始信息
        Assert.Equal("初始专辑名", vm.DetailTitle);
        Assert.Equal("单曲歌手", vm.DetailSubTitle);
        Assert.Equal("https://seed/cover.jpg", vm.DetailCover);
        Assert.Equal(961234L, vm.ActiveAlbumId);

        // 歌曲列表不等待元数据接口阻塞
        await vm.InitialLoadTask!;
        Assert.Single(vm.Songs);
        Assert.False(vm.HasLoadError);

        // 元数据返回后静默回填
        detailGate.SetResult(JsonSerializer.SerializeToElement(new
        {
            status = 1,
            error_code = 0,
            data = new[]
            {
                new
                {
                    album_id = 961234L,
                    album_name = "七里香 (官方版)",
                    author_name = "周杰伦",
                    publish_date = "2004-08-03 00:00:00",
                    sizable_cover = "https://imge.kugou.com/{size}/official.jpg",
                    authors = new[] { new { author_id = 8888L, author_name = "周杰伦" } }
                }
            }
        }));

        await vm.AlbumMetadataHydrationTask!;

        Assert.Equal("七里香 (官方版)", vm.DetailTitle);
        Assert.Equal("七里香 (官方版)", vm.DisplayName);
        Assert.Equal("周杰伦 · 2004-08-03", vm.DetailSubTitle);
        Assert.Equal("https://imge.kugou.com/400/official.jpg", vm.DetailCover);
    }

    [Fact]
    public async Task OnlineCollectionDetailViewModel_DegradesSilentlyWhenAlbumDetailFails()
    {
        var transport = new StubTransport(request =>
        {
            if (request.Path == "/kmr/v2/albums")
                throw new HttpRequestException("simulated metadata failure");

            if (request.Path == "/v1/album_audio/lite")
            {
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    error_code = 0,
                    data = new
                    {
                        total = 1,
                        songs = new[]
                        {
                            new
                            {
                                @base = new { audio_name = "稻香", author_name = "周杰伦", album_id = 555L },
                                audio_info = new { hash = "HASH2", duration = 223000 },
                                album_info = new { album_name = "魔杰座", cover = "https://imge.kugou.com/{size}/mojiezuo.jpg" },
                                authors = new[] { new { author_id = 3520L, author_name = "周杰伦" } }
                            }
                        }
                    }
                }));
            }

            throw new InvalidOperationException($"Unexpected path: {request.Path}");
        });

        using var vm = OnlineCollectionDetailViewModel.CreateForAlbum(
            new SearchAlbumItem
            {
                AlbumId = 555,
                Name = "专辑",
                SingerName = "周杰伦",
                Cover = null
            },
            new PlaylistClient(transport, new KgSessionManager(new CookieContainer())),
            new AlbumClient(transport),
            new RecordingNavigationService(),
            new WeakReferenceMessenger(),
            new NoOpToastManager(),
            NullLogger<OnlineCollectionDetailViewModel>.Instance);

        await vm.InitialLoadTask!;
        await vm.AlbumMetadataHydrationTask!;

        Assert.False(vm.HasLoadError);
        Assert.Single(vm.Songs);
        // 元数据接口失败后，占位标题与默认封面由首曲回退补齐
        Assert.Equal("魔杰座", vm.DetailTitle);
        Assert.Equal("https://imge.kugou.com/400/mojiezuo.jpg", vm.DetailCover);
        Assert.Equal(3520L, vm.AlbumAuthorId);
    }

    [Fact]
    public void TryResolveOnlineAlbumId_ValidatesOnlinePositiveIdsAndRejectsLocalTracks()
    {
        Assert.True(SongInteractionService.TryResolveOnlineAlbumId(
            new SongItem { AlbumId = " 123456 " }, out var resolved));
        Assert.Equal(123456L, resolved);

        Assert.False(SongInteractionService.TryResolveOnlineAlbumId(null, out _));
        Assert.False(SongInteractionService.TryResolveOnlineAlbumId(new SongItem { AlbumId = "" }, out _));
        Assert.False(SongInteractionService.TryResolveOnlineAlbumId(new SongItem { AlbumId = "0" }, out _));
        Assert.False(SongInteractionService.TryResolveOnlineAlbumId(new SongItem { AlbumId = "-12" }, out _));
        Assert.False(SongInteractionService.TryResolveOnlineAlbumId(new SongItem { AlbumId = "not-a-number" }, out _));
        Assert.False(SongInteractionService.TryResolveOnlineAlbumId(
            new SongItem { AlbumId = "123456", LocalFilePath = "/music/song.flac" }, out _));
        Assert.False(SongInteractionService.TryResolveOnlineAlbumId(
            new SongItem { AlbumId = "123456", LocalTrackId = 42 }, out _));
        Assert.False(SongInteractionService.TryResolveOnlineAlbumId(
            new SongItem
            {
                AlbumId = "123456",
                LocalTrackId = 99,
                LocalSourceType = LocalMusicLibraryService.SourceTypeJellyfin
            }, out _));
    }

    [Fact]
    public void NavigateToAlbum_NavigatesAndSkipsDuplicateActiveAlbum()
    {
        var navigation = new RecordingNavigationService();
        var transport = new StubTransport(_ => Task.FromResult(JsonSerializer.SerializeToElement(new
        {
            status = 1,
            data = Array.Empty<object>()
        })));
        var factory = new OnlineCollectionDetailViewModelFactory(
            new PlaylistClient(transport, new KgSessionManager(new CookieContainer())),
            new AlbumClient(transport),
            navigation,
            new WeakReferenceMessenger(),
            new NoOpToastManager(),
            NullLogger<OnlineCollectionDetailViewModel>.Instance);

        var service = new SongInteractionService(
            null!,
            null!,
            null!,
            factory,
            navigation,
            null!,
            null!,
            null!,
            null!,
            new NoOpToastManager());

        var albumSong = new SongItem
        {
            Name = "夜曲",
            Singer = "周杰伦",
            AlbumId = "978001",
            AlbumName = "十一月的萧邦",
            Cover = "https://seed/chopin.jpg"
        };

        // 首次跳转成功压栈
        service.NavigateToAlbum(albumSong);
        Assert.Single(navigation.PushedPages);
        var firstPage = Assert.IsType<OnlineCollectionDetailViewModel>(navigation.CurrentPage);
        Assert.Equal(978001L, firstPage.ActiveAlbumId);
        Assert.Equal("十一月的萧邦", firstPage.DetailTitle);

        // 重复跳同一专辑被拦截
        service.NavigateToAlbum(albumSong);
        Assert.Single(navigation.PushedPages);

        // 当前页换为自定义活动专辑上下文（如歌手页内嵌专辑或收藏专辑）同样拦截同专辑
        navigation.SetCurrentPage(new FakeActiveAlbumPage(978001));
        service.NavigateToAlbum(albumSong);
        Assert.Single(navigation.PushedPages);

        // 跳转到不同专辑放行
        service.NavigateToAlbum(new SongItem
        {
            Name = "以父之名",
            Singer = "周杰伦",
            AlbumId = "978002",
            AlbumName = "叶惠美"
        });
        Assert.Equal(2, navigation.PushedPages.Count);
        var secondPage = Assert.IsType<OnlineCollectionDetailViewModel>(navigation.CurrentPage);
        Assert.Equal(978002L, secondPage.ActiveAlbumId);

        // 本地歌曲或无 AlbumId 忽略
        service.NavigateToAlbum(new SongItem { Name = "本地", AlbumId = "978003", LocalFilePath = "/tmp/a.mp3" });
        service.NavigateToAlbum(new SongItem { Name = "无专辑", AlbumId = "0" });
        Assert.Equal(2, navigation.PushedPages.Count);

        firstPage.Dispose();
        secondPage.Dispose();
    }

    [Fact]
    public void UserCloudViewModel_ToSongItem_MapsPositiveAlbumId()
    {
        var matched = new UserCloudSong
        {
            Name = "青花瓷",
            Hash = "CLOUD1",
            DurationMs = 239000,
            Album = new UserCloudAlbumInfo { AlbumId = 960011, AlbumName = "我很忙" }
        };
        var unmatched = new UserCloudSong
        {
            Name = "自传音频",
            Hash = "CLOUD2",
            DurationMs = 180000,
            Album = new UserCloudAlbumInfo { AlbumId = 0, AlbumName = "" }
        };

        var mappedMatched = UserCloudViewModel.ToSongItem(matched);
        var mappedUnmatched = UserCloudViewModel.ToSongItem(unmatched);

        Assert.Equal("960011", mappedMatched.AlbumId);
        Assert.Equal("我很忙", mappedMatched.AlbumName);
        Assert.Equal(string.Empty, mappedUnmatched.AlbumId);
    }

    private sealed class StubTransport(Func<KgRequest, Task<JsonElement>> handler) : IKgTransport
    {
        public Task<JsonElement> SendAsync(KgRequest request) => handler(request);
    }

    private sealed class FakeActiveAlbumPage(long activeAlbumId) : PageViewModelBase, IActiveAlbumPage
    {
        public long ActiveAlbumId { get; } = activeAlbumId;
        public override string DisplayName => "FakeAlbum";
        public override string Icon => string.Empty;
    }

    private sealed class RecordingNavigationService : INavigationService
    {
        public List<PageViewModelBase> PushedPages { get; } = [];
        public PageViewModelBase? CurrentPage { get; private set; }
        public bool CanGoBack => PushedPages.Count > 1;
        public event Action<PageViewModelBase?>? CurrentPageChanged;

        public void SetCurrentPage(PageViewModelBase page) => CurrentPage = page;
        public void NavigateRoot(PageViewModelBase page) => Push(page);
        public void Navigate(PageViewModelBase page) => Push(page);
        public void NavigateTransient(PageViewModelBase page) => Push(page);
        public bool GoBack() => false;

        private void Push(PageViewModelBase page)
        {
            PushedPages.Add(page);
            CurrentPage = page;
            CurrentPageChanged?.Invoke(page);
        }
    }

    private sealed class NoOpToastManager : IKugouToastManager
    {
        public KugouToastBuilder CreateToast() => new(_ => new NoOpToast());
        public void Dismiss(IKugouToast? toast) { }

        private sealed class NoOpToast : IKugouToast
        {
            public void Dismiss() { }
        }
    }
}
