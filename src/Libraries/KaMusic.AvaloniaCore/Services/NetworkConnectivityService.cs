using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services;

public readonly record struct NetworkProbeResult(bool IsAvailable, string? LocalProxyHint = null);

public interface INetworkConnectivityService
{
    Task<NetworkProbeResult> CheckAsync(CancellationToken cancellationToken = default);
}

public sealed class NetworkConnectivityService(
    IHttpClientFactory httpClientFactory,
    ILogger<NetworkConnectivityService> logger) : INetworkConnectivityService
{
    public async Task<NetworkProbeResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        // Use anonymous HTTPS requests: a connected network adapter alone does not prove internet access.
        using var client = httpClientFactory.CreateClient(nameof(NetworkConnectivityService));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        var kugou = ProbeAsync(client, "https://www.kugou.com/", timeout.Token);
        var fallback = ProbeAsync(client, "https://www.baidu.com/", timeout.Token);
        var first = await Task.WhenAny(kugou, fallback);
        var result = await first;
        if (result.IsAvailable || (first == kugou && result.LocalProxyHint is not null))
            await timeout.CancelAsync();

        var primary = await kugou;
        var secondary = await fallback;
        cancellationToken.ThrowIfCancellationRequested();
        // An explicitly refused proxy for Kugou cannot be fixed by reaching the fallback site.
        return primary.IsAvailable || primary.LocalProxyHint is not null ? primary : secondary;
    }

    private async Task<NetworkProbeResult> ProbeAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return new NetworkProbeResult(response.IsSuccessStatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogDebug(ex, "网络连通性检查失败: {Url}", url);
            return new NetworkProbeResult(false, NetworkError.GetLocalProxyHint(ex));
        }
    }
}
