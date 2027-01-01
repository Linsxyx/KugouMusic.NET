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
        var endpoint = GetUnusedLoopbackEndPoint();
        using var client = CreateProxiedClient(endpoint);
        var transport = new KgHttpTransport(client);
        var session = new KgSessionManager(new CookieContainer(), new InMemorySessionPersistence());
        using var vm = new LoginViewModel(new LoginClient(transport, session),
            new RegisterClient(transport, session), new WeakReferenceMessenger(), NullLogger<LoginViewModel>.Instance)
        {
            Mobile = "13800138000"
        };

        await vm.SendCodeCommand.ExecuteAsync(null);

        Assert.Contains($"本地代理 {endpoint}", vm.StatusMessage);
        Assert.Contains("启动代理", vm.StatusMessage);
        Assert.False(vm.IsSendingCode);
        Assert.Equal(0, vm.Countdown);
    }

    [Fact]
    public async Task Probe_RefusedHttpsProxy_PreservesReasonThroughStartupAndReconnect()
    {
        var endpoint = GetUnusedLoopbackEndPoint();
        var service = new NetworkConnectivityService(new ProxyClientFactory(endpoint),
            NullLogger<NetworkConnectivityService>.Instance);
        using var coordinator = new StartupConnectivityCoordinator(service,
            NullLogger<StartupConnectivityCoordinator>.Instance);
        var transitions = new List<ConnectivityTransition>();
        coordinator.StateChanged += transitions.Add;

        await coordinator.RunStartupAsync((_, _) => throw new InvalidOperationException("Unexpected bootstrap"));
        Assert.False(await coordinator.TryReconnectAsync());

        var offline = transitions.Where(t => t.CurrentState == AppConnectivityState.OfflineLocal).ToList();
        Assert.Equal(2, offline.Count);
        Assert.All(offline, t => Assert.Contains($"本地代理 {endpoint}", t.LocalProxyHint));
    }

    [Fact]
    public async Task DirectLoopbackRequest_Refused_IsNotAProxyError()
    {
        var endpoint = GetUnusedLoopbackEndPoint();
        using var handler = KgPrimaryHandler.Create();
        handler.UseProxy = false;
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            client.GetAsync($"http://{endpoint}/"));
        var socketError = Assert.IsType<SocketException>(error.InnerException);
        Assert.Equal(SocketError.ConnectionRefused, socketError.SocketErrorCode);
        Assert.Null(NetworkError.GetLocalProxyHint(error));
    }

    // Bind and immediately close an ephemeral loopback port so connect() receives a kernel RST
    // (ConnectionRefused) on Windows, Linux, and macOS. Keeping a bound non-listening TCP socket
    // open causes macOS XNU to silently drop SYNs until connect timeout.
    private static IPEndPoint GetUnusedLoopbackEndPoint()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return (IPEndPoint)socket.LocalEndPoint!;
    }

    private static HttpClient CreateProxiedClient(IPEndPoint endpoint)
    {
        var handler = KgPrimaryHandler.Create();
        handler.Proxy = new WebProxy($"http://{endpoint}");
        return new HttpClient(handler);
    }

    private sealed class ProxyClientFactory(IPEndPoint endpoint) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => CreateProxiedClient(endpoint);
    }
}
