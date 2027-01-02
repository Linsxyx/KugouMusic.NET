using System.Diagnostics;
using KaMusic.Core;
using KaMusic.Core.Storage;
using KuGou.Net;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;

namespace KaMusic.Cli.Services;

/// <summary>
///     CLI 侧对 <see cref="KaMusicRuntime" /> 与 <see cref="KuGouClient" /> 的统一门面封装。
/// </summary>
internal sealed class TerminalKugouClients(KaMusicRuntime runtime) : IDisposable
{
    public KaMusicRuntime Runtime { get; } = runtime;
    public KuGouClient Client => Runtime.KuGou;
    public KgSessionManager SessionManager => Runtime.SessionManager;
    public LoginClient Login => Runtime.KuGou.Login;
    public RegisterClient Device => Runtime.KuGou.Device;
    public RecommendClient Recommend => Runtime.KuGou.Recommend;
    public SearchClient Search => Runtime.KuGou.Search;
    public SongClient Song => Runtime.KuGou.Song;
    public PlaylistClient Playlist => Runtime.KuGou.Playlist;
    public UserClient User => Runtime.KuGou.User;
    public LyricClient Lyric => Runtime.KuGou.Lyric;
    public RankClient Rank => Runtime.KuGou.Rank;
    public AlbumClient Album => Runtime.KuGou.Album;
    public ArtistClient Artist => Runtime.KuGou.Artist;
    public CommentClient Comment => Runtime.KuGou.Comment;

    public void Dispose()
    {
        Runtime.Dispose();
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

        var runtime = new KaMusicRuntime(new KaMusicRuntimeOptions
        {
            SessionPersistence = sessionPersistence,
            LoggerFactory = TerminalLoggerFactory.Instance,
            ClientName = ListeningClients.Cli
        });

        return new TerminalKugouClients(runtime);
    }

    internal static TerminalKugouClients CreateForTest(
        IKgTransport transport,
        CoreStorageContext storage)
    {
        var runtime = new KaMusicRuntime(new KaMusicRuntimeOptions
        {
            Storage = storage,
            Transport = transport,
            SessionPersistence = new NullSessionPersistence(),
            ClientName = ListeningClients.Cli
        });

        return new TerminalKugouClients(runtime);
    }

    private sealed class NullSessionPersistence : ISessionPersistence
    {
        public KgSession? Load() => null;
        public void Save(KgSession session) { }
        public void Clear() { }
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
