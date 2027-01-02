using System.Net.Http;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core;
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
using KuGou.Net.Clients;
using KuGou.Net.ExternalPlaylists;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services.DesktopLyric;
using KugouAvaloniaPlayer.Services.GlobalShortcutService;
using KugouAvaloniaPlayer.Services.Startup;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;
using Pure.DI;
using SimpleAudio;
using SimpleAudio.Capture;
using static Pure.DI.Lifetime;
using GlobalShortcutServiceImpl = KugouAvaloniaPlayer.Services.GlobalShortcutService.GlobalShortcutService;
using SystemMediaSessionServiceImpl = KugouAvaloniaPlayer.Services.SystemMediaSession.SystemMediaSessionService;

namespace KugouAvaloniaPlayer.Services;

public sealed partial class AvaloniaAppServiceProvider
{
    [System.Diagnostics.Conditional("DI")]
    private static void Setup() => DI.Setup()
        .Hint(Hint.Resolve, "Off")
        .Root<Owned<DesktopAppRoot>>(
            nameof(CreateRoot),
            kind: RootKinds.Internal | RootKinds.Partial | RootKinds.Method)
        .Bind<DesktopAppRoot>().To<DesktopAppRoot>()

        .RootArg<ILoggerFactory>("loggerFactory")
        .RootArg<Dispatcher>("uiDispatcher")
        .RootArg<DesktopNetworkAccess>("network")
        .Bind<IUiDispatcherService>().As(Singleton).To<UiDispatcherService>()
        .Bind<IUiPreferencesState>().As(Singleton).To<UiPreferencesState>()
        .Bind<IMessenger>().As(Singleton).To(_ => new WeakReferenceMessenger())
        .Bind<ILogger<TT>>().As(Singleton).To((ILoggerFactory loggerFactory) => loggerFactory.CreateLogger<TT>())

        // 统一零 UI 纯核心运行时（收口存储、酷狗 SDK、歌词、日推、本地库、收藏、历史与私人 FM）
        .Bind<ICorePreferences>().As(Singleton).To<SettingsCorePreferences>()
#if KUGOU_WINDOWS
        .Bind<ISessionProtector>().As(Singleton).To<WindowsDpapiSessionProtector>()
#else
        .Bind<ISessionProtector>().As(Singleton).To<PassThroughSessionProtector>()
#endif
        .Bind<KaMusicRuntime>().As(Singleton).To((
            ILoggerFactory loggerFactory,
            ICorePreferences preferences,
            ISessionProtector sessionProtector,
            DesktopNetworkAccess network) => CreateRuntime(loggerFactory, preferences, sessionProtector, network))
        .Bind<KgSessionManager>().To((KaMusicRuntime rt) => rt.SessionManager)
        .Bind<IHttpClientFactory>().To((KaMusicRuntime rt) => rt.HttpClientFactory)
        .Bind<LoginClient>().To((KaMusicRuntime rt) => rt.KuGou.Login)
        .Bind<RegisterClient>().To((KaMusicRuntime rt) => rt.KuGou.Device)
        .Bind<UserClient>().To((KaMusicRuntime rt) => rt.KuGou.User)
        .Bind<SongClient>().To((KaMusicRuntime rt) => rt.KuGou.Song)
        .Bind<PlaylistClient>().To((KaMusicRuntime rt) => rt.KuGou.Playlist)
        .Bind<SearchClient>().To((KaMusicRuntime rt) => rt.KuGou.Search)
        .Bind<RecommendClient>().To((KaMusicRuntime rt) => rt.KuGou.Recommend)
        .Bind<RankClient>().To((KaMusicRuntime rt) => rt.KuGou.Rank)
        .Bind<ArtistClient>().To((KaMusicRuntime rt) => rt.KuGou.Artist)
        .Bind<AlbumClient>().To((KaMusicRuntime rt) => rt.KuGou.Album)
        .Bind<CustomDailyRecommendClient>().To((KaMusicRuntime rt) => rt.CustomDailyRecommend)
        .Bind<LocalDailyRecommendService>().To((KaMusicRuntime rt) => rt.LocalDailyRecommend)
        .Bind<DailyRecommendCacheService>().To((KaMusicRuntime rt) => rt.DailyRecommendCache)
        .Bind<IVipEntitlementService>().To((KaMusicRuntime rt) => rt.VipEntitlement)
        .Bind<IJellyfinClient>().To((KaMusicRuntime rt) => rt.Jellyfin)
        .Bind<ILocalMusicLibraryService>().To((KaMusicRuntime rt) => rt.LocalLibrary)
        .Bind<UserCreatedPlaylistCacheService>().To((KaMusicRuntime rt) => rt.CreatedPlaylistCache)
        .Bind<FavoriteLibraryService>().To((KaMusicRuntime rt) => rt.Favorites)
        .Bind<PersonalFmEngine>().To((KaMusicRuntime rt) => rt.PersonalFm)
        .Bind<CloudListeningSyncService>().As(Singleton).To((KaMusicRuntime rt, IMessenger messenger) =>
            rt.CloudListeningSync.AttachAuthStateMessenger(messenger))
        .Bind<PlaybackHistoryService>().To((KaMusicRuntime rt) => rt.PlaybackHistory)
        .Bind<PlaybackEngine>().To((KaMusicRuntime rt) => rt.PlaybackEngine)
        .Bind<LyricOffsetStore>().To((KaMusicRuntime rt) => rt.LyricOffsets)
        .Bind<LyricsService>().As(Singleton).To((KaMusicRuntime rt, ILogger<LyricsService> logger) =>
            LyricsService.CreateWithRepository(rt.Lyrics, logger))

        .Bind<IKugouToastManager, KugouToastManager>().As(Singleton).To<KugouToastManager>()
        .Bind<IKugouDialogManager, KugouDialogManager>().As(Singleton).To<KugouDialogManager>()
        .Bind<ICreatePlaylistDialogService>().As(Singleton).To<CreatePlaylistDialogService>()
        .Bind<IExternalPlaylistParser>().As(Singleton).To<ExternalPlaylistParser>()
        .Bind<IExternalPlaylistParseStrategy>().As(Singleton).To<NeteasePlaylistParseStrategy>()
        .Bind<IExternalPlaylistParseStrategy>("QQ").As(Singleton).To<QqMusicPlaylistParseStrategy>()
        .Bind<IExternalPlaylistImportService>().As(Singleton).To<ExternalPlaylistImportService>()
        .Bind<ILoginInitializationService>().As(Singleton).To<LoginInitializationService>()
        .Bind<INetworkConnectivityService>().As(Singleton).To<NetworkConnectivityService>()
        .Bind<StartupConnectivityCoordinator>().As(Singleton).To<StartupConnectivityCoordinator>()
        .Bind<ILoginDialogService>().As(Singleton).To<LoginDialogService>()
        .Bind<INavigationService>().As(Singleton).To<NavigationService>()
        .Bind<IMainWindowService, IDesktopMainWindowService>().As(Singleton).To<MainWindowService>()
        .Bind<IStartupActivationService>().As(Singleton).To<StartupActivationService>()
        .Bind<IStartupActivationServer>().As(Singleton).To<StartupActivationServer>()
        .Bind<IDesktopLyricMousePassthroughService>().As(Singleton).To<DesktopLyricMousePassthroughService>()
        .Bind<IDesktopLyricWindowChromeService>().As(Singleton).To<DesktopLyricWindowChromeService>()
        .Bind<IDesktopLyricWindowService>().As(Singleton).To<DesktopLyricWindowService>()
        .Bind<IGlobalShortcutService>().As(Singleton).To<GlobalShortcutServiceImpl>()
        .Bind<ISystemMediaSessionService>().As(Singleton).To<SystemMediaSessionServiceImpl>()
        .Bind<ITaskbarLyricsService>().As(Singleton).To<TaskbarLyricsService>()
        .Bind<IAsioOutputService>().As(Singleton).To<AsioOutputService>()
        .Bind<IFolderPickerService>().As(Singleton).To<FolderPickerService>()
        .Bind<ISongInteractionService>().As(Singleton).To<SongInteractionService>()
        .Bind<ILocalMusicSearchDialogService>().As(Singleton).To<LocalMusicSearchDialogService>()
        .Bind<ITrackPlaylistSearchDialogService>().As(Singleton).To<TrackPlaylistSearchDialogService>()
        .Bind<ILocalSingerMatchService>().As(Singleton).To<LocalSingerMatchService>()
        .Bind<ILocalLyricMatchService>().As(Singleton).To<LocalLyricMatchService>()
        .Bind<SystemAudioCapture>().As(Singleton).To<SystemAudioCapture>()
        .Bind<IAudioMatchDialogService>().As(Singleton).To<AudioMatchDialogService>()
        .Bind<IGitHubReleaseService>().As(Singleton).To<GitHubReleaseService>()
        .Bind<IAppUpdateService>().As(Singleton).To<AppUpdateService>()
        .Bind<ISingerViewModelFactory>().To<SingerViewModelFactory>()
        .Bind<IDiscoverTagViewModelFactory>().To<DiscoverTagViewModelFactory>()
        .Bind<IOnlineCollectionDetailViewModelFactory>().To<OnlineCollectionDetailViewModelFactory>()
        .Bind<IDesktopLyricViewModelFactory>().As(Singleton).To<DesktopLyricViewModelFactory>()

        .Bind<PlaybackQueueManager>().As(Singleton).To((PlaybackEngine engine) => new PlaybackQueueManager(engine.Queue))
        .Bind<FavoritePlaylistService>().As(Singleton).To<FavoritePlaylistService>()
        .Bind<PersonalFmUiOptions>().As(Singleton).To(_ => new PersonalFmUiOptions(EnableHeartbeatInMainFm: true))
        .Bind<PersonalFmService>().As(Singleton).To<PersonalFmService>()
        .Bind<PlaybackVisualizerService>().As(Singleton).To<PlaybackVisualizerService>()
        .Bind<PlayerViewModel>().As(Singleton).To<PlayerViewModel>()
        .Bind<DesktopPlaybackIpcController>().As(Singleton).To<DesktopPlaybackIpcController>()
        .Bind<IPlaybackCommands>().To((PlayerViewModel playerViewModel) => playerViewModel)

        .Bind<LoginViewModel>().As(Singleton).To<LoginViewModel>()
        .Bind<SearchViewModel>().As(Singleton).To<SearchViewModel>()
        .Bind<UserCloudViewModel>().As(Singleton).To<UserCloudViewModel>()
        .Bind<SettingViewModel>().To<SettingViewModel>()
        .Bind<NowPlayingViewModel>().As(Singleton).To<NowPlayingViewModel>()
        .Bind<MainWindowViewModel>().To<MainWindowViewModel>()
        .Bind<DailyRecommendViewModel>().As(Singleton).To<DailyRecommendViewModel>()
        .Bind<HistoryViewModel>().As(Singleton).To<HistoryViewModel>()
        .Bind<PageLoadOptions>().As(Singleton).To(_ => new PageLoadOptions
        {
            DeferDiscoveryLoad = true,
            DeferOnlinePlaylistsLoad = true
        })
        .Bind<DiscoverViewModel>().As(Singleton).To<DiscoverViewModel>()
        .Bind<LocalFolderWatcherService>().As(Singleton).To<LocalFolderWatcherService>()
        .Bind<LocalMusicLibraryViewModel>().As(Singleton).To<LocalMusicLibraryViewModel>()
        .Bind<MyPlaylistsViewModel>().As(Singleton).To<MyPlaylistsViewModel>()
        .Bind<EqSettingsViewModel>().As(Singleton).To<EqSettingsViewModel>()
        .Bind<RankViewModel>().As(Singleton).To<RankViewModel>();

    internal partial Owned<DesktopAppRoot> CreateRoot(
        ILoggerFactory loggerFactory,
        Dispatcher uiDispatcher,
        DesktopNetworkAccess network);

    private static KaMusicRuntime CreateRuntime(
        ILoggerFactory loggerFactory,
        ICorePreferences preferences,
        ISessionProtector sessionProtector,
        DesktopNetworkAccess network) =>
        new(new KaMusicRuntimeOptions
        {
            Storage = CoreStorageContext.Default,
            Preferences = preferences,
            SessionProtector = sessionProtector,
            HttpClientFactory = network,
            KugouHandlerFactory = network.CreateKugouHandler,
            LocalMusicScanner = new FileSystemMusicScanner(),
            LoggerFactory = loggerFactory,
            ClientName = ListeningClients.Desktop,
            PlaybackEngineOptions = PlaybackEngineOptions.CreateGuiDefault()
        });
}

internal readonly record struct DesktopAppRoot(
    MainWindowViewModel MainWindowViewModel,
    PlayerViewModel PlayerViewModel,
    IMainWindowService MainWindowService,
    IGlobalShortcutService GlobalShortcutService,
    ISystemMediaSessionService SystemMediaSessionService,
    ITaskbarLyricsService TaskbarLyricsService,
    IStartupActivationServer StartupActivationServer,
    LocalMusicLibraryViewModel LocalMusicLibraryViewModel,
    LocalFolderWatcherService LocalFolderWatcherService,
    DesktopPlaybackIpcController DesktopPlaybackIpcController);
