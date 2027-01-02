using KaMusic.Cli.Graphics;
using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KaMusic.Cli.Services.MediaSession;
using KaMusic.Cli.Tui;
using KaMusic.Cli.Views;
using KuGou.Net.Abstractions.Models;
using KugouPlayer.ListeningHistory;

namespace KaMusic.Cli;

// 终端播放器主控制器：单线程事件循环、焦点与模态路由、异步页面加载与差量渲染。

internal enum FocusZone
{
    Navigation,
    Content
}

internal enum LocalInputModalMode
{
    None,
    ImportPath,
    CreatePlaylist,
    CreateOnlinePlaylist
}

internal sealed partial class TerminalApp : IAsyncDisposable
{
    private const int SettingsHeaderItemCount = 18;
    private const int SeekStepSeconds = 10;
    private static int SettingsItemCount => SettingsHeaderItemCount + 10;

    private static readonly TerminalPage[] Pages =
    [
        TerminalPage.Daily,
        TerminalPage.PersonalFm,
        TerminalPage.Discover,
        TerminalPage.LocalMusic,
        TerminalPage.Search,
        TerminalPage.MyPlaylists,
        TerminalPage.Queue,
        TerminalPage.Settings,
        TerminalPage.Account,
        TerminalPage.History
    ];

    private static readonly TerminalImageMode[] ImageModes =
    [
        TerminalImageMode.Auto,
        TerminalImageMode.Kitty,
        TerminalImageMode.ITerm,
        TerminalImageMode.Sixel,
        TerminalImageMode.Blocks,
        TerminalImageMode.Off
    ];

    private static readonly TerminalThemeMode[] ThemeModes =
    [
        TerminalThemeMode.Auto,
        TerminalThemeMode.Dark,
        TerminalThemeMode.Light
    ];

    private readonly UiDispatcher _dispatcher = new();
    private readonly TerminalSettingsStore _settingsStore = new();
    private readonly TerminalAppSettings _settings;
    private readonly TerminalKugouClients _clients;
    private readonly TerminalDataService _data;
    private readonly TerminalVipEntitlementService _vipEntitlement;
    private readonly TerminalLyricsService _lyrics;
    private readonly TerminalPersonalFmService _personalFm;
    private readonly TerminalPlaybackService _playback;
    private readonly ITerminalMediaSession _mediaSession;
    private readonly ImageCache _images;
    private readonly Canvas _canvas = new();
    private readonly TerminalRenderer _renderer = new();
    private TerminalThemeKind _detectedThemeKind = TerminalThemeKind.Dark;
    private Theme _theme = Theme.Dark;
    private readonly VisualizerView _visualizer = new();
    private readonly LoginController _login;
    private readonly TerminalUpdateService _updater = new();
    private readonly ExploreViewState _exploreState = new();
    private readonly PersonalFmHitRegions _fmHitRegions = new();
    private readonly List<TerminalSongItem> _fmPreviewSongs = [];
    private TerminalPersonalFmMode _fmMode = TerminalPersonalFmMode.Normal;
    private TerminalPersonalFmSongPoolId _fmSongPoolId = TerminalPersonalFmSongPoolId.Taste;
    private bool _fmLoading;
    private int _fmLoadVersion;
    private readonly TextField _searchInput = new("输入歌名、歌手或专辑关键词", 64);
    private readonly TextField _localPathInput = new("输入本地音乐文件夹或音频文件路径（支持 ~ 展开）", 260);
    private readonly TextField _localPlaylistNameInput = new("输入新建本地歌单名称", 64);
    private readonly Dictionary<TerminalPage, int> _savedSelection = [];
    private TerminalInput? _input;

    private TerminalPage _page = TerminalPage.Daily;
    private FocusZone _focus = FocusZone.Content;
    private readonly List<TerminalSongItem> _songs = [];
    private readonly List<TerminalPlaylistItem> _playlists = [];
    private readonly List<TerminalPlaylistItem> _searchAlbums = [];
    private readonly List<SearchAuthorItem> _searchSingers = [];
    private TerminalSearchTab _searchTab = TerminalSearchTab.Songs;
    private TerminalHistorySnapshot _historySnapshot = new();
    private TerminalHistoryTab _historyTab = TerminalHistoryTab.Timeline;
    private ListeningRangeKind _historyRange = ListeningRangeKind.Last30Days;
    private bool _commentModalOpen;
    private TerminalSongItem? _commentTargetSong;
    private MusicCommentOrder _commentOrder = MusicCommentOrder.Hot;
    private int _commentPageNumber = 1;
    private TerminalCommentPage? _commentPage;
    private int _commentSelectedIndex;
    private bool _commentLoading;
    private int _commentLoadVersion;
    private bool _confirmModalOpen;
    private string _confirmTitle = "";
    private string _confirmMessage = "";
    private string _confirmLabel = "确认";
    private bool _confirmSelected = true;
    private Func<Task>? _confirmAction;
    private TerminalPlaylistItem? _openedPlaylist;
    private int _playlistReturnIndex;
    private TerminalSingerDetail? _openedSinger;
    private int _singerReturnIndex;
    private TerminalPlaylistItem? _singerReturnPlaylist;
    private TerminalSingerDetail? _singerReturnSinger;
    private bool _singerReturnFromSinger;
    private bool _openedFromSinger;
    private bool _singerPickerOpen;
    private int _singerPickerIndex;
    private IReadOnlyList<(long Id, string Name)> _singerPickerItems = [];
    private bool _playlistPickerOpen;
    private int _playlistPickerIndex;
    private TerminalSongItem? _playlistPickerTargetSong;
    private readonly List<TerminalPlaylistItem> _playlistPickerItems = [];
    private TerminalUserProfile _profile = new();
    private string _title = "每日推荐";
    private string _searchKeyword = "";
    private string _status = "启动中";
    private int _selectedIndex;
    private int _settingsIndex;
    private int _loadVersion;
    private bool _isLoading;
    private bool _showingSongs = true;
    private bool _searchModalOpen;
    private LocalInputModalMode _localModalMode;
    private bool _loginPromptOpen;
    private string? _loginPromptSongName;
    private bool _helpModalOpen;
    private bool _exitConfirmOpen;
    private bool _exitConfirmSelected = true;
    private bool _isImmersive;
    private volatile bool _exitRequested;
    private bool _dirty = true;

    public bool UpdateRequested { get; private set; }

    public void RequestShutdown(string reason)
    {
        _ = reason;
        _exitRequested = true;
        _dispatcher.Wake();
    }

    public TerminalApp()
    {
        _settings = _settingsStore.Load();
        _clients = TerminalKugouClientFactory.Create();
        _data = new TerminalDataService(_clients, settingsProvider: () => _settings);
        _vipEntitlement = new TerminalVipEntitlementService(_clients);
        _lyrics = new TerminalLyricsService(_clients.Runtime.Lyrics);
        _personalFm = new TerminalPersonalFmService(_clients, _data.IsLiked);
        _personalFm.StateChanged += () => _dispatcher.Post(() =>
        {
            if (_personalFm.IsActive)
            {
                _fmMode = _personalFm.CurrentMode;
                _fmSongPoolId = _personalFm.CurrentSongPoolId;
            }

            RequestRender();
        });
        // 复用 KaMusicRuntime 统一的 PlaybackHistoryService（共用 kugou-player.db，且联动云端历史、CSCC 与听歌等级同步）
        // 以及 QueueCacheStore（与桌面端共享播放队列缓存，实现跨端无缝续播）。
        _playback = new TerminalPlaybackService(
            _clients.Song,
            _lyrics,
            _settingsStore,
            _settings,
            _vipEntitlement,
            () => _clients.User.IsLoggedIn(),
            _personalFm,
            listeningRecorder: null,
            _clients.Runtime.PlaybackCoordinator,
            _clients.Runtime.TrackSourceRecovery,
            _clients.Runtime.PlaybackHistory,
            _clients.Runtime.QueueCacheStore,
            _clients.Runtime.LyricOffsets);
        if (_clients.User.IsLoggedIn())
            _clients.Runtime.CloudListeningSync.NotifyAuthStateChanged(true);
        _playback.LoginRequired += OnPlaybackLoginRequired;
        InitializeP1();
        _mediaSession = TerminalMediaSessionFactory.Create(_playback, _dispatcher, _clients.Runtime.HttpClientFactory);
        _images = new ImageCache(RequestRender);
        _login = new LoginController(_clients, _images, RequestRender, OnLoginCompletedAsync);
        _renderer.ColorDepth = TerminalCapabilities.DetectColorDepth();
        _renderer.UpdateCellPixelSize(_canvas, TerminalCapabilities.GetCellPixelSize());
        _detectedThemeKind = TerminalCapabilities.DetectThemeKind(probeOsc11: false);
        ApplyTheme();
        _dispatcher.UnhandledException += ex =>
        {
            CliLog.Error("UiDispatcher", $"UI 回调未处理异常 page={_page}", ex);
            _status = ex.Message;
            _dirty = true;
        };
    }

    private void OnPlaybackLoginRequired(TerminalSongItem song)
    {
        _loginPromptSongName = song.Name;
        _loginPromptOpen = true;
        _status = $"请先登录：登录后才能播放在线音乐《{song.Name}》";
        RequestRender();
    }

    public Task RunAsync()
    {
        const long slowTickThresholdMs = 1000;
        const long stallWarnThresholdMs = 10_000;
        const long stallRepeatIntervalMs = 30_000;

        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_dispatcher);
        _renderer.Enter();
        _detectedThemeKind = TerminalCapabilities.DetectThemeKind();
        ApplyTheme();
        _mediaSession.Start();
        StartP1Services();
        _input = new TerminalInput(_dispatcher.Wake);

        var loopPhase = "Init";
        var lastHeartbeatTick = Environment.TickCount64;
        var lastStallWarnTick = 0L;
        var stalled = false;
        using var watchdog = new Timer(_ =>
        {
            var nowTick = Environment.TickCount64;
            var elapsed = nowTick - Volatile.Read(ref lastHeartbeatTick);
            if (elapsed >= stallWarnThresholdMs)
            {
                if (!stalled || nowTick - lastStallWarnTick >= stallRepeatIntervalMs)
                {
                    stalled = true;
                    lastStallWarnTick = nowTick;
                    CliLog.Warn(
                        "MainLoop",
                        $"主循环疑似卡死 elapsed={elapsed}ms phase={Volatile.Read(ref loopPhase)} page={_page}");
                }
            }
            else if (stalled)
            {
                stalled = false;
                CliLog.Info("MainLoop", $"主循环恢复响应 phase={Volatile.Read(ref loopPhase)} page={_page}");
            }
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));

        try
        {
            ObserveTask(InitializeAsync(), "Initialize");
            var nextTick = Environment.TickCount64;

            while (!_exitRequested)
            {
                var tickStart = Environment.TickCount64;
                Volatile.Write(ref lastHeartbeatTick, tickStart);

                Volatile.Write(ref loopPhase, "Key");
                while (_input.TryReadKey(out var key))
                {
                    ObserveTask(HandleKeyAsync(key), "HandleKey");
                    _dirty = true;
                }

                Volatile.Write(ref loopPhase, "Mouse");
                while (_input.TryReadMouse(out var mouse))
                {
                    ObserveTask(HandleMouseAsync(mouse), "HandleMouse");
                    _dirty = true;
                }

                var afterInput = Environment.TickCount64;
                Volatile.Write(ref loopPhase, "Drain");
                if (_dispatcher.Drain())
                {
                    _dirty = true;
                }

                var afterDrain = Environment.TickCount64;
                var now = afterDrain;
                if (_dirty || now >= nextTick)
                {
                    Volatile.Write(ref loopPhase, "Render");
                    RenderFrame();
                    _dirty = false;
                    Volatile.Write(ref loopPhase, "Snapshot");
                    var snapshot = _playback.GetSnapshot();
                    nextTick = now + GetFrameIntervalMs(snapshot);
                }

                var tickEnd = Environment.TickCount64;
                Volatile.Write(ref lastHeartbeatTick, tickEnd);
                var activeMs = tickEnd - tickStart;
                if (activeMs >= slowTickThresholdMs)
                {
                    CliLog.Warn(
                        "MainLoop",
                        $"主循环单帧耗时过长 total={activeMs}ms input={afterInput - tickStart}ms drain={afterDrain - afterInput}ms render={tickEnd - afterDrain}ms page={_page}");
                }

                var wait = (int)Math.Clamp(nextTick - tickEnd, 5, 45);
                if (!_input.HasPending)
                {
                    Volatile.Write(ref loopPhase, "Wait");
                    _dispatcher.Wait(wait);
                }
            }
        }
        finally
        {
            watchdog.Change(Timeout.Infinite, Timeout.Infinite);
            _input.Dispose();
            _login.Dispose();
            _renderer.Exit();
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        return Task.CompletedTask;
    }

    // 捕获即发即忘异步任务的异常并写入日志，避免异常静默丢失。
    private void ObserveTask(Task task, string context)
    {
        if (task.IsCompleted)
        {
            if (task.IsFaulted && task.Exception != null)
            {
                var ex = task.Exception.GetBaseException();
                CliLog.Error(context, $"异步任务异常 page={_page}", ex);
                _status = ex.Message;
                _dirty = true;
            }

            return;
        }

        _ = task.ContinueWith(
            static (t, state) =>
            {
                var (app, ctx) = ((TerminalApp, string))state!;
                var ex = t.Exception?.GetBaseException();
                if (ex == null)
                {
                    return;
                }

                CliLog.Error(ctx, $"异步任务异常 page={app._page}", ex);
                app._dispatcher.Post(() =>
                {
                    app._status = ex.Message;
                    app._dirty = true;
                });
            },
            (this, context),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task InitializeAsync()
    {
        _ = CheckUpdateInBackgroundAsync(silentWhenLatest: true);
        if (await _playback.RestoreCachedQueueAsync())
        {
            RequestRender();
        }

        _profile = await _data.GetUserProfileAsync();
        if (_profile.IsLoggedIn)
        {
            _ = EnsureDailyVipInBackgroundAsync();
            _ = _data.EnsureLikeListLoadedAsync();
        }

        await LoadPageAsync(_page);
    }

    private async Task CheckUpdateInBackgroundAsync(bool silentWhenLatest)
    {
        try
        {
            if (!silentWhenLatest)
            {
                _status = "正在检查 npm (@linsxyx/kamusic) 最新版本...";
                RequestRender();
            }

            var (hasUpdate, message) = await _updater.CheckForUpdateAsync();
            if (hasUpdate || !silentWhenLatest)
            {
                _status = message;
            }

            RequestRender();
        }
        catch (Exception ex)
        {
            if (!silentWhenLatest)
            {
                _status = $"检查更新失败：{ex.Message}";
                RequestRender();
            }
        }
    }

    private void TriggerCheckOrApplyUpdate()
    {
        if (_updater.HasUpdate)
        {
            if (!_updater.SupportsInPlaceNpmUpdate)
            {
                _status = $"发现新版本 v{_updater.LatestVersion}，当前为独立二进制，请前往 {TerminalUpdateService.ReleasesUrl} 下载更新";
                RequestRender();
                return;
            }

            UpdateRequested = true;
            _exitRequested = true;
            return;
        }

        _ = CheckUpdateInBackgroundAsync(silentWhenLatest: false);
    }

    private async Task OnLoginCompletedAsync(string nickname)
    {
        _profile = await _data.GetUserProfileAsync();
        if (!string.IsNullOrWhiteSpace(nickname) && _profile.Name.StartsWith("用户 ", StringComparison.Ordinal))
        {
            _profile = new TerminalUserProfile
            {
                IsLoggedIn = true,
                UserId = _profile.UserId,
                Name = nickname,
                AvatarUrl = _profile.AvatarUrl,
                VipType = _profile.VipType
            };
        }

        _clients.Runtime.CloudListeningSync.NotifyAuthStateChanged(true);
        _status = $"登录成功：{_profile.Name}";
        RequestRender();
        _ = EnsureDailyVipInBackgroundAsync();
        _ = _data.EnsureLikeListLoadedAsync();
        await LoadPageAsync(TerminalPage.Daily, force: true);
    }

    private async Task EnsureDailyVipInBackgroundAsync()
    {
        try
        {
            var result = await _vipEntitlement.TryEnsureDailyVipAsync();
            _status = result.Summary;
            _profile = await _data.GetUserProfileAsync();
            RequestRender();
        }
        catch (Exception ex)
        {
            _status = $"VIP 初始化失败：{ex.Message}";
            RequestRender();
        }
    }

    private void RequestRender()
    {
        _dirty = true;
        _dispatcher.Wake();
    }

    private async Task HandleKeyAsync(ConsoleKeyInfo key)
    {
        if (_exitConfirmOpen)
        {
            HandleExitConfirmKey(key);
            return;
        }

        if (_confirmModalOpen)
        {
            await HandleConfirmModalKeyAsync(key);
            return;
        }

        if (_loginPromptOpen)
        {
            await HandleLoginPromptKeyAsync(key);
            return;
        }

        if (_helpModalOpen)
        {
            _helpModalOpen = false;
            _renderer.Invalidate();
            return;
        }

        if (_commentModalOpen)
        {
            await HandleCommentModalKeyAsync(key);
            return;
        }

        if (_localModalMode != LocalInputModalMode.None)
        {
            await HandleLocalModalKeyAsync(key);
            return;
        }

        if (_singerPickerOpen)
        {
            await HandleSingerPickerKeyAsync(key);
            return;
        }

        if (_playlistPickerOpen)
        {
            await HandlePlaylistPickerKeyAsync(key);
            return;
        }

        if (_searchModalOpen)
        {
            await HandleSearchModalKeyAsync(key);
            return;
        }

        if (_commandPaletteOpen)
        {
            await HandleCommandPaletteKeyAsync(key);
            return;
        }

        if (_listFilterEditing)
        {
            HandleInlineFilterKey(key);
            return;
        }

        // 在账号页的输入框处于焦点时，优先把字符键交给输入框。
        if (_page == TerminalPage.Account && _focus == FocusZone.Content && _login.IsEditingText)
        {
            if (key.Key == ConsoleKey.Escape)
            {
                _focus = FocusZone.Navigation;
                return;
            }

            if (await _login.HandleKeyAsync(key))
            {
                return;
            }
        }

        // 全局功能键
        switch (key.Key)
        {
            case ConsoleKey.F5:
                _isImmersive = false;
                await SwitchToAccountAsync(LoginTab.Qr);
                return;
            case ConsoleKey.F6:
                _isImmersive = false;
                await SwitchToAccountAsync(LoginTab.Sms);
                return;
            case ConsoleKey.F9:
                Logout();
                return;
        }

        if ((key.Key == ConsoleKey.K && (key.Modifiers & ConsoleModifiers.Control) != 0) ||
            key.KeyChar == ';')
        {
            OpenCommandPalette();
            return;
        }

        if (key.KeyChar == '?')
        {
            _helpModalOpen = true;
            return;
        }

        if (key.Key == ConsoleKey.Oem2 || key.KeyChar == '/')
        {
            _isImmersive = false;
            _searchModalOpen = true;
            return;
        }

        if (!_isImmersive &&
            ((key.Key == ConsoleKey.F && (key.Modifiers & ConsoleModifiers.Control) != 0) ||
             key.KeyChar == '\\'))
        {
            OpenInlineFilter();
            return;
        }

        if (_isImmersive)
        {
            await HandleImmersiveKeyAsync(key);
            return;
        }

        // 数字键 1-9 与 0 直接切页
        if ((key.KeyChar is >= '1' and <= '9' || key.KeyChar == '0') &&
            !(_page == TerminalPage.Account && _focus == FocusZone.Content))
        {
            var idx = key.KeyChar == '0' ? 9 : key.KeyChar - '1';
            if (idx < Pages.Length)
            {
                _focus = FocusZone.Content;
                await SetPageAsync(Pages[idx]);
                return;
            }
        }

        if (_page == TerminalPage.Account && _focus == FocusZone.Content)
        {
            if (key.KeyChar == 'L')
            {
                Logout();
                return;
            }

            if (key.KeyChar is 'v' or 'V')
            {
                _ = EnsureDailyVipInBackgroundAsync();
                return;
            }

            if (await _login.HandleKeyAsync(key))
            {
                return;
            }
        }

        switch (key.Key)
        {
            case ConsoleKey.Tab:
                _focus = _focus == FocusZone.Navigation ? FocusZone.Content : FocusZone.Navigation;
                break;
            case ConsoleKey.LeftArrow:
            case ConsoleKey.H:
                if (_page == TerminalPage.Settings && _focus == FocusZone.Content)
                {
                    AdjustSetting(-1);
                }
                else if (IsExploreCardViewActive() && _focus == FocusZone.Content)
                {
                    MoveExploreCard(-1, 0);
                }
                else
                {
                    await CyclePageAsync(-1);
                }

                break;
            case ConsoleKey.RightArrow:
            case ConsoleKey.L when key.KeyChar != 'l' && key.KeyChar != 'L':
                if (_page == TerminalPage.Settings && _focus == FocusZone.Content)
                {
                    AdjustSetting(1);
                }
                else if (IsExploreCardViewActive() && _focus == FocusZone.Content)
                {
                    MoveExploreCard(1, 0);
                }
                else
                {
                    await CyclePageAsync(1);
                }

                break;
            case ConsoleKey.UpArrow:
            case ConsoleKey.K:
                if (_focus == FocusZone.Content && IsQueueViewActive() &&
                    ((key.Modifiers & ConsoleModifiers.Shift) != 0 || key.KeyChar == 'K'))
                {
                    MoveSelectedQueueItem(-1);
                }
                else if (_focus == FocusZone.Navigation)
                {
                    await CyclePageAsync(-1);
                }
                else if (IsExploreCardViewActive())
                {
                    MoveExploreCard(0, -1);
                }
                else
                {
                    MoveSelection(-1);
                }

                break;
            case ConsoleKey.DownArrow:
            case ConsoleKey.J:
                if (_focus == FocusZone.Content && IsQueueViewActive() &&
                    ((key.Modifiers & ConsoleModifiers.Shift) != 0 || key.KeyChar == 'J'))
                {
                    MoveSelectedQueueItem(1);
                }
                else if (_focus == FocusZone.Navigation)
                {
                    await CyclePageAsync(1);
                }
                else if (IsExploreCardViewActive())
                {
                    MoveExploreCard(0, 1);
                }
                else
                {
                    MoveSelection(1);
                }

                break;
            case ConsoleKey.PageUp:
                MoveSelection(-12);
                break;
            case ConsoleKey.PageDown:
                MoveSelection(12);
                break;
            case ConsoleKey.Home:
                JumpSelection(false);
                break;
            case ConsoleKey.End:
                JumpSelection(true);
                break;
            case ConsoleKey.Enter:
                if (_focus == FocusZone.Navigation)
                {
                    _focus = FocusZone.Content;
                }
                else if (_page == TerminalPage.PersonalFm && _openedPlaylist == null && _openedSinger == null)
                {
                    await StartOrTogglePersonalFmAsync();
                }
                else
                {
                    await ActivateSelectionAsync();
                }

                break;
            case ConsoleKey.Backspace:
                ReturnFromDetail();
                break;
            case ConsoleKey.Spacebar:
                if (_page == TerminalPage.PersonalFm && !_personalFm.IsActive && _openedPlaylist == null && _openedSinger == null)
                {
                    await StartOrTogglePersonalFmAsync();
                }
                else
                {
                    _playback.TogglePlayPause();
                }

                break;
            case ConsoleKey.N:
                await _playback.PlayNextAsync();
                break;
            case ConsoleKey.B:
                await _playback.PlayPreviousAsync();
                break;
            case ConsoleKey.Oem4:
                if (_openedSinger != null)
                {
                    await CycleSingerTabAsync(-1);
                }
                else if (IsExploreCardViewActive())
                {
                    CycleExploreTab(-1);
                }
                else if (IsSearchViewActive())
                {
                    CycleSearchTab(-1);
                }
                else if (IsHistoryViewActive())
                {
                    CycleHistoryTab(-1);
                }
                else
                {
                    _playback.SeekRelative(TimeSpan.FromSeconds(-SeekStepSeconds));
                }

                break;
            case ConsoleKey.Oem6:
                if (_openedSinger != null)
                {
                    await CycleSingerTabAsync(1);
                }
                else if (IsExploreCardViewActive())
                {
                    CycleExploreTab(1);
                }
                else if (IsSearchViewActive())
                {
                    CycleSearchTab(1);
                }
                else if (IsHistoryViewActive())
                {
                    CycleHistoryTab(1);
                }
                else
                {
                    _playback.SeekRelative(TimeSpan.FromSeconds(SeekStepSeconds));
                }

                break;
            case ConsoleKey.OemComma:
                if (_openedSinger != null)
                {
                    await CycleSingerTabAsync(-1);
                }
                else if (IsExploreCardViewActive() && _exploreState.ActiveTab == TerminalExploreTab.Playlists)
                {
                    await CycleExploreTagAsync(-1);
                }
                else
                {
                    _playback.CyclePlaybackSpeed(-1);
                }

                break;
            case ConsoleKey.OemPeriod:
                if (_openedSinger != null)
                {
                    await CycleSingerTabAsync(1);
                }
                else if (IsExploreCardViewActive() && _exploreState.ActiveTab == TerminalExploreTab.Playlists)
                {
                    await CycleExploreTagAsync(1);
                }
                else
                {
                    _playback.CyclePlaybackSpeed(1);
                }

                break;
            case ConsoleKey.Add:
            case ConsoleKey.OemPlus:
                if (_page == TerminalPage.Settings && _focus == FocusZone.Content)
                {
                    AdjustSetting(1);
                }
                else
                {
                    _playback.ChangeVolume(0.05f);
                }

                break;
            case ConsoleKey.Subtract:
            case ConsoleKey.OemMinus:
                if (_page == TerminalPage.Settings && _focus == FocusZone.Content)
                {
                    AdjustSetting(-1);
                }
                else
                {
                    _playback.ChangeVolume(-0.05f);
                }

                break;
            case ConsoleKey.S:
                if (_openedSinger != null)
                {
                    await SwitchSingerSortAsync();
                }
                else
                {
                    _playback.ToggleShuffle();
                }

                break;
            case ConsoleKey.T:
                _playback.ToggleSeamlessTransition();
                break;
            case ConsoleKey.A:
                EnqueueNextForCurrentOrSelected();
                break;
            case ConsoleKey.F:
                await OpenAddToPlaylistPickerAsync();
                break;
            case ConsoleKey.G:
                await JumpToSingerAsync();
                break;
            case ConsoleKey.L:
                if (key.KeyChar == 'L')
                {
                    Logout();
                }
                else
                {
                    _playback.CycleLyricMode();
                }

                break;
            case ConsoleKey.P:
                if (key.KeyChar == 'P' && IsQueueViewActive())
                {
                    JumpToCurrentQueueTrack();
                }
                else
                {
                    CycleImageMode();
                }

                break;
            case ConsoleKey.I:
                _isImmersive = true;
                _renderer.Invalidate();
                break;
            case ConsoleKey.V:
                if (_openedSinger != null && _openedPlaylist == null)
                {
                    await SetSingerTabAsync(_openedSinger.Tab == TerminalSingerTab.Albums
                        ? TerminalSingerTab.HotSongs
                        : TerminalSingerTab.Albums);
                }
                else if (_page == TerminalPage.PersonalFm && _openedPlaylist == null)
                {
                    var nextPool = _fmSongPoolId == TerminalPersonalFmSongPoolId.Taste
                        ? TerminalPersonalFmSongPoolId.Style
                        : TerminalPersonalFmSongPoolId.Taste;
                    await SwitchPersonalFmSongPoolAsync(nextPool);
                }
                else if (IsSearchViewActive())
                {
                    CycleSearchTab(1);
                }
                else if (IsHistoryViewActive())
                {
                    CycleHistoryTab(1);
                }

                break;
            case ConsoleKey.W:
                await OpenCommentsModalAsync();
                break;
            case ConsoleKey.M:
                if (_page == TerminalPage.PersonalFm && _openedPlaylist == null && _openedSinger == null)
                {
                    await SwitchPersonalFmModeAsync(TerminalPersonalFmPresentation.GetNextMode(_fmMode));
                }
                else if (IsHistoryViewActive())
                {
                    _historyRange = HistoryView.NextRange(_historyRange);
                    await LoadPageAsync(TerminalPage.History, force: true);
                }

                break;
            case ConsoleKey.O:
                if (_page == TerminalPage.LocalMusic)
                {
                    OpenLocalInputModal(LocalInputModalMode.ImportPath);
                }

                break;
            case ConsoleKey.C:
                if (key.KeyChar == 'C' && IsQueueViewActive())
                {
                    ClearPlaybackQueue();
                }
                else if (_page == TerminalPage.LocalMusic && _openedPlaylist == null)
                {
                    OpenLocalInputModal(LocalInputModalMode.CreatePlaylist);
                }
                else if (_page == TerminalPage.MyPlaylists && _openedPlaylist == null && _openedSinger == null)
                {
                    if (!_profile.IsLoggedIn)
                    {
                        ShowLoginPrompt("新建在线歌单");
                    }
                    else
                    {
                        OpenLocalInputModal(LocalInputModalMode.CreateOnlinePlaylist);
                    }
                }
                else if (_page == TerminalPage.PersonalFm && _openedPlaylist == null && _openedSinger == null)
                {
                    await ToggleFavoriteForCurrentOrSelectedAsync();
                }

                break;
            case ConsoleKey.Z:
                if (IsQueueViewActive() || _playback.CanUndoClearQueue)
                {
                    await UndoClearPlaybackQueueAsync();
                }

                break;
            case ConsoleKey.X:
            case ConsoleKey.Delete:
                if (_page == TerminalPage.Queue && _selectedIndex >= 0 && _selectedIndex < _songs.Count)
                {
                    _playback.RemoveFromQueueAt(_selectedIndex);
                    _songs.Clear();
                    _songs.AddRange(_playback.Queue);
                    _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _songs.Count - 1));
                }
                else if (_page == TerminalPage.LocalMusic)
                {
                    await DeleteSelectedLocalItemAsync();
                }
                else if (_page == TerminalPage.MyPlaylists && _openedSinger == null)
                {
                    RequestDeleteSelectedOnlineItem();
                }

                break;
            case ConsoleKey.D:
                if (_page == TerminalPage.PersonalFm)
                {
                    await DislikePersonalFmAsync();
                }

                break;
            case ConsoleKey.E:
                if (_page == TerminalPage.Settings)
                {
                    _playback.ToggleSurround();
                }
                else
                {
                    await SetPageAsync(TerminalPage.Settings);
                }

                break;
            case ConsoleKey.R:
                if (key.KeyChar == 'R')
                {
                    _playback.ToggleRepeatOne();
                }
                else
                {
                    await LoadPageAsync(_page, force: true);
                }

                break;
            case ConsoleKey.U:
                TriggerCheckOrApplyUpdate();
                break;
            case ConsoleKey.Escape:
                if (!ReturnFromDetail())
                {
                    _focus = _focus == FocusZone.Content ? FocusZone.Navigation : FocusZone.Content;
                }

                break;
            case ConsoleKey.Q:
                if (!ReturnFromDetail())
                {
                    _exitConfirmOpen = true;
                    _exitConfirmSelected = true;
                }

                break;
        }
    }

    private async Task HandleImmersiveKeyAsync(ConsoleKeyInfo key)
    {
        if (key.KeyChar == '<')
        {
            _playback.AdjustCurrentTrackLyricOffsetMs(-200);
            _status = _playback.StatusMessage;
            return;
        }

        if (key.KeyChar == '>')
        {
            _playback.AdjustCurrentTrackLyricOffsetMs(200);
            _status = _playback.StatusMessage;
            return;
        }

        if (key.KeyChar == '0')
        {
            _playback.ResetCurrentTrackLyricOffset();
            _status = _playback.StatusMessage;
            return;
        }

        switch (key.Key)
        {
            case ConsoleKey.Escape:
                if (IsImmersiveLyricBrowsing())
                {
                    CancelImmersiveLyricBrowse();
                    return;
                }

                _isImmersive = false;
                _renderer.Invalidate();
                break;
            case ConsoleKey.I:
            case ConsoleKey.Q:
            case ConsoleKey.Backspace:
                CancelImmersiveLyricBrowse();
                _isImmersive = false;
                _renderer.Invalidate();
                break;
            case ConsoleKey.J:
                StepImmersiveLyricBrowse(1, _playback.GetSnapshot());
                break;
            case ConsoleKey.K:
                StepImmersiveLyricBrowse(-1, _playback.GetSnapshot());
                break;
            case ConsoleKey.Enter:
                CommitImmersiveLyricBrowse();
                break;
            case ConsoleKey.Spacebar:
                _playback.TogglePlayPause();
                break;
            case ConsoleKey.LeftArrow:
            case ConsoleKey.Oem4:
                _playback.SeekRelative(TimeSpan.FromSeconds(-SeekStepSeconds));
                break;
            case ConsoleKey.RightArrow:
            case ConsoleKey.Oem6:
                _playback.SeekRelative(TimeSpan.FromSeconds(SeekStepSeconds));
                break;
            case ConsoleKey.UpArrow:
            case ConsoleKey.Add:
            case ConsoleKey.OemPlus:
                _playback.ChangeVolume(0.05f);
                break;
            case ConsoleKey.DownArrow:
            case ConsoleKey.Subtract:
            case ConsoleKey.OemMinus:
                _playback.ChangeVolume(-0.05f);
                break;
            case ConsoleKey.N:
                await _playback.PlayNextAsync();
                break;
            case ConsoleKey.B:
                await _playback.PlayPreviousAsync();
                break;
            case ConsoleKey.L:
                _playback.CycleLyricMode();
                break;
            case ConsoleKey.P:
                if (key.KeyChar == 'P' && IsQueueViewActive())
                {
                    JumpToCurrentQueueTrack();
                }
                else
                {
                    CycleImageMode();
                }

                break;
            case ConsoleKey.S:
                _playback.ToggleShuffle();
                break;
            case ConsoleKey.R:
                _playback.ToggleRepeatOne();
                break;
            case ConsoleKey.T:
                _playback.ToggleSeamlessTransition();
                break;
            case ConsoleKey.A:
                EnqueueNextForCurrentOrSelected();
                break;
            case ConsoleKey.F:
                await OpenAddToPlaylistPickerAsync();
                break;
            case ConsoleKey.G:
                await JumpToSingerAsync();
                break;
            case ConsoleKey.W:
                await OpenCommentsModalAsync();
                break;
            case ConsoleKey.OemComma:
                _playback.CyclePlaybackSpeed(-1);
                break;
            case ConsoleKey.OemPeriod:
                _playback.CyclePlaybackSpeed(1);
                break;
        }
    }

    private async Task HandleLoginPromptKeyAsync(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.Enter:
            case ConsoleKey.F5:
                _loginPromptOpen = false;
                _isImmersive = false;
                _renderer.Invalidate();
                await SwitchToAccountAsync(LoginTab.Qr);
                break;
            case ConsoleKey.F6:
                _loginPromptOpen = false;
                _isImmersive = false;
                _renderer.Invalidate();
                await SwitchToAccountAsync(LoginTab.Sms);
                break;
            case ConsoleKey.Escape:
            case ConsoleKey.Backspace:
            case ConsoleKey.Q:
                _loginPromptOpen = false;
                _renderer.Invalidate();
                break;
        }
    }

    private void OpenLocalInputModal(LocalInputModalMode mode)
    {
        _localModalMode = mode;
        if (mode is LocalInputModalMode.CreatePlaylist or LocalInputModalMode.CreateOnlinePlaylist)
        {
            _localPlaylistNameInput.Text = "";
        }
    }

    private async Task HandleLocalModalKeyAsync(ConsoleKeyInfo key)
    {
        var activeInput = _localModalMode is LocalInputModalMode.CreatePlaylist or LocalInputModalMode.CreateOnlinePlaylist
            ? _localPlaylistNameInput
            : _localPathInput;

        switch (key.Key)
        {
            case ConsoleKey.Escape:
                _localModalMode = LocalInputModalMode.None;
                _renderer.Invalidate();
                return;
            case ConsoleKey.Enter:
                var mode = _localModalMode;
                var value = activeInput.Text.Trim();
                _localModalMode = LocalInputModalMode.None;
                _renderer.Invalidate();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    await ExecuteLocalModalActionAsync(mode, value);
                }

                return;
        }

        activeInput.HandleKey(key);
    }

    // 执行本地音乐歌单导入、新建本地歌单或新建在线歌单操作，并同步刷新对应视图。
    private async Task ExecuteLocalModalActionAsync(LocalInputModalMode mode, string rawValue)
    {
        try
        {
            if (mode == LocalInputModalMode.CreateOnlinePlaylist)
            {
                _status = $"正在创建在线歌单「{rawValue}」...";
                RequestRender();
                var (ok, message) = await _data.CreateOnlinePlaylistAsync(rawValue);
                _status = message;
                if (ok)
                {
                    await LoadPageAsync(TerminalPage.MyPlaylists, force: true);
                }

                return;
            }

            if (mode == LocalInputModalMode.CreatePlaylist)
            {
                var created = await _data.LocalMusic.CreatePlaylistAsync(rawValue);
                _status = $"已创建本地歌单：《{created.Name}》（按 o 可向歌单导入音频路径）";
                await LoadPageAsync(TerminalPage.LocalMusic, force: true);
                var idx = _playlists.FindIndex(p => p.LocalPlaylistId == created.LocalPlaylistId);
                if (idx >= 0)
                {
                    _selectedIndex = idx;
                }

                return;
            }

            _isLoading = true;
            _status = $"正在扫描并导入本地音乐：{rawValue} ...";
            RequestRender();

            var targetPlaylistId = _openedPlaylist?.Kind == TerminalPlaylistKind.Local
                ? _openedPlaylist.LocalPlaylistId
                : (long?)null;
            var (playlist, addedCount) = await _data.LocalMusic.ImportPathAsync(rawValue, targetPlaylistId);
            if (_openedPlaylist != null && _openedPlaylist.LocalPlaylistId == playlist.LocalPlaylistId)
            {
                _songs.Clear();
                _songs.AddRange(await _data.LocalMusic.GetPlaylistTracksAsync(playlist.LocalPlaylistId, playlist.Name));
                _openedPlaylist.Count = _songs.Count;
                SyncPlayingFlag();
                _status = $"已向《{playlist.Name}》导入 {addedCount} 首本地歌曲（共 {_songs.Count} 首）";
            }
            else
            {
                await LoadPageAsync(TerminalPage.LocalMusic, force: true);
                var idx = _playlists.FindIndex(p => p.LocalPlaylistId == playlist.LocalPlaylistId);
                if (idx >= 0)
                {
                    _selectedIndex = idx;
                }

                _status = $"本地歌单《{playlist.Name}》导入完成，共 {playlist.Count} 首歌曲";
            }
        }
        catch (Exception ex)
        {
            _status = $"本地导入失败：{ex.Message}";
        }
        finally
        {
            _isLoading = false;
            RequestRender();
        }
    }

    private async Task DeleteSelectedLocalItemAsync()
    {
        if (_openedPlaylist?.Kind == TerminalPlaylistKind.Local)
        {
            var song = SelectedSong();
            if (song == null || song.LocalTrackId <= 0)
            {
                return;
            }

            await _data.LocalMusic.RemoveTrackFromPlaylistAsync(_openedPlaylist.LocalPlaylistId, song.LocalTrackId);
            _songs.RemoveAt(_selectedIndex);
            _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _songs.Count - 1));
            _status = $"已从《{_openedPlaylist.Name}》移除：{song.Name}";
            return;
        }

        var playlist = SelectedPlaylist();
        if (playlist == null || playlist.Kind != TerminalPlaylistKind.Local || playlist.LocalPlaylistId <= 0)
        {
            return;
        }

        await _data.LocalMusic.DeletePlaylistAsync(playlist.LocalPlaylistId);
        _playlists.RemoveAt(_selectedIndex);
        _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _playlists.Count - 1));
        _status = $"已删除本地歌单：《{playlist.Name}》";
    }

    private async Task HandleSearchModalKeyAsync(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.Escape:
                _searchModalOpen = false;
                _renderer.Invalidate();
                return;
            case ConsoleKey.Enter:
                _searchModalOpen = false;
                _renderer.Invalidate();
                var keyword = _searchInput.Text.Trim();
                if (!string.IsNullOrEmpty(keyword))
                {
                    await ExecuteSearchAsync(keyword);
                }

                return;
        }

        _searchInput.HandleKey(key);
    }

    private void HandleExitConfirmKey(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.Q:
            case ConsoleKey.Y:
                _exitRequested = true;
                break;
            case ConsoleKey.Enter:
            case ConsoleKey.Spacebar:
                if (_exitConfirmSelected)
                {
                    _exitRequested = true;
                }
                else
                {
                    _exitConfirmOpen = false;
                    _renderer.Invalidate();
                }

                break;
            case ConsoleKey.Escape:
            case ConsoleKey.N:
            case ConsoleKey.Backspace:
                _exitConfirmOpen = false;
                _renderer.Invalidate();
                break;
            case ConsoleKey.LeftArrow:
            case ConsoleKey.RightArrow:
            case ConsoleKey.Tab:
            case ConsoleKey.H:
            case ConsoleKey.L:
                _exitConfirmSelected = !_exitConfirmSelected;
                break;
        }
    }

    private async Task HandleMouseAsync(MouseEvent mouse)
    {
        if (_exitConfirmOpen)
        {
            if (mouse.Kind is not (MouseKind.LeftDown or MouseKind.LeftDoubleClick or MouseKind.RightDown))
            {
                return;
            }

            if (mouse.Kind == MouseKind.RightDown)
            {
                _exitConfirmOpen = false;
                _renderer.Invalidate();
                return;
            }

            var modal = _canvas.Bounds.Center(Math.Min(46, _canvas.Width - 6), 7);
            if (!modal.Contains(mouse.X, mouse.Y))
            {
                _exitConfirmOpen = false;
                _renderer.Invalidate();
                return;
            }

            var btnY = modal.Y + 4;
            var centerX = modal.X + modal.W / 2;
            if (mouse.Y == btnY)
            {
                if (mouse.X >= centerX - 16 && mouse.X < centerX + 2)
                {
                    _exitRequested = true;
                }
                else if (mouse.X >= centerX + 4 && mouse.X < centerX + 18)
                {
                    _exitConfirmOpen = false;
                    _renderer.Invalidate();
                }
            }

            return;
        }

        if (_loginPromptOpen)
        {
            if (mouse.Kind is not (MouseKind.LeftDown or MouseKind.LeftDoubleClick or MouseKind.RightDown))
            {
                return;
            }

            if (mouse.Kind == MouseKind.RightDown)
            {
                _loginPromptOpen = false;
                _renderer.Invalidate();
                return;
            }

            var modal = _canvas.Bounds.Center(Math.Min(58, _canvas.Width - 6), 8);
            if (!modal.Contains(mouse.X, mouse.Y))
            {
                _loginPromptOpen = false;
                _renderer.Invalidate();
                return;
            }

            var btnY = modal.Y + 5;
            var centerX = modal.X + modal.W / 2;
            if (mouse.Y == btnY)
            {
                if (mouse.X >= centerX - 24 && mouse.X < centerX - 3)
                {
                    _loginPromptOpen = false;
                    _isImmersive = false;
                    _renderer.Invalidate();
                    await SwitchToAccountAsync(LoginTab.Qr);
                }
                else if (mouse.X >= centerX - 1 && mouse.X < centerX + 14)
                {
                    _loginPromptOpen = false;
                    _isImmersive = false;
                    _renderer.Invalidate();
                    await SwitchToAccountAsync(LoginTab.Sms);
                }
                else if (mouse.X >= centerX + 16 && mouse.X < centerX + 28)
                {
                    _loginPromptOpen = false;
                    _renderer.Invalidate();
                }
            }

            return;
        }

        if (_helpModalOpen)
        {
            if (mouse.Kind is MouseKind.LeftDown or MouseKind.RightDown)
            {
                _helpModalOpen = false;
                _renderer.Invalidate();
            }

            return;
        }

        if (_localModalMode != LocalInputModalMode.None)
        {
            var modal = _canvas.Bounds.Center(Math.Min(70, _canvas.Width - 6), 6);
            if (!modal.Contains(mouse.X, mouse.Y))
            {
                if (mouse.Kind is MouseKind.LeftDown or MouseKind.RightDown)
                {
                    _localModalMode = LocalInputModalMode.None;
                    _renderer.Invalidate();
                }

                return;
            }

            if (mouse.Kind == MouseKind.LeftDown && mouse.Y == modal.Y + 2)
            {
                var input = _localModalMode == LocalInputModalMode.CreatePlaylist
                    ? _localPlaylistNameInput
                    : _localPathInput;
                input.SetCursorFromVisualColumn(mouse.X - (modal.X + 2), modal.W - 4);
            }

            return;
        }

        if (_searchModalOpen)
        {
            var modal = _canvas.Bounds.Center(Math.Min(64, _canvas.Width - 6), 5);
            if (!modal.Contains(mouse.X, mouse.Y))
            {
                if (mouse.Kind is MouseKind.LeftDown or MouseKind.RightDown)
                {
                    _searchModalOpen = false;
                    _renderer.Invalidate();
                }

                return;
            }

            if (mouse.Kind == MouseKind.LeftDown && mouse.Y == modal.Y + 2)
            {
                _searchInput.SetCursorFromVisualColumn(mouse.X - (modal.X + 2), modal.W - 4);
            }

            return;
        }

        if (_playlistPickerOpen)
        {
            var h = Math.Min(_playlistPickerItems.Count + 4, 16);
            var modal = _canvas.Bounds.Center(Math.Min(60, _canvas.Width - 6), h);
            if (!modal.Contains(mouse.X, mouse.Y))
            {
                if (mouse.Kind is MouseKind.LeftDown or MouseKind.RightDown)
                {
                    _playlistPickerOpen = false;
                    _renderer.Invalidate();
                }

                return;
            }

            var inner = modal.Inset(2, 1);
            if (mouse.Kind is MouseKind.LeftDown or MouseKind.LeftDoubleClick)
            {
                var clickedRow = mouse.Y - inner.Y;
                var start = WorkspaceViews.ComputeScrollStart(_playlistPickerIndex, _playlistPickerItems.Count, inner.H);
                var targetIdx = start + clickedRow;
                if (targetIdx >= 0 && targetIdx < _playlistPickerItems.Count)
                {
                    _playlistPickerIndex = targetIdx;
                    var chosen = _playlistPickerItems[targetIdx];
                    var song = _playlistPickerTargetSong;
                    _playlistPickerOpen = false;
                    _renderer.Invalidate();
                    if (song != null)
                    {
                        await AddSongToPlaylistAsync(song, chosen);
                    }
                }
            }
            else if (mouse.Kind == MouseKind.WheelUp)
            {
                _playlistPickerIndex = Math.Max(0, _playlistPickerIndex - 1);
                _renderer.Invalidate();
            }
            else if (mouse.Kind == MouseKind.WheelDown)
            {
                _playlistPickerIndex = Math.Min(_playlistPickerItems.Count - 1, _playlistPickerIndex + 1);
                _renderer.Invalidate();
            }

            return;
        }

        if (_singerPickerOpen)
        {
            var h = Math.Min(_singerPickerItems.Count + 4, 14);
            var modal = _canvas.Bounds.Center(Math.Min(50, _canvas.Width - 6), h);
            if (!modal.Contains(mouse.X, mouse.Y))
            {
                if (mouse.Kind is MouseKind.LeftDown or MouseKind.RightDown)
                {
                    _singerPickerOpen = false;
                    _renderer.Invalidate();
                }

                return;
            }

            var inner = modal.Inset(2, 1);
            if (mouse.Kind is MouseKind.LeftDown or MouseKind.LeftDoubleClick)
            {
                var clickedRow = mouse.Y - inner.Y;
                var start = WorkspaceViews.ComputeScrollStart(_singerPickerIndex, _singerPickerItems.Count, inner.H);
                var targetIdx = start + clickedRow;
                if (targetIdx >= 0 && targetIdx < _singerPickerItems.Count)
                {
                    _singerPickerIndex = targetIdx;
                    var chosen = _singerPickerItems[targetIdx];
                    _singerPickerOpen = false;
                    _renderer.Invalidate();
                    await OpenSingerPageAsync(chosen.Id, chosen.Name);
                }
            }
            else if (mouse.Kind == MouseKind.WheelUp)
            {
                _singerPickerIndex = Math.Max(0, _singerPickerIndex - 1);
                _renderer.Invalidate();
            }
            else if (mouse.Kind == MouseKind.WheelDown)
            {
                _singerPickerIndex = Math.Min(_singerPickerItems.Count - 1, _singerPickerIndex + 1);
                _renderer.Invalidate();
            }

            return;
        }

        var bounds = _canvas.Bounds;
        if (_isImmersive)
        {
            HandleImmersiveMouse(mouse, bounds);
            return;
        }

        var barHeight = 4;
        var main = bounds.SkipBottom(barHeight);
        var bar = bounds.TakeBottom(barHeight);
        var navWidth = bounds.W >= 88 ? 22 : 0;
        var hideSidePanel = _page == TerminalPage.PersonalFm && _openedPlaylist == null && _openedSinger == null;
        var sideWidth = !hideSidePanel && bounds.W >= 112 ? Math.Clamp(bounds.W * 28 / 100, 30, 42) : 0;
        var navRect = navWidth > 0 ? main.TakeLeft(navWidth) : Rect.Empty;
        var sideRect = sideWidth > 0 ? main.TakeRight(sideWidth) : Rect.Empty;
        var contentRect = main.SkipLeft(navWidth).SkipRight(sideWidth);

        // 滚轮
        if (mouse.Kind is MouseKind.WheelUp or MouseKind.WheelDown)
        {
            var dir = mouse.Kind == MouseKind.WheelUp ? -1 : 1;
            if (bar.Contains(mouse.X, mouse.Y) || sideRect.Contains(mouse.X, mouse.Y))
            {
                _playback.ChangeVolume(dir < 0 ? 0.05f : -0.05f);
            }
            else if (navRect.Contains(mouse.X, mouse.Y))
            {
                await CyclePageAsync(dir);
            }
            else if (IsExploreCardViewActive())
            {
                MoveExploreCard(0, dir);
            }
            else
            {
                MoveSelection(dir * 3);
            }

            return;
        }

        if (mouse.Kind == MouseKind.RightDown)
        {
            ReturnFromPlaylist();
            return;
        }

        // 底部播放控制栏点击（播放/暂停 & 进度条跳转）
        if (bar.Contains(mouse.X, mouse.Y))
        {
            HandlePlaybackBarMouse(mouse, bar);
            return;
        }

        // 右侧正在播放点击进入沉浸页
        if (sideRect.Contains(mouse.X, mouse.Y))
        {
            if (mouse.Kind == MouseKind.LeftDoubleClick)
            {
                _isImmersive = true;
                _renderer.Invalidate();
            }

            return;
        }

        // 左侧导航栏点击切页
        if (navRect.Contains(mouse.X, mouse.Y))
        {
            _focus = FocusZone.Navigation;
            var inner = navRect.Inset(1, 1);
            var pageIndex = mouse.Y - (inner.Y + 3);
            if (pageIndex >= 0 && pageIndex < Pages.Length)
            {
                _focus = FocusZone.Content;
                await SetPageAsync(Pages[pageIndex]);
            }

            return;
        }

        // 中间内容区点击
        if (contentRect.Contains(mouse.X, mouse.Y))
        {
            _focus = FocusZone.Content;
            await HandleContentMouseAsync(mouse, contentRect);
        }
    }

    private async Task HandleContentMouseAsync(MouseEvent mouse, Rect area)
    {
        if (_page == TerminalPage.Account)
        {
            await _login.HandleMouseAsync(mouse, area.Inset(2, 1));
            return;
        }

        if (_page == TerminalPage.PersonalFm && _openedPlaylist == null && _openedSinger == null)
        {
            await HandlePersonalFmMouseAsync(mouse);
            return;
        }

        var inner = area.Inset(2, 1);
        if (!inner.Contains(mouse.X, mouse.Y))
        {
            return;
        }

        if (_page == TerminalPage.Settings)
        {
            var visible = Math.Max(1, inner.H);
            var start = WorkspaceViews.ComputeScrollStart(_settingsIndex, SettingsItemCount, visible);
            var rowIndex = start + (mouse.Y - inner.Y);
            if (rowIndex >= 0 && rowIndex < SettingsHeaderItemCount)
            {
                var same = _settingsIndex == rowIndex;
                _settingsIndex = rowIndex;
                if (same || mouse.Kind == MouseKind.LeftDoubleClick || mouse.X >= inner.X + 20)
                {
                    AdjustSetting(1);
                }
            }
            else if (rowIndex >= SettingsHeaderItemCount && rowIndex < SettingsItemCount)
            {
                var band = rowIndex - SettingsHeaderItemCount;
                _settingsIndex = rowIndex;
                var sliderX = inner.X + 20;
                var sliderW = Math.Clamp(inner.W - 32, 12, 28);
                if (mouse.X >= sliderX && mouse.X < sliderX + sliderW)
                {
                    var ratio = (mouse.X - sliderX) / (double)Math.Max(1, sliderW - 1);
                    var targetGain = (float)Math.Round(ratio * 24.0 - 12.0);
                    var current = _playback.EqGains[band];
                    _playback.SetEqBand(band, targetGain - current);
                }
            }

            return;
        }

        if (IsExploreCardViewActive())
        {
            await HandleExploreMouseAsync(mouse);
            return;
        }

        if (IsHistoryViewActive())
        {
            if (HistoryView.HitTestRangeToggle(area, mouse.X, mouse.Y))
            {
                _historyRange = HistoryView.NextRange(_historyRange);
                await LoadPageAsync(TerminalPage.History, force: true);
                return;
            }

            var hitHistoryTab = HistoryView.HitTestTab(area, mouse.X, mouse.Y);
            if (hitHistoryTab.HasValue)
            {
                _historyTab = hitHistoryTab.Value;
                _selectedIndex = 0;
                RequestRender();
                return;
            }

            var historyListArea = HistoryView.GetListArea(area);
            var historyCount = CurrentListCount();
            if (historyListArea.Contains(mouse.X, mouse.Y) && historyCount > 0)
            {
                var visible = Math.Max(1, historyListArea.H);
                var start = WorkspaceViews.ComputeScrollStart(_selectedIndex, historyCount, visible);
                var idx = start + (mouse.Y - historyListArea.Y);
                if (idx >= 0 && idx < historyCount)
                {
                    var wasSelected = _selectedIndex == idx;
                    _selectedIndex = idx;
                    if (mouse.Kind == MouseKind.LeftDoubleClick || wasSelected)
                        await ActivateSelectionAsync();
                    else
                        RequestRender();
                }
            }

            return;
        }

        if (IsSearchViewActive())
        {
            var hitSearchTab = WorkspaceViews.HitTestSearchTab(
                area,
                mouse.X,
                mouse.Y,
                _songs.Count,
                _playlists.Count,
                _searchAlbums.Count,
                _searchSingers.Count);
            if (hitSearchTab.HasValue)
            {
                SetSearchTab(hitSearchTab.Value);
                RequestRender();
                return;
            }

            var contentArea = inner.SkipTop(2);
            if (_searchTab is TerminalSearchTab.Playlists or TerminalSearchTab.Albums)
            {
                var items = _searchTab == TerminalSearchTab.Albums ? _searchAlbums : _playlists;
                if (_selectedIndex >= 0 && _selectedIndex < items.Count && contentArea.H >= 12 &&
                    EffectiveImageMode() != TerminalImageMode.Off)
                {
                    if (mouse.Y < contentArea.Y + 5)
                    {
                        await ActivateSelectionAsync();
                        return;
                    }

                    contentArea = contentArea.SkipTop(6);
                }
            }

            var rows = contentArea.SkipTop(2);
            var count = CurrentListCount();
            if (rows.Contains(mouse.X, mouse.Y) && count > 0)
            {
                var visible = Math.Max(1, rows.H);
                var start = WorkspaceViews.ComputeScrollStart(_selectedIndex, count, visible);
                var idx = start + (mouse.Y - rows.Y);
                if (idx >= 0 && idx < count)
                {
                    var wasSelected = _selectedIndex == idx;
                    _selectedIndex = idx;
                    if (mouse.Kind == MouseKind.LeftDoubleClick || wasSelected)
                        await ActivateSelectionAsync();
                    else
                        RequestRender();
                }
            }

            return;
        }

        if (_openedSinger != null && _openedPlaylist == null)
        {
            if (mouse.Y == inner.Y)
            {
                if (mouse.X >= inner.X && mouse.X < inner.X + 13)
                    await SetSingerTabAsync(TerminalSingerTab.HotSongs);
                else if (mouse.X >= inner.X + 13 && mouse.X < inner.X + 26)
                    await SetSingerTabAsync(TerminalSingerTab.NewSongs);
                else if (mouse.X >= inner.X + 26 && mouse.X < inner.X + 39)
                    await SetSingerTabAsync(TerminalSingerTab.Albums);
                return;
            }

            var listArea = inner.SkipTop(4);
            if (!listArea.Contains(mouse.X, mouse.Y))
                return;

            var count = CurrentListCount();
            if (count == 0) return;

            var visible = Math.Max(1, listArea.H);
            var start = WorkspaceViews.ComputeScrollStart(_selectedIndex, count, visible);
            var idx = start + (mouse.Y - listArea.Y);
            if (idx >= 0 && idx < count)
            {
                var wasSelected = _selectedIndex == idx;
                _selectedIndex = idx;
                if (mouse.Kind == MouseKind.LeftDoubleClick || wasSelected)
                {
                    await ActivateSelectionAsync();
                }
                else
                {
                    RequestRender();
                }
            }
            return;
        }

        if (_showingSongs)
        {
            var listArea = inner.SkipTop(2);
            if (!listArea.Contains(mouse.X, mouse.Y) || _songs.Count == 0)
            {
                return;
            }

            var visible = Math.Max(1, listArea.H);
            var start = WorkspaceViews.ComputeScrollStart(_selectedIndex, _songs.Count, visible);
            var idx = start + (mouse.Y - listArea.Y);
            if (idx >= 0 && idx < _songs.Count)
            {
                var wasSelected = _selectedIndex == idx;
                _selectedIndex = idx;
                if (mouse.Kind == MouseKind.LeftDoubleClick || wasSelected)
                {
                    await ActivateSelectionAsync();
                }
                else
                {
                    RequestRender();
                }
            }

            return;
        }

        // 歌单列表
        var playlistArea = inner;
        if (_selectedIndex >= 0 && _selectedIndex < _playlists.Count && inner.H >= 14 &&
            EffectiveImageMode() != TerminalImageMode.Off)
        {
            if (mouse.Y < inner.Y + 5)
            {
                await ActivateSelectionAsync();
                return;
            }

            playlistArea = inner.SkipTop(6);
        }

        var rowsArea = playlistArea.SkipTop(2);
        if (!rowsArea.Contains(mouse.X, mouse.Y) || _playlists.Count == 0)
        {
            return;
        }

        var visibleRows = Math.Max(1, rowsArea.H);
        var rowStart = WorkspaceViews.ComputeScrollStart(_selectedIndex, _playlists.Count, visibleRows);
        var playlistIdx = rowStart + (mouse.Y - rowsArea.Y);
        if (playlistIdx >= 0 && playlistIdx < _playlists.Count)
        {
            var wasSelected = _selectedIndex == playlistIdx;
            _selectedIndex = playlistIdx;
            if (mouse.Kind == MouseKind.LeftDoubleClick || wasSelected)
            {
                await ActivateSelectionAsync();
            }
        }
    }

    private void HandlePlaybackBarMouse(MouseEvent mouse, Rect bar)
    {
        var inner = bar.Inset(2, 1);
        if (mouse.Y != inner.Y)
        {
            return;
        }

        var leftW = Math.Clamp(inner.W / 4, 18, 36);
        if (mouse.X < inner.X + 8)
        {
            _playback.TogglePlayPause();
            return;
        }

        var progressX = inner.X + leftW + 2;
        var progressW = Math.Max(12, inner.Right - progressX);
        var snapshot = _playback.GetSnapshot();
        var posLen = VisualizerView.FormatTime(snapshot.Position.TotalSeconds).Length;
        var durLen = VisualizerView.FormatTime(snapshot.Duration.TotalSeconds).Length;
        var barX = progressX + posLen + 2;
        var barW = progressW - posLen - durLen - 4;
        if (barW >= 6 && mouse.X >= barX && mouse.X <= barX + barW)
        {
            var ratio = (mouse.X - barX) / (double)Math.Max(1, barW);
            _playback.SeekToRatio(ratio);
        }
    }

    private void HandleImmersiveMouse(MouseEvent mouse, Rect bounds)
    {
        if (mouse.Kind == MouseKind.RightDown)
        {
            _isImmersive = false;
            _renderer.Invalidate();
            return;
        }

        if (mouse.Kind is MouseKind.WheelUp or MouseKind.WheelDown)
        {
            _playback.ChangeVolume(mouse.Kind == MouseKind.WheelUp ? 0.05f : -0.05f);
            return;
        }

        var footer = bounds.TakeBottom(4).Inset(4, 0);
        if (mouse.Y == footer.Y + 1)
        {
            var snapshot = _playback.GetSnapshot();
            var posLen = VisualizerView.FormatTime(snapshot.Position.TotalSeconds).Length;
            var durLen = VisualizerView.FormatTime(snapshot.Duration.TotalSeconds).Length;
            var barX = footer.X + posLen + 2;
            var barW = footer.W - posLen - durLen - 4;
            if (barW >= 6 && mouse.X >= barX && mouse.X <= barX + barW)
            {
                _playback.SeekToRatio((mouse.X - barX) / (double)Math.Max(1, barW));
            }
        }
        else if (mouse.Kind == MouseKind.LeftDoubleClick)
        {
            _playback.TogglePlayPause();
        }
    }

    private async Task ExecuteSearchAsync(string keyword)
    {
        _searchKeyword = keyword;
        _page = TerminalPage.Search;
        _focus = FocusZone.Content;
        _openedPlaylist = null;
        _openedSinger = null;
        _selectedIndex = 0;
        var version = ++_loadVersion;
        _isLoading = true;
        _title = $"搜索：{keyword}";
        _status = $"正在搜索 \"{keyword}\"...";
        _songs.Clear();
        _playlists.Clear();
        _searchAlbums.Clear();
        _searchSingers.Clear();
        RequestRender();

        try
        {
            var localTask = _data.LocalMusic.SearchTracksAsync(keyword);
            var songsTask = _data.SearchSongsAsync(keyword);
            var playlistsTask = _data.SearchPlaylistsAsync(keyword);
            var albumsTask = _data.SearchAlbumsAsync(keyword);
            var singersTask = _data.SearchSingersAsync(keyword);
            await Task.WhenAll(localTask, songsTask, playlistsTask, albumsTask, singersTask);
            if (version != _loadVersion)
            {
                return;
            }

            _songs.AddRange(await localTask);
            _songs.AddRange(await songsTask);
            _playlists.AddRange(await playlistsTask);
            _searchAlbums.AddRange(await albumsTask);
            _searchSingers.AddRange(await singersTask);
            var defaultTab = _songs.Count > 0
                ? TerminalSearchTab.Songs
                : _playlists.Count > 0
                    ? TerminalSearchTab.Playlists
                    : _searchAlbums.Count > 0
                        ? TerminalSearchTab.Albums
                        : _searchSingers.Count > 0
                            ? TerminalSearchTab.Singers
                            : TerminalSearchTab.Songs;
            SetSearchTab(defaultTab);
            _status = $"找到歌曲 {_songs.Count} · 歌单 {_playlists.Count} · 专辑 {_searchAlbums.Count} · 歌手 {_searchSingers.Count}（按 v 或 [/] 切换）";
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                _status = $"搜索失败：{ex.Message}";
            }
        }
        finally
        {
            if (version == _loadVersion)
            {
                _isLoading = false;
                RequestRender();
            }
        }
    }

    private async Task SwitchToAccountAsync(LoginTab tab)
    {
        await SetPageAsync(TerminalPage.Account);
        _focus = FocusZone.Content;
        _login.SwitchTab(tab);
        if (tab == LoginTab.Qr)
        {
            await _login.RefreshQrAsync();
        }
    }

    private async Task CyclePageAsync(int delta)
    {
        var index = Array.IndexOf(Pages, _page);
        index = (index + delta + Pages.Length) % Pages.Length;
        await SetPageAsync(Pages[index]);
    }

    private async Task SetPageAsync(TerminalPage page)
    {
        if (_page != page)
        {
            _savedSelection[_page] = _selectedIndex;
        }

        if (_page == TerminalPage.Account && page != TerminalPage.Account)
        {
            _login.StopPolling();
        }

        _page = page;
        _openedPlaylist = null;
        _openedSinger = null;
        _openedFromSinger = false;
        _singerReturnPlaylist = null;
        _singerReturnSinger = null;
        _singerReturnFromSinger = false;
        _singerPickerOpen = false;
        _playlistPickerOpen = false;
        ClearListFilterAndSort(resetSort: true);
        await LoadPageAsync(page);
    }

    private async Task LoadPageAsync(TerminalPage page, bool force = false)
    {
        if (page == TerminalPage.Search && !force && !string.IsNullOrEmpty(_searchKeyword) &&
            (_songs.Count > 0 || _playlists.Count > 0 || _searchAlbums.Count > 0 || _searchSingers.Count > 0))
        {
            _title = $"搜索：{_searchKeyword}";
            _showingSongs = _searchTab == TerminalSearchTab.Songs;
            return;
        }

        if (page == TerminalPage.Search && !string.IsNullOrEmpty(_searchKeyword) && force)
        {
            await ExecuteSearchAsync(_searchKeyword);
            return;
        }

        var version = ++_loadVersion;
        _isLoading = true;
        _songs.Clear();
        _playlists.Clear();
        if (page == TerminalPage.Search)
        {
            _searchAlbums.Clear();
            _searchSingers.Clear();
        }

        _title = WorkspaceViews.PageTitle(page);
        if (page == TerminalPage.PersonalFm)
        {
            _showingSongs = false;
            await LoadPersonalFmPageAsync(force);
            return;
        }

        _showingSongs = page is TerminalPage.Daily or TerminalPage.Queue;
        _status = "正在加载...";
        RequestRender();

        try
        {
            switch (page)
            {
                case TerminalPage.Daily:
                    _songs.AddRange(await _data.GetDailySongsAsync(force));
                    break;
                case TerminalPage.Discover:
                    var topCardsTask = _data.GetTopCardsAsync();
                    var tagsTask = _data.GetPlaylistTagsAsync();
                    var selectedTag = _exploreState.SelectedTagIndex >= 0 && _exploreState.SelectedTagIndex < _exploreState.Tags.Count
                        ? _exploreState.Tags[_exploreState.SelectedTagIndex]
                        : new TerminalPlaylistTagItem { Id = 0, CategoryId = 0, Name = "全部推荐" };
                    var playlistCardsTask = _data.GetDiscoverPlaylistCardsAsync(selectedTag.CategoryId, selectedTag.Name);
                    var rankCardsTask = _data.GetRankExploreCardsAsync();
                    await Task.WhenAll(topCardsTask, tagsTask, playlistCardsTask, rankCardsTask);
                    _exploreState.TopCards = await topCardsTask;
                    _exploreState.Tags = await tagsTask;
                    _exploreState.PlaylistCards = await playlistCardsTask;
                    var (featuredRanks, allRanks) = await rankCardsTask;
                    _exploreState.FeaturedRankCards = featuredRanks;
                    _exploreState.AllRankCards = allRanks;
                    break;
                case TerminalPage.LocalMusic:
                    if (force)
                    {
                        _ = await _data.LocalMusic.RefreshImportedFoldersAsync();
                    }

                    _playlists.AddRange(await _data.LocalMusic.GetPlaylistsAsync());
                    break;
                case TerminalPage.MyPlaylists:
                    _playlists.AddRange(await _data.GetMyPlaylistsAsync());
                    break;
                case TerminalPage.Queue:
                    _songs.AddRange(_playback.Queue);
                    break;
                case TerminalPage.History:
                    _historySnapshot = await _data.GetHistorySnapshotAsync(_historyRange);
                    break;
                case TerminalPage.Account:
                    _profile = await _data.GetUserProfileAsync();
                    _login.EnsureStarted();
                    break;
                case TerminalPage.Search:
                    _status = "按 / 输入关键词开始搜索";
                    break;
            }

            if (version != _loadVersion)
            {
                return;
            }

            SyncPlayingFlag();
            var count = CurrentListCount();
            _selectedIndex = _savedSelection.TryGetValue(page, out var saved) && count > 0
                ? Math.Clamp(saved, 0, count - 1)
                : 0;

            if (page == TerminalPage.LocalMusic)
            {
                _status = _playlists.Count > 0
                    ? $"共 {_playlists.Count} 个本地歌单 · o 导入音频目录或文件 · c 新建歌单 · r 刷新文件夹"
                    : "暂无本地歌单 · 按 o 或 Enter 导入本地音乐文件夹（与桌面端共享本地库）";
            }
            else if (page == TerminalPage.MyPlaylists)
            {
                _status = _playlists.Count > 0
                    ? $"共 {_playlists.Count} 个在线歌单 · Enter 打开 · c 新建歌单 · x 删除选中"
                    : _profile.IsLoggedIn
                        ? "暂无在线歌单 · 按 c 新建在线歌单"
                        : "登录后查看我的歌单（按 F5 扫码 / F6 短信）";
            }
            else if (page == TerminalPage.History)
            {
                _status = $"听歌历史（{HistoryView.RangeLabel(_historyRange)}）：共 {_historySnapshot.Summary.Plays} 次播放 · m 切周期 · [ / ] 切标签";
            }
            else if (page == TerminalPage.Discover)
            {
                var cardCount = _exploreState.GetActiveCards().Count;
                _status = cardCount > 0
                    ? $"探索发现就绪（{cardCount} 张卡片）· ←↑↓→ 移动卡片 · [ / ] 切换专区 · Enter 打开"
                    : "暂无探索卡片数据（按 r 重试）";
            }
            else if (page != TerminalPage.Search)
            {
                _status = count > 0 || page is TerminalPage.Settings or TerminalPage.Account
                    ? "就绪"
                    : _profile.IsLoggedIn
                        ? "暂无内容"
                        : "暂无内容（部分功能需按 F5 登录）";
            }
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                _status = ex.Message;
            }
        }
        finally
        {
            if (version == _loadVersion)
            {
                _isLoading = false;
                RequestRender();
            }
        }
    }

    private async Task ActivateSelectionAsync()
    {
        if (_openedSinger != null && _openedPlaylist == null)
        {
            if (_openedSinger.Tab == TerminalSingerTab.Albums)
            {
                if (_selectedIndex >= 0 && _selectedIndex < _openedSinger.Albums.Count)
                {
                    var album = _openedSinger.Albums[_selectedIndex];
                    _openedFromSinger = true;
                    await OpenPlaylistDetailAsync(new TerminalPlaylistItem
                    {
                        Id = album.AlbumId.ToString(),
                        Name = album.Name,
                        Subtitle = album.Subtitle,
                        Cover = album.Cover,
                        Kind = TerminalPlaylistKind.Album
                    }, _selectedIndex);
                }
            }
            else
            {
                var singerSongs = _openedSinger.CurrentSongs;
                if (_selectedIndex >= 0 && _selectedIndex < singerSongs.Count)
                {
                    await _playback.PlayAsync(singerSongs[_selectedIndex], singerSongs);
                    SyncPlayingFlag();
                }
            }
            return;
        }

        if (_page == TerminalPage.Settings)
        {
            if (_settingsIndex == 13)
            {
                _playback.SetGlobalLyricOffsetMs(0);
                _status = _playback.StatusMessage;
            }
            else
            {
                AdjustSetting(1);
            }

            return;
        }

        if (_page == TerminalPage.Search && _songs.Count == 0 && _playlists.Count == 0 &&
            _searchAlbums.Count == 0 && _searchSingers.Count == 0)
        {
            _searchModalOpen = true;
            return;
        }

        if (IsHistoryViewActive())
        {
            if (_historyTab == TerminalHistoryTab.TopArtists)
            {
                if (_selectedIndex >= 0 && _selectedIndex < _historySnapshot.TopArtists.Count)
                {
                    var artist = _historySnapshot.TopArtists[_selectedIndex];
                    await OpenSingerPageAsync(artist.SingerId, artist.Name);
                }

                return;
            }

            var historySongs = CurrentSongContext();
            if (_selectedIndex >= 0 && _selectedIndex < historySongs.Count)
            {
                await _playback.PlayAsync(historySongs[_selectedIndex], historySongs);
                SyncPlayingFlag();
            }

            return;
        }

        if (IsSearchViewActive())
        {
            switch (_searchTab)
            {
                case TerminalSearchTab.Songs:
                    var visibleSearchSongs = GetVisibleSongs(_songs);
                    if (_selectedIndex >= 0 && _selectedIndex < visibleSearchSongs.Count)
                    {
                        await _playback.PlayAsync(visibleSearchSongs[_selectedIndex], _songs);
                        SyncPlayingFlag();
                    }

                    return;
                case TerminalSearchTab.Playlists:
                    var visibleSearchPlaylists = GetVisiblePlaylists(_playlists);
                    if (_selectedIndex >= 0 && _selectedIndex < visibleSearchPlaylists.Count)
                        await OpenPlaylistDetailAsync(visibleSearchPlaylists[_selectedIndex], _selectedIndex);
                    return;
                case TerminalSearchTab.Albums:
                    var visibleSearchAlbums = GetVisiblePlaylists(_searchAlbums);
                    if (_selectedIndex >= 0 && _selectedIndex < visibleSearchAlbums.Count)
                        await OpenPlaylistDetailAsync(visibleSearchAlbums[_selectedIndex], _selectedIndex);
                    return;
                case TerminalSearchTab.Singers:
                    if (_selectedIndex >= 0 && _selectedIndex < _searchSingers.Count)
                    {
                        var author = _searchSingers[_selectedIndex];
                        await OpenSingerPageAsync(author.AuthorId, author.Name);
                    }

                    return;
            }
        }

        if (_page == TerminalPage.LocalMusic && !_showingSongs && _playlists.Count == 0)
        {
            OpenLocalInputModal(LocalInputModalMode.ImportPath);
            return;
        }

        if (IsExploreCardViewActive())
        {
            await ActivateSelectedExploreCardAsync();
            return;
        }

        var song = SelectedSong();
        if (song != null)
        {
            // 与 PC 队列页一致：选择已有队列项时不传歌单上下文。
            var isQueuePage = _page == TerminalPage.Queue && _openedPlaylist == null && _openedSinger == null;
            await _playback.PlayAsync(song, isQueuePage ? null : CurrentSongContext());
            SyncPlayingFlag();
            return;
        }

        var playlist = SelectedPlaylist();
        if (playlist == null)
        {
            return;
        }

        await OpenPlaylistDetailAsync(playlist, _selectedIndex);
    }

    private async Task OpenPlaylistDetailAsync(TerminalPlaylistItem playlist, int returnIndex)
    {
        ClearListFilterAndSort(resetSort: true);
        _playlistReturnIndex = returnIndex;
        _openedPlaylist = playlist;
        _showingSongs = true;
        _title = playlist.Name;
        _songs.Clear();
        _selectedIndex = 0;
        var version = ++_loadVersion;
        _isLoading = true;
        _status = $"正在打开《{playlist.Name}》...";
        RequestRender();

        try
        {
            // 大歌单（如「我喜欢」1598 首）必须按服务端总歌曲数逐页翻到底，并按歌单原始顺序追加。
            var loadedSongs = await _data.GetAllPlaylistSongsAsync(
                playlist,
                new Progress<int>(count =>
                {
                    if (version == _loadVersion)
                    {
                        _status = $"正在打开《{playlist.Name}》... 已加载 {count} 首";
                        RequestRender();
                    }
                }));
            if (version != _loadVersion)
            {
                return;
            }

            _songs.AddRange(loadedSongs);
            SyncPlayingFlag();
            _status = _songs.Count > 0
                ? playlist.Kind == TerminalPlaylistKind.Local
                    ? $"共 {_songs.Count} 首 · Enter 播放 · o 导入音频 · x 移除 · Backspace 返回"
                    : $"共 {_songs.Count} 首 · Enter 播放 · Backspace 返回"
                : playlist.Kind == TerminalPlaylistKind.Local
                    ? "本地歌单为空 · 按 o 导入音频文件夹或音频文件 · Backspace 返回"
                    : "歌单为空 · Backspace 返回";
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                _status = ex.Message;
            }
        }
        finally
        {
            if (version == _loadVersion)
            {
                _isLoading = false;
                RequestRender();
            }
        }
    }

    private bool ReturnFromPlaylist()
    {
        if (_openedPlaylist == null)
        {
            return false;
        }

        _openedPlaylist = null;
        _showingSongs = _page == TerminalPage.Search && _searchTab == TerminalSearchTab.Songs;
        _songs.Clear();
        if (_page == TerminalPage.Discover)
        {
            var cardCount = _exploreState.GetActiveCards().Count;
            _exploreState.SelectedCardIndex = Math.Clamp(_playlistReturnIndex, 0, Math.Max(0, cardCount - 1));
        }
        else if (_page == TerminalPage.Search)
        {
            var count = CurrentListCount();
            _selectedIndex = Math.Clamp(_playlistReturnIndex, 0, Math.Max(0, count - 1));
        }
        else
        {
            _selectedIndex = Math.Clamp(_playlistReturnIndex, 0, Math.Max(0, _playlists.Count - 1));
        }

        _title = _page == TerminalPage.Search && !string.IsNullOrEmpty(_searchKeyword)
            ? $"搜索：{_searchKeyword}"
            : WorkspaceViews.PageTitle(_page);
        _status = "就绪";
        return true;
    }

    private bool ReturnFromDetail()
    {
        if (HasActiveListFilter)
        {
            ClearListFilterAndSort(resetSort: false);
            _selectedIndex = 0;
            _status = "已清除页内筛选";
            RequestRender();
            return true;
        }

        if (_playlistPickerOpen)
        {
            _playlistPickerOpen = false;
            RequestRender();
            return true;
        }

        if (_singerPickerOpen)
        {
            _singerPickerOpen = false;
            RequestRender();
            return true;
        }

        if (_openedPlaylist != null)
        {
            if (_openedFromSinger)
            {
                _openedPlaylist = null;
                _openedFromSinger = false;
                _selectedIndex = Math.Clamp(_playlistReturnIndex, 0, Math.Max(0, (_openedSinger?.Albums.Count ?? 1) - 1));
                _title = $"歌手 · {_openedSinger?.Name}";
                _status = $"返回「{_openedSinger?.Name}」歌手主页";
                RequestRender();
                return true;
            }

            return ReturnFromPlaylist();
        }

        if (_openedSinger != null)
        {
            var singerName = _openedSinger.Name;
            _openedSinger = _singerReturnSinger;
            _openedPlaylist = _singerReturnPlaylist;
            _openedFromSinger = _singerReturnFromSinger;
            _singerReturnSinger = null;
            _singerReturnPlaylist = null;
            _singerReturnFromSinger = false;
            _selectedIndex = _singerReturnIndex;
            _title = _openedPlaylist != null
                ? _openedPlaylist.Name
                : _openedSinger != null
                    ? $"歌手 · {_openedSinger.Name}"
                    : WorkspaceViews.PageTitle(_page);
            _status = $"已从「{singerName}」返回";
            RequestRender();
            return true;
        }

        return false;
    }

    private TerminalSongItem? ResolveTargetSong()
    {
        if (_isImmersive)
        {
            return _playback.CurrentSong;
        }

        if (_page == TerminalPage.PersonalFm && _openedPlaylist == null && _openedSinger == null)
        {
            return _personalFm.IsActive
                ? _personalFm.CurrentSong ?? _playback.CurrentSong
                : _fmPreviewSongs.FirstOrDefault() ?? _playback.CurrentSong;
        }

        return SelectedSong() ?? _playback.CurrentSong;
    }

    // 弹出「添加到歌单」对话框，异步获取用户歌单列表供选择。
    private async Task OpenAddToPlaylistPickerAsync()
    {
        var target = ResolveTargetSong();
        if (target == null)
        {
            _status = "未选择歌曲";
            RequestRender();
            return;
        }

        if (!_profile.IsLoggedIn)
        {
            ShowLoginPrompt(target.Name);
            return;
        }

        if (string.IsNullOrWhiteSpace(target.Hash))
        {
            _status = "该歌曲没有在线音频标识，无法添加到歌单";
            RequestRender();
            return;
        }

        _status = "正在加载歌单列表...";
        RequestRender();

        var playlists = await _data.GetUserCreatedPlaylistsAsync();
        if (playlists.Count == 0)
        {
            _status = "未找到可用歌单，请先在手机或网页端创建歌单";
            RequestRender();
            return;
        }

        _playlistPickerTargetSong = target;
        _playlistPickerItems.Clear();
        _playlistPickerItems.AddRange(playlists);
        _playlistPickerIndex = 0;
        _playlistPickerOpen = true;
        _status = $"请选择要将《{target.Name}》添加到的目标歌单";
        RequestRender();
    }

    // 处理「添加到歌单」弹窗的快捷键选择与回车确认。
    private async Task HandlePlaylistPickerKeyAsync(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.Escape:
            case ConsoleKey.Backspace:
            case ConsoleKey.Q:
                _playlistPickerOpen = false;
                _status = "已取消添加到歌单";
                RequestRender();
                break;
            case ConsoleKey.UpArrow:
            case ConsoleKey.K:
                _playlistPickerIndex = Math.Max(0, _playlistPickerIndex - 1);
                RequestRender();
                break;
            case ConsoleKey.DownArrow:
            case ConsoleKey.J:
                _playlistPickerIndex = Math.Min(_playlistPickerItems.Count - 1, _playlistPickerIndex + 1);
                RequestRender();
                break;
            case ConsoleKey.Enter:
                if (_playlistPickerIndex >= 0 && _playlistPickerIndex < _playlistPickerItems.Count && _playlistPickerTargetSong != null)
                {
                    var chosen = _playlistPickerItems[_playlistPickerIndex];
                    var song = _playlistPickerTargetSong;
                    _playlistPickerOpen = false;
                    RequestRender();
                    await AddSongToPlaylistAsync(song, chosen);
                }
                break;
            default:
                if (key.KeyChar is >= '1' and <= '9')
                {
                    var idx = key.KeyChar - '1';
                    if (idx < _playlistPickerItems.Count && _playlistPickerTargetSong != null)
                    {
                        var chosen = _playlistPickerItems[idx];
                        var song = _playlistPickerTargetSong;
                        _playlistPickerOpen = false;
                        RequestRender();
                        await AddSongToPlaylistAsync(song, chosen);
                    }
                }
                break;
        }
    }

    // 执行添加单曲到目标歌单，并在状态栏提示操作结果。
    private async Task AddSongToPlaylistAsync(TerminalSongItem song, TerminalPlaylistItem playlist)
    {
        _status = $"正在将《{song.Name}》添加到「{playlist.Name}」...";
        RequestRender();

        var (_, message) = await _data.AddSongToPlaylistAsync(song, playlist);
        _status = message;
        SyncPlayingFlag();
        RequestRender();
    }

    private async Task ToggleFavoriteForCurrentOrSelectedAsync()
    {
        var target = ResolveTargetSong();
        if (target == null)
        {
            _status = "未选择歌曲";
            RequestRender();
            return;
        }

        if (!_profile.IsLoggedIn)
        {
            ShowLoginPrompt(target.Name);
            return;
        }

        var (_, _, message) = await _data.ToggleFavoriteAsync(target);
        _status = message;
        SyncPlayingFlag();
        RequestRender();
    }

    private bool IsSearchViewActive() =>
        _page == TerminalPage.Search && _openedPlaylist == null && _openedSinger == null;

    private bool IsHistoryViewActive() =>
        _page == TerminalPage.History && _openedPlaylist == null && _openedSinger == null;

    private void SetSearchTab(TerminalSearchTab tab)
    {
        _searchTab = tab;
        _showingSongs = tab == TerminalSearchTab.Songs;
        _selectedIndex = 0;
    }

    private void CycleSearchTab(int delta)
    {
        TerminalSearchTab[] tabs =
        [
            TerminalSearchTab.Songs,
            TerminalSearchTab.Playlists,
            TerminalSearchTab.Albums,
            TerminalSearchTab.Singers
        ];
        var idx = Array.IndexOf(tabs, _searchTab);
        idx = (idx + delta + tabs.Length) % tabs.Length;
        SetSearchTab(tabs[idx]);
        RequestRender();
    }

    private void CycleHistoryTab(int delta)
    {
        TerminalHistoryTab[] tabs =
        [
            TerminalHistoryTab.Timeline,
            TerminalHistoryTab.TopSongs,
            TerminalHistoryTab.TopArtists
        ];
        var idx = Array.IndexOf(tabs, _historyTab);
        idx = (idx + delta + tabs.Length) % tabs.Length;
        _historyTab = tabs[idx];
        _selectedIndex = 0;
        RequestRender();
    }

    private async Task OpenCommentsModalAsync()
    {
        var target = ResolveTargetSong();
        if (target == null)
        {
            _status = "没有可查看评论的歌曲";
            RequestRender();
            return;
        }

        _commentTargetSong = target;
        _commentOrder = MusicCommentOrder.Hot;
        _commentPageNumber = 1;
        _commentSelectedIndex = 0;
        _commentPage = null;
        _commentModalOpen = true;
        await LoadCommentsPageAsync();
    }

    private async Task LoadCommentsPageAsync()
    {
        if (_commentTargetSong == null)
            return;

        var version = ++_commentLoadVersion;
        _commentLoading = true;
        RequestRender();

        try
        {
            var page = await _data.GetSongCommentsAsync(_commentTargetSong, _commentOrder, _commentPageNumber, pageSize: 20);
            if (version != _commentLoadVersion)
                return;

            _commentPage = page;
            _commentSelectedIndex = 0;
        }
        finally
        {
            if (version == _commentLoadVersion)
            {
                _commentLoading = false;
                RequestRender();
            }
        }
    }

    private async Task HandleCommentModalKeyAsync(ConsoleKeyInfo key)
    {
        var count = _commentPage?.Comments.Count ?? 0;
        switch (key.Key)
        {
            case ConsoleKey.Escape:
            case ConsoleKey.Q:
            case ConsoleKey.W:
            case ConsoleKey.Backspace:
                _commentModalOpen = false;
                _renderer.Invalidate();
                return;
            case ConsoleKey.UpArrow:
            case ConsoleKey.K:
                if (count > 0)
                    _commentSelectedIndex = Math.Max(0, _commentSelectedIndex - 1);
                return;
            case ConsoleKey.DownArrow:
            case ConsoleKey.J:
                if (count > 0)
                    _commentSelectedIndex = Math.Min(count - 1, _commentSelectedIndex + 1);
                return;
            case ConsoleKey.PageUp:
                if (count > 0)
                    _commentSelectedIndex = Math.Max(0, _commentSelectedIndex - 5);
                return;
            case ConsoleKey.PageDown:
                if (count > 0)
                    _commentSelectedIndex = Math.Min(count - 1, _commentSelectedIndex + 5);
                return;
            case ConsoleKey.Oem4:
            case ConsoleKey.LeftArrow when key.KeyChar != 'b':
                await CycleCommentOrderAsync(-1);
                return;
            case ConsoleKey.Oem6:
            case ConsoleKey.Tab:
                await CycleCommentOrderAsync(1);
                return;
            case ConsoleKey.N:
            case ConsoleKey.RightArrow:
                if (_commentPage is { HasMore: true } && !_commentLoading)
                {
                    _commentPageNumber++;
                    await LoadCommentsPageAsync();
                }

                return;
            case ConsoleKey.B:
                if (_commentPageNumber > 1 && !_commentLoading)
                {
                    _commentPageNumber--;
                    await LoadCommentsPageAsync();
                }

                return;
        }
    }

    private async Task CycleCommentOrderAsync(int delta)
    {
        MusicCommentOrder[] orders = [MusicCommentOrder.Hot, MusicCommentOrder.New, MusicCommentOrder.All];
        var idx = Array.IndexOf(orders, _commentOrder);
        idx = (idx + delta + orders.Length) % orders.Length;
        _commentOrder = orders[idx];
        _commentPageNumber = 1;
        await LoadCommentsPageAsync();
    }

    private void RequestDeleteSelectedOnlineItem()
    {
        if (!_profile.IsLoggedIn)
        {
            ShowLoginPrompt("管理在线歌单");
            return;
        }

        if (_openedPlaylist?.Kind == TerminalPlaylistKind.Online)
        {
            var playlist = _openedPlaylist;
            var song = SelectedSong();
            if (song == null)
                return;

            if (song.FileId <= 0)
            {
                _status = "该歌曲缺少 FileId，无法从在线歌单移除";
                RequestRender();
                return;
            }

            OpenConfirmModal(
                "确认移除歌曲",
                $"确定从「{playlist.Name}」移除《{song.Name}》吗？",
                "移除",
                async () =>
                {
                    var (ok, message) = await _data.RemoveSongFromOnlinePlaylistAsync(playlist, song);
                    _status = message;
                    if (ok && ReferenceEquals(_openedPlaylist, playlist))
                    {
                        var removeIdx = _songs.IndexOf(song);
                        if (removeIdx >= 0)
                        {
                            _songs.RemoveAt(removeIdx);
                            _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _songs.Count - 1));
                            if (playlist.Count > 0)
                                playlist.Count--;
                        }
                    }

                    RequestRender();
                });
            return;
        }

        var selectedPlaylist = SelectedPlaylist();
        if (selectedPlaylist == null || selectedPlaylist.Kind is not (TerminalPlaylistKind.Online or TerminalPlaylistKind.Album))
            return;

        if (selectedPlaylist.IsDefault == 2 || string.Equals(selectedPlaylist.ListId, "2", StringComparison.Ordinal))
        {
            _status = "默认「我喜欢」歌单不能删除";
            RequestRender();
            return;
        }

        var isAlbum = selectedPlaylist.Kind == TerminalPlaylistKind.Album;
        OpenConfirmModal(
            isAlbum ? "确认取消收藏专辑" : "确认删除在线歌单",
            isAlbum
                ? $"确定取消收藏专辑「{selectedPlaylist.Name}」吗？"
                : $"确定删除在线歌单「{selectedPlaylist.Name}」吗？删除后无法恢复。",
            isAlbum ? "取消收藏" : "删除歌单",
            async () =>
            {
                var (ok, message) = await _data.DeleteOnlinePlaylistAsync(selectedPlaylist);
                _status = message;
                if (ok)
                {
                    var removeIdx = _playlists.IndexOf(selectedPlaylist);
                    if (removeIdx >= 0)
                    {
                        _playlists.RemoveAt(removeIdx);
                        _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _playlists.Count - 1));
                    }
                }

                RequestRender();
            });
    }

    private void OpenConfirmModal(string title, string message, string confirmLabel, Func<Task> onConfirm)
    {
        _confirmTitle = title;
        _confirmMessage = message;
        _confirmLabel = confirmLabel;
        _confirmAction = onConfirm;
        _confirmSelected = true;
        _confirmModalOpen = true;
        RequestRender();
    }

    private async Task HandleConfirmModalKeyAsync(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.Y:
                await ExecutePendingConfirmAsync();
                break;
            case ConsoleKey.Enter:
            case ConsoleKey.Spacebar:
                if (_confirmSelected)
                {
                    await ExecutePendingConfirmAsync();
                }
                else
                {
                    _confirmModalOpen = false;
                    _confirmAction = null;
                    _renderer.Invalidate();
                }

                break;
            case ConsoleKey.Escape:
            case ConsoleKey.N:
            case ConsoleKey.Backspace:
            case ConsoleKey.Q:
                _confirmModalOpen = false;
                _confirmAction = null;
                _renderer.Invalidate();
                break;
            case ConsoleKey.LeftArrow:
            case ConsoleKey.RightArrow:
            case ConsoleKey.Tab:
            case ConsoleKey.H:
            case ConsoleKey.L:
                _confirmSelected = !_confirmSelected;
                break;
        }
    }

    private async Task ExecutePendingConfirmAsync()
    {
        var action = _confirmAction;
        _confirmModalOpen = false;
        _confirmAction = null;
        _renderer.Invalidate();
        if (action != null)
        {
            await action();
        }
    }

    private bool IsQueueViewActive() =>
        _page == TerminalPage.Queue && _openedPlaylist == null && _openedSinger == null;

    private void MoveSelectedQueueItem(int delta)
    {
        if (!IsQueueViewActive() || _songs.Count < 2)
        {
            return;
        }

        if (HasActiveListFilter || HasActiveListSort)
        {
            _status = "筛选或排序生效时暂不支持调整队列顺序（按 Esc 清除）";
            RequestRender();
            return;
        }

        var targetIndex = _selectedIndex + delta;
        if (targetIndex < 0 || targetIndex >= _songs.Count)
        {
            return;
        }

        if (_playback.MoveQueueItem(_selectedIndex, targetIndex))
        {
            _songs.Clear();
            _songs.AddRange(_playback.Queue);
            _selectedIndex = targetIndex;
            _status = _playback.StatusMessage;
            RequestRender();
        }
        else
        {
            _status = _playback.StatusMessage;
            RequestRender();
        }
    }

    private void JumpToCurrentQueueTrack()
    {
        if (!IsQueueViewActive())
        {
            return;
        }

        var currentIndex = _playback.CurrentQueueIndex;
        if (currentIndex < 0 || currentIndex >= _songs.Count)
        {
            _status = "当前没有正在播放的队列曲目";
            RequestRender();
            return;
        }

        _selectedIndex = currentIndex;
        _status = $"已定位到当前曲目：#{currentIndex + 1} {_songs[currentIndex].Name}";
        RequestRender();
    }

    private void ClearPlaybackQueue()
    {
        if (!IsQueueViewActive() || !_playback.ClearQueue())
        {
            return;
        }

        _songs.Clear();
        _selectedIndex = 0;
        _status = _playback.StatusMessage;
        RequestRender();
    }

    private async Task UndoClearPlaybackQueueAsync()
    {
        var restored = await _playback.UndoClearQueueAsync();
        if (restored && IsQueueViewActive())
        {
            _songs.Clear();
            _songs.AddRange(_playback.Queue);
            var currentIndex = _playback.CurrentQueueIndex;
            _selectedIndex = currentIndex >= 0
                ? currentIndex
                : Math.Clamp(_selectedIndex, 0, Math.Max(0, _songs.Count - 1));
        }

        _status = _playback.StatusMessage;
        SyncPlayingFlag();
        RequestRender();
    }

    private void EnqueueNextForCurrentOrSelected()
    {
        var target = ResolveTargetSong();
        if (target == null)
        {
            _status = "未选择歌曲";
            RequestRender();
            return;
        }

        _playback.EnqueueNext(target);
        _status = $"已加入下一首播放：《{target.Name}》";
        if (_page == TerminalPage.Queue && _openedSinger == null && _openedPlaylist == null)
        {
            _songs.Clear();
            _songs.AddRange(_playback.Queue);
        }

        RequestRender();
    }

    private async Task JumpToSingerAsync()
    {
        var song = ResolveTargetSong();
        if (song == null)
        {
            _status = "没有正在播放或选中的歌曲";
            RequestRender();
            return;
        }

        if (song.Singers is { Count: > 1 })
        {
            _singerPickerItems = song.Singers.Select(s => (s.Id, s.Name)).ToList();
            _singerPickerIndex = 0;
            _singerPickerOpen = true;
            RequestRender();
            return;
        }

        var authorId = song.AuthorId;
        var singerName = song.Singer;
        if (authorId <= 0 && song.Singers is { Count: 1 } list)
        {
            authorId = list[0].Id;
            singerName = list[0].Name;
        }

        await OpenSingerPageAsync(authorId, singerName);
    }

    private async Task OpenSingerPageAsync(long authorId, string singerName)
    {
        if (string.IsNullOrWhiteSpace(singerName) && authorId <= 0)
        {
            _status = "无法识别歌手信息";
            RequestRender();
            return;
        }

        if (authorId <= 0)
        {
            _status = $"正在查找歌手 \"{singerName}\"...";
            RequestRender();
            var results = await _data.SearchSingersAsync(singerName);
            if (results.Count == 0)
            {
                _status = $"未找到歌手 \"{singerName}\"";
                RequestRender();
                return;
            }

            if (results.Count > 1)
            {
                var exact = results.FirstOrDefault(r => string.Equals(r.Name, singerName, StringComparison.OrdinalIgnoreCase));
                if (exact == null)
                {
                    _singerPickerItems = results.Select(r => (r.AuthorId, r.Name)).ToList();
                    _singerPickerIndex = 0;
                    _singerPickerOpen = true;
                    RequestRender();
                    return;
                }

                authorId = exact.AuthorId;
                singerName = exact.Name;
            }
            else
            {
                authorId = results[0].AuthorId;
                singerName = results[0].Name;
            }
        }

        _isImmersive = false;
        _isLoading = true;
        _status = $"正在加载歌手「{singerName}」...";
        RequestRender();

        var detail = await _data.GetSingerDetailAsync(authorId, singerName);
        if (detail == null)
        {
            _status = "加载歌手失败";
            _isLoading = false;
            RequestRender();
            return;
        }

        detail.HotSongs.AddRange(await _data.GetSingerSongsAsync(authorId, "hot"));
        detail.HasLoadedHotSongs = true;
        _singerReturnIndex = _selectedIndex;
        _singerReturnPlaylist = _openedPlaylist;
        _singerReturnSinger = _openedSinger;
        _singerReturnFromSinger = _openedFromSinger;
        _openedPlaylist = null;
        _openedFromSinger = false;
        _selectedIndex = 0;
        _openedSinger = detail;
        _title = $"歌手 · {detail.Name}";
        _isLoading = false;
        SyncPlayingFlag();
        _status = $"已打开「{detail.Name}」主页 · {detail.HotSongs.Count} 首热门单曲 · s 切换排序 · [ / ] 切换专辑";
        RequestRender();
    }

    private async Task SwitchSingerSortAsync()
    {
        if (_openedSinger == null)
            return;

        if (_openedSinger.Tab == TerminalSingerTab.Albums)
        {
            await SetSingerTabAsync(TerminalSingerTab.HotSongs);
            return;
        }

        if (_openedSinger.Tab == TerminalSingerTab.HotSongs)
        {
            _openedSinger.Tab = TerminalSingerTab.NewSongs;
            if (!_openedSinger.HasLoadedNewSongs)
            {
                _isLoading = true;
                _status = $"正在加载「{_openedSinger.Name}」最新单曲...";
                RequestRender();
                _openedSinger.NewSongs.AddRange(await _data.GetSingerSongsAsync(_openedSinger.AuthorId, "new"));
                _openedSinger.HasLoadedNewSongs = true;
                _isLoading = false;
            }

            _selectedIndex = 0;
            SyncPlayingFlag();
            _status = $"已切换到「{_openedSinger.Name}」最新单曲 · 共 {_openedSinger.NewSongs.Count} 首";
        }
        else
        {
            _openedSinger.Tab = TerminalSingerTab.HotSongs;
            if (!_openedSinger.HasLoadedHotSongs)
            {
                _isLoading = true;
                _status = $"正在加载「{_openedSinger.Name}」热门单曲...";
                RequestRender();
                _openedSinger.HotSongs.AddRange(await _data.GetSingerSongsAsync(_openedSinger.AuthorId, "hot"));
                _openedSinger.HasLoadedHotSongs = true;
                _isLoading = false;
            }

            _selectedIndex = 0;
            SyncPlayingFlag();
            _status = $"已切换到「{_openedSinger.Name}」热门单曲 · 共 {_openedSinger.HotSongs.Count} 首";
        }

        RequestRender();
    }

    private async Task CycleSingerTabAsync(int direction)
    {
        if (_openedSinger == null)
            return;

        var current = (int)_openedSinger.Tab;
        var next = (current + direction) % 3;
        if (next < 0) next += 3;
        await SetSingerTabAsync((TerminalSingerTab)next);
    }

    private async Task SetSingerTabAsync(TerminalSingerTab tab)
    {
        if (_openedSinger == null)
            return;

        _openedSinger.Tab = tab;
        _selectedIndex = 0;
        if (tab == TerminalSingerTab.Albums && !_openedSinger.HasLoadedAlbums)
        {
            _isLoading = true;
            _status = $"正在加载「{_openedSinger.Name}」专辑列表...";
            RequestRender();
            _openedSinger.Albums.AddRange(await _data.GetSingerAlbumsAsync(_openedSinger.AuthorId));
            _openedSinger.HasLoadedAlbums = true;
            _isLoading = false;
            _status = $"已加载「{_openedSinger.Name}」专辑共 {_openedSinger.Albums.Count} 张 · Enter 查看曲目 · Backspace 返回";
        }
        else if (tab == TerminalSingerTab.NewSongs && !_openedSinger.HasLoadedNewSongs)
        {
            _isLoading = true;
            _status = $"正在加载「{_openedSinger.Name}」最新单曲...";
            RequestRender();
            _openedSinger.NewSongs.AddRange(await _data.GetSingerSongsAsync(_openedSinger.AuthorId, "new"));
            _openedSinger.HasLoadedNewSongs = true;
            _isLoading = false;
            _status = $"已加载「{_openedSinger.Name}」最新单曲共 {_openedSinger.NewSongs.Count} 首";
        }
        else if (tab == TerminalSingerTab.HotSongs && !_openedSinger.HasLoadedHotSongs)
        {
            _isLoading = true;
            _status = $"正在加载「{_openedSinger.Name}」热门单曲...";
            RequestRender();
            _openedSinger.HotSongs.AddRange(await _data.GetSingerSongsAsync(_openedSinger.AuthorId, "hot"));
            _openedSinger.HasLoadedHotSongs = true;
            _isLoading = false;
            _status = $"已加载「{_openedSinger.Name}」热门单曲共 {_openedSinger.HotSongs.Count} 首";
        }

        SyncPlayingFlag();
        RequestRender();
    }

    private async Task HandleSingerPickerKeyAsync(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.Escape:
            case ConsoleKey.Backspace:
            case ConsoleKey.Q:
                _singerPickerOpen = false;
                RequestRender();
                break;
            case ConsoleKey.UpArrow:
            case ConsoleKey.K:
                _singerPickerIndex = Math.Max(0, _singerPickerIndex - 1);
                RequestRender();
                break;
            case ConsoleKey.DownArrow:
            case ConsoleKey.J:
                _singerPickerIndex = Math.Min(_singerPickerItems.Count - 1, _singerPickerIndex + 1);
                RequestRender();
                break;
            case ConsoleKey.Enter:
                if (_singerPickerIndex >= 0 && _singerPickerIndex < _singerPickerItems.Count)
                {
                    var chosen = _singerPickerItems[_singerPickerIndex];
                    _singerPickerOpen = false;
                    await OpenSingerPageAsync(chosen.Id, chosen.Name);
                }
                break;
            default:
                if (key.KeyChar is >= '1' and <= '9')
                {
                    var idx = key.KeyChar - '1';
                    if (idx < _singerPickerItems.Count)
                    {
                        var chosen = _singerPickerItems[idx];
                        _singerPickerOpen = false;
                        await OpenSingerPageAsync(chosen.Id, chosen.Name);
                    }
                }
                break;
        }
    }

    private void ShowLoginPrompt(string? songName)
    {
        _loginPromptSongName = songName;
        _loginPromptOpen = true;
        _status = string.IsNullOrWhiteSpace(songName)
            ? "请先登录酷狗账号（按 F5 扫码登录 / F6 短信登录）"
            : $"请先登录：登录后才能使用此功能《{songName}》";
        RequestRender();
    }

    private bool IsExploreCardViewActive() =>
        _page == TerminalPage.Discover && _openedPlaylist == null && _openedSinger == null;

    private void MoveExploreCard(int dx, int dy)
    {
        var cards = _exploreState.GetActiveCards();
        _exploreState.SelectedCardIndex = ExploreView.MoveCardSelection(
            _exploreState.SelectedCardIndex,
            dx,
            dy,
            cards.Count,
            _exploreState.LastGridColumns);
        _selectedIndex = _exploreState.SelectedCardIndex;
    }

    private void CycleExploreTab(int delta)
    {
        TerminalExploreTab[] tabs =
        [
            TerminalExploreTab.Overview,
            TerminalExploreTab.TopCards,
            TerminalExploreTab.Playlists,
            TerminalExploreTab.Ranks
        ];
        var idx = Array.IndexOf(tabs, _exploreState.ActiveTab);
        idx = (idx + delta + tabs.Length) % tabs.Length;
        _exploreState.ActiveTab = tabs[idx];
        _exploreState.SelectedCardIndex = 0;
        _selectedIndex = 0;
    }

    private async Task CycleExploreTagAsync(int delta)
    {
        if (_exploreState.Tags.Count == 0)
        {
            return;
        }

        var nextIdx = (_exploreState.SelectedTagIndex + delta + _exploreState.Tags.Count) % _exploreState.Tags.Count;
        await SelectExploreTagAsync(nextIdx);
    }

    private async Task SelectExploreTagAsync(int tagIndex)
    {
        if (tagIndex < 0 || tagIndex >= _exploreState.Tags.Count)
        {
            return;
        }

        _exploreState.SelectedTagIndex = tagIndex;
        _exploreState.SelectedCardIndex = 0;
        var tag = _exploreState.Tags[tagIndex];
        _isLoading = true;
        _status = $"正在加载「{tag.Name}」歌单...";
        RequestRender();

        try
        {
            _exploreState.PlaylistCards = await _data.GetDiscoverPlaylistCardsAsync(tag.CategoryId, tag.Name);
            _status = $"已切换歌单标签：{tag.Name}（{_exploreState.PlaylistCards.Count} 个歌单）";
        }
        catch (Exception ex)
        {
            _status = $"加载分类歌单失败：{ex.Message}";
        }
        finally
        {
            _isLoading = false;
            RequestRender();
        }
    }

    private async Task ActivateSelectedExploreCardAsync()
    {
        var cards = _exploreState.GetActiveCards();
        if (cards.Count == 0)
        {
            return;
        }

        var idx = Math.Clamp(_exploreState.SelectedCardIndex, 0, cards.Count - 1);
        var card = cards[idx];
        if (card.Kind == TerminalExploreCardKind.Action && card.TargetTab.HasValue)
        {
            _exploreState.ActiveTab = card.TargetTab.Value;
            _exploreState.SelectedCardIndex = 0;
            _selectedIndex = 0;
            return;
        }

        if (card.Playlist != null)
        {
            await OpenPlaylistDetailAsync(card.Playlist, idx);
        }
    }

    private async Task HandleExploreMouseAsync(MouseEvent mouse)
    {
        if (mouse.Kind is not (MouseKind.LeftDown or MouseKind.LeftDoubleClick))
        {
            return;
        }

        foreach (var (rect, tab) in _exploreState.TabHitBoxes)
        {
            if (rect.Contains(mouse.X, mouse.Y))
            {
                _exploreState.ActiveTab = tab;
                _exploreState.SelectedCardIndex = 0;
                _selectedIndex = 0;
                return;
            }
        }

        foreach (var (rect, tagIdx) in _exploreState.TagHitBoxes)
        {
            if (rect.Contains(mouse.X, mouse.Y))
            {
                await SelectExploreTagAsync(tagIdx);
                return;
            }
        }

        foreach (var (rect, cardIdx) in _exploreState.CardHitBoxes)
        {
            if (rect.Contains(mouse.X, mouse.Y))
            {
                var wasSelected = _exploreState.SelectedCardIndex == cardIdx;
                _exploreState.SelectedCardIndex = cardIdx;
                _selectedIndex = cardIdx;
                if (mouse.Kind == MouseKind.LeftDoubleClick || wasSelected)
                {
                    await ActivateSelectedExploreCardAsync();
                }

                return;
            }
        }
    }

    private void MoveSelection(int delta)
    {
        if (_page == TerminalPage.Settings)
        {
            _settingsIndex = Math.Clamp(_settingsIndex + delta, 0, SettingsItemCount - 1);
            return;
        }

        var count = CurrentListCount();
        if (count <= 0)
        {
            _selectedIndex = 0;
            return;
        }

        if (Math.Abs(delta) == 1)
        {
            _selectedIndex = (_selectedIndex + delta + count) % count;
        }
        else
        {
            _selectedIndex = Math.Clamp(_selectedIndex + delta, 0, count - 1);
        }
    }

    private void JumpSelection(bool toEnd)
    {
        if (_page == TerminalPage.Settings)
        {
            _settingsIndex = toEnd ? SettingsItemCount - 1 : 0;
            return;
        }

        var count = CurrentListCount();
        _selectedIndex = toEnd ? Math.Max(0, count - 1) : 0;
    }

    private int CurrentListCount()
    {
        if (_openedSinger != null && _openedPlaylist == null)
        {
            return _openedSinger.Tab == TerminalSingerTab.Albums
                ? _openedSinger.Albums.Count
                : _openedSinger.CurrentSongs.Count;
        }

        if (IsExploreCardViewActive())
        {
            return _exploreState.GetActiveCards().Count;
        }

        if (IsHistoryViewActive())
        {
            return _historyTab switch
            {
                TerminalHistoryTab.Timeline => _historySnapshot.Timeline.Count,
                TerminalHistoryTab.TopSongs => _historySnapshot.TopSongs.Count,
                TerminalHistoryTab.TopArtists => _historySnapshot.TopArtists.Count,
                _ => 0
            };
        }

        if (IsSearchViewActive())
        {
            return _searchTab switch
            {
                TerminalSearchTab.Songs => GetVisibleSongs(_songs).Count,
                TerminalSearchTab.Playlists => GetVisiblePlaylists(_playlists).Count,
                TerminalSearchTab.Albums => GetVisiblePlaylists(_searchAlbums).Count,
                TerminalSearchTab.Singers => _searchSingers.Count,
                _ => 0
            };
        }

        return _showingSongs ? GetVisibleSongs(CurrentSongContext()).Count : GetVisiblePlaylists(_playlists).Count;
    }

    private IReadOnlyList<TerminalSongItem> CurrentSongContext()
    {
        if (_openedSinger != null && _openedPlaylist == null)
        {
            return _openedSinger.CurrentSongs;
        }

        if (IsHistoryViewActive())
        {
            return _historyTab switch
            {
                TerminalHistoryTab.Timeline => _historySnapshot.Timeline.Select(static e => e.Song).ToList(),
                TerminalHistoryTab.TopSongs => _historySnapshot.TopSongs.Select(static e => e.Song).ToList(),
                _ => []
            };
        }

        return _page == TerminalPage.Queue && _openedPlaylist == null ? _playback.Queue : _songs;
    }

    private TerminalSongItem? SelectedSong()
    {
        if (_openedSinger != null && _openedPlaylist == null)
        {
            if (_openedSinger.Tab == TerminalSingerTab.Albums)
                return null;

            var list = _openedSinger.CurrentSongs;
            return _selectedIndex >= 0 && _selectedIndex < list.Count ? list[_selectedIndex] : null;
        }

        if (IsHistoryViewActive())
        {
            if (_historyTab == TerminalHistoryTab.TopArtists)
                return null;

            var entries = _historyTab == TerminalHistoryTab.Timeline
                ? _historySnapshot.Timeline
                : _historySnapshot.TopSongs;
            return _selectedIndex >= 0 && _selectedIndex < entries.Count ? entries[_selectedIndex].Song : null;
        }

        if (IsSearchViewActive())
        {
            var visibleSearchSongs = GetVisibleSongs(_songs);
            return _searchTab == TerminalSearchTab.Songs && _selectedIndex >= 0 && _selectedIndex < visibleSearchSongs.Count
                ? visibleSearchSongs[_selectedIndex]
                : null;
        }

        var visibleContext = GetVisibleSongs(CurrentSongContext());
        return _showingSongs && _selectedIndex >= 0 && _selectedIndex < visibleContext.Count ? visibleContext[_selectedIndex] : null;
    }

    private TerminalPlaylistItem? SelectedPlaylist()
    {
        if (_openedSinger != null)
            return null;

        if (IsSearchViewActive())
        {
            var visiblePlaylists = GetVisiblePlaylists(_playlists);
            var visibleAlbums = GetVisiblePlaylists(_searchAlbums);
            return _searchTab switch
            {
                TerminalSearchTab.Playlists when _selectedIndex >= 0 && _selectedIndex < visiblePlaylists.Count => visiblePlaylists[_selectedIndex],
                TerminalSearchTab.Albums when _selectedIndex >= 0 && _selectedIndex < visibleAlbums.Count => visibleAlbums[_selectedIndex],
                _ => null
            };
        }

        var visible = GetVisiblePlaylists(_playlists);
        return !_showingSongs && _selectedIndex >= 0 && _selectedIndex < visible.Count ? visible[_selectedIndex] : null;
    }

    private void AdjustSetting(int direction)
    {
        switch (_settingsIndex)
        {
            case 0:
                _playback.CycleQuality();
                break;
            case 1:
                _playback.CycleOutputDevice(direction);
                break;
            case 2:
                _playback.CycleChannelMode(direction);
                break;
            case 3:
                _playback.CyclePlaybackSpeed(direction);
                break;
            case 4:
                _playback.ToggleVolumeNormalization();
                break;
            case 5:
                _playback.ToggleSurround();
                break;
            case 6:
                _playback.ToggleSeamlessTransition();
                break;
            case 7:
                _playback.ToggleShuffle();
                break;
            case 8:
                _playback.ToggleRepeatOne();
                break;
            case 9:
                _playback.CycleLyricMode();
                break;
            case 10:
                CycleImageMode(direction);
                break;
            case 11:
                CycleThemeMode(direction);
                break;
            case 12:
                CycleThemePreset(direction);
                break;
            case 13:
                _playback.AdjustGlobalLyricOffsetMs(direction * 200);
                _status = _playback.StatusMessage;
                break;
            case 14:
                _playback.TogglePauseOnOutputDeviceDisconnect();
                _status = _playback.StatusMessage;
                break;
            case 15:
                ToggleLocalIpcControl();
                break;
            case 16:
                TriggerCheckOrApplyUpdate();
                break;
            case 17:
                _playback.CycleEqPreset(direction);
                break;
            default:
                _playback.SetEqBand(_settingsIndex - SettingsHeaderItemCount, direction);
                break;
        }
    }

    private void CycleThemeMode(int direction = 1)
    {
        var idx = Array.IndexOf(ThemeModes, _settings.ThemeMode);
        idx = (idx + direction + ThemeModes.Length) % ThemeModes.Length;
        _settings.ThemeMode = ThemeModes[idx];
        _settingsStore.Save(_settings);
        ApplyTheme();
        _renderer.Invalidate();
        _status = $"主题配色：{TerminalCapabilities.DisplayName(_settings.ThemeMode)}（当前生效：{TerminalCapabilities.DisplayName(EffectiveThemeKind())}）";
    }

    private TerminalThemeKind EffectiveThemeKind() =>
        _settings.ThemeMode switch
        {
            TerminalThemeMode.Dark => TerminalThemeKind.Dark,
            TerminalThemeMode.Light => TerminalThemeKind.Light,
            _ => _detectedThemeKind
        };

    private void ApplyTheme()
    {
        _theme = Theme.For(EffectiveThemeKind(), _settings.ThemePreset);
    }

    private void CycleImageMode(int direction = 1)
    {
        var idx = Array.IndexOf(ImageModes, _settings.ImageMode);
        idx = (idx + direction + ImageModes.Length) % ImageModes.Length;
        _settings.ImageMode = ImageModes[idx];
        _settingsStore.Save(_settings);
        _renderer.Invalidate();
        var effective = EffectiveImageMode();
        _status = $"图片显示：{TerminalCapabilities.DisplayName(_settings.ImageMode)}（当前生效：{TerminalCapabilities.DisplayName(effective)}）";
    }

    private TerminalImageMode EffectiveImageMode() =>
        _settings.ImageMode == TerminalImageMode.Auto
            ? TerminalCapabilities.DetectImageMode()
            : _settings.ImageMode;

    private void Logout()
    {
        _login.StopPolling();
        _personalFm.Clear();
        _fmPreviewSongs.Clear();
        _clients.Login.LogOutAsync();
        _clients.Runtime.CloudListeningSync.NotifyAuthStateChanged(false);
        _profile = new TerminalUserProfile { IsLoggedIn = false, Name = "未登录" };
        _status = "已退出登录";
    }

    private void SyncPlayingFlag()
    {
        var current = _playback.CurrentSong;
        foreach (var song in _songs)
        {
            song.IsPlaying = song.IsSameTrack(current);
            song.IsFavorite = _data.IsLiked(song.Hash);
        }

        if (_openedSinger != null)
        {
            foreach (var song in _openedSinger.HotSongs)
            {
                song.IsPlaying = song.IsSameTrack(current);
                song.IsFavorite = _data.IsLiked(song.Hash);
            }
            foreach (var song in _openedSinger.NewSongs)
            {
                song.IsPlaying = song.IsSameTrack(current);
                song.IsFavorite = _data.IsLiked(song.Hash);
            }
        }

        if (current != null)
        {
            current.IsFavorite = _data.IsLiked(current.Hash);
        }

        if (_personalFm.CurrentSong != null)
        {
            _personalFm.CurrentSong.IsFavorite = _data.IsLiked(_personalFm.CurrentSong.Hash);
        }

        foreach (var song in _fmPreviewSongs)
        {
            song.IsPlaying = song.IsSameTrack(current);
            song.IsFavorite = _data.IsLiked(song.Hash);
        }

        foreach (var entry in _historySnapshot.Timeline)
        {
            entry.Song.IsPlaying = entry.Song.IsSameTrack(current);
            entry.Song.IsFavorite = _data.IsLiked(entry.Song.Hash);
        }

        foreach (var entry in _historySnapshot.TopSongs)
        {
            entry.Song.IsPlaying = entry.Song.IsSameTrack(current);
            entry.Song.IsFavorite = _data.IsLiked(entry.Song.Hash);
        }
    }

    private void RenderFrame()
    {
        // Font/line-spacing changes can leave the row and column counts unchanged.
        _renderer.UpdateCellPixelSize(_canvas, TerminalCapabilities.GetCellPixelSize());
        var (width, height) = GetConsoleSize();
        var effectiveMode = EffectiveImageMode();
        _canvas.ImageMode = effectiveMode;
        _canvas.Reset(width, height);
        if (_theme.CanvasBg.HasValue)
        {
            _canvas.Fill(_canvas.Bounds, new CellStyle(_theme.Text, _theme.CanvasBg));
        }

        if (_page == TerminalPage.Queue && !_isLoading)
        {
            _songs.Clear();
            _songs.AddRange(_playback.Queue);
            _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, CurrentListCount() - 1));
        }

        SyncPlayingFlag();
        var snapshot = _playback.GetSnapshot();
        _mediaSession.SyncSnapshot(snapshot, _playback.GetFormattedLrcLyrics());
        SyncIpcSnapshot(snapshot);

        if (_isImmersive)
        {
            var browsing = IsImmersiveLyricBrowsing();
            _visualizer.RenderImmersive(_canvas, snapshot, _images, _theme, GetImmersiveLyricOverride(snapshot), browsing);
        }
        else
        {
            RenderWorkspace(snapshot, effectiveMode);
        }

        if (_singerPickerOpen)
        {
            WorkspaceViews.RenderSingerPickerModal(_canvas, _singerPickerItems, _singerPickerIndex, _theme);
        }

        if (_playlistPickerOpen && _playlistPickerTargetSong != null)
        {
            WorkspaceViews.RenderPlaylistPickerModal(_canvas, _playlistPickerTargetSong.Name, _playlistPickerItems, _playlistPickerIndex, _theme);
        }

        if (_searchModalOpen)
        {
            WorkspaceViews.RenderSearchModal(_canvas, _searchInput, _theme);
        }

        if (_commandPaletteOpen)
        {
            WorkspaceViews.RenderCommandPaletteModal(_canvas, _commandPaletteInput, _commandPaletteFiltered, _commandPaletteIndex, _theme);
        }

        if (_localModalMode != LocalInputModalMode.None)
        {
            var isCreateLocal = _localModalMode == LocalInputModalMode.CreatePlaylist;
            var isCreateOnline = _localModalMode == LocalInputModalMode.CreateOnlinePlaylist;
            var modalTitle = isCreateOnline
                ? "新建在线歌单"
                : isCreateLocal
                    ? "新建本地歌单"
                    : _openedPlaylist?.Kind == TerminalPlaylistKind.Local
                        ? $"导入本地音频到《{_openedPlaylist.Name}》"
                        : "导入本地歌单（支持音频文件夹或音频文件路径）";
            var modalHint = isCreateOnline
                ? "Enter 创建在线歌单并同步到酷狗账号   Esc 取消"
                : isCreateLocal
                    ? "Enter 创建本地歌单   Esc 取消"
                    : "Enter 立即扫描并写入共享本地音乐库   Esc 取消";
            var input = isCreateLocal || isCreateOnline ? _localPlaylistNameInput : _localPathInput;
            WorkspaceViews.RenderLocalInputModal(_canvas, modalTitle, modalHint, input, _theme);
        }

        if (_commentModalOpen && _commentTargetSong != null)
        {
            WorkspaceViews.RenderCommentModal(
                _canvas,
                _commentTargetSong.Name,
                _commentOrder,
                _commentPage,
                _commentSelectedIndex,
                _commentLoading,
                _theme);
        }

        if (_loginPromptOpen)
        {
            WorkspaceViews.RenderLoginRequiredModal(_canvas, _loginPromptSongName, _theme);
        }

        if (_confirmModalOpen)
        {
            WorkspaceViews.RenderConfirmModal(_canvas, _confirmTitle, _confirmMessage, _confirmLabel, _confirmSelected, _theme);
        }

        if (_helpModalOpen)
        {
            WorkspaceViews.RenderHelpModal(_canvas, _theme);
        }

        if (_exitConfirmOpen)
        {
            WorkspaceViews.RenderExitConfirmModal(_canvas, _exitConfirmSelected, _theme);
        }

        _renderer.Present(_canvas);
    }

    private void RenderWorkspace(PlaybackStateSnapshot snapshot, TerminalImageMode effectiveMode)
    {
        var bounds = _canvas.Bounds;
        var barHeight = 4;
        var main = bounds.SkipBottom(barHeight);
        var bar = bounds.TakeBottom(barHeight);

        var navWidth = bounds.W >= 88 ? 22 : 0;
        var hideSidePanel = _page == TerminalPage.PersonalFm && _openedPlaylist == null && _openedSinger == null;
        var sideWidth = !hideSidePanel && bounds.W >= 112 ? Math.Clamp(bounds.W * 28 / 100, 30, 42) : 0;
        var contentRect = main.SkipLeft(navWidth).SkipRight(sideWidth);

        if (navWidth > 0)
        {
            WorkspaceViews.RenderNavigation(
                _canvas,
                main.TakeLeft(navWidth),
                Pages,
                _page,
                _profile,
                _updater,
                _focus == FocusZone.Navigation,
                _theme);
        }

        RenderContentArea(contentRect);

        if (sideWidth > 0)
        {
            WorkspaceViews.RenderNowPlayingSide(
                _canvas,
                main.TakeRight(sideWidth),
                snapshot,
                _playback.MusicQuality,
                _images,
                _theme);
        }

        WorkspaceViews.RenderPlaybackBar(
            _canvas,
            bar,
            snapshot,
            _playback.StatusMessage,
            _status,
            effectiveMode,
            _theme);
    }

    private void RenderContentArea(Rect area)
    {
        var focused = _focus == FocusZone.Content;
        switch (_page)
        {
            case TerminalPage.Settings:
                WorkspaceViews.RenderSettings(
                    _canvas,
                    area,
                    _settings,
                    EffectiveImageMode(),
                    EffectiveThemeKind(),
                    _playback,
                    _updater,
                    _settingsIndex,
                    focused,
                    _theme);
                return;
            case TerminalPage.Account:
                var border = focused ? new CellStyle(_theme.Accent) : _theme.BorderStyle;
                _canvas.Box(area, border, "账号与登录 · F5 扫码 · F6 短信 · L 退出登录",
                    focused ? _theme.AccentBold : _theme.Bold);
                _login.Render(_canvas, area.Inset(2, 1), _profile, _theme, focused);
                return;
            case TerminalPage.PersonalFm when _openedPlaylist == null && _openedSinger == null:
                var snapshot = _playback.GetSnapshot();
                var fmSongs = _personalFm.IsActive ? _personalFm.GetDisplaySongs(5) : _fmPreviewSongs;
                var fmState = new PersonalFmViewState
                {
                    IsLoggedIn = _profile.IsLoggedIn,
                    IsLoading = _fmLoading,
                    IsFmActive = _personalFm.IsActive,
                    IsPlaying = snapshot.IsPlaying,
                    IsPaused = snapshot.IsPaused,
                    SelectedMode = _fmMode,
                    SelectedSongPoolId = _fmSongPoolId,
                    CurrentSong = _personalFm.IsActive
                        ? _personalFm.CurrentSong ?? snapshot.CurrentSong
                        : _fmPreviewSongs.FirstOrDefault(),
                    UpcomingSongs = fmSongs.Skip(1).ToList(),
                    HasHistory = _personalFm.HistoryCount > 0,
                    Quality = _playback.MusicQuality,
                    PlaybackSnapshot = snapshot
                };
                PersonalFmView.Render(_canvas, area, fmState, _fmHitRegions, focused, _images, _theme);
                return;
        }

        var subtitle = BuildContentSubtitle();
        if (IsExploreCardViewActive())
        {
            ExploreView.Render(_canvas, area, _exploreState, focused, _isLoading, _images, _theme);
            return;
        }

        if (IsHistoryViewActive())
        {
            HistoryView.Render(_canvas, area, _historySnapshot, _historyTab, _selectedIndex, focused, _isLoading, _theme);
            return;
        }

        if (IsSearchViewActive())
        {
            var visibleSearchSongs = GetVisibleSongs(_songs);
            var visibleSearchPlaylists = GetVisiblePlaylists(_playlists);
            var visibleSearchAlbums = GetVisiblePlaylists(_searchAlbums);
            var searchArea = area;
            if (IsListFilterApplicable() && (_listFilterEditing || HasActiveListFilter || HasActiveListSort) && area.H >= 5)
            {
                var (matchedCount, totalCount) = _searchTab switch
                {
                    TerminalSearchTab.Songs => (visibleSearchSongs.Count, _songs.Count),
                    TerminalSearchTab.Playlists => (visibleSearchPlaylists.Count, _playlists.Count),
                    TerminalSearchTab.Albums => (visibleSearchAlbums.Count, _searchAlbums.Count),
                    _ => (_searchSingers.Count, _searchSingers.Count)
                };
                WorkspaceViews.RenderInlineFilterBar(
                    _canvas,
                    area.TakeTop(1),
                    _listFilterInput,
                    _listFilterEditing,
                    _searchTab == TerminalSearchTab.Songs ? FormatSortLabel() : "",
                    matchedCount,
                    totalCount,
                    _theme);
                searchArea = area.SkipTop(1);
            }

            WorkspaceViews.RenderSearchPage(
                _canvas,
                searchArea,
                _searchKeyword,
                _searchTab,
                visibleSearchSongs,
                visibleSearchPlaylists,
                visibleSearchAlbums,
                _searchSingers,
                _selectedIndex,
                focused,
                _isLoading,
                _images,
                _theme);
            return;
        }

        if (_openedSinger != null && _openedPlaylist == null)
        {
            WorkspaceViews.RenderSingerPage(
                _canvas,
                area,
                _openedSinger,
                _selectedIndex,
                focused,
                _isLoading,
                _images,
                _theme);
            return;
        }

        if (_showingSongs)
        {
            var visibleSongs = GetVisibleSongs(_songs);
            var songsArea = area;
            if (IsListFilterApplicable() && (_listFilterEditing || HasActiveListFilter || HasActiveListSort) && area.H >= 5)
            {
                WorkspaceViews.RenderInlineFilterBar(
                    _canvas,
                    area.TakeTop(1),
                    _listFilterInput,
                    _listFilterEditing,
                    FormatSortLabel(),
                    visibleSongs.Count,
                    _songs.Count,
                    _theme);
                songsArea = area.SkipTop(1);
            }

            WorkspaceViews.RenderSongs(
                _canvas,
                songsArea,
                _title,
                subtitle,
                visibleSongs,
                _selectedIndex,
                focused,
                _isLoading,
                _theme);
        }
        else
        {
            var visiblePlaylists = GetVisiblePlaylists(_playlists);
            var playlistsArea = area;
            if (IsListFilterApplicable() && (_listFilterEditing || HasActiveListFilter) && area.H >= 5)
            {
                WorkspaceViews.RenderInlineFilterBar(
                    _canvas,
                    area.TakeTop(1),
                    _listFilterInput,
                    _listFilterEditing,
                    "",
                    visiblePlaylists.Count,
                    _playlists.Count,
                    _theme);
                playlistsArea = area.SkipTop(1);
            }

            var emptyMessage = _page == TerminalPage.LocalMusic
                ? "暂无本地歌单 · 按 o 或 Enter 导入本地音乐文件夹（与桌面客户端共享本地库）· 按 c 新建歌单"
                : null;
            WorkspaceViews.RenderPlaylists(
                _canvas,
                playlistsArea,
                _title,
                subtitle,
                visiblePlaylists,
                _selectedIndex,
                focused,
                _isLoading,
                _images,
                _theme,
                emptyMessage);
        }
    }

    private string BuildContentSubtitle()
    {
        if (_openedPlaylist != null)
        {
            if (_openedPlaylist.Kind == TerminalPlaylistKind.Local)
                return $"共 {_songs.Count} 首 · Enter 播放 · o 导入音频 · x 移除 · Backspace 返回";
            if (_page == TerminalPage.MyPlaylists && _openedPlaylist.Kind == TerminalPlaylistKind.Online)
                return $"共 {_songs.Count} 首 · Enter 播放 · a 下一首 · f 加歌单 · w 热评 · x 移除 · Backspace 返回";
            return $"共 {_songs.Count} 首 · Enter 播放 · a 下一首 · f 加歌单 · g 歌手 · w 热评 · Backspace 返回";
        }

        if (_page == TerminalPage.LocalMusic)
        {
            return $"共 {_playlists.Count} 个本地歌单 · Enter 打开 · o 导入目录/文件 · c 新建歌单 · r 刷新 · x 删除";
        }

        if (_page == TerminalPage.MyPlaylists)
        {
            return $"共 {_playlists.Count} 个在线歌单 · Enter 打开 · c 新建歌单 · x 删除歌单 · r 刷新";
        }

        if (_page == TerminalPage.Search)
        {
            return $"歌曲 {_songs.Count} · 歌单 {_playlists.Count} · 专辑 {_searchAlbums.Count} · 歌手 {_searchSingers.Count} · v 切换";
        }

        if (_page == TerminalPage.Queue)
        {
            return _playback.CanUndoClearQueue
                ? $"共 {_songs.Count} 首 · J/K(Shift+↑/↓) 调序 · P 定位当前 · C 清空 · z 撤回清空 · x 移除"
                : $"共 {_songs.Count} 首 · J/K(Shift+↑/↓) 调序 · P 定位当前 · C 清空 · x 移除";
        }

        if (_page == TerminalPage.PersonalFm)
        {
            return "Enter 播放 · a 下一首 · f 加歌单 · g 歌手 · d 不喜欢并切歌 · r 换一批";
        }

        return _showingSongs ? $"共 {_songs.Count} 首 · Enter 播放 · a 下一首 · f 加歌单 · g 歌手" : $"共 {_playlists.Count} 个 · Enter 打开";
    }

    private int GetFrameIntervalMs(PlaybackStateSnapshot snapshot)
    {
        if (_page == TerminalPage.Account && _login.CooldownSeconds > 0)
        {
            return 250;
        }

        if (_isImmersive && snapshot.IsPlaying)
        {
            return 60;
        }

        return snapshot.IsPlaying ? 250 : 900;
    }

    private static (int Width, int Height) GetConsoleSize()
    {
        try
        {
            var w = Console.WindowWidth;
            var h = Console.WindowHeight;
            if (w > 20 && h > 10)
            {
                return (w, h);
            }
        }
        catch
        {
        }

        return (120, 34);
    }

    // 加载或刷新私人 FM 页面：未激活时拉取预览并在空闲时自动开播；已激活且非强制刷新时直接同步会话状态。
    private async Task LoadPersonalFmPageAsync(bool force)
    {
        if (!_profile.IsLoggedIn)
        {
            _fmPreviewSongs.Clear();
            _fmLoading = false;
            _status = "登录后开启私人 FM（按 F5 扫码 / F6 短信）";
            RequestRender();
            return;
        }

        if (_personalFm.IsActive && !force)
        {
            _fmMode = _personalFm.CurrentMode;
            _fmSongPoolId = _personalFm.CurrentSongPoolId;
            _fmLoading = false;
            _status = $"私人 FM · {TerminalPersonalFmPresentation.GetTitle(_fmMode)}";
            RequestRender();
            return;
        }

        var fmVersion = ++_fmLoadVersion;
        _fmLoading = true;
        _status = "正在获取私人 FM 推荐...";
        RequestRender();

        try
        {
            var songs = await _personalFm.FetchPreviewAsync(_fmMode, _fmSongPoolId);
            if (fmVersion != _fmLoadVersion)
            {
                return;
            }

            _fmPreviewSongs.Clear();
            _fmPreviewSongs.AddRange(songs);

            if (songs.Count == 0)
            {
                _status = "暂时没有新的私人 FM 推荐";
                return;
            }

            if (force || _playback.CurrentSong == null || _personalFm.IsActive)
            {
                await _playback.StartPersonalFmAsync(songs, _fmMode, _fmSongPoolId, songs[0]);
                SyncPlayingFlag();
                _status = $"私人 FM 已就绪：{songs[0].Name}";
            }
            else
            {
                _status = $"私人 FM 预览已加载：{songs[0].Name}（按 Enter/Space 开始播放）";
            }
        }
        catch (Exception ex)
        {
            if (fmVersion == _fmLoadVersion)
            {
                _status = $"私人 FM 加载失败：{ex.Message}";
            }
        }
        finally
        {
            if (fmVersion == _fmLoadVersion)
            {
                _fmLoading = false;
                RequestRender();
            }
        }
    }

    private async Task StartOrTogglePersonalFmAsync()
    {
        if (!_profile.IsLoggedIn)
        {
            ShowLoginPrompt("私人 FM");
            return;
        }

        if (_personalFm.IsActive)
        {
            _playback.TogglePlayPause();
            return;
        }

        if (_fmPreviewSongs.Count > 0)
        {
            await _playback.StartPersonalFmAsync(_fmPreviewSongs, _fmMode, _fmSongPoolId, _fmPreviewSongs[0]);
            SyncPlayingFlag();
            return;
        }

        await LoadPersonalFmPageAsync(force: true);
    }

    private async Task DislikePersonalFmAsync()
    {
        if (!_personalFm.IsActive)
        {
            _status = "请先开始播放私人 FM";
            RequestRender();
            return;
        }

        var dislikedName = _personalFm.CurrentSong?.Name;
        var ok = await _playback.DislikeCurrentPersonalFmAsync();
        SyncPlayingFlag();
        if (ok && !string.IsNullOrWhiteSpace(dislikedName))
        {
            _status = $"已标记不喜欢《{dislikedName}》，已切到下一首";
        }

        RequestRender();
    }

    private async Task SwitchPersonalFmModeAsync(TerminalPersonalFmMode mode)
    {
        if (_fmMode == mode && _personalFm.IsActive)
        {
            return;
        }

        _fmMode = mode;
        await LoadPersonalFmPageAsync(force: true);
    }

    private async Task SwitchPersonalFmSongPoolAsync(TerminalPersonalFmSongPoolId songPoolId)
    {
        if (_fmSongPoolId == songPoolId && _personalFm.IsActive)
        {
            return;
        }

        _fmSongPoolId = songPoolId;
        await LoadPersonalFmPageAsync(force: true);
    }

    private async Task HandlePersonalFmMouseAsync(MouseEvent mouse)
    {
        if (mouse.Kind is not (MouseKind.LeftDown or MouseKind.LeftDoubleClick))
        {
            return;
        }

        if (_fmHitRegions.ModeNormalRect.Contains(mouse.X, mouse.Y))
        {
            await SwitchPersonalFmModeAsync(TerminalPersonalFmMode.Normal);
            return;
        }

        if (_fmHitRegions.ModeSmallRect.Contains(mouse.X, mouse.Y))
        {
            await SwitchPersonalFmModeAsync(TerminalPersonalFmMode.Small);
            return;
        }

        if (_fmHitRegions.ModePeakRect.Contains(mouse.X, mouse.Y))
        {
            await SwitchPersonalFmModeAsync(TerminalPersonalFmMode.Peak);
            return;
        }

        if (_fmHitRegions.PoolTasteRect.Contains(mouse.X, mouse.Y))
        {
            await SwitchPersonalFmSongPoolAsync(TerminalPersonalFmSongPoolId.Taste);
            return;
        }

        if (_fmHitRegions.PoolStyleRect.Contains(mouse.X, mouse.Y))
        {
            await SwitchPersonalFmSongPoolAsync(TerminalPersonalFmSongPoolId.Style);
            return;
        }

        if (_personalFm.IsActive &&
            _fmHitRegions.ProgressBarWidth > 0 &&
            _fmHitRegions.ProgressBarRect.Contains(mouse.X, mouse.Y))
        {
            var ratio = (mouse.X - _fmHitRegions.ProgressBarStartX) / (double)Math.Max(1, _fmHitRegions.ProgressBarWidth - 1);
            _playback.SeekToRatio(ratio);
            return;
        }

        if (_fmHitRegions.PreviousButtonRect.Contains(mouse.X, mouse.Y))
        {
            await _playback.PlayPreviousAsync();
            return;
        }

        if (_fmHitRegions.DislikeButtonRect.Contains(mouse.X, mouse.Y))
        {
            await DislikePersonalFmAsync();
            return;
        }

        if (_fmHitRegions.PlayPauseButtonRect.Contains(mouse.X, mouse.Y))
        {
            await StartOrTogglePersonalFmAsync();
            return;
        }

        if (_fmHitRegions.NextButtonRect.Contains(mouse.X, mouse.Y))
        {
            if (_personalFm.IsActive)
            {
                await _playback.PlayNextAsync();
            }
            else
            {
                await StartOrTogglePersonalFmAsync();
            }

            return;
        }

        if (_fmHitRegions.FavoriteButtonRect.Contains(mouse.X, mouse.Y))
        {
            await ToggleFavoriteForCurrentOrSelectedAsync();
            return;
        }

        if (_fmHitRegions.RefreshButtonRect.Contains(mouse.X, mouse.Y))
        {
            await LoadPersonalFmPageAsync(force: true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        DisposeP1();
        _mediaSession.Dispose();
        _renderer.Dispose();
        _input?.Dispose();
        _login.Dispose();
        _images.Dispose();
        _playback.Dispose();
        await DrainPlaybackHistoryAsync();
        _personalFm.Dispose();
        _clients.Dispose();
        _dispatcher.Dispose();
    }

    // 等待听歌记录最后一次结算落库；数据库被长时间锁住时最多等几秒，避免退出卡死。
    private async Task DrainPlaybackHistoryAsync()
    {
        try
        {
            await _clients.Runtime.PlaybackHistory.DrainAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException)
        {
            CliLog.Warn("ListeningHistory", "退出时等待听歌记录写入超时，最后一次结算可能丢失");
        }
        catch (Exception ex)
        {
            CliLog.Warn("ListeningHistory", "退出时结算听歌记录失败", ex);
        }
    }
}
