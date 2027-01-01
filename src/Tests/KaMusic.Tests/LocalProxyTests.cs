using System.Net;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Tests;

public sealed class LocalProxyTests
{
    [Fact]
    public async Task Sms_RefusedHttpProxy_ShowsEndpointWithoutStartingCountdown()
    {
        using var socket = ReservePort();
        using var client = CreateProxiedClient(socket);
        var transport = new KgHttpTransport(client);
        var session = new KgSessionManager(new CookieContainer(), new InMemorySessionPersistence());
        using var vm = new LoginViewModel(new LoginClient(transport, session),
            new RegisterClient(transport, session), new WeakReferenceMessenger(), NullLogger<LoginViewModel>.Instance)
        {
            Mobile = "13800138000"
        };

        await vm.SendCodeCommand.ExecuteAsync(null);

        Assert.Contains($"本地代理 {socket.LocalEndPoint}", vm.StatusMessage);
        Assert.Contains("启动代理", vm.StatusMessage);
        Assert.False(vm.IsSendingCode);
        Assert.Equal(0, vm.Countdown);
    }

    [Fact]
    public async Task Probe_RefusedHttpsProxy_PreservesReasonThroughStartupAndReconnect()
    {
        using var socket = ReservePort();
        var service = new NetworkConnectivityService(new ProxyClientFactory(socket),
            NullLogger<NetworkConnectivityService>.Instance);
        using var coordinator = new StartupConnectivityCoordinator(service,
            NullLogger<StartupConnectivityCoordinator>.Instance);
        var transitions = new List<ConnectivityTransition>();
        coordinator.StateChanged += transitions.Add;

        await coordinator.RunStartupAsync((_, _) => throw new InvalidOperationException("Unexpected bootstrap"));
        Assert.False(await coordinator.TryReconnectAsync());

        var offline = transitions.Where(t => t.CurrentState == AppConnectivityState.OfflineLocal).ToList();
        Assert.Equal(2, offline.Count);
        Assert.All(offline, t => Assert.Contains($"本地代理 {socket.LocalEndPoint}", t.LocalProxyHint));
    }

    [Fact]
    public async Task DirectLoopbackRequest_Refused_IsNotAProxyError()
    {
        using var socket = ReservePort();
        using var handler = KgPrimaryHandler.Create();
        handler.UseProxy = false;
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            client.GetAsync($"http://{socket.LocalEndPoint}/"));
        Assert.Null(NetworkError.GetLocalProxyHint(error));
    }

    // Bind without listening so no other process can accept the test requests.
    private static Socket ReservePort()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static HttpClient CreateProxiedClient(Socket socket)
    {
        var handler = KgPrimaryHandler.Create();
        handler.Proxy = new WebProxy($"http://{socket.LocalEndPoint}");
        return new HttpClient(handler);
    }

    private sealed class ProxyClientFactory(Socket socket) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => CreateProxiedClient(socket);
    }
}
