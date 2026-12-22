using System.Diagnostics;
using KuGou.Net;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using Microsoft.Extensions.Logging;

namespace KaMusic.Cli.Services;

// 构建 KuGou.Net 统一客户端，并与桌面端共用同一个持久化 Session。

internal sealed class TerminalKugouClients(KuGouClient client) : IDisposable
{
    public KuGouClient Client { get; } = client;
    public KgSessionManager SessionManager => Client.Session;
    public LoginClient Login => Client.Login;
    public RegisterClient Device => Client.Device;
    public RecommendClient Recommend => Client.Recommend;
    public SearchClient Search => Client.Search;
    public SongClient Song => Client.Song;
    public PlaylistClient Playlist => Client.Playlist;
    public UserClient User => Client.User;
    public LyricClient Lyric => Client.Lyric;
    public RankClient Rank => Client.Rank;
    public AlbumClient Album => Client.Album;
    public ArtistClient Artist => Client.Artist;

    public void Dispose()
    {
        Client.Dispose();
    }
}

internal static class TerminalKugouClientFactory
{
    public static TerminalKugouClients Create()
    {
        var sessionPersistence = new TerminalSessionPersistence(warningLogger: message =>
        {
            CliLog.Warn("Session", message);
            Trace.TraceWarning(message);
        });
        var client = KuGouClient.Create(sessionPersistence, TerminalLoggerFactory.Instance);
        return new TerminalKugouClients(client);
    }

    private sealed class TerminalLoggerFactory : ILoggerFactory
    {
        public static readonly TerminalLoggerFactory Instance = new();

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => CliLog.CreateLogger(categoryName);

        public void Dispose()
        {
        }
    }
}
