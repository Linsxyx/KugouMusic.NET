using System.Net;
using System.Net.Http;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Mobile.ViewModels;
using KuGou.Net;
using KuGou.Net.Clients;
using KuGou.Net.ExternalPlaylists;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.Jellyfin;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using Pure.DI;
using SimpleAudio;
using static Pure.DI.Lifetime;
using KaMusic.Core.Recommendations;

namespace KaMusic.Mobile.Services;

public sealed partial class MobileAppServiceProvider
{
    [System.Diagnostics.Conditional("DI")]
    private static void Setup() => DI.Setup()
        .Hint(Hint.Resolve, "Off")
        .Root<Owned<MobileAppRoot>>(
            nameof(CreateRoot),
            kind: RootKinds.Internal | RootKinds.Partial | RootKinds.Method)
        .Bind<MobileAppRoot>().To<MobileAppRoot>()

        .RootArg<ILoggerFactory>("loggerFactory")
        .RootArg<Dispatcher>("uiDispatcher")
        .RootArg<IMobilePlatformServices>("platform")
        .Bind<ISessionProtector>().As(Singleton).To((IMobilePlatformServices p) => p.CreateSessionProtector())
        .Bind<ISystemMediaSessionService>().As(Singleton).To((IMobilePlatformServices p) => p.CreateSystemMediaSessionService())
        .Bind<IFolderPickerService>().As(Singleton).To((IMobilePlatformServices p) => p.CreateFolderPickerService())
        .Bind<ILocalMusicScanner>().As(Singleton).To((IMobilePlatformServices p) => p.CreateLocalMusicScanner())
        .Bind<ISessionPersistence>().As(Singleton).To<KugouSessionPersistence>()
        .Bind<CookieContainer>().As(Singleton).To<CookieContainer>()
        .Bind<IUiDispatcherService>().As(Singleton).To<UiDispatcherService>()
        .Bind<IUiPreferencesState>().As(Singleton).To<UiPreferencesState>()
        .Bind<IMessenger>().As(Singleton).To(_ => new WeakReferenceMessenger())
        .Bind<ILogger<TT>>().As(Singleton).To((ILoggerFactory loggerFactory) => loggerFactory.CreateLogger<TT>())

        .Bind<KgSessionManager>().As(Singleton).To<KgSessionManager>()
        .Bind<HttpClient>().As(Singleton).To((CookieContainer cookieContainer, KgSessionManager sessionManager, IMobilePlatformServices p) =>
            KgHttpClientFactory.CreateHttpClient(
                cookieContainer,
                sessionManager,
                p.IsHeadlessTest ? new OfflineHandler() : null))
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

        .Bind<IKugouToastManager, MobileToastManager>().As(Singleton).To<MobileToastManager>()
        .Bind<IKugouDialogManager, MobileDialogManager>().As(Singleton).To<MobileDialogManager>()
        .Bind<IHttpClientFactory>().As(Singleton).To((IMobilePlatformServices p) =>
            p.IsHeadlessTest ? (IHttpClientFactory)new OfflineHttpClientFactory() : new SimpleHttpClientFactory())
        .Bind<CustomDailyRecommendClient>().As(Singleton).To((IHttpClientFactory httpClientFactory) =>
            new CustomDailyRecommendClient(httpClientFactory))
        .Bind<LocalDailyRecommendService>().As(Singleton).To<LocalDailyRecommendService>()
        .Bind<ICreatePlaylistDialogService>().As(Singleton).To<MobileCreatePlaylistDialogService>()
        .Bind<IExternalPlaylistParser>().As(Singleton).To<ExternalPlaylistParser>()
        .Bind<IExternalPlaylistParseStrategy>().As(Singleton).To<NeteasePlaylistParseStrategy>()
        .Bind<IExternalPlaylistParseStrategy>("QQ").As(Singleton).To<QqMusicPlaylistParseStrategy>()
        .Bind<IExternalPlaylistImportService>().As(Singleton).To<ExternalPlaylistImportService>()
        .Bind<ILoginInitializationService>().As(Singleton).To<LoginInitializationService>()
        .Bind<IVipEntitlementService>().As(Singleton).To<VipEntitlementService>()
        .Bind<INetworkConnectivityService>().As(Singleton).To<NetworkConnectivityService>()

        .Bind<IMobileActionSheetService, MobileActionSheetService>().As(Singleton).To<MobileActionSheetService>()
        .Bind<INavigationService, MobileNavigationService>().As(Singleton).To<MobileNavigationService>()
        .Bind<ILoginDialogService>().As(Singleton).To<MobileLoginDialogService>()
        .Bind<IMainWindowService>().As(Singleton).To<MobileWindowService>()
        .Bind<ISongInteractionService, MobileSongInteractionService>().As(Singleton).To<MobileSongInteractionService>()
        .Bind<SongInteractionService>().As(Singleton).To<SongInteractionService>()
        .Bind<IJellyfinClient>().As(Singleton).To<JellyfinClient>()
        .Bind<ILocalMusicLibraryService>().As(Singleton).To<LocalMusicLibraryService>()
        .Bind<ILocalMusicSearchDialogService, ITrackPlaylistSearchDialogService>().As(Singleton).To<MobileLibrarySearchService>()
        .Bind<ILocalSingerMatchService, ILocalLyricMatchService>().As(Singleton).To<MobileMatchService>()
        .Bind<IAudioMatchDialogService>().As(Singleton).To<MobileAudioMatchDialogService>()
        .Bind<IAppUpdateService, MobileAppUpdateService>().As(Singleton).To<MobileAppUpdateService>()
        .Bind<ISingerViewModelFactory>().To<SingerViewModelFactory>()
        .Bind<IDiscoverTagViewModelFactory>().To<DiscoverTagViewModelFactory>()
        .Bind<IOnlineCollectionDetailViewModelFactory>().To<OnlineCollectionDetailViewModelFactory>()
        .Bind<UserCreatedPlaylistCacheService>().As(Singleton).To<UserCreatedPlaylistCacheService>()
        .Bind<DailyRecommendCacheService>().As(Singleton).To<DailyRecommendCacheService>()

        .Bind<PlaybackQueueManager>().As(Singleton).To<PlaybackQueueManager>()
        .Bind<PlaybackQueueCacheService>().As(Singleton).To<PlaybackQueueCacheService>()
        .Bind<LyricsService>().As(Singleton).To<LyricsService>()
        .Bind<FavoritePlaylistService>().As(Singleton).To<FavoritePlaylistService>()
        .Bind<CloudListeningSyncService>().As(Singleton).To<CloudListeningSyncService>()
        .Bind<PlaybackHistoryService>().As(Singleton).To<PlaybackHistoryService>()
        .Bind<PersonalFmUiOptions>().As(Singleton).To(_ => new PersonalFmUiOptions(EnableHeartbeatInMainFm: false))
        .Bind<PersonalFmService>().As(Singleton).To<PersonalFmService>()
        .Bind<PlaybackAudioEffectsService>().As(Singleton).To<PlaybackAudioEffectsService>()
        .Bind<PlaybackVisualizerService>().As(Singleton).To<PlaybackVisualizerService>()
        .Bind<IPlaybackSourceResolver>().As(Singleton).To<PlaybackSourceResolver>()
        .Bind<IPlaybackSourceRecoveryService>().As(Singleton).To<PlaybackSourceRecoveryService>()
        .Bind<IPlaybackCoordinator>().As(Singleton).To<PlaybackCoordinator>()
        .Bind<ITransitionAnalysisService>().As(Singleton).To<ManagedBassTransitionAnalysisService>()
        .Bind<PlayerViewModel>().As(Singleton).To<PlayerViewModel>()
        .Bind<IPlaybackCommands>().To((PlayerViewModel playerViewModel) => playerViewModel)

        .Bind<PlaybackSettingsService>().As(Singleton).To<PlaybackSettingsService>()
        .Bind<PageLoadOptions>().As(Singleton).To(_ => new PageLoadOptions { DeferInitialLoad = true })
        .Bind<LoginViewModel>().As(Singleton).To<LoginViewModel>()
        .Bind<SearchViewModel>().As(Singleton).To<SearchViewModel>()
        .Bind<UserCloudViewModel>().As(Singleton).To<UserCloudViewModel>()
        .Bind<NowPlayingViewModel>().As(Singleton).To<NowPlayingViewModel>()
        .Bind<DailyRecommendViewModel>().As(Singleton).To<DailyRecommendViewModel>()
        .Bind<HistoryViewModel>().As(Singleton).To<HistoryViewModel>()
        .Bind<DiscoverViewModel>().As(Singleton).To<DiscoverViewModel>()
        .Bind<LocalMusicLibraryViewModel>().As(Singleton).To<LocalMusicLibraryViewModel>()
        .Bind<MyPlaylistsViewModel>().As(Singleton).To<MyPlaylistsViewModel>()
        .Bind<EqSettingsViewModel>().As(Singleton).To<EqSettingsViewModel>()
        .Bind<RankViewModel>().As(Singleton).To<RankViewModel>()
        .Bind<MobileSettingsViewModel>().As(Singleton).To<MobileSettingsViewModel>()
        .Bind<MobileMultiPlatformDailyViewModel>().As(Singleton).To<MobileMultiPlatformDailyViewModel>()
        .Bind<MobileCustomDailySettingsViewModel>().As(Singleton).To<MobileCustomDailySettingsViewModel>()
        .Bind<MobileProfileViewModel>().As(Singleton).To<MobileProfileViewModel>()
        .Bind<MobileShellViewModel>().As(Singleton).To<MobileShellViewModel>();

    internal partial Owned<MobileAppRoot> CreateRoot(
        ILoggerFactory loggerFactory,
        Dispatcher uiDispatcher,
        IMobilePlatformServices platform);

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    private sealed class OfflineHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new OfflineHandler(), disposeHandler: true);
    }
}

public sealed record MobileAppRoot(
    MobileShellViewModel ShellViewModel,
    ISystemMediaSessionService MediaSession,
    INetworkConnectivityService Connectivity,
    ISingerViewModelFactory Singers,
    IDiscoverTagViewModelFactory Tags,
    IOnlineCollectionDetailViewModelFactory Collections);
