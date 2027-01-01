using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KuGou.Net.Infrastructure.Http;

namespace KugouAvaloniaPlayer.Services;

/// <summary>One cancellation scope per online period. Connectivity probes must work even when offline.</summary>
public sealed class DesktopNetworkAccess : IHttpClientFactory, IDisposable
{
    private readonly Lock _sync = new();
    private readonly HttpMessageHandler _probes = KgPrimaryHandler.Create();
    private readonly HttpMessageHandler _requests;
    private CancellationTokenSource? _online;

    public DesktopNetworkAccess() => _requests = new OnlineHandler(this, KgPrimaryHandler.Create());

    internal event Action? ConnectionFailed;
    public bool IsOnline => Volatile.Read(ref _online) is not null;

    internal CancellationToken OnlineToken
    {
        get
        {
            lock (_sync)
                return _online?.Token ?? new CancellationToken(canceled: true);
        }
    }

    internal void SetOnline(bool online)
    {
        CancellationTokenSource? previous;
        lock (_sync)
        {
            if (online == IsOnline)
                return;
            previous = _online;
            _online = online ? new CancellationTokenSource() : null;
        }

        // Cancellation callbacks can run application code. Never invoke them under the lock.
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
    }

    public HttpClient CreateClient(string name) =>
        new(name == nameof(NetworkConnectivityService) ? _probes : _requests, disposeHandler: false);

    public HttpMessageHandler CreateKugouHandler(CookieContainer cookies) =>
        new OnlineHandler(this, KgPrimaryHandler.Create(cookies));

    public void Dispose()
    {
        SetOnline(false);
        _requests.Dispose();
        _probes.Dispose();
    }

    internal sealed class OnlineHandler(DesktopNetworkAccess network, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var online = network.OnlineToken;
            if (online.IsCancellationRequested)
                throw new OperationCanceledException("当前处于离线模式，请点击顶栏重连。", online);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(online, cancellationToken);
            try
            {
                return await base.SendAsync(request, linked.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError
                or HttpRequestError.SecureConnectionError or HttpRequestError.NameResolutionError)
            {
                if (!linked.IsCancellationRequested)
                    network.ConnectionFailed?.Invoke();
                throw;
            }
        }
    }
}
