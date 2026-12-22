using System.Net;
using System.Net.Http;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net;
using KuGou.Net.Clients;
using KuGou.Net.ExternalPlaylists;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services.DesktopLyric;
using KugouAvaloniaPlayer.Services.GlobalShortcutService;
using KugouAvaloniaPlayer.Services.Jellyfin;
using KugouAvaloniaPlayer.Services.Startup;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using Pure.DI;
using SimpleAudio;
using SimpleAudio.Capture;
using static Pure.DI.Lifetime;
using GlobalShortcutServiceImpl = KugouAvaloniaPlayer.Services.GlobalShortcutService.GlobalShortcutService;
using SystemMediaSessionServiceImpl = KugouAvaloniaPlayer.Services.SystemMediaSession.SystemMediaSessionService;
using KaMusic.Core.Recommendations;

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
#if KUGOU_WINDOWS
        .Bind<ISessionProtector>().As(Singleton).To<WindowsDpapiSessionProtector>()
#else
        .Bind<ISessionProtector>().As(Singleton).To<PassThroughSessionProtector>()
#endif
        .Bind<ISessionPersistence>().As(Singleton).To<KugouSessionPersistence>()
        .Bind<CookieContainer>().As(Singleton).To<CookieContainer>()
        .Bind<IUiDispatcherService>().As(Singleton).To<UiDispatcherService>()
        .Bind<IUiPreferencesState>().As(Singleton).To<UiPreferencesState>()
        .Bind<IMessenger>().As(Singleton).To(_ => new WeakReferenceMessenger())
        .Bind<ILogger<TT>>().As(Singleton).To((ILoggerFactory loggerFactory) => loggerFactory.CreateLogger<TT>())

        .Bind<KgSessionManager>().As(Singleton).To<KgSessionManager>()
        .Bind<HttpClient>().As(Singleton).To((CookieContainer cookieContainer, KgSessionManager sessionManager) =>
            KgHttpClientFactory.CreateHttpClient(cookieContainer, sessionManager))
        .Bind<IKgTransport>().As(Singleton).To<KgHttpTransport>()
        .Bind<KuGouClient>().As(Singleton).To<KuGouClient>()
        .Bind<LoginClient>().To((KuGouClient kg) => kg.Login)
        .Bind<RegisterClient>().To((KuGouClient kg) => kg.Device)
        .Bind<UserClient>().To((KuGouClient kg) => kg.User)
        .Bind<SongClient>().To((KuGouClient kg) => kg.Song)
        .Bind<PlaylistClient>().To((KuGouClient kg) => kg.Playlist)
        .Bind<SearchClient>().To((KuGouClient kg) => kg.Search)
        .Bind<RecommendClient>().To((KuGouClient kg) => kg.Recommend)
        .Bind<RankClient>().To((KuGouClient kg) => kg.Rank)
        .Bind<ArtistClient>().To((KuGouClient kg) => kg.Artist)
        .Bind<AlbumClient>().To((KuGouClient kg) => kg.Album)
        .Bind<LyricClient>().To((KuGouClient kg) => kg.Lyric)
        .Bind<ReportClient>().To((KuGouClient kg) => kg.Report)

        .Bind<IKugouToastManager, KugouToastManager>().As(Singleton).To<KugouToastManager>()
        .Bind<IKugouDialogManager, KugouDialogManager>().As(Singleton).To<KugouDialogManager>()
        .Bind<IHttpClientFactory>().As(Singleton).To<SimpleHttpClientFactory>()
        .Bind<CustomDailyRecommendClient>().As(Singleton).To((IHttpClientFactory httpClientFactory) =>
            new CustomDailyRecommendClient(httpClientFactory))
        .Bind<LocalDailyRecommendService>().As(Singleton).To<LocalDailyRecommendService>()
        .Bind<ICreatePlaylistDialogService>().As(Singleton).To<CreatePlaylistDialogService>()
        .Bind<IExternalPlaylistParser>().As(Singleton).To<ExternalPlaylistParser>()
        .Bind<IExternalPlaylistParseStrategy>().As(Singleton).To<NeteasePlaylistParseStrategy>()
        .Bind<IExternalPlaylistParseStrategy>("QQ").As(Singleton).To<QqMusicPlaylistParseStrategy>()
        .Bind<IExternalPlaylistImportService>().As(Singleton).To<ExternalPlaylistImportService>()
        .Bind<ILoginInitializationService>().As(Singleton).To<LoginInitializationService>()
        .Bind<IVipEntitlementService>().As(Singleton).To<VipEntitlementService>()
        .Bind<INetworkConnectivityService>().As(Singleton).To<NetworkConnectivityService>()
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
        .Bind<IFolderPickerService>().As(Singleton).To<FolderPickerService>()
        .Bind<ISongInteractionService>().As(Singleton).To<SongInteractionService>()
        .Bind<IJellyfinClient>().As(Singleton).To<JellyfinClient>()
        .Bind<ILocalMusicScanner>().As(Singleton).To<FileSystemMusicScanner>()
        .Bind<ILocalMusicLibraryService>().As(Singleton).To<LocalMusicLibraryService>()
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
        .Bind<UserCreatedPlaylistCacheService>().As(Singleton).To<UserCreatedPlaylistCacheService>()
        .Bind<DailyRecommendCacheService>().As(Singleton).To<DailyRecommendCacheService>()

        .Bind<PlaybackQueueManager>().As(Singleton).To<PlaybackQueueManager>()
        .Bind<PlaybackQueueCacheService>().As(Singleton).To<PlaybackQueueCacheService>()
        .Bind<LyricsService>().As(Singleton).To<LyricsService>()
        .Bind<FavoritePlaylistService>().As(Singleton).To<FavoritePlaylistService>()
        .Bind<CloudListeningSyncService>().As(Singleton).To<CloudListeningSyncService>()
        .Bind<PlaybackHistoryService>().As(Singleton).To<PlaybackHistoryService>()
        .Bind<PersonalFmUiOptions>().As(Singleton).To(_ => new PersonalFmUiOptions(EnableHeartbeatInMainFm: true))
        .Bind<PersonalFmService>().As(Singleton).To<PersonalFmService>()
        .Bind<PlaybackAudioEffectsService>().As(Singleton).To<PlaybackAudioEffectsService>()
        .Bind<PlaybackVisualizerService>().As(Singleton).To<PlaybackVisualizerService>()
        .Bind<IPlaybackSourceResolver>().As(Singleton).To<PlaybackSourceResolver>()
        .Bind<IPlaybackSourceRecoveryService>().As(Singleton).To<PlaybackSourceRecoveryService>()
        .Bind<IPlaybackCoordinator>().As(Singleton).To<PlaybackCoordinator>()
        .Bind<ITransitionAnalysisService>().As(Singleton).To<ManagedBassTransitionAnalysisService>()
        .Bind<PlayerViewModel>().As(Singleton).To<PlayerViewModel>()
        .Bind<IPlaybackCommands>().To((PlayerViewModel playerViewModel) => playerViewModel)

        .Bind<LoginViewModel>().To<LoginViewModel>()
        .Bind<SearchViewModel>().As(Singleton).To<SearchViewModel>()
        .Bind<UserCloudViewModel>().To<UserCloudViewModel>()
        .Bind<SettingViewModel>().To<SettingViewModel>()
        .Bind<NowPlayingViewModel>().To<NowPlayingViewModel>()
        .Bind<MainWindowViewModel>().To<MainWindowViewModel>()
        .Bind<DailyRecommendViewModel>().To<DailyRecommendViewModel>()
        .Bind<HistoryViewModel>().To<HistoryViewModel>()
        .Bind<DiscoverViewModel>().To<DiscoverViewModel>()
        .Bind<LocalMusicLibraryViewModel>().To<LocalMusicLibraryViewModel>()
        .Bind<MyPlaylistsViewModel>().To<MyPlaylistsViewModel>()
        .Bind<EqSettingsViewModel>().To<EqSettingsViewModel>()
        .Bind<RankViewModel>().As(Singleton).To<RankViewModel>();

    internal partial Owned<DesktopAppRoot> CreateRoot(
        ILoggerFactory loggerFactory,
        Dispatcher uiDispatcher);
}

internal readonly record struct DesktopAppRoot(
    MainWindowViewModel MainWindowViewModel,
    PlayerViewModel PlayerViewModel,
    IMainWindowService MainWindowService,
    IGlobalShortcutService GlobalShortcutService,
    ISystemMediaSessionService SystemMediaSessionService,
    ITaskbarLyricsService TaskbarLyricsService,
    IStartupActivationServer StartupActivationServer);
