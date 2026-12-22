using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KuGou.Net;

/// <summary>
///     酷狗底层原始协议入口（返回未解析的 JsonElement），主要供 WebAPI 透传与高级诊断使用。
///     普通播放器业务优先使用 <see cref="KuGouClient" /> 上的强类型领域客户端。
/// </summary>
public sealed class KuGouRawClient
{
    public KuGouRawClient(
        IKgTransport transport,
        KgSessionManager sessionManager,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(sessionManager);

        var lf = loggerFactory ?? NullLoggerFactory.Instance;

        Album = new RawAlbumApi(transport);
        Artist = new RawArtistApi(transport, sessionManager);
        Comment = new RawCommentApi(transport);
        Device = new RawDeviceApi(transport, sessionManager, lf.CreateLogger<RawDeviceApi>());
        Discovery = new RawDiscoveryApi(transport);
        Fm = new RawFmApi(transport, sessionManager);
        Login = new RawLoginApi(transport, sessionManager, lf.CreateLogger<RawLoginApi>());
        Lyric = new RawLyricApi(transport);
        MediaCatalog = new RawMediaCatalogApi(transport, sessionManager);
        Playlist = new RawPlaylistApi(transport, lf.CreateLogger<RawPlaylistApi>());
        Rank = new RawRankApi(transport);
        Report = new RawReportApi(transport);
        Search = new RawSearchApi(transport);
        Song = new RawSongApi(transport, sessionManager);
        User = new RawUserApi(transport);
    }

    public RawAlbumApi Album { get; }
    public RawArtistApi Artist { get; }
    public RawCommentApi Comment { get; }
    public RawDeviceApi Device { get; }
    public RawDiscoveryApi Discovery { get; }
    public RawFmApi Fm { get; }
    public RawLoginApi Login { get; }
    public RawLyricApi Lyric { get; }
    public RawMediaCatalogApi MediaCatalog { get; }
    public RawPlaylistApi Playlist { get; }
    public RawRankApi Rank { get; }
    public RawReportApi Report { get; }
    public RawSearchApi Search { get; }
    public RawSongApi Song { get; }
    public RawUserApi User { get; }
}
