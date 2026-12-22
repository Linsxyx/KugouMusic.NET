using System.Net;
using KuGou.Net.Infrastructure.Http.Handlers;
using KuGou.Net.Protocol.Session;

namespace KuGou.Net.Infrastructure.Http;

/// <summary>
///     负责组装酷狗协议所需的 HttpClient 与 IKgTransport。
/// </summary>
public static class KgHttpClientFactory
{
    /// <summary>
    ///     创建带签名中间件的 HttpClient（自动串联 CookieContainer、IPv4 优先的 SocketsHttpHandler 与 KgSignatureHandler）。
    /// </summary>
    public static HttpClient CreateHttpClient(
        CookieContainer cookieContainer,
        KgSessionManager sessionManager,
        HttpMessageHandler? innerHandler = null)
    {
        ArgumentNullException.ThrowIfNull(cookieContainer);
        ArgumentNullException.ThrowIfNull(sessionManager);

        var signatureHandler = new KgSignatureHandler(sessionManager)
        {
            InnerHandler = innerHandler ?? KgPrimaryHandler.Create(cookieContainer)
        };

        var httpClient = new HttpClient(signatureHandler, disposeHandler: true);
        httpClient.DefaultRequestHeaders.Connection.Add("keep-alive");
        return httpClient;
    }

    public static (IKgTransport Transport, KgSessionManager Session) CreateWithSession(
        ISessionPersistence? sessionPersistence = null,
        HttpMessageHandler? innerHandler = null)
    {
        var (transport, sessionManager, _) = CreateOwnedWithSession(sessionPersistence, innerHandler);
        return (transport, sessionManager);
    }

    internal static (IKgTransport Transport, KgSessionManager Session, HttpClient HttpClient) CreateOwnedWithSession(
        ISessionPersistence? sessionPersistence = null,
        HttpMessageHandler? innerHandler = null)
    {
        var cookieContainer = new CookieContainer();
        var sessionManager = new KgSessionManager(cookieContainer, sessionPersistence ?? new InMemorySessionPersistence());
        var httpClient = CreateHttpClient(cookieContainer, sessionManager, innerHandler);
        return (new KgHttpTransport(httpClient), sessionManager, httpClient);
    }

    /// <summary>
    ///     创建一个配置好的传输层对象。若传入已有 sessionManager，则会与该会话共享登录态与 CookieContainer。
    /// </summary>
    public static IKgTransport Create(
        KgSessionManager? existingSession = null,
        ISessionPersistence? sessionPersistence = null,
        HttpMessageHandler? innerHandler = null)
    {
        var cookieContainer = new CookieContainer();
        var sessionManager = existingSession
                             ?? new KgSessionManager(cookieContainer,
                                 sessionPersistence ?? new InMemorySessionPersistence());

        var httpClient = CreateHttpClient(cookieContainer, sessionManager, innerHandler);
        return new KgHttpTransport(httpClient);
    }
}
