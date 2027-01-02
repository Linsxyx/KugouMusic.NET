using System;
using System.Threading;
using System.Threading.Tasks;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using KaMusic.Core.Auth;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.GlobalShortcutService;
using KugouAvaloniaPlayer.Services.Startup;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views;
using Serilog;
using Serilog.Extensions.Logging;
using SimpleAudio;
using Vela.Avalonia;
using Vela.Avalonia.Tokens;

namespace KugouAvaloniaPlayer;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Avalonia Application lifetime is framework-managed; owned resources are disposed on desktop.Exit.")]
public partial class App : Application
{
#if KUGOU_SYSTEM_SQLITE
    static App()
    {
        KaMusic.Core.Storage.SqliteNativeResolver.InitializeSystemSqlite(new SQLitePCL.SQLite3Provider_sqlite3());
    }
#endif

    private SerilogLoggerFactory? _loggerFactory;
    private AvaloniaAppServiceProvider? _serviceProvider;
    private BoundedDiskCachedWebImageLoader? _imageLoader;
    private readonly DesktopNetworkAccess _network = new();
    private CancellationTokenSource? _audioInitCts;
    private Task? _audioInitTask;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
#if KUGOU_MACOS
        InitializeMacApplicationMenu();
#endif
#if DEBUG
        this.AttachDeveloperTools();
#endif
    }

    public override void OnFrameworkInitializationCompleted()
    {
        CrashReporting.RegisterUiThreadHandler();
        try
        {
            ConfigureImageLoader();
#if KUGOU_WINDOWS
            SettingsManager.ConfigureProtector(new WindowsDpapiSessionProtector());
#else
            SettingsManager.ConfigureProtector(new PassThroughSessionProtector());
#endif
            SettingsManager.Load();

            _loggerFactory = new SerilogLoggerFactory(Log.Logger, true);

            ApplySavedTheme();
            ApplySavedAccent();
            AppFontService.ApplyGlobalFont(this);
            _serviceProvider = new AvaloniaAppServiceProvider();
            var ownedRoot = _serviceProvider.CreateRoot(
                _loggerFactory,
                Dispatcher.CurrentDispatcher,
                _network);
            var (vm,
                playerVm,
                mainWindowService,
                globalShortcutService,
                systemMediaSessionService,
                taskbarLyricsService,
                startupActivationServer,
                localMusicLibraryViewModel,
                localFolderWatcherService,
                desktopPlaybackIpcController) = ownedRoot.Value;

            localMusicLibraryViewModel.AttachFolderWatcher(localFolderWatcherService);

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var mainWindow = new MainWindow
                {
                    DataContext = vm
                };
                desktop.MainWindow = mainWindow;
                WindowsVcRedistHelper.AttachDialogManager(vm.DialogManager);
#if DEBUG
                DebugSnapshot.Attach(mainWindow, vm);
#endif

                ScheduleDeferredAudioInitialization();

                void InitializeGlobalShortcuts(object? _, EventArgs __)
                {
                    mainWindow.Opened -= InitializeGlobalShortcuts;
                    globalShortcutService.Initialize(mainWindow);
                    globalShortcutService.LoadFromSettings(SettingsManager.Settings.GlobalShortcuts);
                    systemMediaSessionService.Initialize(mainWindow, playerVm);
                }

                mainWindow.Opened += InitializeGlobalShortcuts;
                if (Program.ShouldStartActivationServer)
                    startupActivationServer.Start();
                desktopPlaybackIpcController.SetEnabled(SettingsManager.Settings.EnableLocalIpcControl);
                if (taskbarLyricsService.IsSupported)
                    taskbarLyricsService.SetEnabled(SettingsManager.Settings.EnableTaskbarLyrics);

#if KUGOU_MACOS
                var activatableLifetime = this.TryGetFeature<IActivatableLifetime>();

                void OnApplicationActivated(object? _, ActivatedEventArgs e)
                {
                    if (e.Kind == ActivationKind.Reopen)
                        mainWindowService.ShowMainWindow();
                }

                if (activatableLifetime != null)
                    activatableLifetime.Activated += OnApplicationActivated;

                AttachMacApplicationMenuHandlers(vm, mainWindowService);
#endif
                desktop.ShutdownRequested += (_, _) =>
                {
                    mainWindow.CanClose = true;
                    SettingsManager.FlushPendingSave();
                };

                InitializeTrayIcon(playerVm, desktop, vm, mainWindowService);
                desktop.Exit += (s, e) =>
                {
#if KUGOU_MACOS
                    DetachMacApplicationMenuHandlers();
                    if (activatableLifetime != null)
                        activatableLifetime.Activated -= OnApplicationActivated;
#endif
                    globalShortcutService.UnregisterAll();
                    WindowsVcRedistHelper.AttachDialogManager(null);
                    ShutdownTrayIcon();
                    CancelAndDrainDeferredAudioInit();
                    _imageLoader?.Dispose();
                    ownedRoot.Dispose();
                    _serviceProvider?.Dispose();
                    _network.Dispose();
                    SimpleAudioPlayer.Free();
                    SettingsManager.FlushPendingSave();
                    AppDatabase.CloseAllPools();
                    Program.ShutdownStartupCoordinator();
                    _loggerFactory?.Dispose();
                    Log.CloseAndFlush();
                };
            }

            base.OnFrameworkInitializationCompleted();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "应用启动失败");
            Log.CloseAndFlush();
            throw;
        }
    }

    private void ScheduleDeferredAudioInitialization()
    {
#if KUGOU_WINDOWS
        var enableAsioOutput = SettingsManager.Settings.EnableAsioOutput;
        var asioOutputDeviceKey = SettingsManager.Settings.AsioOutputDeviceKey;
#endif
        var cts = new CancellationTokenSource();
        _audioInitCts = cts;

        // Defer BASS device/plugin initialization past first frame so MainWindow paints immediately.
        Dispatcher.UIThread.Post(() =>
        {
            if (cts.IsCancellationRequested)
                return;

            _audioInitTask = Task.Run(() =>
            {
                if (cts.IsCancellationRequested)
                    return;

                try
                {
                    SettingsManager.ConfigureOutputDeviceValidator(SimpleAudioPlayer.IsOutputDeviceAvailable);
                    var fellBackToDefault =
                        SettingsManager.ValidateAudioOutputDevice(SimpleAudioPlayer.IsOutputDeviceAvailable);
                    var outputDeviceId = SettingsManager.Settings.AudioOutputDeviceId;
                    if (fellBackToDefault)
                    {
                        Log.Warning("已保存的音频输出设备不可用，已回退到系统默认设备。");
                        SettingsManager.ScheduleSave();
                    }

                    if (cts.IsCancellationRequested)
                        return;

                    SimpleAudioPlayer.Initialize(outputDeviceId);
#if KUGOU_WINDOWS
                    if (!cts.IsCancellationRequested &&
                        SimpleAudioPlayer.IsAsioSupported && enableAsioOutput &&
                        !SimpleAudioPlayer.SetAsioOutputDevice(asioOutputDeviceKey, out var asioError))
                    {
                        Log.Warning("无法恢复 ASIO 输出，已使用系统音频输出。{AsioError}", asioError);
                    }
#endif
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "延迟初始化音频引擎失败");
                    WindowsVcRedistHelper.TryPromptOnNativeLoadFailure(ex, "音频播放引擎");
                }
            });
        }, DispatcherPriority.Loaded);
    }

    private void CancelAndDrainDeferredAudioInit()
    {
        var cts = Interlocked.Exchange(ref _audioInitCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        var task = Interlocked.Exchange(ref _audioInitTask, null);
        if (task is { IsCompleted: false })
        {
            try { task.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    private void ApplySavedTheme()
    {
        var theme = SettingsManager.Settings.AppTheme switch
        {
            AppSettings.ThemeDark => ThemeVariant.Dark,
            AppSettings.ThemeLight => ThemeVariant.Light,
            _ => ThemeVariant.Default
        };

        RequestedThemeVariant = theme;
    }

    public static VelaAccent ResolveSavedAccent(string? configured = null)
    {
        var raw = configured ?? SettingsManager.Settings.AppAccent;
        if (Enum.TryParse<VelaAccent>(raw, ignoreCase: true, out var parsed) &&
            parsed is VelaAccent.Violet or VelaAccent.Blue or VelaAccent.Green
                or VelaAccent.Amber or VelaAccent.Orange or VelaAccent.Coral)
        {
            return parsed;
        }

        return VelaAccent.Blue;
    }

    public static void ApplyAccent(VelaAccent accent, Application? application = null)
    {
        var target = application ?? Current;
        if (target is null)
            return;

        foreach (var style in target.Styles)
        {
            if (style is VelaTheme velaTheme)
            {
                velaTheme.Accent = accent;
                break;
            }
        }
    }

    private void ApplySavedAccent()
    {
        ApplyAccent(ResolveSavedAccent(), this);
    }

    private void ConfigureImageLoader()
    {
        var previousLoader = ImageLoader.AsyncImageLoader;
        _imageLoader = new BoundedDiskCachedWebImageLoader(
            BoundedDiskCachedWebImageLoader.DefaultCacheDirectory,
            TimeSpan.FromDays(7),
            httpClient: _network.CreateClient(nameof(BoundedDiskCachedWebImageLoader)),
            canDownload: () => _network.IsOnline,
            maxMemoryEntries: 200,
            maxMemoryBytes: 32L * 1024 * 1024,
            maxDiskBytes: 256L * 1024 * 1024);

        ImageLoader.AsyncImageLoader = _imageLoader;

        if (!ReferenceEquals(previousLoader, _imageLoader))
            previousLoader.Dispose();
    }

}
