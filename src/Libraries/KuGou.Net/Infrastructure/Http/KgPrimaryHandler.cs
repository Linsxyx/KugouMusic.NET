using System.Net;
using System.Net.Sockets;

namespace KuGou.Net.Infrastructure.Http;

/// <summary>
///     构建底层 SocketsHttpHandler，连接时 IPv4 优先。
///     部分网络（如校园网）的 IPv6 链路对酷狗 CDN 是 TCP 黑洞，默认按 DNS 返回顺序
///     先试 IPv6 会让请求挂起直到超时；这里固定先连 IPv4，全部失败再用 IPv6 兜底。
/// </summary>
public static class KgPrimaryHandler
{
    private static readonly TimeSpan ConnectTimeoutPerAddress = TimeSpan.FromSeconds(5);
    private static readonly object RefusedProxyKey = new();

    // HttpClient wraps the socket error. Keep the original exception and avoid parsing localized messages.
    public static IPEndPoint? GetRefusedLocalProxy(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is SocketException && error.Data[RefusedProxyKey] is IPEndPoint endpoint)
                return endpoint;

        return null;
    }

    public static SocketsHttpHandler Create(CookieContainer? cookieContainer = null)
    {
        return new SocketsHttpHandler
        {
            UseCookies = cookieContainer != null,
            CookieContainer = cookieContainer ?? new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = ConnectPreferingIpv4
        };
    }

    private static async ValueTask<Stream> ConnectPreferingIpv4(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);

        var ipv4 = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
        var ipv6 = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).ToArray();
        var ordered = ipv4.Length > 0 ? ipv4.Concat(ipv6).ToArray() : addresses;

        Exception? lastError = null;
        foreach (var address in ordered)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            ConfigureTcpKeepAlive(socket);
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(ConnectTimeoutPerAddress);
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, timeoutCts.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                socket.Dispose();
                var request = context.InitialRequestMessage;
                // HTTPS tunnels use CONNECT. For plain HTTP the connection targets the
                // proxy host instead of the origin. Exclude direct requests to local services.
                if (ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused } &&
                    IPAddress.IsLoopback(address) &&
                    (request.Method == HttpMethod.Connect ||
                     (request.RequestUri is { IsLoopback: false } uri &&
                      !context.DnsEndPoint.Host.Equals(uri.IdnHost, StringComparison.OrdinalIgnoreCase))))
                {
                    ex.Data[RefusedProxyKey] = new IPEndPoint(address, context.DnsEndPoint.Port);
                }

                lastError = ex;
            }
        }

        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static void ConfigureTcpKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch
        {
            // 部分平台/内核不支持全部 Keep-Alive 细分选项，忽略即可。
        }
    }
}
