using System.Net;
using KaMusic.Core.Auth;
using KaMusic.Core.Contracts;
using KaMusic.Core.Favorites;
using KaMusic.Core.History;
using KaMusic.Core.Library;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Playback;
using KaMusic.Core.Radio;
using KaMusic.Core.Recommendations;
using KaMusic.Core.Storage;
using KuGou.Net;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;

namespace KaMusic.Core;

/// <summary>
///     <see cref="KaMusicRuntime" /> 宿主装配选项：桌面端、移动端、CLI 或并发测试按需注入平台能力与隔离存储。
/// </summary>
public sealed class KaMusicRuntimeOptions
{
    public CoreStorageContext? Storage { get; init; }
    public ICorePreferences? Preferences { get; init; }
    public ISessionProtector? SessionProtector { get; init; }
    public ISessionPersistence? SessionPersistence { get; init; }
    public ILocalMusicScanner? LocalMusicScanner { get; init; }
    public IHttpClientFactory? HttpClientFactory { get; init; }
    public HttpMessageHandler? KugouHttpMessageHandler { get; init; }
    public IKgTransport? Transport { get; init; }
    public ILoggerFactory? LoggerFactory { get; init; }
    public string? ClientName { get; init; }
    public IPlaybackCoordinator? PlaybackCoordinator { get; init; }
    public ITransitionAnalysisService? TransitionAnalysisService { get; init; }
    public PlaybackEngineOptions? PlaybackEngineOptions { get; init; }
}

/// <summary>
///     KaMusic 核心运行时门面：组合存储、酷狗 SDK、歌词、日推、本地媒体库、收藏、历史、私人 FM 与播放引擎，
///     消除多端宿主 DI 根中重复的底层服务装配样板代码。
/// </summary>
public sealed class KaMusicRuntime : IDisposable
{
    private readonly HttpClient? _ownedKugouHttpClient;
    private readonly Lazy<IPlaybackCoordinator> _playbackCoordinator;
    private readonly Lazy<PlaybackEngine> _playbackEngine;
    private readonly bool _ownsPlaybackCoordinator;
    private int _disposed;

    public KaMusicRuntime(KaMusicRuntimeOptions? options = null)
    {
        options ??= new KaMusicRuntimeOptions();
        var loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;

        Storage = options.Storage ?? CoreStorageContext.Default;
        KvStore = ReferenceEquals(Storage, CoreStorageContext.Default)
            ? SqliteKvStore.Default
            : new SqliteKvStore(Storage);
        Preferences = options.Preferences ?? NullCorePreferences.Instance;

        SessionProtector = options.SessionProtector ?? new PassThroughSessionProtector();
        SessionPersistence = options.SessionPersistence ?? new KugouSessionPersistence(Storage, KvStore, SessionProtector);
        CookieContainer = new CookieContainer();
        SessionManager = new KgSessionManager(CookieContainer, SessionPersistence);

        if (options.Transport is not null)
        {
            Transport = options.Transport;
        }
        else
        {
            _ownedKugouHttpClient = KgHttpClientFactory.CreateHttpClient(
                CookieContainer,
                SessionManager,
                options.KugouHttpMessageHandler);
            Transport = new KgHttpTransport(_ownedKugouHttpClient);
        }

        KuGou = new KuGouClient(Transport, SessionManager);
        HttpClientFactory = options.HttpClientFactory ?? new DefaultCoreHttpClientFactory();

        LyricParseCache = ReferenceEquals(Storage, CoreStorageContext.Default)
            ? LyricParseCache.Default
            : new LyricParseCache(Storage);
        LyricSelections = ReferenceEquals(Storage, CoreStorageContext.Default)
            ? LyricSelectionStore.Default
            : new LyricSelectionStore(KvStore, loggerFactory.CreateLogger<LyricSelectionStore>());
        Lyrics = new LyricRepository(
            KuGou.Lyric,
            LyricParseCache,
            loggerFactory.CreateLogger<LyricRepository>(),
            KuGou.Search);

        VipEntitlement = new VipEntitlementService(
            KuGou.User,
            loggerFactory.CreateLogger<VipEntitlementService>());

        DailyRecommendCache = new DailyRecommendCacheService(
            KvStore,
            loggerFactory.CreateLogger<DailyRecommendCacheService>());
        CustomDailyRecommend = new CustomDailyRecommendClient(HttpClientFactory);
        LocalDailyRecommend = new LocalDailyRecommendService(
            KuGou.Search,
            HttpClientFactory,
            DailyRecommendCache,
            loggerFactory.CreateLogger<LocalDailyRecommendService>(),
            KvStore,
            Preferences);
        DailyRecommend = new DailyRecommendOrchestrator(
            KuGou.Recommend,
            CustomDailyRecommend,
            LocalDailyRecommend,
            DailyRecommendCache,
            SessionManager,
            loggerFactory.CreateLogger<DailyRecommendOrchestrator>());

        Jellyfin = new JellyfinClient(
            HttpClientFactory,
            Preferences,
            loggerFactory.CreateLogger<JellyfinClient>());
        LocalMusicScanner = options.LocalMusicScanner ?? new FileSystemMusicScanner();
        LocalLibrary = new LocalMusicLibraryService(
            Jellyfin,
            LocalMusicScanner,
            loggerFactory.CreateLogger<LocalMusicLibraryService>(),
            Storage,
            Preferences);

        CreatedPlaylistCache = new UserCreatedPlaylistCacheService();
        Favorites = new FavoriteLibraryService(
            KuGou.User,
            KuGou.Playlist,
            SessionManager,
            CreatedPlaylistCache,
            Storage,
            KvStore,
            loggerFactory.CreateLogger<FavoriteLibraryService>());

        CloudListeningSync = new CloudListeningSyncService(
            KuGou.Report,
            KuGou.User,
            KuGou.Song,
            SessionManager,
            loggerFactory.CreateLogger<CloudListeningSyncService>(),
            kvStore: KvStore);
        PlaybackHistory = new PlaybackHistoryService(
            SessionManager,
            CloudListeningSync,
            loggerFactory.CreateLogger<PlaybackHistoryService>(),
            Storage,
            KvStore,
            options.ClientName);

        PersonalFm = new PersonalFmEngine(
            KuGou.Recommend,
            LocalDailyRecommend,
            loggerFactory.CreateLogger<PersonalFmEngine>());

        TrackSourceResolver = new TrackSourceResolver(
            KuGou.Song,
            KuGou.User,
            SessionManager,
            Jellyfin,
            loggerFactory.CreateLogger<TrackSourceResolver>());
        TrackSourceRecovery = new TrackSourceRecoveryService(
            TrackSourceResolver,
            SessionManager,
            KuGou.Login,
            VipEntitlement,
            loggerFactory.CreateLogger<TrackSourceRecoveryService>());
        QueueCacheStore = new PlaybackQueueCacheStore(
            KvStore,
            loggerFactory.CreateLogger<PlaybackQueueCacheStore>());

        if (options.PlaybackCoordinator is not null)
        {
            _playbackCoordinator = new Lazy<IPlaybackCoordinator>(() => options.PlaybackCoordinator);
            _ownsPlaybackCoordinator = false;
        }
        else
        {
            _playbackCoordinator = new Lazy<IPlaybackCoordinator>(() =>
                new PlaybackCoordinator(loggerFactory.CreateLogger<PlaybackCoordinator>()));
            _ownsPlaybackCoordinator = true;
        }

        _playbackEngine = new Lazy<PlaybackEngine>(() => new PlaybackEngine(
            PlaybackCoordinator,
            TrackSourceRecovery,
            QueueCacheStore,
            PlaybackHistory,
            PersonalFm,
            options.TransitionAnalysisService,
            options: options.PlaybackEngineOptions,
            logger: loggerFactory.CreateLogger<PlaybackEngine>()));
    }

    public CoreStorageContext Storage { get; }
    public SqliteKvStore KvStore { get; }
    public ICorePreferences Preferences { get; }
    public ISessionProtector SessionProtector { get; }
    public ISessionPersistence SessionPersistence { get; }
    public CookieContainer CookieContainer { get; }
    public KgSessionManager SessionManager { get; }
    public IKgTransport Transport { get; }
    public KuGouClient KuGou { get; }
    public IHttpClientFactory HttpClientFactory { get; }
    public LyricParseCache LyricParseCache { get; }
    public LyricSelectionStore LyricSelections { get; }
    public LyricRepository Lyrics { get; }
    public IVipEntitlementService VipEntitlement { get; }
    public DailyRecommendCacheService DailyRecommendCache { get; }
    public CustomDailyRecommendClient CustomDailyRecommend { get; }
    public LocalDailyRecommendService LocalDailyRecommend { get; }
    public DailyRecommendOrchestrator DailyRecommend { get; }
    public IJellyfinClient Jellyfin { get; }
    public ILocalMusicScanner LocalMusicScanner { get; }
    public ILocalMusicLibraryService LocalLibrary { get; }
    public UserCreatedPlaylistCacheService CreatedPlaylistCache { get; }
    public FavoriteLibraryService Favorites { get; }
    public CloudListeningSyncService CloudListeningSync { get; }
    public PlaybackHistoryService PlaybackHistory { get; }
    public PersonalFmEngine PersonalFm { get; }
    public ITrackSourceResolver TrackSourceResolver { get; }
    public ITrackSourceRecoveryService TrackSourceRecovery { get; }
    public PlaybackQueueCacheStore QueueCacheStore { get; }
    public IPlaybackCoordinator PlaybackCoordinator => _playbackCoordinator.Value;
    public PlaybackEngine PlaybackEngine => _playbackEngine.Value;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_playbackEngine.IsValueCreated)
            _playbackEngine.Value.Dispose();
        if (_ownsPlaybackCoordinator && _playbackCoordinator.IsValueCreated)
            _playbackCoordinator.Value.Dispose();
        PersonalFm.Dispose();
        PlaybackHistory.Dispose();
        CloudListeningSync.Dispose();
        _ownedKugouHttpClient?.Dispose();
    }

    private sealed class DefaultCoreHttpClientFactory : IHttpClientFactory
    {
        private static readonly SocketsHttpHandler SharedHandler = KgPrimaryHandler.Create();

        public HttpClient CreateClient(string name) =>
            new(SharedHandler, disposeHandler: false);
    }
}
