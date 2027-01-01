using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Tests;

public sealed class DesktopNetworkAccessTests
{
    [Fact]
    public async Task CheckingAndOffline_BlockSdkRequestsAndCancelOutstandingGetWithoutRetry()
    {
        using var network = new DesktopNetworkAccess();
        var inner = new PendingHandler();
        using var client = new HttpClient(new DesktopNetworkAccess.OnlineHandler(network, inner));
        var lyrics = new LyricClient(new KgHttpTransport(client));
        Task Search() => lyrics.SearchLyricAsync("test", null, "Test", "no");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(Search);
        Assert.Equal(0, inner.Calls);
        network.SetOnline(true);
        var pending = Search();
        await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        network.SetOnline(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(Search);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task TlsFailure_RequestsConnectivityCheckWithoutAssumingAnOutage()
    {
        using var network = new DesktopNetworkAccess();
        network.SetOnline(true);
        var checks = 0;
        network.ConnectionFailed += () => checks++;
        using var client = new HttpClient(new DesktopNetworkAccess.OnlineHandler(network, new TlsFailureHandler()));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://example.invalid/"));
        Assert.Equal(1, checks);
        Assert.True(network.IsOnline);
    }

    [Fact]
    public async Task OfflineDiscovery_ChannelChangesAndRefreshDoNotLoadRecommendations()
    {
        var transport = new RecordingTransport();
        var session = new KgSessionManager(new CookieContainer(), new InMemorySessionPersistence());
        var options = new PageLoadOptions { DeferDiscoveryLoad = true };
        var discover = new DiscoverViewModel(null!, new RecommendClient(transport, session), new RankClient(transport),
            null!, null!, null!, null!, null!, new WeakReferenceMessenger(), NullLogger<DiscoverViewModel>.Instance, options);

        discover.SetOnline(false);
        discover.SelectedPlaylistChannelIndex = 1;
        await discover.RefreshDiscoveryCommand.ExecuteAsync(null);
        await discover.RetryPlaylistsCommand.ExecuteAsync(null);
        Assert.Equal(0, transport.Calls);
        Assert.False(discover.IsLoading);
        discover.SetOnline(true);
        await discover.RetryPlaylistsCommand.ExecuteAsync(null);
        Assert.Equal(1, transport.Calls);
    }

    private sealed class RecordingTransport : IKgTransport
    {
        public int Calls { get; private set; }

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            Calls++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { status = 1, data = new { } }));
        }
    }

    private sealed class TlsFailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.SecureConnectionError,
                "TLS handshake failed", new IOException("Unexpected EOF")));
    }

    private sealed class PendingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
