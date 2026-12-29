using System.ComponentModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.Views.Player;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.ViewModels;

public sealed partial class MobileShellViewModel : ObservableObject, IDisposable
{
    private readonly IMessenger _messenger;
    private readonly ILoginInitializationService _login;
    private readonly MobilePage _searchPage;
    private int _accountVersion;

    public MobileShellViewModel(
        IMobilePlatformServices platform, MobileNavigationService navigation,
        MobileToastManager toasts, MobileDialogManager dialogs, MobileActionSheetService sheets,
        MobileSongInteractionService interactions, PlayerViewModel player, NowPlayingViewModel nowPlaying,
        SongCommentViewModel comments, DiscoverViewModel discover, DailyRecommendViewModel daily,
        MyPlaylistsViewModel library, MobileProfileViewModel profile, SearchViewModel search, RankViewModel rank,
        IMessenger messenger, ILoginInitializationService login, IAudioMatchDialogService audioMatch)
    {
        Platform = platform;
        Navigation = navigation;
        ToastManager = toasts;
        DialogManager = dialogs;
        ActionSheets = sheets;
        SongInteractions = interactions;
        // The shared player reads Desktop's preference. Disable transitions before queue restore
        // without persisting a change to that preference.
        player.SetSeamlessTransitionEnabled(false);
        Player = player;
        NowPlaying = nowPlaying;
        Comments = comments;
        Discover = discover;
        DailyRecommend = daily;
        Library = library;
        Profile = profile;
        Search = search;
        Rank = rank;
        AudioMatch = audioMatch;
        _messenger = messenger;
        _login = login;
        _searchPage = new MobilePage("搜索", Search);
        Navigation.SetTabs(Discover, new MobilePage("漫游", daily) { PlaylistSource = Discover }, Library, Profile);
        Navigation.CurrentPageChanged += OnPageChanged;
        Player.PropertyChanged += OnPlayerChanged;
        NowPlaying.PropertyChanged += OnNowPlayingChanged;
        Comments.LoginRequested += OnCommentsLoginRequested;
        messenger.Register<MobileShellViewModel, AuthStateChangedEvent>(this,
            static (shell, message) => _ = shell.UpdateAccountAsync(message.IsLoggedIn));
    }

    public IMobilePlatformServices Platform { get; }
    public MobileNavigationService Navigation { get; }
    public MobileToastManager ToastManager { get; }
    public MobileDialogManager DialogManager { get; }
    public MobileActionSheetService ActionSheets { get; }
    public MobileSongInteractionService SongInteractions { get; }
    public PlayerViewModel Player { get; }
    public NowPlayingViewModel NowPlaying { get; }
    public SongCommentViewModel Comments { get; }
    public DiscoverViewModel Discover { get; }
    public DailyRecommendViewModel DailyRecommend { get; }
    public MyPlaylistsViewModel Library { get; }
    public MobileProfileViewModel Profile { get; }
    public SearchViewModel Search { get; }
    public RankViewModel Rank { get; }
    public IAudioMatchDialogService AudioMatch { get; }

    public int SelectedTabIndex
    {
        get => Navigation.SelectedTabIndex;
        set
        {
            if (value is >= 0 and < 4 && value != SelectedTabIndex)
            {
                Navigation.SelectTab(value);
                Platform.TriggerHaptic();
            }
        }
    }

    public bool HasActiveTrack => Player.CurrentPlayingSong is not null;
    public bool IsNowPlayingExpanded
    {
        get => NowPlaying.IsOpen;
        set => NowPlaying.IsOpen = value;
    }

    private Task? _restorePlaybackTask;
    private Task? _initializeAccountTask;
    private Task? _dailyRecommendLoadTask;

    internal async Task InitializeAsync()
    {
        try
        {
            if (Platform.IsHeadlessTest)
            {
                await Discover.LoadContentAsync();
                return;
            }

            var startupPlayVersion = Player.PlayRequestVersion;
            var restoreTask = EnsureRestorePlaybackAsync();
            var accountTask = EnsureInitializeAccountAsync();
            var dailyTask = EnsureDailyRecommendLoadedAsync();
            var autoPlayTask = TryAutoPlayOnStartupAsync(startupPlayVersion, restoreTask, dailyTask);

            // The local session already provides the cache key. A slow profile request
            // must not hold up the cached queue or the home page.
            await Task.WhenAll(
                restoreTask,
                accountTask,
                dailyTask,
                autoPlayTask,
                Discover.LoadContentAsync(),
                CheckForUpdatesOnStartupAsync());
        }
        catch (Exception error)
        {
            Log.Error(error, "移动端初始化失败");
        }
    }

    internal async Task<bool> TryAutoPlayOnStartupAsync(int startupPlayVersion, Task restoreTask, Task dailyTask)
    {
        try
        {
            await restoreTask;
            if (!Platform.IsAudioEnabled || !SettingsManager.Settings.AutoPlayOnStartup)
                return false;

            return await Player.TryAutoPlayOnStartupAsync(
                startupPlayVersion,
                async () =>
                {
                    try
                    {
                        await dailyTask;
                    }
                    catch (Exception error)
                    {
                        Log.Warning(error, "启动自动播放等待每日推荐失败");
                        return Array.Empty<SongItem>();
                    }

                    if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
                        return await Dispatcher.UIThread.InvokeAsync(() => (IReadOnlyList<SongItem>)DailyRecommend.Songs.ToList());

                    return DailyRecommend.Songs.ToList();
                },
                shouldContinue: () => Platform.IsAudioEnabled && SettingsManager.Settings.AutoPlayOnStartup);
        }
        catch (Exception error)
        {
            Log.Warning(error, "移动端启动自动播放失败");
            return false;
        }
    }

    internal async Task EnsurePlaybackReadyAsync()
    {
        if (Platform.IsHeadlessTest)
            return;

        // Account and remote favorite sync can be slow or offline; run them without
        // blocking local cached queue restoration for widget cold-start playback.
        _ = EnsureInitializeAccountSafeAsync();
        await EnsureRestorePlaybackAsync();
    }

    internal async Task EnsureAccountInitializedAsync()
    {
        if (Platform.IsHeadlessTest)
            return;

        await EnsureInitializeAccountAsync();
    }

    internal Task EnsureDailyRecommendLoadedAsync() =>
        EnsureSingleFlightAsync(
            () => _dailyRecommendLoadTask,
            task => _dailyRecommendLoadTask = task,
            DailyRecommend.LoadContentAsync);

    private Task EnsureRestorePlaybackAsync() =>
        EnsureSingleFlightAsync(
            () => _restorePlaybackTask,
            task => _restorePlaybackTask = task,
            RestorePlaybackAsync);

    private Task EnsureInitializeAccountAsync() =>
        EnsureSingleFlightAsync(
            () => _initializeAccountTask,
            task => _initializeAccountTask = task,
            InitializeAccountAsync);

    private async Task EnsureInitializeAccountSafeAsync()
    {
        try
        {
            await EnsureInitializeAccountAsync();
        }
        catch (Exception error)
        {
            Log.Warning(error, "后台初始化账户信息失败");
        }
    }

    private static Task EnsureSingleFlightAsync(Func<Task?> getSlot, Action<Task?> setSlot, Func<Task> factory)
    {
        var existing = getSlot();
        if (existing is { IsFaulted: false, IsCanceled: false })
            return existing;

        Task? created = null;
        created = RunAsync();
        setSlot(created);
        return created;

        async Task RunAsync()
        {
            try
            {
                await factory();
            }
            catch
            {
                if (ReferenceEquals(getSlot(), created))
                    setSlot(null);
                throw;
            }
        }
    }

    private async Task RestorePlaybackAsync()
    {
        if (!Platform.IsAudioEnabled)
            return;
        if (Player.DisplayPlaybackQueueCount > 0 || Player.CurrentPlayingSong is not null)
            return;
        await Player.RestoreCachedPlaybackQueueAsync();
        Player.ApplySavedPlaybackModePreference();
    }

    private async Task InitializeAccountAsync()
    {
        var version = _accountVersion;
        var account = await _login.InitializeLocalSessionAsync();
        if (version != _accountVersion)
            return;
        Profile.SetAccount(account.IsLoggedIn, account.Profile);
        if (account.IsLoggedIn)
            await Player.LoadLikeListAsync();
    }

    internal async Task<UpdateCheckResult?> CheckForUpdatesOnStartupAsync()
    {
        try
        {
            return await Profile.Settings.TryCheckForUpdatesOnStartupAsync();
        }
        catch (Exception error)
        {
            Log.Warning(error, "启动自动检查更新失败");
            return null;
        }
    }

    private async Task UpdateAccountAsync(bool loggedIn)
    {
        if (Navigation.CurrentPage is MobilePage { Model: LoginViewModel })
            Navigation.PopPage();
        var version = ++_accountVersion;
        Profile.SetAccount(loggedIn, null);
        try
        {
            if (loggedIn)
            {
                var account = await _login.LoadCurrentUserProfileAsync();
                if (version != _accountVersion)
                    return;
                Profile.SetAccount(true, account.Profile);
            }
            await Task.WhenAll(DailyRecommend.OnAuthStateChangedAsync(),
                loggedIn ? Player.LoadLikeListAsync() : Task.CompletedTask);
        }
        catch (Exception error)
        {
            Log.Error(error, "刷新账户信息失败");
        }
    }

    private void OnPageChanged(PageViewModelBase? page)
    {
        IsNowPlayingExpanded = false;
        // Opening a chart card pushes its detail directly and does not need the list.
        if (page == Rank && Rank.RankSections.Count == 0 && Rank.LoadAllRanksCommand.ExecutionTask is null)
            _ = Rank.LoadAllRanksCommand.ExecuteAsync(null);
        if (page == Library && Library.Items.Count == 0 && Library.LoadAllPlaylistsCommand.ExecutionTask is null)
            _ = Library.LoadAllPlaylistsCommand.ExecuteAsync(null);

        // Both tabs show the local track count. Share the first read with the full library page.
        var local = Profile.LocalMusic;
        if ((page == Library || page == Profile || page == local) && local.LoadLocalLibraryCommand.ExecutionTask is null)
            _ = local.LoadLocalLibraryCommand.ExecuteAsync(null);

        if (page == Profile.Settings || page == Profile.Equalizer)
            Profile.Settings.RefreshChannelRouting();
        Profile.UpdateHistoryActivity();
        OnPropertyChanged(nameof(SelectedTabIndex));
    }

    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Player.IsPlayingAudio) ||
            (e.PropertyName == nameof(Player.IsSwitchingQuality) && !Player.IsSwitchingQuality))
            Profile.Settings.RefreshChannelRouting();
        if (e.PropertyName != nameof(Player.CurrentPlayingSong))
            return;
        Profile.Settings.RefreshChannelRouting(changingTrack: true);
        if (!HasActiveTrack)
            IsNowPlayingExpanded = false;
        OnPropertyChanged(nameof(HasActiveTrack));
    }

    private void OnNowPlayingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NowPlaying.IsOpen))
        {
            OnPropertyChanged(nameof(IsNowPlayingExpanded));
            Comments.SetPlayerExpanded(NowPlaying.IsOpen);
        }
    }

    private void OnCommentsLoginRequested(object? sender, EventArgs e)
    {
        ActionSheets.Close();
        Profile.OpenLoginCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenSearch()
    {
        Search.IsOpen = true;
        Navigation.PushPage(_searchPage);
    }

    [RelayCommand]
    private Task RefreshRoamingAsync() => Task.WhenAll(
        DailyRecommend.CanUsePersonalFm
            ? DailyRecommend.RefreshPersonalFmCommand.ExecuteAsync(null)
            : Task.CompletedTask,
        Discover.RetryTopCardsCommand.ExecuteAsync(null));

    [RelayCommand] private void OpenDailyRecommend() => Navigation.PushPage(DailyRecommend);
    [RelayCommand] private void OpenNowPlaying() => IsNowPlayingExpanded = HasActiveTrack;
    [RelayCommand] private void ShowSongActions(SongItem song) => SongInteractions.ShowSongActions(song);

    [RelayCommand]
    private void OpenQueue() => ActionSheets.ShowSheet(new MobilePlaybackQueueSheet { DataContext = Player },
        new VelaBottomSheetOptions { Detents = [VelaSheetDetent.Fraction(0.7), VelaSheetDetent.Fraction(0.94)] });

    [RelayCommand]
    private void OpenComments() => OpenCommentsForSong(Player.CurrentPlayingSong);

    public void OpenCommentsForSong(SongItem? song)
    {
        Comments.OpenForSong(song ?? Player.CurrentPlayingSong);
        ActionSheets.ShowSheet(
            new MobileSongCommentsSheet { DataContext = Comments },
            new VelaBottomSheetOptions { Detents = [VelaSheetDetent.Fraction(0.78), VelaSheetDetent.Fraction(0.94)] },
            onClosed: Comments.CloseSheet);
    }

    public void Dispose()
    {
        _accountVersion++;
        _messenger.UnregisterAll(this);
        Navigation.CurrentPageChanged -= OnPageChanged;
        Player.PropertyChanged -= OnPlayerChanged;
        NowPlaying.PropertyChanged -= OnNowPlayingChanged;
        Comments.LoginRequested -= OnCommentsLoginRequested;
        Comments.Dispose();
        Profile.History.Deactivate();
        Profile.Login.StopQrPolling();
    }
}
