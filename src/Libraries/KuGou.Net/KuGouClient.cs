using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KuGou.Net;

/// <summary>
///     酷狗音乐 SDK 统一入口门面。
///     聚合会话管理、全部强类型领域客户端以及底层 <see cref="Raw" /> 协议入口，避免宿主重复手工装配 Raw API。
/// </summary>
public sealed class KuGouClient : IDisposable
{
    private readonly HttpClient? _ownedHttpClient;
    private int _disposed;

    /// <summary>
    ///     使用外部提供的传输层与会话管理器构造门面（例如 ASP.NET Core Scoped 传输或单元测试桩）。
    ///     此模式下 <see cref="Dispose" /> 不会释放外部传入的传输层资源。
    /// </summary>
    public KuGouClient(
        IKgTransport transport,
        KgSessionManager sessionManager,
        ILoggerFactory? loggerFactory = null)
        : this(transport, sessionManager, loggerFactory, ownedHttpClient: null)
    {
    }

    private KuGouClient(
        IKgTransport transport,
        KgSessionManager sessionManager,
        ILoggerFactory? loggerFactory,
        HttpClient? ownedHttpClient)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(sessionManager);

        _ownedHttpClient = ownedHttpClient;
        var lf = loggerFactory ?? NullLoggerFactory.Instance;

        Transport = transport;
        Session = sessionManager;
        Raw = new KuGouRawClient(transport, sessionManager, lf);

        Album = new AlbumClient(Raw.Album);
        Artist = new ArtistClient(Raw.Artist, Raw.Search, sessionManager);
        Comment = new CommentClient(Raw.Comment, sessionManager);
        Device = new RegisterClient(Raw.Device, sessionManager, lf.CreateLogger<RegisterClient>());
        Fm = new FmClient(Raw.Fm);
        Login = new LoginClient(Raw.Login, sessionManager, lf.CreateLogger<LoginClient>());
        Lyric = new LyricClient(Raw.Lyric);
        Playlist = new PlaylistClient(Raw.Playlist, sessionManager);
        Rank = new RankClient(Raw.Rank);
        Recommend = new RecommendClient(Raw.Discovery, sessionManager);
        Report = new ReportClient(Raw.Report, sessionManager);
        Search = new SearchClient(Raw.Search, sessionManager);
        Song = new SongClient(Raw.Song);
        User = new UserClient(Raw.User, sessionManager);
    }

    /// <summary>
    ///     创建一个独立自托管 HTTP 传输与会话的 <see cref="KuGouClient" /> 实例。
    /// </summary>
    public static KuGouClient Create(
        ISessionPersistence? sessionPersistence = null,
        ILoggerFactory? loggerFactory = null,
        HttpMessageHandler? innerHandler = null)
    {
        var (transport, sessionManager, httpClient) =
            KgHttpClientFactory.CreateOwnedWithSession(sessionPersistence, innerHandler);
        return new KuGouClient(transport, sessionManager, loggerFactory, httpClient);
    }

    public IKgTransport Transport { get; }
    public KgSessionManager Session { get; }

    public LoginClient Login { get; }
    public RegisterClient Device { get; }
    public UserClient User { get; }
    public SongClient Song { get; }
    public PlaylistClient Playlist { get; }
    public SearchClient Search { get; }
    public RecommendClient Recommend { get; }
    public RankClient Rank { get; }
    public ArtistClient Artist { get; }
    public AlbumClient Album { get; }
    public LyricClient Lyric { get; }
    public ReportClient Report { get; }
    public FmClient Fm { get; }
    public CommentClient Comment { get; }

    /// <summary>
    ///     底层原始协议入口（返回 JsonElement），隔离非核心强类型与冷门目录接口。
    /// </summary>
    public KuGouRawClient Raw { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _ownedHttpClient?.Dispose();
    }
}
