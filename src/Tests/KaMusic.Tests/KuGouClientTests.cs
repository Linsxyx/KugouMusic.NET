using System.Net;
using System.Text;
using System.Text.Json;
using KuGou.Net;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;

namespace KaMusic.Tests;

public sealed class KuGouClientTests
{
    [Fact]
    public async Task WrapTransport_RoutesBothTypedAndRawClientsThroughSingleTransportAndSession()
    {
        var transport = new StubTransport();
        var session = new KgSessionManager(new CookieContainer(), new InMemorySessionPersistence());
        session.UpdateAuth("10086", "tok-abc", "1", "vip-tok", "t1-val");

        using var client = new KuGouClient(transport, session);

        Assert.Same(transport, client.Transport);
        Assert.Same(session, client.Session);

        // Typed client request
        var ranks = await client.Rank.GetAllRanksAsync(withSong: 0);
        Assert.NotNull(ranks);

        // Raw client request (previously behind passthrough shell clients)
        var videoDetail = await client.Raw.MediaCatalog.GetVideoDetailAsync("vid-1");
        Assert.Equal(1, videoDetail.GetProperty("status").GetInt32());

        // Session-aware typed client request
        var userInfo = await client.User.GetUserInfoAsync();
        Assert.NotNull(userInfo);

        Assert.Equal(3, transport.Paths.Count);
        Assert.Equal("/ocean/v6/rank/list", transport.Paths[0]);
        Assert.Equal("/v1/video", transport.Paths[1]);
        Assert.Equal("/v3/get_my_info", transport.Paths[2]);
    }

    [Fact]
    public async Task Create_WithCustomInnerHandler_SignsRequestsAndDisposesCleanly()
    {
        var handler = new RecordingHttpHandler();
        var persistence = new InMemorySessionPersistence();

        using (var client = KuGouClient.Create(persistence, innerHandler: handler))
        {
            client.Session.UpdateAuth("42", "secret-token", "0", "", "t1");
            await client.Raw.Rank.GetRankListAsync(1);

            Assert.Single(handler.Requests);
            var req = handler.Requests[0];
            Assert.NotNull(req.RequestUri);
            Assert.Contains("/ocean/v6/rank/list", req.RequestUri!.AbsolutePath);
            Assert.Contains("signature=", req.RequestUri.Query);

            // Idempotent dispose must not throw
            client.Dispose();
        }

        Assert.True(handler.Disposed);
    }

    [Fact]
    public async Task StandaloneClients_CanBeConstructedDirectlyFromTransportWithoutRawApis()
    {
        var transport = new StubTransport();
        var session = new KgSessionManager(new CookieContainer(), new InMemorySessionPersistence());
        session.UpdateAuth("7", "tok", "0", "", "");

        var song = new SongClient(transport, session);
        var album = new AlbumClient(transport);
        var rank = new RankClient(transport);
        var search = new SearchClient(transport, session);
        var login = new LoginClient(transport, session);
        var device = new RegisterClient(transport, session);

        Assert.NotNull(await song.GetPlayInfoAsync("HASH1"));
        Assert.NotNull(await album.GetAlbumSongsPageAsync("ALB1"));
        Assert.NotNull(await rank.GetAllRanksAsync());
        Assert.NotNull(await search.SearchAsync("周杰伦"));
        Assert.NotNull(await login.GetQrCodeAsync());
        Assert.False(await device.InitDeviceAsync());
        Assert.Equal(6, transport.Paths.Count);
    }

    private sealed class StubTransport : IKgTransport
    {
        public List<string> Paths { get; } = [];

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            Paths.Add(request.Path);
            using var doc = JsonDocument.Parse("""{"status":1,"errcode":0,"data":{}}""");
            return Task.FromResult(doc.RootElement.Clone());
        }
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":1,"data":{}}""", Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
