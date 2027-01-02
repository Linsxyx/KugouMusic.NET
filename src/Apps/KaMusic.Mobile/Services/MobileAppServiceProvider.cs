using System.Net;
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
using KaMusic.Mobile.ViewModels;
using KuGou.Net.Clients;
using KuGou.Net.ExternalPlaylists;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;
using Pure.DI;
using SimpleAudio;
using static Pure.DI.Lifetime;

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
        .Root<MobileHeadlessPlaybackRoot>(
            nameof(CreateHeadlessPlaybackRoot),
            kind: RootKinds.Internal | RootKinds.Partial | RootKinds.Method)
        .Bind<MobileHeadlessPlaybackRoot>().To<MobileHeadlessPlaybackRoot>()

        .RootArg<ILoggerFactory>("loggerFactory")
        .RootArg<Dispatcher>("uiDispatcher")
        .RootArg<IMobilePlatformServices>("platform")
        .Bind<ISystemMediaSessionService>().As(Singleton).To((IMobilePlatformServices p) => p.CreateSystemMediaSessionService())
        .Bind<IFolderPickerService>().As(Singleton).To((IMobilePlatformServices p) => p.CreateFolderPickerService())
        .Bind<IUiDispatcherService>().As(Singleton).To<UiDispatcherService>()
        .Bind<IUiPreferencesState>().As(Singleton).To<UiPreferencesState>()
        .Bind<IMessenger>().As(Singleton).To(_ => new WeakReferenceMessenger())
        .Bind<ILogger<TT>>().As(Singleton).To((ILoggerFactory loggerFactory) => loggerFactory.CreateLogger<TT>())

        .Bind<ICorePreferences>().As(Singleton).To<SettingsCorePreferences>()
        .Bind<KaMusicRuntime>().As(Singleton).To((
            ILoggerFactory loggerFactory,
            ICorePreferences preferences,
            IMobilePlatformServices p) => CreateRuntime(loggerFactory, preferences, p))
        .Bind<KgSessionManager>().To((KaMusicRuntime rt) => rt.SessionManager)
        .Bind<IHttpClientFactory>().To((KaMusicRuntime rt) => rt.HttpClientFactory)
        .Bind<LoginClient>().To((KaMusicRuntime rt) => rt.KuGou.Login)
        .Bind<RegisterClient>().To((KaMusicRuntime rt) => rt.KuGou.Device)
        .Bind<UserClient>().To((KaMusicRuntime rt) => rt.KuGou.User)
        .Bind<PlaylistClient>().To((KaMusicRuntime rt) => rt.KuGou.Playlist)
        .Bind<SearchClient>().To((KaMusicRuntime rt) => rt.KuGou.Search)
        .Bind<RecommendClient>().To((KaMusicRuntime rt) => rt.KuGou.Recommend)
        .Bind<RankClient>().To((KaMusicRuntime rt) => rt.KuGou.Rank)
        .Bind<ArtistClient>().To((KaMusicRuntime rt) => rt.KuGou.Artist)
        .Bind<AlbumClient>().To((KaMusicRuntime rt) => rt.KuGou.Album)
        .Bind<SongClient>().To((KaMusicRuntime rt) => rt.KuGou.Song)
        .Bind<CommentClient>().To((KaMusicRuntime rt) => rt.KuGou.Comment)
        .Bind<CustomDailyRecommendClient>().To((KaMusicRuntime rt) => rt.CustomDailyRecommend)
        .Bind<LocalDailyRecommendService>().To((KaMusicRuntime rt) => rt.LocalDailyRecommend)
        .Bind<DailyRecommendCacheService>().To((KaMusicRuntime rt) => rt.DailyRecommendCache)
        .Bind<IJellyfinClient>().To((KaMusicRuntime rt) => rt.Jellyfin)
        .Bind<ILocalMusicLibraryService>().To((KaMusicRuntime rt) => rt.LocalLibrary)
        .Bind<UserCreatedPlaylistCacheService>().To((KaMusicRuntime rt) => rt.CreatedPlaylistCache)
        .Bind<FavoriteLibraryService>().To((KaMusicRuntime rt) => rt.Favorites)
        .Bind<PersonalFmEngine>().To((KaMusicRuntime rt) => rt.PersonalFm)
        .Bind<CloudListeningSyncService>().As(Singleton).To((KaMusicRuntime rt, IMessenger messenger) =>
            CoreHistoryExtensions.AttachAuthStateMessenger(rt.CloudListeningSync, messenger))
        .Bind<PlaybackHistoryService>().To((KaMusicRuntime rt) => rt.PlaybackHistory)
        .Bind<IPlaybackCoordinator>().To((KaMusicRuntime rt) => rt.PlaybackCoordinator)
        .Bind<PlaybackEngine>().To((KaMusicRuntime rt) => rt.PlaybackEngine)
        .Bind<LyricOffsetStore>().To((KaMusicRuntime rt) => rt.LyricOffsets)
        .Bind<LyricsService>().As(Singleton).To((KaMusicRuntime rt, ILogger<LyricsService> logger) =>
            LyricsService.CreateWithRepository(rt.Lyrics, logger))

        .Bind<IKugouToastManager, MobileToastManager>().As(Singleton).To<MobileToastManager>()
        .Bind<IKugouDialogManager, MobileDialogManager>().As(Singleton).To<MobileDialogManager>()
        .Bind<ICreatePlaylistDialogService>().As(Singleton).To<MobileCreatePlaylistDialogService>()
        .Bind<IExternalPlaylistParser>().As(Singleton).To<ExternalPlaylistParser>()
        .Bind<IExternalPlaylistParseStrategy>().As(Singleton).To<NeteasePlaylistParseStrategy>()
        .Bind<IExternalPlaylistParseStrategy>("QQ").As(Singleton).To<QqMusicPlaylistParseStrategy>()
        .Bind<IExternalPlaylistImportService>().As(Singleton).To<ExternalPlaylistImportService>()
        .Bind<ILoginInitializationService>().As(Singleton).To<LoginInitializationService>()
        .Bind<INetworkConnectivityService>().As(Singleton).To<NetworkConnectivityService>()

        .Bind<IMobileActionSheetService, MobileActionSheetService>().As(Singleton).To<MobileActionSheetService>()
        .Bind<INavigationService, MobileNavigationService>().As(Singleton).To<MobileNavigationService>()
        .Bind<ILoginDialogService>().As(Singleton).To<MobileLoginDialogService>()
        .Bind<IMainWindowService>().As(Singleton).To<MobileWindowService>()
        .Bind<ISongInteractionService, MobileSongInteractionService>().As(Singleton).To<MobileSongInteractionService>()
        .Bind<SongInteractionService>().As(Singleton).To<SongInteractionService>()
        .Bind<ILocalMusicSearchDialogService, ITrackPlaylistSearchDialogService>().As(Singleton).To<MobileLibrarySearchService>()
        .Bind<ILocalSingerMatchService, ILocalLyricMatchService>().As(Singleton).To<MobileMatchService>()
        .Bind<IAudioMatchDialogService>().As(Singleton).To<MobileAudioMatchDialogService>()
        .Bind<IAppUpdateService, MobileAppUpdateService>().As(Singleton).To<MobileAppUpdateService>()
        .Bind<ISingerViewModelFactory>().To<SingerViewModelFactory>()
        .Bind<IDiscoverTagViewModelFactory>().To<DiscoverTagViewModelFactory>()
        .Bind<IOnlineCollectionDetailViewModelFactory>().To<OnlineCollectionDetailViewModelFactory>()

        .Bind<PlaybackQueueManager>().As(Singleton).To((PlaybackEngine engine) => new PlaybackQueueManager(engine.Queue))
        .Bind<FavoritePlaylistService>().As(Singleton).To<FavoritePlaylistService>()
        .Bind<PersonalFmUiOptions>().As(Singleton).To(_ => new PersonalFmUiOptions(EnableHeartbeatInMainFm: false))
        .Bind<PersonalFmService>().As(Singleton).To<PersonalFmService>()
        .Bind<PlaybackVisualizerService>().As(Singleton).To<PlaybackVisualizerService>()
        .Bind<PlayerViewModel>().As(Singleton).To<PlayerViewModel>()
        .Bind<IPlaybackCommands>().To((PlayerViewModel playerViewModel) => playerViewModel)

        .Bind<PlaybackSettingsService>().As(Singleton).To<PlaybackSettingsService>()
        .Bind<PageLoadOptions>().As(Singleton).To(_ => new PageLoadOptions { DeferInitialLoad = true })
        .Bind<LoginViewModel>().As(Singleton).To<LoginViewModel>()
        .Bind<SearchViewModel>().As(Singleton).To<SearchViewModel>()
        .Bind<UserCloudViewModel>().As(Singleton).To<UserCloudViewModel>()
        .Bind<NowPlayingViewModel>().As(Singleton).To<NowPlayingViewModel>()
        .Bind<SongCommentViewModel>().As(Singleton).To<SongCommentViewModel>()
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

    internal partial MobileHeadlessPlaybackRoot CreateHeadlessPlaybackRoot(
        ILoggerFactory loggerFactory,
        Dispatcher uiDispatcher,
        IMobilePlatformServices platform);

    private static KaMusicRuntime CreateRuntime(
        ILoggerFactory loggerFactory,
        ICorePreferences preferences,
        IMobilePlatformServices p) =>
        new(new KaMusicRuntimeOptions
        {
            Storage = CoreStorageContext.Default,
            Preferences = preferences,
            SessionProtector = p.CreateSessionProtector(),
            LocalMusicScanner = p.CreateLocalMusicScanner(),
            HttpClientFactory = p.IsHeadlessTest ? new OfflineHttpClientFactory() : null,
            KugouHttpMessageHandler = p.IsHeadlessTest ? new OfflineHandler() : null,
            LoggerFactory = loggerFactory,
            ClientName = ListeningClients.Mobile,
            PlaybackEngineOptions = PlaybackEngineOptions.CreateGuiDefault()
        });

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

public sealed record MobileHeadlessPlaybackRoot(
    KaMusicRuntime Runtime,
    PlayerViewModel Player,
    ISystemMediaSessionService MediaSession);

public sealed record MobileAppRoot(
    MobileShellViewModel ShellViewModel,
    ISystemMediaSessionService MediaSession,
    INetworkConnectivityService Connectivity,
    ISingerViewModelFactory Singers,
    IDiscoverTagViewModelFactory Tags,
    IOnlineCollectionDetailViewModelFactory Collections);
