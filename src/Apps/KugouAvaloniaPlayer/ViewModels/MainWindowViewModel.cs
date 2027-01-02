using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using ZLinq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;
using KaMusic.Core.Auth;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private static readonly Lock CustomBackgroundImageSync = new();
    private static Bitmap? _sCachedCustomBackgroundBitmap;
    private static string? _sCachedCustomBackgroundPath;
    private static int _sCachedCustomBackgroundDecodeWidth;

    private const int DefaultCustomBackgroundDecodeWidth = 1920;
    private const int MaxCustomBackgroundDecodeWidth = 2560;

    private readonly IAppUpdateService _appUpdateService;
    private readonly IAudioMatchDialogService _audioMatchDialogService;
    private readonly IDesktopLyricWindowService _desktopLyricWindowService;
    private readonly ITaskbarLyricsService _taskbarLyricsService;
    private readonly DailyRecommendViewModel _dailyRecommendViewModel;
    private readonly ILogger<MainWindowViewModel> _logger;
    private readonly ILoginDialogService _loginDialogService;
    private readonly ILoginInitializationService _loginInitializationService;
    private readonly IMainWindowService _mainWindowService;
    private readonly IMessenger _messenger;
    private readonly INavigationService _navigationService;
    private readonly INetworkConnectivityService _networkConnectivityService;
    private readonly StartupConnectivityCoordinator _connectivityCoordinator;
    private readonly IUiPreferencesState _uiPreferencesState;
    private readonly IVipEntitlementService _vipEntitlementService;
    private readonly DiscoverViewModel _discoverViewModel;
    private readonly LocalMusicLibraryViewModel _localMusicLibraryViewModel;
    private readonly UserCloudViewModel _userCloudViewModel;
    private readonly KgSessionManager _sessionManager;
    private readonly SettingViewModel _settingViewModel;
    private readonly TaskCompletionSource _startupDailyRecommendReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _startupPlayRequestVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOfflineLocalMode))]
    [NotifyPropertyChangedFor(nameof(IsReconnectingNetwork))]
    [NotifyPropertyChangedFor(nameof(ShowOfflineModePill))]
    [NotifyPropertyChangedFor(nameof(OfflineModePillText))]
    [NotifyPropertyChangedFor(nameof(OfflineModeTooltip))]
    public partial AppConnectivityState ConnectivityState { get; set; } = AppConnectivityState.Checking;

    private string? _localProxyHint;

    public bool IsOfflineLocalMode => ConnectivityState == AppConnectivityState.OfflineLocal;
    public bool IsReconnectingNetwork => ConnectivityState == AppConnectivityState.Reconnecting;
    public bool ShowOfflineModePill => ConnectivityState is AppConnectivityState.OfflineLocal or AppConnectivityState.Reconnecting;

    public string OfflineModePillText => ConnectivityState == AppConnectivityState.Reconnecting
        ? "正在重连..."
        : "离线模式 · 重连";

    public string OfflineModeTooltip => ConnectivityState == AppConnectivityState.Reconnecting
        ? "正在检查网络连接并同步在线数据"
        : _localProxyHint ?? "当前处于离线本地模式，点击重新检查网络连接并同步在线数据";

    [ObservableProperty]
    public partial PageViewModelBase ActivePage { get; set; }

    [ObservableProperty]
    public partial PageViewModelBase NavigationHostPage { get; set; }

    private readonly TransientPageHostViewModel _transientPageHost = new();

    [ObservableProperty]
    public partial PageViewModelBase? SelectedMenuPage { get; set; }

    [ObservableProperty]
    public partial bool IsDesktopLyricEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsTaskbarLyricsEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsLoggedIn { get; set; }

    [ObservableProperty]
    public partial bool IsCreatedPlaylistsExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool IsCollectedPlaylistsExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsAlbumPlaylistsExpanded { get; set; }

    [ObservableProperty]
    public partial PlaylistItem? QuickLikePlaylist { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomBackgroundImage))]
    [NotifyPropertyChangedFor(nameof(IsCustomBackgroundClear))]
    [NotifyPropertyChangedFor(nameof(IsCustomBackgroundMist))]
    [NotifyPropertyChangedFor(nameof(IsCustomBackgroundFrosted))]
    [NotifyPropertyChangedFor(nameof(NavigationPaneVariant))]
    [NotifyPropertyChangedFor(nameof(NavigationPaneFrostedBlurRadius))]
    [NotifyPropertyChangedFor(nameof(CustomBackgroundOverlayOpacity))]
    public partial bool IsMiniPlayerOpaque { get; set; } = true;

    [ObservableProperty]
    public partial IImage? CustomBackgroundImage { get; set; }

    [ObservableProperty]
    public partial double CustomBackgroundOpacity { get; set; } = 0.55;

    [ObservableProperty]
    public partial double CustomBackgroundBlurRadius { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomBackgroundClear))]
    [NotifyPropertyChangedFor(nameof(IsCustomBackgroundMist))]
    [NotifyPropertyChangedFor(nameof(IsCustomBackgroundFrosted))]
    [NotifyPropertyChangedFor(nameof(NavigationPaneVariant))]
    [NotifyPropertyChangedFor(nameof(NavigationPaneFrostedBlurRadius))]
    [NotifyPropertyChangedFor(nameof(CustomBackgroundOverlayOpacity))]
    public partial CustomBackgroundSurfaceStyle CustomBackgroundSurfaceStyle { get; set; } = CustomBackgroundSurfaceStyle.Clear;

    [ObservableProperty]
    public partial VelaSurfaceMaterial BottomPlaybackBarMaterial { get; set; } = VelaSurfaceMaterial.LiquidGlass;

    public bool HasCustomBackgroundImage => !IsMiniPlayerOpaque;

    public bool IsCustomBackgroundClear =>
        HasCustomBackgroundImage && CustomBackgroundSurfaceStyle == CustomBackgroundSurfaceStyle.Clear;

    public bool IsCustomBackgroundMist =>
        HasCustomBackgroundImage && CustomBackgroundSurfaceStyle == CustomBackgroundSurfaceStyle.Mist;

    public bool IsCustomBackgroundFrosted =>
        HasCustomBackgroundImage && CustomBackgroundSurfaceStyle == CustomBackgroundSurfaceStyle.Frosted;

    public VelaNavigationPaneVariant NavigationPaneVariant =>
        HasCustomBackgroundImage && CustomBackgroundSurfaceStyle != CustomBackgroundSurfaceStyle.Clear
            ? VelaNavigationPaneVariant.Frosted
            : VelaNavigationPaneVariant.Floating;

    public double NavigationPaneFrostedBlurRadius => CustomBackgroundSurfaceStyle switch
    {
        CustomBackgroundSurfaceStyle.Mist => 8.0,
        CustomBackgroundSurfaceStyle.Frosted => 16.0,
        _ => 0.0
    };

    public double CustomBackgroundOverlayOpacity => CustomBackgroundSurfaceStyle switch
    {
        CustomBackgroundSurfaceStyle.Clear => 0.14,
        CustomBackgroundSurfaceStyle.Mist => 0.10,
        _ => 0.06
    };

    private bool _isUpdatingActivePageFromNavigation;
    private bool _isUpdatingSelectedMenuPageFromNavigation;
    private bool _isClosingDesktopLyricForShutdown;
    private bool _hasUserNavigatedDuringStartup;
    private bool _isDisposed;
    private int _customBackgroundVersion;

    public string SearchShortcutHint => OperatingSystem.IsMacOS() ? "⌘K" : "Ctrl+K";

    [ObservableProperty]
    public partial string? UserAvatar { get; set; }

    [ObservableProperty]
    public partial string UserName { get; set; } = "未登录";

    public MainWindowViewModel(
        KugouToastManager toastManager,
        PlayerViewModel player,
        KugouDialogManager dialogManager,
        KgSessionManager sessionManager,
        ISongInteractionService songInteractionService,
        IAppUpdateService appUpdateService,
        IAudioMatchDialogService audioMatchDialogService,
        IDesktopLyricWindowService desktopLyricWindowService,
        ITaskbarLyricsService taskbarLyricsService,
        ILoginDialogService loginDialogService,
        ILoginInitializationService loginInitializationService,
        IMainWindowService mainWindowService,
        IMessenger messenger,
        IUiPreferencesState uiPreferencesState,
        IVipEntitlementService vipEntitlementService,
        INetworkConnectivityService networkConnectivityService,
        StartupConnectivityCoordinator connectivityCoordinator,
        INavigationService navigationService,
        NowPlayingViewModel nowPlaying,
        LoginViewModel loginViewModel,
        SearchViewModel searchViewModel,
        UserCloudViewModel userCloudViewModel,
        SettingViewModel settingViewModel,
        DailyRecommendViewModel dailyRecommendViewModel,
        HistoryViewModel historyViewModel,
        DiscoverViewModel discoverViewModel,
        LocalMusicLibraryViewModel localMusicLibraryViewModel,
        MyPlaylistsViewModel myPlaylistsViewModel,
        ILogger<MainWindowViewModel> logger)
    {
        DialogManager = dialogManager;
        _sessionManager = sessionManager;
        _dailyRecommendViewModel = dailyRecommendViewModel;
        _appUpdateService = appUpdateService;
        _audioMatchDialogService = audioMatchDialogService;
        _desktopLyricWindowService = desktopLyricWindowService;
        _taskbarLyricsService = taskbarLyricsService;
        _loginDialogService = loginDialogService;
        _loginInitializationService = loginInitializationService;
        _mainWindowService = mainWindowService;
        _messenger = messenger;
        _uiPreferencesState = uiPreferencesState;
        _vipEntitlementService = vipEntitlementService;
        _networkConnectivityService = networkConnectivityService;
        _connectivityCoordinator = connectivityCoordinator;
        _navigationService = navigationService;
        _discoverViewModel = discoverViewModel;
        _localMusicLibraryViewModel = localMusicLibraryViewModel;

        LoginViewModel = loginViewModel;
        Search = searchViewModel;
        _userCloudViewModel = userCloudViewModel;
        _settingViewModel = settingViewModel;
        PlaylistsViewModel = myPlaylistsViewModel;
        _logger = logger;

        _settingViewModel.CheckForUpdateRequested += OnCheckForUpdateRequested;
        _desktopLyricWindowService.IsOpenChanged += OnDesktopLyricWindowStateChanged;
        _taskbarLyricsService.IsEnabledChanged += OnTaskbarLyricsStateChanged;

        Player = player;
        Player.SetOnlineLyricsEnabled(false);
        _discoverViewModel.SetOnline(false);
        SongInteractions = songInteractionService;
        NowPlaying = nowPlaying;
        ToastManager = toastManager;

        Pages.Add(_dailyRecommendViewModel);
        Pages.Add(historyViewModel);
        Pages.Add(localMusicLibraryViewModel);
        Pages.Add(discoverViewModel);
        Pages.Add(_userCloudViewModel);
        _navigationService.CurrentPageChanged += OnNavigationCurrentPageChanged;
        _navigationService.NavigateRoot(_dailyRecommendViewModel);
        ActivePage = _dailyRecommendViewModel;
        NavigationHostPage = _dailyRecommendViewModel;
        SelectedMenuPage = _dailyRecommendViewModel;
        IsDesktopLyricEnabled = _desktopLyricWindowService.IsOpen;
        IsTaskbarLyricsEnabled = _taskbarLyricsService.IsEnabled;
        ScheduleInitialCustomBackground(_uiPreferencesState.Current.AppBackground);
        BottomPlaybackBarMaterial = (VelaSurfaceMaterial)_uiPreferencesState.Current.BottomPlaybackBarMaterial;
        _uiPreferencesState.PropertyChanged += OnUiPreferencesChanged;

        PlaylistsViewModel.Items.CollectionChanged += OnPlaylistItemsChanged;
        PlaylistsViewModel.PropertyChanged += OnPlaylistViewModelPropertyChanged;
        RefreshSidebarPlaylists();

        _messenger.Register<AuthStateChangedEvent>(this, (_, m) =>
        {
            if (m.IsLoggedIn)
                _ = OnLoginSuccessAsync();
            else
                OnLogoutRequested();
        });

        _startupPlayRequestVersion = Player.PlayRequestVersion;
        _connectivityCoordinator.StateChanged += OnConnectivityStateChanged;

        _ = InitializeStartupAsync();

        _ = ApplyDeferredStartupPreferencesAsync();
    }

    private async Task InitializeStartupAsync()
    {
        try
        {
            try
            {
                await _connectivityCoordinator.RunStartupAsync(RunOnlineBootstrapAsync);
            }
            finally
            {
                _startupDailyRecommendReady.TrySetResult();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启动后台初始化任务失败");
        }
    }

    private async Task RunOnlineBootstrapAsync(bool isRecovery, CancellationToken cancellationToken)
    {
        // The coordinator probes on a worker thread. Commands and bound collections belong to the UI.
        await Dispatcher.UIThread.Resume();
        if (_isDisposed || cancellationToken.IsCancellationRequested)
            return;

        try
        {
            await LoadLocalSessionOrLogin();
            if (_isDisposed || cancellationToken.IsCancellationRequested)
                return;

            if (isRecovery && ReferenceEquals(ActivePage, _userCloudViewModel))
                _ = RefreshActiveOnlinePageAsync();

            var playlistsTask = PlaylistsViewModel.LoadAllPlaylistsCommand.ExecuteAsync(null);
            var dailyTask = GetDailyRecommendations();
            await Task.WhenAll(playlistsTask, dailyTask);
        }
        finally
        {
            _startupDailyRecommendReady.TrySetResult();
        }

        if (_isDisposed || cancellationToken.IsCancellationRequested)
            return;

        if (SettingsManager.Settings.AutoCheckUpdate)
            _ = CheckForUpdatesInBackgroundAsync();
    }

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        try
        {
            await _appUpdateService.CheckForUpdatesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "在线初始化阶段检查更新失败");
        }
    }

    private async Task RefreshActiveOnlinePageAsync()
    {
        try
        {
            if (ActivePage is DiscoverViewModel discover && !discover.RefreshDiscoveryCommand.IsRunning &&
                (discover.TopCards.Count == 0 || discover.Playlists.Count == 0 || discover.HasLoadError))
                await discover.RefreshDiscoveryCommand.ExecuteAsync(null);
            else if (ActivePage is RankViewModel { IsShowingSongs: false } rank && rank.Ranks.Count == 0 &&
                     !rank.LoadAllRanksCommand.IsRunning)
                await rank.LoadAllRanksCommand.ExecuteAsync(null);
            else if (ReferenceEquals(ActivePage, _userCloudViewModel) && IsLoggedIn &&
                     !_userCloudViewModel.LoadCloudCommand.IsRunning)
                await _userCloudViewModel.LoadCloudCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "联网恢复后刷新在线页面失败");
        }
    }

    private void OnConnectivityStateChanged(ConnectivityTransition transition)
    {
        if (_isDisposed)
            return;

        void Apply()
        {
            if (_isDisposed)
                return;

            _localProxyHint = transition.LocalProxyHint;
            ConnectivityState = transition.CurrentState;
            var online = ConnectivityState == AppConnectivityState.Online;
            Player.SetOnlineLyricsEnabled(online);
            _discoverViewModel.SetOnline(online);
            if (online && (transition.OnlineBootstrapExecuted || ActivePage is DiscoverViewModel or RankViewModel))
                _ = RefreshActiveOnlinePageAsync();

            if (transition.CurrentState == AppConnectivityState.OfflineLocal &&
                transition.Trigger == ConnectivityProbeTrigger.Startup)
            {
                if (!_hasUserNavigatedDuringStartup && ReferenceEquals(ActivePage, _dailyRecommendViewModel))
                    _navigationService.NavigateRoot(_localMusicLibraryViewModel);

                ToastManager.CreateToast()
                    .OfType(NotificationType.Information)
                    .WithTitle("已进入离线本地模式")
                    .WithContent(transition.LocalProxyHint is { } hint
                        ? $"{hint} 可点击顶栏重连。"
                        : "未检测到网络连接，已暂停在线请求；联网后将自动同步或可点击顶栏重连。")
                    .Dismiss().After(TimeSpan.FromSeconds(4))
                    .Dismiss().ByClicking()
                    .Queue();
                return;
            }

            if (transition.CurrentState == AppConnectivityState.OfflineLocal &&
                transition.Trigger == ConnectivityProbeTrigger.Manual)
            {
                ToastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle(transition.LocalProxyHint is null ? "网络仍不可用" : "无法连接本地代理")
                    .WithContent(transition.LocalProxyHint ?? "暂未检测到网络连接，继续保持本地模式。")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
                return;
            }

            if (transition.CurrentState == AppConnectivityState.Online &&
                transition.PreviousState == AppConnectivityState.Reconnecting)
            {
                ToastManager.CreateToast()
                    .OfType(NotificationType.Success)
                    .WithTitle("网络已恢复")
                    .WithContent("已重新连接，可以使用在线功能。")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ReconnectNetworkAsync()
    {
        try
        {
            await _connectivityCoordinator.TryReconnectAsync(ConnectivityProbeTrigger.Manual);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "重连后初始化在线数据失败");
        }
    }

    private async Task ApplyDeferredStartupPreferencesAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            if (_isDisposed)
                return;

            await Player.RestoreCachedPlaybackQueueAsync();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_isDisposed)
                    return;

                var savedPlaybackMode = SettingsManager.Settings.PlaybackMode;
                if (savedPlaybackMode != PlayMode.Normal)
                    Player.ApplySavedPlaybackModePreference();

                if (SettingsManager.Settings.OpenDesktopLyricOnStartup && !_desktopLyricWindowService.IsOpen)
                    _desktopLyricWindowService.Toggle();
            });

            if (!_isDisposed && SettingsManager.Settings.AutoPlayOnStartup)
            {
                var hasLocalCachedTrack = Player.CurrentPlayingSong is { IsLocalFile: true };
                if (!hasLocalCachedTrack && _connectivityCoordinator.State == AppConnectivityState.Checking)
                    await _startupDailyRecommendReady.Task;

                await Player.TryAutoPlayOnStartupAsync(
                    _startupPlayRequestVersion,
                    async () =>
                    {
                        await _startupDailyRecommendReady.Task;
                        if (_isDisposed || _connectivityCoordinator.State != AppConnectivityState.Online)
                            return Array.Empty<SongItem>();

                        return await Dispatcher.UIThread.InvokeAsync(() =>
                            (IReadOnlyList<SongItem>)_dailyRecommendViewModel.Songs.ToList());
                    },
                    shouldContinue: () =>
                        !_isDisposed &&
                        SettingsManager.Settings.AutoPlayOnStartup &&
                        (_connectivityCoordinator.State == AppConnectivityState.Online ||
                         Player.CurrentPlayingSong is { IsLocalFile: true }));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "应用延迟启动设置失败");
        }
    }

    private void ScheduleInitialCustomBackground(AppBackgroundPreferences preferences)
    {
        CustomBackgroundOpacity = Math.Clamp(preferences.CustomImageOpacity, 0.1, 1.0);
        CustomBackgroundBlurRadius = Math.Clamp(preferences.CustomImageBlurRadius, 0.0, 30.0);
        CustomBackgroundSurfaceStyle = Enum.IsDefined(preferences.SurfaceStyle)
            ? preferences.SurfaceStyle
            : CustomBackgroundSurfaceStyle.Clear;

        if (!preferences.UseCustomImage || string.IsNullOrWhiteSpace(preferences.CustomImagePath))
        {
            ApplyCustomBackgroundImage(preferences);
            return;
        }

        // Defer large custom wallpaper disk I/O + 1920px decode past first frame.
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed)
                ApplyCustomBackgroundImage(_uiPreferencesState.Current.AppBackground);
        }, DispatcherPriority.Loaded);
    }

    private void ApplyCustomBackgroundImage(
        bool useCustomImage,
        string? customImagePath,
        double customImageOpacity,
        double customImageBlurRadius,
        CustomBackgroundSurfaceStyle surfaceStyle)
    {
        var version = Interlocked.Increment(ref _customBackgroundVersion);
        var clampedOpacity = Math.Clamp(customImageOpacity, 0.1, 1.0);
        var clampedBlur = Math.Clamp(customImageBlurRadius, 0.0, 30.0);
        var normalizedStyle = Enum.IsDefined(surfaceStyle) ? surfaceStyle : CustomBackgroundSurfaceStyle.Clear;

        CustomBackgroundOpacity = clampedOpacity;
        CustomBackgroundBlurRadius = clampedBlur;
        CustomBackgroundSurfaceStyle = normalizedStyle;

        if (!useCustomImage || string.IsNullOrWhiteSpace(customImagePath))
        {
            var previousToDispose = DetachCachedCustomBackgroundBitmap();
            ApplyResolvedCustomBackground(null, false, clampedOpacity, previousToDispose);
            return;
        }

        var decodeWidth = GetCustomBackgroundDecodeWidth();
        if (TryGetCachedCustomBackgroundBitmap(customImagePath, decodeWidth, out var cachedBitmap))
        {
            ApplyResolvedCustomBackground(cachedBitmap, true, clampedOpacity, null);
            return;
        }

        _ = DecodeAndApplyCustomBackgroundAsync(version, customImagePath, decodeWidth, clampedOpacity);
    }

    private async Task DecodeAndApplyCustomBackgroundAsync(
        int version,
        string path,
        int decodeWidth,
        double clampedOpacity)
    {
        Bitmap? decoded = null;
        Bitmap? previousBitmapToDispose = null;
        var hasCustomImage = false;

        try
        {
            (decoded, hasCustomImage, previousBitmapToDispose) = await Task.Run(() =>
                ResolveCustomBackgroundBitmapOffThread(path, decodeWidth, version));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "解码自定义背景图片失败: {Path}", path);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_isDisposed || Volatile.Read(ref _customBackgroundVersion) != version)
            {
                previousBitmapToDispose?.Dispose();
                return;
            }

            ApplyResolvedCustomBackground(decoded, hasCustomImage, clampedOpacity, previousBitmapToDispose);
        });
    }

    private void ApplyResolvedCustomBackground(
        Bitmap? bitmap,
        bool hasCustomImage,
        double clampedOpacity,
        Bitmap? previousBitmapToDispose)
    {
        CustomBackgroundImage = bitmap;
        IsMiniPlayerOpaque = !hasCustomImage;

        var brush = hasCustomImage && bitmap is not null
            ? (IBrush)new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill, Opacity = clampedOpacity }
            : Brushes.Transparent;

        Dispatcher.UIThread.Post(() =>
        {
            if (Avalonia.Application.Current is { } app)
            {
                app.Resources["KugouCustomBackgroundBrush"] = brush;
                app.Resources["KugouHeroBackgroundImageVisible"] = !hasCustomImage;
            }

            previousBitmapToDispose?.Dispose();
        });
    }

    private static bool TryGetCachedCustomBackgroundBitmap(string path, int decodeWidth, out Bitmap? bitmap)
    {
        lock (CustomBackgroundImageSync)
        {
            if (_sCachedCustomBackgroundBitmap is not null &&
                string.Equals(_sCachedCustomBackgroundPath, path, StringComparison.OrdinalIgnoreCase) &&
                _sCachedCustomBackgroundDecodeWidth == decodeWidth)
            {
                bitmap = _sCachedCustomBackgroundBitmap;
                return true;
            }
        }

        bitmap = null;
        return false;
    }

    private (Bitmap? Bitmap, bool HasCustomImage, Bitmap? PreviousBitmapToDispose) ResolveCustomBackgroundBitmapOffThread(
        string path,
        int decodeWidth,
        int version)
    {
        if (Volatile.Read(ref _customBackgroundVersion) != version)
            return (null, false, null);

        if (!File.Exists(path))
        {
            var prev = Volatile.Read(ref _customBackgroundVersion) == version
                ? DetachCachedCustomBackgroundBitmap()
                : null;
            return (null, false, prev);
        }

        try
        {
            using var stream = File.OpenRead(path);
            var decoded = Bitmap.DecodeToWidth(stream, decodeWidth);

            lock (CustomBackgroundImageSync)
            {
                if (_isDisposed || Volatile.Read(ref _customBackgroundVersion) != version)
                {
                    decoded.Dispose();
                    return (null, false, null);
                }

                var previousBitmapToDispose = _sCachedCustomBackgroundBitmap;
                _sCachedCustomBackgroundBitmap = decoded;
                _sCachedCustomBackgroundPath = path;
                _sCachedCustomBackgroundDecodeWidth = decodeWidth;
                return (decoded, true, previousBitmapToDispose);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取自定义背景图片失败: {Path}", path);
            var prev = Volatile.Read(ref _customBackgroundVersion) == version
                ? DetachCachedCustomBackgroundBitmap()
                : null;
            return (null, false, prev);
        }
    }

    private static int GetCustomBackgroundDecodeWidth()
    {
        var mainWindow = (Avalonia.Application.Current?.ApplicationLifetime
                           as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow;

        var renderScaling = mainWindow?.RenderScaling ?? 1;
        var clientWidth = mainWindow?.ClientSize.Width ?? 0;
        var width = clientWidth > 0
            ? (int)Math.Ceiling(clientWidth * renderScaling)
            : DefaultCustomBackgroundDecodeWidth;

        return Math.Clamp(width, 1, MaxCustomBackgroundDecodeWidth);
    }

    private static Bitmap? DetachCachedCustomBackgroundBitmap(string? path = null)
    {
        lock (CustomBackgroundImageSync)
        {
            if (path is not null &&
                !string.Equals(_sCachedCustomBackgroundPath, path, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var previous = _sCachedCustomBackgroundBitmap;
            _sCachedCustomBackgroundBitmap = null;
            _sCachedCustomBackgroundPath = null;
            _sCachedCustomBackgroundDecodeWidth = 0;
            return previous;
        }
    }

    //public string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public PlayerViewModel Player { get; }
    public ISongInteractionService SongInteractions { get; }
    public NowPlayingViewModel NowPlaying { get; }
    public SearchViewModel Search { get; }
    public KugouToastManager ToastManager { get; }
    public KugouDialogManager DialogManager { get; }

    public AvaloniaList<PageViewModelBase> Pages { get; } = new();

    private LoginViewModel LoginViewModel { get; }
    public MyPlaylistsViewModel PlaylistsViewModel { get; }

    public AvaloniaList<PlaylistItem> SidebarCreatedPlaylists { get; } = new();
    public AvaloniaList<PlaylistItem> SidebarCollectedPlaylists { get; } = new();
    public AvaloniaList<PlaylistItem> SidebarAlbumPlaylists { get; } = new();

    private void OnDesktopLyricWindowStateChanged(bool isOpen)
    {
        if (!_isClosingDesktopLyricForShutdown)
        {
            SettingsManager.Settings.OpenDesktopLyricOnStartup = isOpen;
            SettingsManager.Save();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            IsDesktopLyricEnabled = isOpen;
            return;
        }

        Dispatcher.UIThread.Post(() => IsDesktopLyricEnabled = isOpen);
    }

    private void OnTaskbarLyricsStateChanged(bool isEnabled)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            IsTaskbarLyricsEnabled = isEnabled;
            return;
        }

        Dispatcher.UIThread.Post(() => IsTaskbarLyricsEnabled = isEnabled);
    }

    partial void OnIsCreatedPlaylistsExpandedChanged(bool value)
    {
        if (!value)
            return;

        IsCollectedPlaylistsExpanded = false;
        IsAlbumPlaylistsExpanded = false;
    }

    partial void OnIsCollectedPlaylistsExpandedChanged(bool value)
    {
        if (!value)
            return;

        IsCreatedPlaylistsExpanded = false;
        IsAlbumPlaylistsExpanded = false;
    }

    partial void OnIsAlbumPlaylistsExpandedChanged(bool value)
    {
        if (!value)
            return;

        IsCreatedPlaylistsExpanded = false;
        IsCollectedPlaylistsExpanded = false;
    }

    partial void OnActivePageChanged(PageViewModelBase value)
    {
        if (_isUpdatingActivePageFromNavigation)
            return;

        NavigateToPage(value);
    }

    partial void OnSelectedMenuPageChanged(PageViewModelBase? value)
    {
        if (_isUpdatingSelectedMenuPageFromNavigation || value == null)
            return;

        NavigateToPage(value);
    }

    private void OnNavigationCurrentPageChanged(PageViewModelBase? page)
    {
        if (page == null)
            return;

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyNavigationPage(page);
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyNavigationPage(page));
    }

    private void ApplyNavigationPage(PageViewModelBase page)
    {
        NowPlaying.CloseCommand.Execute(null);
        _isUpdatingActivePageFromNavigation = true;
        ActivePage = page;
        _isUpdatingActivePageFromNavigation = false;

        var isTransient = _navigationService.IsCurrentPageTransient
            || page is OnlineCollectionDetailViewModel or SingerViewModel or DiscoverTagViewModel;
        if (isTransient)
        {
            _transientPageHost.CurrentPage = page;
            NavigationHostPage = _transientPageHost;
        }
        else
        {
            NavigationHostPage = page;
            _transientPageHost.CurrentPage = null;
        }

        // Start each feed once. Returning from a detail page must preserve the list and scroll position.
        if (ConnectivityState == AppConnectivityState.Online && page is DiscoverViewModel or RankViewModel)
            _ = RefreshActiveOnlinePageAsync();

        _isUpdatingSelectedMenuPageFromNavigation = true;
        SelectedMenuPage = Pages.Contains(page) ? page : null;
        _isUpdatingSelectedMenuPageFromNavigation = false;

        UpdateSidebarSelection();
    }

    [RelayCommand]
    private void ReclickMenuPage(PageViewModelBase? page)
    {
        if (page == null)
            return;

        NavigateToPage(page);
    }

    private void NavigateToPage(PageViewModelBase page)
    {
        _hasUserNavigatedDuringStartup = true;

        if (_navigationService.CurrentPage == page)
            return;

        if (Pages.Contains(page))
        {
            _navigationService.NavigateRoot(page);
            return;
        }

        _navigationService.Navigate(page);
    }

    // --- 登录相关 ---
    private async Task LoadLocalSessionOrLogin()
    {
        var result = await _loginInitializationService.InitializeLocalSessionAsync();
        if (!result.IsLoggedIn)
            return;

        IsLoggedIn = true;
        ApplyUserProfile(result.Profile);

        if (result.UserProfileLoadFailed)
            ShowLoadUserInfoFailedToast();

        _ = InitializeVipAndLikesAsync("获取VIP或喜欢列表失败", LogLevel.Warning);
    }

    private async Task LoadUserInfo()
    {
        var result = await _loginInitializationService.LoadCurrentUserProfileAsync();
        ApplyUserProfile(result.Profile);
        if (result.Failed)
            ShowLoadUserInfoFailedToast();
    }

    private async Task OnLoginSuccessAsync()
    {
        _connectivityCoordinator.MarkOnlineConfirmed(bootstrapAlreadyCompleted: true);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            DialogManager.DismissDialog();
            IsLoggedIn = true;
        });

        await LoadUserInfo();
        _logger.LogInformation("登录成功");

        if (ReferenceEquals(ActivePage, _userCloudViewModel))
            await _userCloudViewModel.LoadCloudCommand.ExecuteAsync(null);

        _ = InitializeVipAndLikesAsync("初始化VIP或喜欢列表失败", LogLevel.Error);

        await Task.WhenAll(
            PlaylistsViewModel.LoadAllPlaylistsCommand.ExecuteAsync(null),
            GetDailyRecommendations());
    }

    private async Task InitializeVipAndLikesAsync(string failureMessage, LogLevel logLevel)
    {
        try
        {
            var token = _sessionManager.Session.Token;
            var vipResult = await _vipEntitlementService.TryEnsureDailyVipAsync();
            await ShowVipInitializationFailureAsync(vipResult, token);

            await Player.LoadLikeListAsync();
        }
        catch (Exception ex)
        {
            _logger.Log(logLevel, ex, "{FailureMessage}", failureMessage);
        }
    }

    private async Task ShowVipInitializationFailureAsync(VipEntitlementResult result, string? token)
    {
        if (result.FailureReason == VipEntitlementFailureReason.HistoryUnavailable)
        {
            var probe = await _networkConnectivityService.CheckAsync();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Ignore a startup result belonging to a session that has since changed.
                if (_isDisposed || !IsLoggedIn || _sessionManager.Session.Token != token)
                    return;

                if (probe.IsAvailable)
                {
                    _loginDialogService.ShowSessionExpiredDialog();
                    return;
                }

                ToastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("网络异常")
                    .WithContent(probe.LocalProxyHint ?? "无法连接网络，请检查网络连接后重试。")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Queue();
            });
            return;
        }

        var toastContent = result.FailureReason switch
        {
            VipEntitlementFailureReason.ReceiveFailed =>
                ("领取VIP失败", "请重新登录或在手机上手动领取"),
            _ => default
        };
        if (toastContent == default)
            return;

        await Dispatcher.UIThread.InvokeAsync(() =>
            ToastManager.CreateToast()
                .OfType(NotificationType.Warning)
                .WithTitle(toastContent.Item1)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .WithContent(toastContent.Item2)
                .Queue());
    }

    private void ApplyUserProfile(UserProfileSnapshot? profile)
    {
        if (profile == null)
            return;

        UserName = profile.UserName;
        UserAvatar = profile.UserAvatar;
        _settingViewModel.UserName = profile.UserName;
        _settingViewModel.UserAvatar = profile.UserAvatar;
        _settingViewModel.UserId = profile.UserId;
    }

    private void ShowLoadUserInfoFailedToast()
    {
        ToastManager.CreateToast()
            .OfType(NotificationType.Warning)
            .WithTitle("加载用户失败")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    private void OnLogoutRequested()
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsLoggedIn = false;
            UserName = "未登录";
            UserAvatar = null;
            _settingViewModel.UserName = UserName;
            _settingViewModel.UserAvatar = null;
            _settingViewModel.UserId = string.Empty;
            _settingViewModel.VipStatus = "未开通";
            Player.ClearPersonalFmSession();
            _userCloudViewModel.LoadCloudCommand.Execute(null);
            _ = _dailyRecommendViewModel.OnAuthStateChangedAsync();
            _logger.LogInformation("已退出登录");

            // 返回每日推荐页面
            _navigationService.NavigateRoot(_dailyRecommendViewModel);
        });
    }

    private void OnCheckForUpdateRequested()
    {
        _ = CheckForUpdatesFromUserAsync();
    }

    private async Task CheckForUpdatesFromUserAsync()
    {
        try
        {
            var result = await _appUpdateService.CheckForUpdatesAsync(true);
            Dispatcher.UIThread.Post(() => _settingViewModel.UpdateStatus = result.Message);
        }
        finally
        {
            Dispatcher.UIThread.Post(() => _settingViewModel.SetCheckingUpdateState(false));
        }
    }

    [RelayCommand]
    private void ShowLoginDialog()
    {
        _loginDialogService.ShowLoginDialog(LoginViewModel);
    }

    [RelayCommand]
    private void NavigateToUser()
    {
        if (IsLoggedIn)
            _ = _settingViewModel.LoadUserInfoAsync();

        NavigateToPage(_settingViewModel);
    }

    public void OpenSettings(string? section = null)
    {
        if (!string.IsNullOrWhiteSpace(section))
        {
            _settingViewModel.SwitchSettingsSectionCommand.Execute(section);
        }
        else if (string.Equals(_settingViewModel.SelectedSettingsSection, "about", StringComparison.Ordinal))
        {
            _settingViewModel.SwitchSettingsSectionCommand.Execute("appearance");
        }

        NowPlaying.CloseCommand.Execute(null);

        if (IsLoggedIn)
            _ = _settingViewModel.LoadUserInfoAsync();

        NavigateToPage(_settingViewModel);
    }

    [RelayCommand]
    private void RequestWindowToggleFullScreen()
    {
        _mainWindowService.ToggleFullScreen();
    }

    [RelayCommand]
    private void RequestWindowMinimize()
    {
        _mainWindowService.Minimize();
    }

    [RelayCommand]
    private void RequestWindowToggleMaximize()
    {
        _mainWindowService.ToggleMaximize();
    }

    [RelayCommand]
    private void RequestWindowClose()
    {
        _mainWindowService.Close();
    }

    [RelayCommand]
    private async Task GetDailyRecommendations()
    {
        await _dailyRecommendViewModel.LoadContentAsync();
    }

    [RelayCommand]
    private void OpenSearch()
    {
        Search.IsOpen = true;
    }

    [RelayCommand]
    private void OpenAudioMatch()
    {
        _audioMatchDialogService.ShowAudioMatchDialog();
    }

    [RelayCommand]
    private async Task OpenSidebarPlaylist(PlaylistItem? item)
    {
        if (item == null || item.Type == PlaylistType.AddButton) return;

        NavigateToPage(PlaylistsViewModel);
        await PlaylistsViewModel.OpenPlaylistCommand.ExecuteAsync(item);
    }

    private void OnPlaylistViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MyPlaylistsViewModel.SelectedPlaylist))
            UpdateSidebarSelection();
    }

    private void OnPlaylistItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshSidebarPlaylists();
    }

    private void UpdateSidebarSelection()
    {
        var selected = ReferenceEquals(ActivePage, PlaylistsViewModel)
            ? PlaylistsViewModel.SelectedPlaylist
            : null;

        foreach (var item in SidebarCreatedPlaylists)
            item.IsSelected = IsSameItem(selected, item);
        foreach (var item in SidebarCollectedPlaylists)
            item.IsSelected = IsSameItem(selected, item);
        foreach (var item in SidebarAlbumPlaylists)
            item.IsSelected = IsSameItem(selected, item);
    }

    private static bool IsSameItem(PlaylistItem? a, PlaylistItem b)
    {
        if (a == null) return false;
        if (a.Type != b.Type) return false;

        return a.Type switch
        {
            PlaylistType.Online or PlaylistType.Album => a.ListId > 0 && b.ListId > 0
                ? a.ListId == b.ListId
                : string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private void RefreshSidebarPlaylists()
    {
        SidebarCreatedPlaylists.Clear();
        SidebarCollectedPlaylists.Clear();
        SidebarAlbumPlaylists.Clear();

        SidebarCreatedPlaylists.AddRange(PlaylistsViewModel.Items.AsValueEnumerable().Where(IsCreatedOnlinePlaylist).ToArray());
        SidebarCollectedPlaylists.AddRange(PlaylistsViewModel.Items.AsValueEnumerable().Where(IsCollectedOnlinePlaylist).ToArray());
        SidebarAlbumPlaylists.AddRange(PlaylistsViewModel.Items.AsValueEnumerable().Where(x => x.Type == PlaylistType.Album).ToArray());
        QuickLikePlaylist = PlaylistsViewModel.Items.AsValueEnumerable().FirstOrDefault(x => x.IsLikePlaylist);

        UpdateSidebarSelection();
    }

    private static bool IsCreatedOnlinePlaylist(PlaylistItem item)
    {
        return item.Type == PlaylistType.Online && item.UserPlaylistType == 0;
    }

    private static bool IsCollectedOnlinePlaylist(PlaylistItem item)
    {
        return item.Type == PlaylistType.Online && item.UserPlaylistType != 0;
    }

    [RelayCommand]
    private void ToggleDesktopLyric()
    {
        SettingsManager.Settings.OpenDesktopLyricOnStartup = !_desktopLyricWindowService.IsOpen;
        SettingsManager.Save();
        _desktopLyricWindowService.Toggle();
    }


    [RelayCommand]
    private void NavigateBack()
    {
        if (_navigationService.GoBack())
            return;

        var dailyVm = Pages.AsValueEnumerable().OfType<DailyRecommendViewModel>().FirstOrDefault();
        if (dailyVm != null) _navigationService.NavigateRoot(dailyVm);
    }


    public void ForceCloseDesktopLyric()
    {
        _isClosingDesktopLyricForShutdown = true;
        _desktopLyricWindowService.Close();
    }

    private void OnUiPreferencesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IUiPreferencesState.Current))
        {
            ApplyCustomBackgroundImage(_uiPreferencesState.Current.AppBackground);
            BottomPlaybackBarMaterial = (VelaSurfaceMaterial)_uiPreferencesState.Current.BottomPlaybackBarMaterial;
        }
    }

    private void ApplyCustomBackgroundImage(AppBackgroundPreferences preferences)
    {
        ApplyCustomBackgroundImage(
            preferences.UseCustomImage,
            preferences.CustomImagePath,
            preferences.CustomImageOpacity,
            preferences.CustomImageBlurRadius,
            preferences.SurfaceStyle);
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _startupDailyRecommendReady.TrySetResult();
        _connectivityCoordinator.StateChanged -= OnConnectivityStateChanged;
        Interlocked.Increment(ref _customBackgroundVersion);
        _messenger.UnregisterAll(this);
        _uiPreferencesState.PropertyChanged -= OnUiPreferencesChanged;
        _settingViewModel.CheckForUpdateRequested -= OnCheckForUpdateRequested;
        _desktopLyricWindowService.IsOpenChanged -= OnDesktopLyricWindowStateChanged;
        _taskbarLyricsService.IsEnabledChanged -= OnTaskbarLyricsStateChanged;
        _navigationService.CurrentPageChanged -= OnNavigationCurrentPageChanged;
        PlaylistsViewModel.Items.CollectionChanged -= OnPlaylistItemsChanged;
        PlaylistsViewModel.PropertyChanged -= OnPlaylistViewModelPropertyChanged;
        _transientPageHost.CurrentPage = null;
        GC.SuppressFinalize(this);
    }

}
