using System.Diagnostics;
using System.Net;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using KaMusic.Core;
using KaMusic.Core.Playback;
using KaMusic.Core.Storage;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KuGou.Net.Infrastructure.Http;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Pure.DI;
using Serilog;
using Serilog.Extensions.Logging;
using SimpleAudio;

namespace KaMusic.Mobile;

public partial class MobileApp : Application
{
    private static IMobilePlatformServices _platform = new DefaultMobilePlatformServices();
    private MobileAppServiceProvider? _provider;
    private Owned<MobileAppRoot>? _owned;
    private SerilogLoggerFactory? _logging;
    private HttpClient? _images;
    private BoundedDiskCachedWebImageLoader? _loader;
    private IActivatableLifetime? _activatableLifetime;
    private bool _platformLifecycleHooked;
    private bool _isAppInBackground;
    private bool _isScreenInteractive = true;
    private bool _audioStarted;
    private bool _playbackCoreInitialized;
    private bool _startupScheduled;
    private bool _themeChangedHooked;
    private long _startupTimestamp;

    internal bool IsUiRootInitialized => _owned is not null;

    private const int MobileImageMaxMemoryEntries = 96;
    private const long MobileImageMaxMemoryBytes = 16L * 1024 * 1024;
    private const long MobileImageMaxDiskBytes = 256L * 1024 * 1024;
    private const int MobileImageMaxDecodedCoverEntries = 64;
    private const long MobileImageMaxDecodedCoverBytes = 24L * 1024 * 1024;

    public static void ConfigurePlatform(IMobilePlatformServices platform) =>
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IActivityApplicationLifetime activity)
        {
            // Android may start the Application purely for a headless widget/service action
            // with no Activity mounted; avoid constructing the full 18+ UI ViewModels graph
            // until CreateMainView() or playback activation actually needs it.
            activity.MainViewFactory = CreateMainView;
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            single.MainView = CreateMainView();
        }
        else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = CreateDesktopWindow(CreateMainView());
            desktop.Exit += (_, _) => Shutdown();
        }
        else
        {
            EnsureRootInitialized();
        }
        AttachActivatableLifetime();
        base.OnFrameworkInitializationCompleted();
    }

    protected virtual Window CreateDesktopWindow(MobileMainView view) =>
        new() { Content = view, Width = 393, Height = 852, Title = "KaMusic" };

    private void EnsureEnvironmentInitialized()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_logging is not null)
            return;

        _startupTimestamp = Stopwatch.GetTimestamp();
        AppStoragePaths.Configure(_platform.DataDirectory, _platform.CacheDirectory);
        Directory.CreateDirectory(AppStoragePaths.DataDirectory);
        Directory.CreateDirectory(AppStoragePaths.CacheDirectory);
        var log = new LoggerConfiguration().MinimumLevel.Information();
        if (!_platform.IsHeadlessTest)
            log.WriteTo.Async(s => s.Console().WriteTo.Debug().WriteTo.File(
                Path.Combine(AppStoragePaths.CacheDirectory, "logs", "mobile-.log"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7));
        Log.Logger = log.CreateLogger();
        _logging = new SerilogLoggerFactory(Log.Logger);

        SettingsManager.ConfigureProtector(_platform.CreateSessionProtector());
        SettingsManager.Load();
        RequestedThemeVariant = SettingsManager.Settings.AppTheme switch
        {
            AppSettings.ThemeDark => ThemeVariant.Dark,
            AppSettings.ThemeLight => ThemeVariant.Light,
            _ => ThemeVariant.Default
        };
        if (!_themeChangedHooked)
        {
            ActualThemeVariantChanged += OnThemeChanged;
            _themeChangedHooked = true;
        }
        AttachPlatformLifecycle();
    }

    // The application outlives individual Android activities. No visual belongs to this root.
    public MobileAppRoot EnsureRootInitialized()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_owned is { } existing)
            return existing.Value;

        try
        {
            EnsureEnvironmentInitialized();

            _images = new HttpClient(KgPrimaryHandler.Create());
            _loader = new BoundedDiskCachedWebImageLoader(
                BoundedDiskCachedWebImageLoader.DefaultCacheDirectory,
                TimeSpan.FromDays(7),
                _images,
                maxMemoryEntries: MobileImageMaxMemoryEntries,
                maxMemoryBytes: MobileImageMaxMemoryBytes,
                maxDiskBytes: MobileImageMaxDiskBytes,
                maxDecodedCoverEntries: MobileImageMaxDecodedCoverEntries,
                maxDecodedCoverBytes: MobileImageMaxDecodedCoverBytes);
            var previous = ImageLoader.AsyncImageLoader;
            ImageLoader.AsyncImageLoader = _loader;
            previous.Dispose();

            _provider = new MobileAppServiceProvider();
            var owned = _provider.CreateRoot(_logging!, Dispatcher.UIThread, _platform);
            _owned = owned;
            var root = owned.Value;
            root.ShellViewModel.Navigation.CurrentPageChanged += OnPageChanged;
            SyncBackgroundExecutionState();
            Log.Information("移动端服务初始化完成，耗时 {Elapsed} ms", Stopwatch.GetElapsedTime(_startupTimestamp).TotalMilliseconds);
            return root;
        }
        catch
        {
            Shutdown();
            throw;
        }
    }

    public MobileMainView CreateMainView() =>
        new() { DataContext = EnsureRootInitialized().ShellViewModel };

    public async Task<bool> EnsureHeadlessPlaybackReadyAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(EnsureHeadlessPlaybackReadyAsync);

        var root = EnsureRootInitialized();
        EnsureHeadlessBackgroundState();
        EnsurePlaybackCoreInitialized(root, headless: true);
        await root.ShellViewModel.EnsurePlaybackReadyAsync();
        return root.ShellViewModel.Player.DisplayedPlayingSong != null;
    }

    public async Task<bool> TryStartWidgetFallbackPlaybackAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(TryStartWidgetFallbackPlaybackAsync);

        var root = EnsureRootInitialized();
        EnsureHeadlessBackgroundState();
        EnsurePlaybackCoreInitialized(root, headless: true);
        var shell = root.ShellViewModel;
        await shell.EnsurePlaybackReadyAsync();

        if (shell.Player.DisplayedPlayingSong != null)
            return true;

        try
        {
            if (shell.DailyRecommend.Songs.Count == 0)
                await shell.EnsureDailyRecommendLoadedAsync();

            if (shell.DailyRecommend.Songs.Count > 0)
            {
                await shell.Player.PlaySongAsync(shell.DailyRecommend.Songs[0], shell.DailyRecommend.Songs);
                if (shell.Player.IsPlayingAudio)
                    return true;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "小组件后台兜底加载每日推荐失败");
        }

        try
        {
            var recent = await shell.Profile.GetRecentSongsAsync();
            if (recent.Length > 0)
            {
                await shell.Player.PlaySongAsync(recent[0], recent);
                if (shell.Player.IsPlayingAudio)
                    return true;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "小组件后台兜底加载最近播放失败");
        }

        return false;
    }

    public async Task<int> CyclePlayModeHeadlessAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(CyclePlayModeHeadlessAsync);

        if (_owned is null)
        {
            EnsureEnvironmentInitialized();
            EnsureHeadlessBackgroundState();
            var nextMode = SettingsManager.Settings.PlaybackMode switch
            {
                PlayMode.Normal => PlayMode.Shuffle,
                PlayMode.Shuffle => PlayMode.RepeatOne,
                _ => PlayMode.Normal
            };
            SettingsManager.Settings.PlaybackMode = nextMode;
            SettingsManager.Save();
            return nextMode == PlayMode.RepeatOne ? 2 : nextMode == PlayMode.Shuffle ? 1 : 0;
        }

        var root = EnsureRootInitialized();
        EnsureHeadlessBackgroundState();
        var shell = root.ShellViewModel;
        await shell.EnsurePlaybackReadyAsync();
        shell.Player.CyclePlayModeCommand.Execute(null);
        return shell.Player.IsRepeatOneMode ? 2 : shell.Player.IsShuffleMode ? 1 : 0;
    }

    public async Task<bool?> ToggleFavoriteHeadlessAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(ToggleFavoriteHeadlessAsync);

        if (_owned is null)
            return await ToggleFavoriteWithoutUiGraphAsync();

        var root = EnsureRootInitialized();
        EnsureHeadlessBackgroundState();
        var shell = root.ShellViewModel;
        await shell.EnsurePlaybackReadyAsync();
        if (shell.Player.CurrentPlayingSong is not { } song || string.IsNullOrWhiteSpace(song.Hash))
            return null;

        await shell.EnsureAccountInitializedAsync();
        if (shell.Player.ToggleLikeCommand.CanExecute(null))
            await shell.Player.ToggleLikeCommand.ExecuteAsync(null);
        return shell.Player.IsLiked;
    }

    private async Task<bool?> ToggleFavoriteWithoutUiGraphAsync()
    {
        EnsureEnvironmentInitialized();
        EnsureHeadlessBackgroundState();

        using var runtime = CreateHeadlessCoreRuntime();
        var snapshot = runtime.QueueCacheStore.Load();
        if (snapshot is null || snapshot.Tracks.Count == 0)
            return null;

        var currentIndex = PlaybackQueueCacheStore.ResolveCurrentIndex(
            snapshot.Tracks,
            snapshot.CurrentTrackKey,
            snapshot.CurrentIndex);
        if (currentIndex < 0 || currentIndex >= snapshot.Tracks.Count)
            return null;

        var track = snapshot.Tracks[currentIndex];
        if (string.IsNullOrWhiteSpace(track.Hash) ||
            string.IsNullOrEmpty(runtime.SessionManager.Session.Token))
            return null;

        await runtime.Favorites.EnsureLikeListLoadedAsync();
        var currentLiked = runtime.Favorites.IsLiked(track.Hash);
        return await runtime.Favorites.ToggleLikeAsync(track, currentLiked);
    }

    private KaMusicRuntime CreateHeadlessCoreRuntime() =>
        new(new KaMusicRuntimeOptions
        {
            Storage = CoreStorageContext.Default,
            Preferences = new SettingsCorePreferences(),
            SessionProtector = _platform.CreateSessionProtector(),
            LocalMusicScanner = _platform.CreateLocalMusicScanner(),
            HttpClientFactory = _platform.IsHeadlessTest ? new HeadlessOfflineHttpClientFactory() : null,
            KugouHttpMessageHandler = _platform.IsHeadlessTest ? new HeadlessOfflineHandler() : null,
            LoggerFactory = _logging,
            ClientName = ListeningClients.Mobile
        });

    private sealed class HeadlessOfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    private sealed class HeadlessOfflineHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new HeadlessOfflineHandler(), disposeHandler: true);
    }

    private void EnsureHeadlessBackgroundState()
    {
        if (_platform.IsForegroundHostActive || _isAppInBackground)
            return;

        _isAppInBackground = true;
        SyncBackgroundExecutionState();
        _platform.OnAppBackgroundStateChanged(true);
    }

    private void EnsurePlaybackCoreInitialized(MobileAppRoot root, bool headless = false)
    {
        if (_playbackCoreInitialized)
            return;

        _playbackCoreInitialized = true;
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (!_platform.IsHeadlessTest && _platform.IsAudioEnabled && !_audioStarted)
            {
                _platform.InitializeAudioEngine();
                _audioStarted = true;
            }
            root.MediaSession.Initialize(null, root.ShellViewModel.Player);
        }
        catch (Exception error)
        {
            Log.Error(error, "移动端音频或媒体会话初始化失败");
            root.ShellViewModel.ToastManager.CreateToast().WithTitle("音频初始化失败，播放可能受限")
                .Dismiss().After(TimeSpan.FromSeconds(4)).Queue();
        }
        if (headless)
        {
            Log.Information("移动端后台小组件音频及媒体会话初始化 {AudioMs} ms",
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        else
        {
            Log.Information("移动端主视图加载 {ViewMs} ms，音频及媒体会话初始化 {AudioMs} ms",
                Stopwatch.GetElapsedTime(_startupTimestamp, start).TotalMilliseconds,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    internal void OnMainViewAttached(MobileShellViewModel shell)
    {
        if (_startupScheduled || _owned?.Value is not { } root || root.ShellViewModel != shell)
            return;

        // A recreated Activity reuses the running player. Let the first layout run before
        // opening the audio device, but initialize it ahead of queued user input.
        _startupScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_owned?.Value, root))
                return;

            EnsurePlaybackCoreInitialized(root);
            _ = shell.InitializeAsync();
        }, DispatcherPriority.Loaded);
    }

    // The player and immersive headers keep a dark scrim in both themes.
    public void SyncSystemBars() => _platform.SyncSystemBars(
        ActualThemeVariant == ThemeVariant.Dark || _owned?.Value.ShellViewModel is
            { IsNowPlayingExpanded: true } or { Navigation.IsImmersive: true });

    private void OnThemeChanged(object? sender, EventArgs e) => SyncSystemBars();
    private void OnPageChanged(PageViewModelBase? page) => SyncSystemBars();

    private void AttachActivatableLifetime()
    {
        DetachActivatableLifetime();
        _activatableLifetime = this.TryGetFeature<IActivatableLifetime>();
        if (_activatableLifetime is not null)
        {
            _activatableLifetime.Activated += OnLifetimeActivated;
            _activatableLifetime.Deactivated += OnLifetimeDeactivated;
        }
    }

    private void DetachActivatableLifetime()
    {
        if (_activatableLifetime is not null)
        {
            _activatableLifetime.Activated -= OnLifetimeActivated;
            _activatableLifetime.Deactivated -= OnLifetimeDeactivated;
            _activatableLifetime = null;
        }
    }

    private void AttachPlatformLifecycle()
    {
        if (_platformLifecycleHooked)
            return;

        _platformLifecycleHooked = true;
        _isScreenInteractive = _platform.IsScreenInteractive;
        _platform.ScreenInteractiveChanged += OnScreenInteractiveChanged;
        _platform.FloatingLyricsStateChanged += OnFloatingLyricsStateChanged;
        _platform.HomeScreenWidgetStateChanged += OnHomeScreenWidgetStateChanged;
    }

    private void DetachPlatformLifecycle()
    {
        if (!_platformLifecycleHooked)
            return;

        _platformLifecycleHooked = false;
        _platform.ScreenInteractiveChanged -= OnScreenInteractiveChanged;
        _platform.FloatingLyricsStateChanged -= OnFloatingLyricsStateChanged;
        _platform.HomeScreenWidgetStateChanged -= OnHomeScreenWidgetStateChanged;
    }

    private void OnLifetimeActivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind == ActivationKind.Background)
            SetPlatformBackgroundState(false);
    }

    private void OnLifetimeDeactivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind == ActivationKind.Background)
            SetPlatformBackgroundState(true);
    }

    private void OnScreenInteractiveChanged(bool interactive)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnScreenInteractiveChanged(interactive));
            return;
        }

        if (_isScreenInteractive == interactive)
            return;

        _isScreenInteractive = interactive;
        SyncBackgroundExecutionState();
    }

    private void OnFloatingLyricsStateChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnFloatingLyricsStateChanged);
            return;
        }

        SyncBackgroundExecutionState();
    }

    private void OnHomeScreenWidgetStateChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnHomeScreenWidgetStateChanged);
            return;
        }

        SyncBackgroundExecutionState();
    }

    public void SetPlatformBackgroundState(bool isInBackground)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetPlatformBackgroundState(isInBackground));
            return;
        }

        if (_isAppInBackground == isInBackground)
            return;

        _isAppInBackground = isInBackground;
        SyncBackgroundExecutionState();
        _platform.OnAppBackgroundStateChanged(isInBackground);
        if (isInBackground)
        {
            SettingsManager.FlushPendingSave();
            OnMemoryTrimRequested(MemoryTrimSeverity.UiHidden);
        }
    }

    public void OnMemoryTrimRequested(MemoryTrimSeverity severity)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnMemoryTrimRequested(severity));
            return;
        }

        _loader?.TrimMemory(severity);
        _owned?.Value.ShellViewModel.Player.FlushListeningHistory();
        MobileBackgroundLifecycle.RequestMemoryTrim(severity);
        if (severity >= MemoryTrimSeverity.Moderate)
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
    }

    private void SyncBackgroundExecutionState()
    {
        var suspended = _isAppInBackground || !_isScreenInteractive;
        MobileBackgroundLifecycle.SetBackgroundSuspended(suspended);
        _owned?.Value.ShellViewModel.Player.SetBackgroundExecutionState(
            isInBackground: _isAppInBackground,
            isScreenInteractive: _isScreenInteractive,
            hasActiveFloatingLyrics: _platform.IsFloatingLyricsOverlayActive,
            hasBackgroundLineLyricConsumer: _platform.IsHomeScreenWidgetActive);
    }

    public void Shutdown()
    {
        DetachActivatableLifetime();
        DetachPlatformLifecycle();
        _isAppInBackground = false;
        _isScreenInteractive = true;
        MobileBackgroundLifecycle.SetBackgroundSuspended(false);
        if (_logging is null)
            return;
        if (_themeChangedHooked)
        {
            ActualThemeVariantChanged -= OnThemeChanged;
            _themeChangedHooked = false;
        }
        if (_owned is { } owned)
            owned.Value.ShellViewModel.Navigation.CurrentPageChanged -= OnPageChanged;
        _owned?.Value.MediaSession.Shutdown();
        _owned?.Dispose();
        _owned = null;
        _startupScheduled = false;
        _playbackCoreInitialized = false;
        _provider?.Dispose();
        _provider = null;
        if (_audioStarted)
            SimpleAudioPlayer.Free();
        _audioStarted = false;
        SettingsManager.FlushPendingSave();
        AppDatabase.CloseAllPools();
        _loader?.Dispose();
        _loader = null;
        _images?.Dispose();
        _images = null;
        _logging.Dispose();
        _logging = null;
        Log.CloseAndFlush();
    }
}
