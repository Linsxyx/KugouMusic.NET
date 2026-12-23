using System;
using System.Net.Http;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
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

namespace KugouAvaloniaPlayer;

public partial class App : Application
{
#if KUGOU_SYSTEM_SQLITE
    static App()
    {
        // Runtime packages provide libsqlite3.so.0; libsqlite3.so usually needs a development package.
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(
            typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly,
            (name, assembly, searchPath) => name == "sqlite3"
                ? System.Runtime.InteropServices.NativeLibrary.Load("libsqlite3.so.0", assembly, searchPath)
                : IntPtr.Zero);
        SQLitePCL.Batteries_V2.Init();
    }
#endif

    private SerilogLoggerFactory? _loggerFactory;
    private AvaloniaAppServiceProvider? _serviceProvider;
    private BoundedDiskCachedWebImageLoader? _imageLoader;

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
        CrashReporting.ConfigureLogging();
        CrashReporting.RegisterUiThreadHandler();
        try
        {
            ConfigureImageLoader();
            SettingsManager.Load();
            SimpleAudioPlayer.Initialize(SettingsManager.Settings.AudioOutputDeviceId);
#if KUGOU_WINDOWS
            if (SimpleAudioPlayer.IsAsioSupported && SettingsManager.Settings.EnableAsioOutput &&
                !SimpleAudioPlayer.SetAsioOutputDevice(SettingsManager.Settings.AsioOutputDeviceKey, out var asioError))
            {
                Log.Warning("无法恢复 ASIO 输出，已使用系统音频输出。{AsioError}", asioError);
            }
#endif

            _loggerFactory = new SerilogLoggerFactory(Log.Logger, true);

            ApplySavedTheme();
            AppFontService.ApplyGlobalFont(this);
            _serviceProvider = new AvaloniaAppServiceProvider();
            var ownedRoot = _serviceProvider.CreateRoot(
                _loggerFactory,
                Dispatcher.CurrentDispatcher);
            var (vm,
                playerVm,
                mainWindowService,
                globalShortcutService,
                systemMediaSessionService,
                taskbarLyricsService,
                startupActivationServer) = ownedRoot.Value;

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var mainWindow = new MainWindow
                {
                    DataContext = vm
                };
                desktop.MainWindow = mainWindow;
#if DEBUG
                DebugSnapshot.Attach(mainWindow, vm);
#endif

                void InitializeGlobalShortcuts(object? _, EventArgs __)
                {
                    mainWindow.Opened -= InitializeGlobalShortcuts;
                    globalShortcutService.Initialize(mainWindow);
                    globalShortcutService.LoadFromSettings(SettingsManager.Settings.GlobalShortcuts);
                    systemMediaSessionService.Initialize(mainWindow, playerVm);
                }

                mainWindow.Opened += InitializeGlobalShortcuts;
                startupActivationServer.Start();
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
                desktop.ShutdownRequested += (_, _) => mainWindow.CanClose = true;

                InitializeTrayIcon(playerVm, desktop, vm, mainWindowService);
                desktop.Exit += (s, e) =>
                {
#if KUGOU_MACOS
                    DetachMacApplicationMenuHandlers();
                    if (activatableLifetime != null)
                        activatableLifetime.Activated -= OnApplicationActivated;
#endif
                    globalShortcutService.UnregisterAll();
                    ShutdownTrayIcon();
                    _imageLoader?.Dispose();
                    ownedRoot.Dispose();
                    _serviceProvider?.Dispose();
                    SimpleAudioPlayer.Free();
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

    private void ConfigureImageLoader()
    {
        var previousLoader = ImageLoader.AsyncImageLoader;
        _imageLoader = new BoundedDiskCachedWebImageLoader(
            BoundedDiskCachedWebImageLoader.DefaultCacheDirectory,
            TimeSpan.FromDays(7),
            httpClient: new HttpClient(KuGou.Net.Infrastructure.Http.KgPrimaryHandler.Create()),
            maxMemoryEntries: 200,
            maxMemoryBytes: 32L * 1024 * 1024,
            maxDiskBytes: 256L * 1024 * 1024);

        ImageLoader.AsyncImageLoader = _imageLoader;

        if (!ReferenceEquals(previousLoader, _imageLoader))
            previousLoader.Dispose();
    }

}
