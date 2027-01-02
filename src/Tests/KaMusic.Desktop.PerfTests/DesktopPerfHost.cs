using System.Diagnostics;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core;
using KaMusic.Core.Auth;
using KaMusic.Core.Library;
using KaMusic.Core.Playback;
using KaMusic.Core.Storage;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views;
using Microsoft.Extensions.Logging.Abstractions;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;

namespace KaMusic.Desktop.PerfTests;

/// <summary>
///     Full desktop MainWindow headless host wired with real Vela/Skia rendering, real SQLite storage,
///     real BoundedDiskCachedWebImageLoader (backed by synthetic offline PNGs), and zero external OS/network side effects.
/// </summary>
internal sealed class DesktopPerfHost : IDisposable
{
    private readonly string _tempRoot;
    private readonly SyntheticCoverStore _covers;
    private readonly OfflineHttpClientFactory _httpFactory;
    private readonly DesktopNetworkAccess _network;
    private readonly BoundedDiskCachedWebImageLoader _imageLoader;
    private readonly IAsyncImageLoader? _previousImageLoader;
    private readonly KaMusicRuntime _runtime;
    private readonly StartupConnectivityCoordinator _connectivityCoordinator;
    private readonly NoOpNetworkChangeMonitor _networkChangeMonitor;
    private readonly NoOpPlaybackCoordinator _playbackCoordinator;
    private readonly WeakReferenceMessenger _messenger;
    private readonly UiPreferencesState _uiPreferencesState;
    private readonly StubMainWindowService _mainWindowService;
    private readonly StubTaskbarLyricsService _taskbarLyricsService;
    private readonly StubSystemMediaSessionService _systemMediaSessionService;
    private readonly List<IDisposable> _disposables = [];

    public MainWindow Window { get; }
    public MainWindowViewModel MainVm { get; }
    public NavigationService Navigation { get; }
    public DailyRecommendViewModel DailyRecommend { get; }
    public HistoryViewModel History { get; }
    public LocalMusicLibraryViewModel LocalLibrary { get; }
    public DiscoverViewModel Discover { get; }
    public RankViewModel Rank { get; }
    public UserCloudViewModel UserCloud { get; }
    public MyPlaylistsViewModel MyPlaylists { get; }
    public SettingViewModel Settings { get; }
    public EqSettingsViewModel EqSettings { get; }
    public SearchViewModel Search { get; }
    public NowPlayingViewModel NowPlaying { get; }
    public PlayerViewModel Player { get; }
    public LyricsService Lyrics { get; }
    public SingerViewModelFactory SingerFactory { get; }
    public DiscoverTagViewModelFactory DiscoverTagFactory { get; }
    public OnlineCollectionDetailViewModelFactory CollectionDetailFactory { get; }
    public BoundedDiskCachedWebImageLoader ImageLoaderInstance => _imageLoader;
    public SyntheticCoverStore Covers => _covers;
    public double StartupFirstFrameMs { get; }

    public DesktopPerfHost(PlaybackBarMaterial bottomBarMaterial)
    {
        _tempRoot = Directory.CreateTempSubdirectory("kamusic-desktop-perf-").FullName;
        var dataDir = Path.Combine(_tempRoot, "data");
        var cacheDir = Path.Combine(_tempRoot, "cache");
        var coverDir = Path.Combine(_tempRoot, "covers");
        var fakeMusicRoot = Path.Combine(_tempRoot, "music");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(fakeMusicRoot);

        // 1. Isolate storage & settings before touching SQLite or ViewModels.
        CoreStorageContext.Default.CloseAllPools();
        AppStoragePaths.Configure(dataDir, cacheDir);
        SettingsManager.ConfigureProtector(new PassThroughSessionProtector());
        SettingsManager.Load();
        SettingsManager.Settings.BottomPlaybackBarMaterial = bottomBarMaterial;
        SettingsManager.Settings.AutoCheckUpdate = false;
        SettingsManager.Settings.AutoPlayOnStartup = false;
        SettingsManager.Settings.NowPlayingThemePreset = NowPlayingThemePreset.Standard;
        SettingsManager.Settings.FoliaVisualizerBackgroundMode = FoliaVisualizerBackgroundMode.BlurredCover;
        SettingsManager.Settings.UiScale = UiScale.Min;
        SettingsManager.Save();

        // 2. Generate deterministic synthetic PNGs & seed real SQLite databases.
        _covers = new SyntheticCoverStore(coverDir);
        DesktopPerfSeeder.SeedSqlite(CoreStorageContext.Default, _covers, fakeMusicRoot);

        // 3. Configure production BoundedDiskCachedWebImageLoader backed by offline synthetic PNG handler.
        _httpFactory = new OfflineHttpClientFactory(_covers);
        _previousImageLoader = ImageLoader.AsyncImageLoader;
        _imageLoader = new BoundedDiskCachedWebImageLoader(
            Path.Combine(cacheDir, "image-cache"),
            TimeSpan.FromDays(7),
            httpClient: _httpFactory.CreateClient(nameof(BoundedDiskCachedWebImageLoader)),
            canDownload: () => true,
            maxMemoryEntries: 200,
            maxMemoryBytes: 32L * 1024 * 1024,
            maxDiskBytes: 256L * 1024 * 1024);
        ImageLoader.AsyncImageLoader = _imageLoader;

        // 4. Construct core runtime & ViewModels cleanly with zero hardware/network side effects.
        _network = new DesktopNetworkAccess();
        _network.SetOnline(false);
        _playbackCoordinator = new NoOpPlaybackCoordinator();
        _messenger = new WeakReferenceMessenger();
        var uiDispatcher = new UiDispatcherService(Dispatcher.UIThread);
        _uiPreferencesState = new UiPreferencesState();
        var loggerFactory = NullLoggerFactory.Instance;

        _runtime = new KaMusicRuntime(new KaMusicRuntimeOptions
        {
            Storage = CoreStorageContext.Default,
            Preferences = new SettingsCorePreferences(),
            SessionProtector = new PassThroughSessionProtector(),
            HttpClientFactory = _httpFactory,
            KugouHttpMessageHandler = new SyntheticCoverHttpHandler(_covers),
            LocalMusicScanner = new StubLocalMusicScanner(),
            LoggerFactory = loggerFactory,
            ClientName = KugouPlayer.ListeningHistory.ListeningClients.Desktop,
            PlaybackCoordinator = _playbackCoordinator,
            PlaybackEngineOptions = PlaybackEngineOptions.CreateGuiDefault()
        });

        Navigation = new NavigationService();
        var toastManager = new KugouToastManager();
        var dialogManager = new KugouDialogManager();
        _mainWindowService = new StubMainWindowService();
        _taskbarLyricsService = new StubTaskbarLyricsService();
        _systemMediaSessionService = new StubSystemMediaSessionService();
        _networkChangeMonitor = new NoOpNetworkChangeMonitor();
        _connectivityCoordinator = StartupConnectivityCoordinator.CreateForTesting(
            new OfflineNetworkConnectivityService(),
            _networkChangeMonitor,
            NullLogger<StartupConnectivityCoordinator>.Instance,
            probeTimeout: TimeSpan.FromMilliseconds(50),
            networkEventDebounce: TimeSpan.Zero,
            network: _network);

        var queueManager = new PlaybackQueueManager(_runtime.PlaybackEngine.Queue);
        var favoriteService = new FavoritePlaylistService(_runtime.Favorites, toastManager, dialogManager, uiDispatcher);
        var personalFmService = new PersonalFmService(_runtime.PersonalFm);
        var visualizerService = new PlaybackVisualizerService();
        Lyrics = LyricsService.CreateWithRepository(_runtime.Lyrics, NullLogger<LyricsService>.Instance);

        Player = new PlayerViewModel(
            _runtime.PlaybackEngine,
            toastManager,
            NullLogger<PlayerViewModel>.Instance,
            queueManager,
            Lyrics,
            favoriteService,
            personalFmService,
            visualizerService,
            _systemMediaSessionService);
        _disposables.Add(Player);

        SingerFactory = new SingerViewModelFactory(
            _runtime.KuGou.Artist,
            _runtime.KuGou.Album,
            _runtime.KuGou.Playlist,
            toastManager,
            _messenger,
            NullLogger<SingerViewModel>.Instance);

        DiscoverTagFactory = new DiscoverTagViewModelFactory(
            _runtime.KuGou.Playlist,
            _runtime.KuGou.Recommend,
            Navigation,
            toastManager,
            _messenger,
            NullLogger<DiscoverTagViewModel>.Instance);

        CollectionDetailFactory = new OnlineCollectionDetailViewModelFactory(
            _runtime.KuGou.Playlist,
            _runtime.KuGou.Album,
            Navigation,
            _messenger,
            toastManager,
            NullLogger<OnlineCollectionDetailViewModel>.Instance);

        var songInteractions = new SongInteractionService(
            favoriteService,
            Player,
            SingerFactory,
            CollectionDetailFactory,
            Navigation,
            _runtime.KuGou.Search,
            new StubLocalSingerMatchService(),
            new StubLocalLyricMatchService(),
            Lyrics,
            toastManager);

        var pageLoadOptions = new PageLoadOptions
        {
            DeferDiscoveryLoad = true,
            DeferOnlinePlaylistsLoad = true
        };

        var loginVm = new LoginViewModel(
            _runtime.KuGou.Login,
            _runtime.KuGou.Device,
            _messenger,
            NullLogger<LoginViewModel>.Instance);

        Search = new SearchViewModel(
            _runtime.KuGou.Search,
            CollectionDetailFactory,
            Navigation,
            Player,
            songInteractions,
            NullLogger<SearchViewModel>.Instance);

        UserCloud = new UserCloudViewModel(
            _runtime.KuGou.User,
            toastManager,
            NullLogger<UserCloudViewModel>.Instance);

        EqSettings = new EqSettingsViewModel(Player, Navigation);

        var desktopLyricService = new StubDesktopLyricWindowService();
        Settings = new SettingViewModel(
            Player,
            _runtime.KuGou.User,
            _runtime.KuGou.Login,
            dialogManager,
            EqSettings,
            _runtime.SessionManager,
            new StubGlobalShortcutService(),
            new StubGitHubReleaseService(),
            new StubFolderPickerService(),
            _uiPreferencesState,
            _mainWindowService,
            _messenger,
            _taskbarLyricsService,
            new StubAsioOutputService(),
            desktopLyricService,
            Navigation,
            _runtime.CloudListeningSync,
            _runtime.CustomDailyRecommend,
            _runtime.LocalDailyRecommend,
            toastManager);

        NowPlaying = new NowPlayingViewModel(
            Player,
            _runtime.KuGou.Artist,
            NullLogger<NowPlayingViewModel>.Instance,
            _uiPreferencesState,
            _mainWindowService,
            songInteractions);
        _disposables.Add(NowPlaying);

        DailyRecommend = new DailyRecommendViewModel(
            _runtime.KuGou.Recommend,
            _runtime.CustomDailyRecommend,
            _runtime.LocalDailyRecommend,
            _runtime.DailyRecommendCache,
            _messenger,
            Player,
            songInteractions,
            _runtime.SessionManager,
            toastManager,
            new PersonalFmUiOptions(EnableHeartbeatInMainFm: true),
            NullLogger<DailyRecommendViewModel>.Instance);
        _disposables.Add(DailyRecommend);

        History = new HistoryViewModel(
            _runtime.PlaybackHistory,
            _runtime.CloudListeningSync,
            Player,
            songInteractions,
            toastManager,
            NullLogger<HistoryViewModel>.Instance);

        Rank = new RankViewModel(
            _runtime.KuGou.Rank,
            Navigation,
            toastManager,
            NullLogger<RankViewModel>.Instance,
            pageLoadOptions);

        Discover = new DiscoverViewModel(
            _runtime.KuGou.Playlist,
            _runtime.KuGou.Recommend,
            _runtime.KuGou.Rank,
            Rank,
            DiscoverTagFactory,
            Navigation,
            Player,
            toastManager,
            _messenger,
            NullLogger<DiscoverViewModel>.Instance,
            pageLoadOptions);

        LocalLibrary = new LocalMusicLibraryViewModel(
            new StubCreatePlaylistDialogService(),
            new StubFolderPickerService(),
            _runtime.Jellyfin,
            _runtime.LocalLibrary,
            new StubLocalMusicSearchDialogService(),
            Player,
            new StubTrackPlaylistSearchDialogService(),
            toastManager,
            dialogManager,
            NullLogger<LocalMusicLibraryViewModel>.Instance,
            pageLoadOptions);

        MyPlaylists = new MyPlaylistsViewModel(
            _runtime.KuGou.User,
            _runtime.KuGou.Playlist,
            _runtime.KuGou.Album,
            favoriteService,
            _runtime.CreatedPlaylistCache,
            toastManager,
            dialogManager,
            new StubCreatePlaylistDialogService(),
            new StubExternalPlaylistImportService(),
            Navigation,
            _messenger,
            NullLogger<MyPlaylistsViewModel>.Instance,
            pageLoadOptions);
        _disposables.Add(MyPlaylists);

        MainVm = new MainWindowViewModel(
            toastManager,
            Player,
            dialogManager,
            _runtime.SessionManager,
            songInteractions,
            new StubAppUpdateService(),
            new StubAudioMatchDialogService(),
            desktopLyricService,
            _taskbarLyricsService,
            new StubLoginDialogService(),
            new StubLoginInitializationService(),
            _mainWindowService,
            _messenger,
            _uiPreferencesState,
            _runtime.VipEntitlement,
            new OfflineNetworkConnectivityService(),
            _connectivityCoordinator,
            Navigation,
            NowPlaying,
            loginVm,
            Search,
            UserCloud,
            Settings,
            DailyRecommend,
            History,
            Discover,
            LocalLibrary,
            MyPlaylists,
            NullLogger<MainWindowViewModel>.Instance);
        _disposables.Add(MainVm);

        MainVm.BottomPlaybackBarMaterial = (VelaSurfaceMaterial)bottomBarMaterial;

        // Seed all online ViewModels right before MainWindow shows so first frame renders full real content.
        DesktopPerfSeeder.SeedOnlineViewModels(
            MainVm, DailyRecommend, Discover, Rank, UserCloud, MyPlaylists, Search, Player, Lyrics, _covers);

        // 5. Measure MainWindow creation, show, layout, and first full Skia frame.
        var t0 = Stopwatch.GetTimestamp();
        Window = new MainWindow
        {
            Width = 1160,
            Height = 760,
            DataContext = MainVm
        };
        _mainWindowService.MainWindow = Window;
        Window.Show();
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
        using (var firstFrame = Window.GetLastRenderedFrame())
        {
            _ = firstFrame?.PixelSize;
        }

        StartupFirstFrameMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        // Wait briefly for offline startup probe & initial async SQLite/image loads to settle cleanly.
        SettleAsyncTasks(120);
        // Ensure we start tests on DailyRecommend (offline startup may have auto-routed to LocalLibrary).
        Navigation.NavigateRoot(DailyRecommend);
        PumpFrame();
    }

    public FrameSample PumpFrame()
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var t0 = Stopwatch.GetTimestamp();
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
        var t1 = Stopwatch.GetTimestamp();
        // Advance exactly one compositor/Skia frame (CaptureRenderedFrame in Avalonia 12 runs up to 31 settle ticks).
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
        using (var frame = Window.GetLastRenderedFrame())
        {
            _ = frame?.PixelSize;
        }

        var t2 = Stopwatch.GetTimestamp();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();

        return new FrameSample(
            Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds,
            Math.Max(0, allocAfter - allocBefore));
    }

    public void SettleAsyncTasks(int milliseconds = 120)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(milliseconds * (Stopwatch.Frequency / 1000.0));
        while (Stopwatch.GetTimestamp() < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    public ScenarioMetrics MeasureActionFrames(
        string category,
        string name,
        string notes,
        Action<int> stepAction,
        int frames,
        int warmupFrames = 0)
    {
        for (var w = 0; w < warmupFrames; w++)
        {
            stepAction(w);
            PumpFrame();
        }

        var g0 = GC.CollectionCount(0);
        var g1 = GC.CollectionCount(1);
        var g2 = GC.CollectionCount(2);

        var samples = new List<FrameSample>(frames);
        for (var i = 0; i < frames; i++)
        {
            stepAction(i);
            samples.Add(PumpFrame());
        }

        return PerfReportBuilder.Summarize(
            category,
            name,
            notes,
            samples,
            GC.CollectionCount(0) - g0,
            GC.CollectionCount(1) - g1,
            GC.CollectionCount(2) - g2,
            _imageLoader);
    }

    public ScenarioMetrics MeasurePageSwitch(
        string category,
        string name,
        Action navigateAction,
        int settleFrames = 3,
        string notes = "")
    {
        var g0 = GC.CollectionCount(0);
        var g1 = GC.CollectionCount(1);
        var g2 = GC.CollectionCount(2);

        var samples = new List<FrameSample>(settleFrames);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var t0 = Stopwatch.GetTimestamp();
        navigateAction();
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
        var t1 = Stopwatch.GetTimestamp();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
        using (var frame = Window.GetLastRenderedFrame())
        {
            _ = frame?.PixelSize;
        }

        var t2 = Stopwatch.GetTimestamp();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        samples.Add(new FrameSample(
            Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds,
            Math.Max(0, allocAfter - allocBefore)));

        for (var i = 1; i < settleFrames; i++)
            samples.Add(PumpFrame());

        return PerfReportBuilder.Summarize(
            category,
            name,
            notes,
            samples,
            GC.CollectionCount(0) - g0,
            GC.CollectionCount(1) - g1,
            GC.CollectionCount(2) - g2,
            _imageLoader);
    }

    public ScrollViewer? FindActivePageScrollViewer(Func<ScrollViewer, bool>? predicate = null)
    {
        // Search inside AppNav's active content presenter first so sidebar ScrollViewers are excluded.
        var nav = Window.FindControl<VelaNavigationView>("AppNav");
        Visual searchRoot = nav ?? (Visual)Window;
        var sidebarPanel = Window.FindControl<Control>("PlaylistsSectionPanel");

        ScrollViewer? best = null;
        double bestExtent = -1;

        foreach (var sv in searchRoot.GetVisualDescendants().OfType<ScrollViewer>())
        {
            if (!sv.IsEffectivelyVisible || sv.Bounds.Width < 120 || sv.Bounds.Height < 120)
                continue;

            if (sv.Name == "PART_ItemsScroller")
                continue;

            if (sidebarPanel is not null && sv.GetVisualAncestors().Any(a => ReferenceEquals(a, sidebarPanel)))
                continue;

            if (predicate is not null && !predicate(sv))
                continue;

            var maxY = sv.Extent.Height - sv.Viewport.Height;
            if (maxY > bestExtent)
            {
                bestExtent = maxY;
                best = sv;
            }
        }

        return best;
    }

    public int GetPageDeckChildCount()
    {
        var deck = Window.GetVisualDescendants().OfType<VelaPageDeck>().FirstOrDefault();
        return deck?.Children.Count ?? -1;
    }

    public ScenarioMetrics MeasureHorizontalScroll(
        string category,
        string name,
        ScrollViewer? scrollViewer,
        int frames = 40,
        double stepPx = 180,
        int warmupFrames = 4)
    {
        if (scrollViewer is null)
        {
            return PerfReportBuilder.Summarize(
                category, name, "ScrollViewer not found", [], 0, 0, 0, _imageLoader);
        }

        scrollViewer.Offset = new Vector(0, 0);
        PumpFrame();

        var maxOffset = Math.Max(0, scrollViewer.Extent.Width - scrollViewer.Viewport.Width);
        if (maxOffset < 10)
        {
            return PerfReportBuilder.Summarize(
                category,
                name,
                $"Non-scrollable H (extentW={scrollViewer.Extent.Width:F0}, vpW={scrollViewer.Viewport.Width:F0})",
                [PumpFrame()],
                0, 0, 0, _imageLoader);
        }

        SettleAsyncTasks(100);
        var x = 0.0;
        var dir = 1.0;

        void Step(int _)
        {
            x += dir * stepPx;
            if (x >= maxOffset)
            {
                x = maxOffset;
                dir = -1.0;
            }
            else if (x <= 0)
            {
                x = 0;
                dir = 1.0;
            }

            scrollViewer.Offset = new Vector(x, 0);
        }

        var metrics = MeasureActionFrames(
            category,
            name,
            $"extentW={scrollViewer.Extent.Width:F0}px vpW={scrollViewer.Viewport.Width:F0}px",
            Step,
            frames,
            warmupFrames);

        scrollViewer.Offset = new Vector(0, 0);
        PumpFrame();
        return metrics;
    }

    public ScenarioMetrics MeasureScroll(
        string category,
        string name,
        ScrollViewer? scrollViewer,
        int frames = 60,
        double stepPx = 140,
        int warmupFrames = 4)
    {
        if (scrollViewer is null)
        {
            return PerfReportBuilder.Summarize(
                category, name, "ScrollViewer not found", [], 0, 0, 0, _imageLoader);
        }

        scrollViewer.Offset = new Vector(0, 0);
        PumpFrame();

        var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        if (maxOffset < 10)
        {
            return PerfReportBuilder.Summarize(
                category,
                name,
                $"Non-scrollable (extent={scrollViewer.Extent.Height:F0}, vp={scrollViewer.Viewport.Height:F0})",
                [PumpFrame()],
                0, 0, 0, _imageLoader);
        }

        // Warm up initial viewport + cover decoding before steady-state scroll sampling.
        SettleAsyncTasks(100);
        var y = 0.0;
        var dir = 1.0;

        void Step(int _)
        {
            y += dir * stepPx;
            if (y >= maxOffset)
            {
                y = maxOffset;
                dir = -1.0;
            }
            else if (y <= 0)
            {
                y = 0;
                dir = 1.0;
            }

            scrollViewer.Offset = new Vector(0, y);
        }

        var metrics = MeasureActionFrames(
            category,
            name,
            $"extent={scrollViewer.Extent.Height:F0}px vp={scrollViewer.Viewport.Height:F0}px",
            Step,
            frames,
            warmupFrames);

        scrollViewer.Offset = new Vector(0, 0);
        PumpFrame();
        return metrics;
    }

    public void Dispose()
    {
        try
        {
            Window.CanClose = true;
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
        }
        catch
        {
            // Best-effort headless window teardown.
        }

        foreach (var d in _disposables)
        {
            try { d.Dispose(); } catch { }
        }

        _connectivityCoordinator.Dispose();
        _networkChangeMonitor.Dispose();
        _runtime.Dispose();
        _playbackCoordinator.Dispose();
        _network.Dispose();
        _systemMediaSessionService.Dispose();
        _taskbarLyricsService.Dispose();

        if (_previousImageLoader is not null)
            ImageLoader.AsyncImageLoader = _previousImageLoader;
        _imageLoader.Dispose();
        _httpFactory.Dispose();

        SettingsManager.FlushPendingSave();
        CoreStorageContext.Default.CloseAllPools();

        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Temp cleanup is best-effort.
        }
    }
}
