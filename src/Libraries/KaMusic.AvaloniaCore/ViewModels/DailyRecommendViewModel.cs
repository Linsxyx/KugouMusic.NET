using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net;
using System.Net.Http;
using ZLinq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using KaMusic.Core.Recommendations;
using KaMusic.Core.Radio;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class DailyRecommendViewModel : PageViewModelBase, IDisposable
{
    private const string DefaultCover = CoverAssets.Default;
    private const string DefaultDailySubtitle = "今天为你精选的好音乐";
    private static readonly string[] CustomPlatformSources = ["netease", "qqmusic", "ytmusic"];
    private static readonly string[] ProbeCustomSources = ["all", "netease", "qqmusic", "ytmusic"];
    private readonly RecommendClient _discoveryClient;
    private readonly CustomDailyRecommendClient _customDailyRecommendClient;
    private readonly LocalDailyRecommendService _localRecService;
    private readonly DailyRecommendCacheService _dailyCache;
    private readonly IMessenger _messenger;
    private readonly ILogger<DailyRecommendViewModel> _logger;
    private readonly PlayerViewModel _player;
    private readonly ISongInteractionService _songInteractions;
    private readonly KgSessionManager _sessionManager;
    private readonly IKugouToastManager _toastManager;
    private readonly PersonalFmUiOptions _fmUiOptions;
    private CancellationTokenSource? _fmPreviewLoadCancellation;
    private CancellationTokenSource? _homeHeartbeatLoadCancellation;
    private CancellationTokenSource? _dailyProbeCancellation;
    private CustomSourceProbeSnapshot? _probeSnapshot;
    private bool _isDisposed;
    private bool _isSyncingDailySourceIndex;
    private int _fmPreviewRequestVersion;
    private int _homeHeartbeatRequestVersion;
    private int _dailyLoadVersion;
    private int _dailyProbeVersion;
    private long _lastNeteaseCredentialVersion;

    private sealed record CustomSourceProbeSnapshot(
        string SubscriptionKey,
        string LocalDate,
        bool AfterCutoff,
        HashSet<string> AvailableCustomSources);

    private sealed record CustomSourceProbeOutcome(
        string SourceKey,
        DailyRecommendResponse? Response,
        string Subtitle,
        bool IsAvailable,
        Exception? Error);

    [ObservableProperty]
    public partial SongItem? CurrentFmPreviewSong { get; set; }

    [ObservableProperty]
    public partial bool IsDailyRecommendationsLoading { get; set; }

    [ObservableProperty]
    public partial string DailyRecommendSubtitle { get; set; } = DefaultDailySubtitle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDailySourceSwitcher))]
    public partial bool IsCustomDailySourceEnabled { get; set; }

    [ObservableProperty]
    public partial string SelectedDailySource { get; set; } = "all";

    [ObservableProperty]
    public partial int SelectedDailySourceIndex { get; set; } = -1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFmPlaying), nameof(FmPlayIconPath), nameof(IsHomeFmCardPlaying))]
    public partial bool IsFmActive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFmConfiguration), nameof(FmStatusCaption), nameof(FmEmptyText))]
    [NotifyPropertyChangedFor(nameof(ShowFmLoginState), nameof(ShowFmEmptyState), nameof(ShowFmSongs),
        nameof(ShowFmControls), nameof(ShowCompactFmPreview), nameof(IsHomeFmCardLoading))]
    public partial bool IsFmLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HomeFmCardTagline), nameof(HomeFmPreviewCover))]
    public partial SongItem? HomeHeartbeatPreviewSong { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHomeHeartbeatPlaying), nameof(IsHomeFmCardPlaying))]
    public partial bool IsHomeHeartbeatActive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHomeFmCardLoading))]
    public partial bool IsHomeHeartbeatLoading { get; set; }

    [ObservableProperty]
    public partial PersonalFmMode SelectedFmMode { get; set; } = PersonalFmMode.Normal;

    [ObservableProperty]
    public partial PersonalFmSongPoolId SelectedFmSongPoolId { get; set; } = PersonalFmSongPoolId.Taste;

    public DailyRecommendViewModel(
        RecommendClient discoveryClient,
        CustomDailyRecommendClient customDailyRecommendClient,
        LocalDailyRecommendService localRecService,
        DailyRecommendCacheService dailyCache,
        IMessenger messenger,
        PlayerViewModel player,
        ISongInteractionService songInteractions,
        KgSessionManager sessionManager,
        IKugouToastManager toastManager,
        PersonalFmUiOptions fmUiOptions,
        ILogger<DailyRecommendViewModel> logger)
    {
        _discoveryClient = discoveryClient;
        _customDailyRecommendClient = customDailyRecommendClient;
        _localRecService = localRecService;
        _dailyCache = dailyCache;
        _messenger = messenger;
        _player = player;
        _songInteractions = songInteractions;
        _sessionManager = sessionManager;
        _toastManager = toastManager;
        _fmUiOptions = fmUiOptions;
        _logger = logger;

        _lastNeteaseCredentialVersion = _localRecService.GetNeteaseCredentialVersion();
        if (_fmUiOptions.EnableHeartbeatInMainFm && _lastNeteaseCredentialVersion > 0)
            SelectedFmMode = PersonalFmMode.NeteaseHeartbeat;

        SyncCustomDailySettings(resetSelectedSource: true);
        _localRecService.TriggerBackgroundWarmupIfNeeded();
        _messenger.Register<CustomDailyRecommendSettingsChangedEvent>(this, static (recipient, message) =>
        {
            var vm = (DailyRecommendViewModel)recipient;
            Dispatcher.UIThread.Post(() =>
            {
                vm.SyncCustomDailySettings(resetSelectedSource: true);
                vm.HandleNeteaseBindingChanged();
                _ = vm.LoadDailyRecommendationsAsync(forceRefresh: true);
            });
        });

        PersonalFmSongs.CollectionChanged += (_, _) => RaiseFmCollectionStateChanged();
        _player.PersonalFmStateChanged += SyncFmStateFromPlayer;
        _player.PropertyChanged += OnPlayerPropertyChanged;
    }

    public override string DisplayName => "每日推荐";
    public override string Icon => "/Assets/Radio.svg";

    public AvaloniaList<SongItem> Songs { get; } = new();
    public AvaloniaList<SongItem> PersonalFmSongs { get; } = new();
    public AvaloniaList<SongItem> HomeHeartbeatSongs { get; } = new();
    public AvaloniaList<DailyRecommendSourceOption> AvailableDailySources { get; } = new();
    public bool ShowDailySourceSwitcher => IsCustomDailySourceEnabled && AvailableDailySources.Count > 1;
    public PlayerViewModel Player => _player;

    [RelayCommand]
    private Task PlaySong(SongItem? song) =>
        song is null
            ? Task.CompletedTask
            : ((IPlaybackCommands)_player).PlayAsync(song, Songs);

    [RelayCommand]
    private void AddSongToNext(SongItem? song)
    {
        if (song != null)
            ((IPlaybackCommands)_player).AddToNext(song);
    }

    [RelayCommand]
    private Task ShowSongPlaylistDialog(SongItem? song) =>
        song is null
            ? Task.CompletedTask
            : _songInteractions.ShowAddToPlaylistDialogAsync(song);

    [RelayCommand]
    private void ViewSongSinger(KuGou.Net.Abstractions.Models.SingerLite? singer)
    {
        if (singer != null)
            _songInteractions.NavigateToSinger(singer);
    }

    public PersonalFmSongPoolOption[] FmSongPoolOptions { get; } =
    [
        new(PersonalFmSongPoolId.Taste, "根据口味"),
        new(PersonalFmSongPoolId.Style, "根据风格")
    ];

    public bool CanUsePersonalFm => !string.IsNullOrWhiteSpace(_sessionManager.Session.Token) &&
                                    _sessionManager.Session.UserId != "0";

    public bool HasPersonalFmSongs => PersonalFmSongs.Count > 0;
    public bool ShowFmLoginState => !CanUsePersonalFm && !IsFmLoading;
    public bool ShowFmEmptyState => CanUsePersonalFm && !IsFmLoading && !HasPersonalFmSongs;
    public bool ShowFmSongs => CanUsePersonalFm && !IsFmLoading && HasPersonalFmSongs;
    public bool CanEditFmConfiguration => !IsFmLoading;
    public bool ShowFmControls => CanUsePersonalFm && !IsFmLoading && HasPersonalFmSongs;
    public bool ShowCompactFmPreview => ShowFmSongs && PersonalFmSongs.Count > 1;
    public SongItem[] UpcomingFmSongs => PersonalFmSongs.AsValueEnumerable().Skip(1).Take(3).ToArray();
    public bool IsNeteaseBound => _localRecService.IsNeteaseBound();
    public bool IsHeartbeatModeSelected => SelectedFmMode == PersonalFmMode.NeteaseHeartbeat;
    public bool IsHomeHeartbeatMode => !_fmUiOptions.EnableHeartbeatInMainFm && IsNeteaseBound;
    public bool IsHomeHeartbeatPlaying => IsHomeHeartbeatActive && _player.IsPlayingAudio;
    public string HomeFmCardTitle => IsHomeHeartbeatMode ? "心动模式" : "私人漫游";

    public string HomeFmCardTagline
    {
        get
        {
            if (!IsHomeHeartbeatMode)
                return FmCardTagline;

            return HomeHeartbeatPreviewSong != null
                ? $"{HomeHeartbeatPreviewSong.Name} · {HomeHeartbeatPreviewSong.Singer}"
                : "心动模式 · 混排";
        }
    }

    public string? HomeFmPreviewCover => IsHomeHeartbeatMode ? HomeHeartbeatPreviewSong?.Cover : CurrentFmPreviewSong?.Cover;
    public bool IsHomeFmCardPlaying => IsHomeHeartbeatMode ? IsHomeHeartbeatPlaying : IsFmPlaying;
    public bool IsHomeFmCardLoading => IsHomeHeartbeatMode ? IsHomeHeartbeatLoading : IsFmLoading;

    public bool IsFmPlaying => IsFmActive && _player.IsPlayingAudio;
    public string FmCardTitle => PersonalFmPresentation.GetTitle(SelectedFmMode);
    public string FmModeShortLabel => PersonalFmPresentation.GetModeLabel(SelectedFmMode);
    public string FmSongPoolButtonText => PersonalFmPresentation.GetSongPoolButtonText(SelectedFmMode, SelectedFmSongPoolId);
    public string FmCardTagline => $"{PersonalFmPresentation.GetModeLabel(SelectedFmMode)} · {PersonalFmPresentation.GetSongPoolLabel(SelectedFmMode, SelectedFmSongPoolId)}";
    public string FmDislikeTooltip => IsHeartbeatModeSelected ? "不喜欢并切下一首" : "不喜欢";
    public string FmRefreshTooltip => IsHeartbeatModeSelected ? "下一首" : "刷新";

    public string FmCardSubtitle
    {
        get
        {
            if (CurrentFmPreviewSong != null)
                return $"{CurrentFmPreviewSong.Name} · {CurrentFmPreviewSong.Singer}";

            if (!CanUsePersonalFm)
                return "登录后查看猜你喜欢和实时推荐";

            return $"{PersonalFmPresentation.GetSubtitle(SelectedFmMode)} · {PersonalFmPresentation.GetSongPoolLabel(SelectedFmMode, SelectedFmSongPoolId)}";
        }
    }

    public string FmEmptyText
    {
        get
        {
            if (!CanUsePersonalFm)
                return "登录后开启私人 FM";

            return IsFmLoading ? "正在为你更新专属推荐..." : "暂时没有新的私人 FM 推荐";
        }
    }

    public string FmActionHint =>
        !CanUsePersonalFm ? "猜你喜欢和实时推荐需要登录状态" : "实时推荐会根据你的反馈持续更新";

    public string FmStatusCaption
    {
        get
        {
            if (!CanUsePersonalFm)
                return "登录后使用";

            if (IsFmLoading)
                return "正在更新";

            if (!HasPersonalFmSongs)
                return "暂无推荐";

            return "实时推荐";
        }
    }

    public string CompactFmPreviewSongsText
    {
        get
        {
            var previewNames = UpcomingFmSongs.AsValueEnumerable()
                .Select(song => song.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToArray();

            return previewNames.Length == 0 ? string.Empty : string.Join(" · ", previewNames);
        }
    }

    public string FmPlayIconPath => IsFmPlaying ? "/Assets/pause-1006-svgrepo-com.svg" : "/Assets/play-1003-svgrepo-com.svg";

    public async Task LoadContentAsync()
    {
        await LoadDailyRecommendationsAsync();
        await LoadPersonalFmPreviewAsync(false, false);
        if (IsHomeHeartbeatMode && CanUsePersonalFm)
            await LoadHomeHeartbeatPreviewAsync(showErrorToast: false);
    }

    public async Task OnAuthStateChangedAsync()
    {
        OnPropertyChanged(nameof(CanUsePersonalFm));
        OnPropertyChanged(nameof(FmEmptyText));
        OnPropertyChanged(nameof(FmActionHint));
        OnPropertyChanged(nameof(FmCardSubtitle));
        OnPropertyChanged(nameof(ShowFmLoginState));
        OnPropertyChanged(nameof(ShowFmEmptyState));
        OnPropertyChanged(nameof(ShowFmSongs));
        OnPropertyChanged(nameof(HasPersonalFmSongs));
        OnPropertyChanged(nameof(CanEditFmConfiguration));
        OnPropertyChanged(nameof(ShowFmControls));
        OnPropertyChanged(nameof(ShowCompactFmPreview));
        OnPropertyChanged(nameof(FmStatusCaption));
        OnPropertyChanged(nameof(CompactFmPreviewSongsText));
        RaiseHomeFmPropertiesChanged();

        if (!CanUsePersonalFm)
        {
            CancelAndDisposeHomeHeartbeatLoad();
            PersonalFmSongs.Clear();
            CurrentFmPreviewSong = null;
            IsFmActive = false;
            HomeHeartbeatSongs.Clear();
            HomeHeartbeatPreviewSong = null;
            IsHomeHeartbeatActive = false;
            _player.ClearPersonalFmSession();
            RaiseHomeFmPropertiesChanged();
            return;
        }

        await LoadPersonalFmPreviewAsync(false, false);
        if (IsHomeHeartbeatMode)
            await LoadHomeHeartbeatPreviewAsync(showErrorToast: false);
        if (!IsCustomDailySourceEnabled || SelectedDailySource == "kugou")
            await LoadDailyRecommendationsAsync(forceRefresh: false);
    }

    [RelayCommand]
    private async Task LoadPersonalFmPreview()
    {
        await LoadPersonalFmPreviewAsync(IsFmActive, false);
    }

    [RelayCommand]
    private async Task ChangePersonalFmMode(PersonalFmMode mode)
    {
        if (SelectedFmMode == mode || IsFmLoading)
            return;

        if (mode == PersonalFmMode.NeteaseHeartbeat && (!_fmUiOptions.EnableHeartbeatInMainFm || !IsNeteaseBound))
            return;

        SelectedFmMode = mode;
        await LoadPersonalFmPreviewAsync(IsFmActive, true);
    }

    [RelayCommand]
    private async Task ChangePersonalFmSongPool(PersonalFmSongPoolId songPoolId)
    {
        if (SelectedFmSongPoolId == songPoolId || IsFmLoading)
            return;

        SelectedFmSongPoolId = songPoolId;
        await LoadPersonalFmPreviewAsync(IsFmActive, true);
    }

    [RelayCommand]
    private async Task CyclePersonalFmMode()
    {
        if (IsFmLoading)
            return;

        if (_fmUiOptions.EnableHeartbeatInMainFm && IsNeteaseBound)
        {
            SelectedFmMode = SelectedFmMode switch
            {
                PersonalFmMode.NeteaseHeartbeat => PersonalFmMode.Normal,
                PersonalFmMode.Normal => PersonalFmMode.Small,
                PersonalFmMode.Small => PersonalFmMode.Peak,
                _ => PersonalFmMode.NeteaseHeartbeat
            };
        }
        else
        {
            SelectedFmMode = SelectedFmMode switch
            {
                PersonalFmMode.Peak => PersonalFmMode.Normal,
                PersonalFmMode.Normal => PersonalFmMode.Small,
                _ => PersonalFmMode.Peak
            };
        }

        await LoadPersonalFmPreviewAsync(IsFmActive, true);
    }

    [RelayCommand]
    private async Task TogglePersonalFmSongPool()
    {
        if (IsFmLoading)
            return;

        SelectedFmSongPoolId = SelectedFmSongPoolId == PersonalFmSongPoolId.Taste
            ? PersonalFmSongPoolId.Style
            : PersonalFmSongPoolId.Taste;

        await LoadPersonalFmPreviewAsync(IsFmActive, true);
    }

    [RelayCommand]
    private async Task PlayPersonalFm()
    {
        if (!CanUsePersonalFm)
        {
            ShowToast("请先登录", "登录后才能使用私人 FM", NotificationType.Warning);
            return;
        }

        if (IsFmActive && _player.CurrentPlayingSong?.PlaybackSource == SongPlaybackSource.PersonalFm)
        {
            _player.TogglePlayPauseCommand.Execute(null);
            OnPropertyChanged(nameof(IsFmPlaying));
            OnPropertyChanged(nameof(FmPlayIconPath));
            return;
        }

        if (PersonalFmSongs.Count == 0)
            await LoadPersonalFmPreviewAsync(false, false);

        if (PersonalFmSongs.Count == 0)
            return;

        await _player.StartPersonalFmAsync(PersonalFmSongs.AsValueEnumerable().ToList(), SelectedFmMode, SelectedFmSongPoolId,
            CurrentFmPreviewSong ?? PersonalFmSongs[0]);
        SyncFmStateFromPlayer();
    }

    [RelayCommand]
    private async Task PlayHomeFm()
    {
        if (!IsHomeHeartbeatMode)
        {
            await PlayPersonalFm();
            return;
        }

        if (!CanUsePersonalFm)
        {
            ShowToast("请先登录", "登录后才能使用心动模式", NotificationType.Warning);
            return;
        }

        if (IsHomeHeartbeatActive &&
            _player.CurrentPlayingSong?.PlaybackSource == SongPlaybackSource.PersonalFm &&
            _player.CurrentPersonalFmMode == PersonalFmMode.NeteaseHeartbeat)
        {
            _player.TogglePlayPauseCommand.Execute(null);
            OnPropertyChanged(nameof(IsHomeHeartbeatPlaying));
            OnPropertyChanged(nameof(IsHomeFmCardPlaying));
            return;
        }

        await StartHomeHeartbeatCoreAsync();
    }

    public async Task<bool> StartOrResumeHomeHeartbeatAsync()
    {
        if (!IsHomeHeartbeatMode)
            return false;

        if (!CanUsePersonalFm)
        {
            ShowToast("请先登录", "登录后才能使用心动模式", NotificationType.Warning);
            return false;
        }

        if (IsHomeHeartbeatActive &&
            _player.CurrentPlayingSong?.PlaybackSource == SongPlaybackSource.PersonalFm &&
            _player.CurrentPersonalFmMode == PersonalFmMode.NeteaseHeartbeat)
        {
            if (!_player.IsPlayingAudio)
                _player.TogglePlayPauseCommand.Execute(null);
            OnPropertyChanged(nameof(IsHomeHeartbeatPlaying));
            OnPropertyChanged(nameof(IsHomeFmCardPlaying));
            return true;
        }

        return await StartHomeHeartbeatCoreAsync();
    }

    [RelayCommand]
    private async Task SelectPersonalFmSong(SongItem? song)
    {
        if (song == null || IsFmLoading || !CanUsePersonalFm)
            return;

        await _player.StartPersonalFmAsync(PersonalFmSongs.AsValueEnumerable().ToList(), SelectedFmMode, SelectedFmSongPoolId, song);
        SyncFmStateFromPlayer();
    }

    [RelayCommand]
    private async Task DislikePersonalFm()
    {
        if (IsFmLoading)
            return;

        if (SelectedFmMode == PersonalFmMode.NeteaseHeartbeat)
        {
            if (IsFmActive && _player.CurrentPersonalFmMode == PersonalFmMode.NeteaseHeartbeat)
            {
                var ok = await _player.DislikeCurrentPersonalFmAsync();
                if (!ok)
                    ShowToast("心动模式", "当前没有可跳转的下一首", NotificationType.Warning);
                SyncFmStateFromPlayer();
                return;
            }

            await AdvanceHeartbeatPreviewAsync(markCurrentDisliked: true);
            return;
        }

        if (!IsFmActive)
            return;

        var success = await _player.DislikeCurrentPersonalFmAsync();
        if (!success)
            ShowToast("私人 FM", "当前没有可跳转的下一首", NotificationType.Warning);

        SyncFmStateFromPlayer();
    }

    [RelayCommand]
    private async Task RefreshPersonalFm()
    {
        if (IsFmLoading)
            return;

        if (SelectedFmMode == PersonalFmMode.NeteaseHeartbeat)
        {
            if (IsFmActive && _player.CurrentPersonalFmMode == PersonalFmMode.NeteaseHeartbeat)
            {
                await _player.PlayNextPersonalFmAsync(trackFinished: false);
                SyncFmStateFromPlayer();
                return;
            }

            await AdvanceHeartbeatPreviewAsync(markCurrentDisliked: false);
            return;
        }

        await LoadPersonalFmPreviewAsync(IsFmActive, true);
    }

    public static DailyRecommendSourceOption[] BuildAvailableSources(IReadOnlySet<string>? availableCustomSources)
    {
        var platforms = new List<string>(CustomPlatformSources.Length);
        if (availableCustomSources != null)
        {
            foreach (var platform in CustomPlatformSources)
            {
                if (availableCustomSources.Contains(platform))
                    platforms.Add(platform);
            }
        }

        var hasAll = availableCustomSources != null && availableCustomSources.Contains("all");
        // 仅 1 个自定义平台有数据时隐藏冗余的「全部聚合」；>=2 个或仅存在聚合接口时才保留「全部聚合」。
        var includeAll = hasAll && platforms.Count != 1;

        var result = new List<DailyRecommendSourceOption>(platforms.Count + (includeAll ? 2 : 1));
        if (includeAll)
            result.Add(DailyRecommendSourceOption.Find("all"));

        foreach (var platform in platforms)
            result.Add(DailyRecommendSourceOption.Find(platform));

        result.Add(DailyRecommendSourceOption.Find("kugou"));
        return [.. result];
    }

    partial void OnSelectedDailySourceIndexChanged(int value)
    {
        if (_isSyncingDailySourceIndex)
            return;

        if (value < 0 || value >= AvailableDailySources.Count)
            return;

        var targetSource = AvailableDailySources[value].Key;
        if (SelectedDailySource == targetSource && Songs.Count > 0)
            return;

        SelectedDailySource = targetSource;
        _ = LoadDailyRecommendationsAsync(forceRefresh: false);
    }

    [RelayCommand]
    private async Task RefreshDailyRecommendations()
    {
        if (IsDailyRecommendationsLoading)
            return;

        await LoadDailyRecommendationsAsync(forceRefresh: true);
    }

    private void SyncCustomDailySettings(bool resetSelectedSource)
    {
        var cfg = SettingsManager.Settings.CustomDailyRecommend;
        var wasEnabled = IsCustomDailySourceEnabled;
        var isLocalMode = cfg is { Enabled: true, IsLocalMode: true };
        var enabled = isLocalMode
            ? _localRecService.HasAnyBoundPlatform()
            : cfg is { Enabled: true } && !string.IsNullOrWhiteSpace(cfg.Url);
        IsCustomDailySourceEnabled = enabled;

        if (!enabled)
        {
            Interlocked.Increment(ref _dailyProbeVersion);
            CancelAndDisposeDailyProbe();
            _probeSnapshot = null;
            ApplyAvailableSources([DailyRecommendSourceOption.Find("kugou")], "kugou", resolveToAvailable: true);
            return;
        }

        var subscriptionKey = isLocalMode
            ? $"local:{_localRecService.BuildBoundSignature()}"
            : BuildSubscriptionKey(cfg!.Url, cfg.BearerToken);
        var subscriptionChanged = _probeSnapshot != null
                                  && !string.Equals(_probeSnapshot.SubscriptionKey, subscriptionKey, StringComparison.Ordinal);
        if (subscriptionChanged)
        {
            Interlocked.Increment(ref _dailyProbeVersion);
            CancelAndDisposeDailyProbe();
            _probeSnapshot = null;
        }

        var preferredSource = resetSelectedSource || !wasEnabled || subscriptionChanged
            ? CustomDailyRecommendClient.NormalizeSource(cfg!.DefaultSource)
            : CustomDailyRecommendClient.NormalizeSource(SelectedDailySource);

        var now = DateTimeOffset.Now;
        if (_probeSnapshot != null && IsProbeSnapshotFresh(_probeSnapshot, now))
        {
            ApplyAvailableSources(
                BuildAvailableSources(_probeSnapshot.AvailableCustomSources),
                preferredSource,
                resolveToAvailable: true);
            return;
        }

        if (isLocalMode)
        {
            var localSources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in ProbeCustomSources)
            {
                if (_dailyCache.TryGetFresh(LocalDailyRecommendService.BuildLocalCacheKey(source), out var cached) && cached != null)
                    localSources.Add(source);
            }

            if (localSources.Count == 0)
            {
                var bound = _localRecService.GetBoundPlatforms();
                foreach (var p in bound)
                    localSources.Add(p);
                if (bound.Count > 1)
                    localSources.Add("all");
            }

            ApplyAvailableSources(
                BuildAvailableSources(localSources),
                preferredSource,
                resolveToAvailable: true);
            return;
        }

        if (TryBuildCustomCacheKeys(cfg!.Url, out var cacheKeys))
        {
            var cachedCustomSources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in ProbeCustomSources)
            {
                if (_dailyCache.TryGetFresh(cacheKeys[source], out var cached) && cached != null)
                    cachedCustomSources.Add(source);
            }

            if (cachedCustomSources.Count > 0)
            {
                var cachedAvailable = BuildAvailableSources(cachedCustomSources);
                if (FindSourceIndex(cachedAvailable, preferredSource) >= 0)
                {
                    ApplyAvailableSources(cachedAvailable, preferredSource, resolveToAvailable: false);
                    return;
                }
            }
        }

        ApplyAvailableSources(
            [DailyRecommendSourceOption.Find("kugou")],
            preferredSource,
            resolveToAvailable: false);
    }

    private void ApplyAvailableSources(
        DailyRecommendSourceOption[] nextSources,
        string preferredSource,
        bool resolveToAvailable)
    {
        var normalizedPreferred = CustomDailyRecommendClient.NormalizeSource(preferredSource);
        var nextIndex = FindSourceIndex(nextSources, normalizedPreferred);
        string nextKey;
        if (nextIndex >= 0)
        {
            nextKey = nextSources[nextIndex].Key;
        }
        else if (resolveToAvailable && nextSources.Length > 0)
        {
            nextIndex = 0;
            nextKey = nextSources[0].Key;
        }
        else
        {
            nextKey = normalizedPreferred;
            nextIndex = -1;
        }

        var listChanged = !HasSameSources(AvailableDailySources, nextSources);

        _isSyncingDailySourceIndex = true;
        try
        {
            if (listChanged)
            {
                AvailableDailySources.Clear();
                AvailableDailySources.AddRange(nextSources);
                // 集合重置后强制重发 SelectedIndex，防止 VelaSegmentedControl 停留在 -1。
                SelectedDailySourceIndex = -1;
            }

            SelectedDailySource = nextKey;
            SelectedDailySourceIndex = nextIndex;
        }
        finally
        {
            _isSyncingDailySourceIndex = false;
        }

        if (listChanged)
            OnPropertyChanged(nameof(ShowDailySourceSwitcher));
    }

    private static int FindSourceIndex(IReadOnlyList<DailyRecommendSourceOption> sources, string key)
    {
        for (var i = 0; i < sources.Count; i++)
        {
            if (string.Equals(sources[i].Key, key, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static bool HasSameSources(
        IReadOnlyList<DailyRecommendSourceOption> current,
        IReadOnlyList<DailyRecommendSourceOption> next)
    {
        if (current.Count != next.Count)
            return false;

        for (var i = 0; i < current.Count; i++)
        {
            if (!string.Equals(current[i].Key, next[i].Key, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static string BuildSubscriptionKey(string? url, string? bearerToken)
    {
        return $"{(url ?? string.Empty).Trim()}|{(bearerToken ?? string.Empty).Trim()}";
    }

    private static bool TryBuildCustomCacheKeys(
        string rawUrl,
        out Dictionary<string, string> cacheKeys)
    {
        cacheKeys = new Dictionary<string, string>(ProbeCustomSources.Length, StringComparer.Ordinal);
        try
        {
            foreach (var source in ProbeCustomSources)
                cacheKeys[source] = DailyRecommendCachePolicy.BuildCustomKey(rawUrl, source);
            return true;
        }
        catch (ArgumentException)
        {
            cacheKeys.Clear();
            return false;
        }
    }

    private static bool IsAfterDailyCutoff(DateTimeOffset localNow)
    {
        var cutoff = new DateTimeOffset(
            localNow.Year,
            localNow.Month,
            localNow.Day,
            DailyRecommendCachePolicy.DailyRefreshCutoff.Hour,
            DailyRecommendCachePolicy.DailyRefreshCutoff.Minute,
            0,
            localNow.Offset);
        return localNow >= cutoff;
    }

    private static bool IsProbeSnapshotFresh(CustomSourceProbeSnapshot snapshot, DateTimeOffset localNow)
    {
        if (!string.Equals(snapshot.LocalDate, localNow.ToString("yyyyMMdd"), StringComparison.Ordinal))
            return false;

        if (!snapshot.AfterCutoff && IsAfterDailyCutoff(localNow))
            return false;

        return true;
    }

    private async Task LoadDailyRecommendationsAsync(bool forceRefresh = false)
    {
        var requestVersion = Interlocked.Increment(ref _dailyLoadVersion);
        await Dispatcher.UIThread.InvokeAsync(() => SyncCustomDailySettings(resetSelectedSource: false));

        var cfg = SettingsManager.Settings.CustomDailyRecommend;
        var nativeCacheKey = DailyRecommendCachePolicy.BuildNativeKey(_sessionManager.Session.UserId);
        if (IsCustomDailySourceEnabled && cfg is { Enabled: true, IsLocalMode: true })
        {
            await LoadLocalDailyRecommendationsAsync(requestVersion, nativeCacheKey, forceRefresh);
            return;
        }

        if (!IsCustomDailySourceEnabled
            || cfg == null
            || !TryBuildCustomCacheKeys(cfg.Url, out var customCacheKeys))
        {
            await LoadNativeDailyRecommendationsAsync(requestVersion, nativeCacheKey, forceRefresh);
            return;
        }

        var subscriptionKey = BuildSubscriptionKey(cfg.Url, cfg.BearerToken);
        var now = DateTimeOffset.Now;
        var requestedSource = CustomDailyRecommendClient.NormalizeSource(SelectedDailySource);

        var snapshotFresh = !forceRefresh
                            && _probeSnapshot != null
                            && string.Equals(_probeSnapshot.SubscriptionKey, subscriptionKey, StringComparison.Ordinal)
                            && IsProbeSnapshotFresh(_probeSnapshot, now);

        if (snapshotFresh)
        {
            if (requestedSource == "kugou")
            {
                await LoadNativeDailyRecommendationsAsync(requestVersion, nativeCacheKey, forceRefresh: false);
                return;
            }

            var sourceCacheKey = customCacheKeys[requestedSource];
            if (_dailyCache.TryGetFresh(sourceCacheKey, out var cached) && cached != null)
            {
                _logger.LogInformation("命中每日推荐本地缓存。key={CacheKey}, count={Count}", sourceCacheKey, cached.Response.Songs.Count);
                await ApplyDailyRecommendationsAsync(requestVersion, cached.Response, cached.Subtitle);
                return;
            }

            await LoadSingleCustomSourceOrFallbackAsync(
                requestVersion,
                cfg,
                subscriptionKey,
                requestedSource,
                sourceCacheKey,
                nativeCacheKey);
            return;
        }

        var cachedEntries = new Dictionary<string, DailyRecommendCacheEntry>(StringComparer.Ordinal);
        if (!forceRefresh)
        {
            foreach (var source in ProbeCustomSources)
            {
                if (_dailyCache.TryGetFresh(customCacheKeys[source], out var entry) && entry != null)
                    cachedEntries[source] = entry;
            }
        }

        var showedImmediateCache = false;
        if (!forceRefresh)
        {
            if (requestedSource == "kugou"
                && _dailyCache.TryGetFresh(nativeCacheKey, out var nativeCached)
                && nativeCached != null)
            {
                await ApplyDailyRecommendationsAsync(requestVersion, nativeCached.Response, nativeCached.Subtitle);
                showedImmediateCache = true;
            }
            else if (requestedSource != "kugou" && cachedEntries.TryGetValue(requestedSource, out var cachedTarget))
            {
                await ApplyDailyRecommendationsAsync(requestVersion, cachedTarget.Response, cachedTarget.Subtitle);
                showedImmediateCache = true;
            }
        }

        var sourcesToProbe = ProbeCustomSources
            .AsValueEnumerable()
            .Where(source => !cachedEntries.ContainsKey(source))
            .ToArray();

        if (sourcesToProbe.Length == 0)
        {
            var availableKeys = new HashSet<string>(cachedEntries.Keys, StringComparer.Ordinal);
            var resolvedSource = await CommitProbeSnapshotAsync(
                subscriptionKey,
                now,
                availableKeys,
                preferredSource: requestedSource);
            if (requestVersion != _dailyLoadVersion)
                return;

            if (showedImmediateCache && resolvedSource == requestedSource)
                return;

            await ApplyResolvedSourceAsync(
                requestVersion,
                resolvedSource,
                cachedEntries,
                nativeCacheKey,
                forceRefresh: false,
                showFallbackToast: false,
                firstError: null);
            return;
        }

        var probeVersion = Interlocked.Increment(ref _dailyProbeVersion);
        var probeCts = ResetDailyProbeCancellation();
        Task? nativeLoadTask = null;

        if (requestedSource == "kugou" && !showedImmediateCache)
        {
            nativeLoadTask = LoadNativeDailyRecommendationsAsync(requestVersion, nativeCacheKey, forceRefresh);
        }
        else if (!showedImmediateCache)
        {
            await Dispatcher.UIThread.InvokeAsync(() => IsDailyRecommendationsLoading = true);
        }

        try
        {
            _logger.LogInformation("正在探测自定义每日推荐可用分源... targets={Targets}, force={Force}",
                string.Join(",", sourcesToProbe), forceRefresh);

            var probeTasks = new Task<CustomSourceProbeOutcome>[sourcesToProbe.Length];
            for (var i = 0; i < sourcesToProbe.Length; i++)
            {
                var source = sourcesToProbe[i];
                probeTasks[i] = ProbeSingleCustomSourceAsync(cfg, source, customCacheKeys[source], probeCts.Token);
            }

            await Task.WhenAll(probeTasks);

            if (probeCts.IsCancellationRequested || _isDisposed || probeVersion != _dailyProbeVersion)
                return;

            var availableKeys = new HashSet<string>(cachedEntries.Keys, StringComparer.Ordinal);
            Exception? firstError = null;

            foreach (var task in probeTasks)
            {
                var outcome = task.Result;
                if (outcome.IsAvailable && outcome.Response != null)
                {
                    availableKeys.Add(outcome.SourceKey);
                    cachedEntries[outcome.SourceKey] = DailyRecommendCachePolicy.CreateEntry(
                        outcome.Subtitle, outcome.Response, now);
                }
                else if (outcome.Error != null && firstError == null)
                {
                    firstError = outcome.Error;
                }
            }

            var preferredAfterProbe = requestVersion == _dailyLoadVersion
                ? requestedSource
                : CustomDailyRecommendClient.NormalizeSource(SelectedDailySource);

            var resolvedSource = await CommitProbeSnapshotAsync(
                subscriptionKey,
                now,
                availableKeys,
                preferredSource: preferredAfterProbe);

            if (nativeLoadTask != null)
            {
                await nativeLoadTask;
                return;
            }

            if (requestVersion != _dailyLoadVersion)
                return;

            if (showedImmediateCache && resolvedSource == requestedSource)
                return;

            var fellBackToNative = requestedSource != "kugou" && resolvedSource == "kugou";
            await ApplyResolvedSourceAsync(
                requestVersion,
                resolvedSource,
                cachedEntries,
                nativeCacheKey,
                forceRefresh,
                showFallbackToast: fellBackToNative,
                firstError: firstError);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取每日推荐失败");
        }
        finally
        {
            if (nativeLoadTask != null)
            {
                try
                {
                    await nativeLoadTask;
                }
                catch
                {
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (requestVersion == _dailyLoadVersion)
                    IsDailyRecommendationsLoading = false;
            });
        }
    }

    private async Task LoadLocalDailyRecommendationsAsync(
        int requestVersion,
        string nativeCacheKey,
        bool forceRefresh)
    {
        var requestedSource = CustomDailyRecommendClient.NormalizeSource(SelectedDailySource);
        var subscriptionKey = $"local:{_localRecService.BuildBoundSignature()}";
        var now = DateTimeOffset.Now;

        if (requestedSource == "kugou" && !forceRefresh)
        {
            await LoadNativeDailyRecommendationsAsync(requestVersion, nativeCacheKey, forceRefresh: false);
            return;
        }

        if (!forceRefresh)
        {
            var cachedEntries = new Dictionary<string, DailyRecommendCacheEntry>(StringComparer.Ordinal);
            foreach (var source in ProbeCustomSources)
            {
                if (_dailyCache.TryGetFresh(LocalDailyRecommendService.BuildLocalCacheKey(source), out var entry) && entry != null)
                    cachedEntries[source] = entry;
            }

            if (cachedEntries.Count > 0)
            {
                var resolved = await CommitProbeSnapshotAsync(
                    subscriptionKey,
                    now,
                    new HashSet<string>(cachedEntries.Keys, StringComparer.Ordinal),
                    preferredSource: requestedSource);

                if (requestVersion != _dailyLoadVersion)
                    return;

                if (resolved != "kugou" && cachedEntries.TryGetValue(resolved, out var targetEntry))
                {
                    _logger.LogInformation("命中本地直连日推缓存。source={Source}, count={Count}", resolved, targetEntry.Response.Songs.Count);
                    await ApplyDailyRecommendationsAsync(requestVersion, targetEntry.Response, targetEntry.Subtitle);
                    return;
                }
            }
        }

        var probeVersion = Interlocked.Increment(ref _dailyProbeVersion);
        var probeCts = ResetDailyProbeCancellation();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (requestVersion == _dailyLoadVersion)
            {
                IsDailyRecommendationsLoading = true;
                DailyRecommendSubtitle = "正在拉取各平台今日推荐...";
            }
        });

        try
        {
            var result = await _localRecService.SyncAsync(
                onProgress: progress =>
                {
                    if (progress.IsFinal || probeCts.IsCancellationRequested || _isDisposed || requestVersion != _dailyLoadVersion)
                        return;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (requestVersion != _dailyLoadVersion || _isDisposed)
                            return;

                        var activeTab = CustomDailyRecommendClient.NormalizeSource(SelectedDailySource);
                        if (activeTab == "kugou")
                            return;

                        DailyRecommendResponse? resp = null;
                        string? sub = null;
                        if (progress.PartialResponses.TryGetValue(activeTab, out var exact))
                        {
                            resp = exact;
                            progress.PartialSubtitles.TryGetValue(activeTab, out sub);
                        }
                        else if (progress.PartialResponses.TryGetValue("all", out var allResp))
                        {
                            resp = allResp;
                            progress.PartialSubtitles.TryGetValue("all", out sub);
                        }
                        else
                        {
                            foreach (var kv in progress.PartialResponses)
                            {
                                if (kv.Value != null)
                                {
                                    resp = kv.Value;
                                    progress.PartialSubtitles.TryGetValue(kv.Key, out sub);
                                    break;
                                }
                            }
                        }

                        if (resp?.Songs is { Count: > 0 })
                        {
                            ApplySongsImmediateOnUiThread(
                                resp,
                                string.IsNullOrWhiteSpace(sub) ? resp.SubTitle : sub);
                        }
                    });
                },
                useMatchCache: true,
                ct: probeCts.Token);

            if (probeCts.IsCancellationRequested || _isDisposed || probeVersion != _dailyProbeVersion)
                return;

            var availableKeys = new HashSet<string>(result.Responses.Keys, StringComparer.Ordinal);
            var preferredAfterSync = requestVersion == _dailyLoadVersion
                ? requestedSource
                : CustomDailyRecommendClient.NormalizeSource(SelectedDailySource);

            var resolvedSource = await CommitProbeSnapshotAsync(
                subscriptionKey,
                DateTimeOffset.Now,
                availableKeys,
                preferredSource: preferredAfterSync);

            if (requestVersion != _dailyLoadVersion)
                return;

            if (resolvedSource != "kugou" && result.Responses.TryGetValue(resolvedSource, out var finalResp))
            {
                var finalSub = result.Subtitles.TryGetValue(resolvedSource, out var s) && !string.IsNullOrWhiteSpace(s)
                    ? s
                    : finalResp.SubTitle;
                await ApplyDailyRecommendationsAsync(requestVersion, finalResp, finalSub);
                return;
            }

            if (requestedSource != "kugou")
            {
                string errMsg;
                if (result.Errors.Count > 0)
                {
                    var parts = new List<string>(result.Errors.Count);
                    foreach (var kv in result.Errors)
                        parts.Add($"{kv.Key}: {kv.Value}");
                    errMsg = string.Join("；", parts);
                }
                else
                {
                    errMsg = "已绑定的平台暂未获取到可匹配歌曲";
                }
                ShowToast("多平台每日推荐", $"{errMsg}，已回退酷狗原生推荐", NotificationType.Warning);
            }

            await LoadNativeDailyRecommendationsAsync(requestVersion, nativeCacheKey, forceRefresh: false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "本地直连每日推荐同步失败");
            if (requestVersion == _dailyLoadVersion)
            {
                ShowToast("多平台每日推荐", $"同步失败，已回退酷狗原生：{ex.Message}", NotificationType.Warning);
                await LoadNativeDailyRecommendationsAsync(requestVersion, nativeCacheKey, forceRefresh: false);
            }
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (requestVersion == _dailyLoadVersion)
                    IsDailyRecommendationsLoading = false;
            });
        }
    }

    private void ApplySongsImmediateOnUiThread(DailyRecommendResponse response, string subtitle)
    {
        var songs = response.Songs
            .AsValueEnumerable().Select(item => new SongItem
            {
                Name = item.Name,
                Singer = item.SingerName,
                Hash = item.Hash,
                AlbumId = item.AlbumId,
                AlbumAudioId = item.MixSongId,
                AlbumName = item.AlbumName,
                AudioId = item.AudioId,
                Singers = item.Singers,
                Cover = string.IsNullOrWhiteSpace(item.SizableCover) ? DefaultCover : item.SizableCover,
                DurationSeconds = item.Duration
            }).ToArray();

        DailyRecommendSubtitle = string.IsNullOrWhiteSpace(subtitle) ? DefaultDailySubtitle : subtitle;
        IsDailyRecommendationsLoading = false;
        Songs.Clear();
        Songs.AddRange(songs);
    }

    private async Task<CustomSourceProbeOutcome> ProbeSingleCustomSourceAsync(
        CustomDailyRecommendSettings cfg,
        string sourceKey,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _customDailyRecommendClient.FetchAsync(
                new CustomDailyRecommendOptions(cfg.Url, cfg.BearerToken, sourceKey),
                cancellationToken);

            if (response?.Songs is { Count: > 0 })
            {
                var subtitle = string.IsNullOrWhiteSpace(response.SubTitle)
                    ? "来自自定义每日推荐源"
                    : response.SubTitle;
                _dailyCache.Save(cacheKey, subtitle, response);
                return new CustomSourceProbeOutcome(sourceKey, response, subtitle, true, null);
            }

            _dailyCache.Remove(cacheKey);
            return new CustomSourceProbeOutcome(sourceKey, null, DefaultDailySubtitle, false, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _dailyCache.Remove(cacheKey);
            _logger.LogInformation("自定义日推分源不存在（HTTP 404），已隐藏。source={Source}", sourceKey);
            return new CustomSourceProbeOutcome(sourceKey, null, DefaultDailySubtitle, false, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "探测自定义日推分源失败。source={Source}", sourceKey);
            return new CustomSourceProbeOutcome(sourceKey, null, DefaultDailySubtitle, false, ex);
        }
    }

    private async Task<string> CommitProbeSnapshotAsync(
        string subscriptionKey,
        DateTimeOffset now,
        HashSet<string> availableCustomSources,
        string preferredSource)
    {
        var snapshot = new CustomSourceProbeSnapshot(
            subscriptionKey,
            now.ToString("yyyyMMdd"),
            IsAfterDailyCutoff(now),
            availableCustomSources);
        _probeSnapshot = snapshot;

        var nextSources = BuildAvailableSources(availableCustomSources);
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ApplyAvailableSources(nextSources, preferredSource, resolveToAvailable: true);
            return SelectedDailySource;
        });
    }

    private async Task ApplyResolvedSourceAsync(
        int requestVersion,
        string resolvedSource,
        IReadOnlyDictionary<string, DailyRecommendCacheEntry> resolvedCustomEntries,
        string nativeCacheKey,
        bool forceRefresh,
        bool showFallbackToast,
        Exception? firstError)
    {
        if (resolvedSource != "kugou" && resolvedCustomEntries.TryGetValue(resolvedSource, out var customEntry))
        {
            await ApplyDailyRecommendationsAsync(requestVersion, customEntry.Response, customEntry.Subtitle);
            return;
        }

        if (showFallbackToast)
        {
            if (firstError != null)
                ShowToast("自定义每日推荐", $"请求失败，已回退酷狗原生：{firstError.Message}", NotificationType.Warning);
            else
                ShowToast("自定义每日推荐", "自定义来源暂无可用数据，已回退到酷狗原生推荐", NotificationType.Warning);
        }

        await LoadNativeDailyRecommendationsAsync(requestVersion, nativeCacheKey, forceRefresh);
    }

    private async Task LoadSingleCustomSourceOrFallbackAsync(
        int requestVersion,
        CustomDailyRecommendSettings cfg,
        string subscriptionKey,
        string sourceKey,
        string sourceCacheKey,
        string nativeCacheKey)
    {
        await Dispatcher.UIThread.InvokeAsync(() => IsDailyRecommendationsLoading = true);
        try
        {
            var outcome = await ProbeSingleCustomSourceAsync(cfg, sourceKey, sourceCacheKey, CancellationToken.None);
            if (requestVersion != _dailyLoadVersion)
                return;

            if (outcome.IsAvailable && outcome.Response != null)
            {
                await ApplyDailyRecommendationsAsync(requestVersion, outcome.Response, outcome.Subtitle);
                return;
            }

            if (_probeSnapshot != null && string.Equals(_probeSnapshot.SubscriptionKey, subscriptionKey, StringComparison.Ordinal))
            {
                var updated = new HashSet<string>(_probeSnapshot.AvailableCustomSources, StringComparer.Ordinal);
                updated.Remove(sourceKey);
                var resolvedSource = await CommitProbeSnapshotAsync(
                    subscriptionKey,
                    DateTimeOffset.Now,
                    updated,
                    preferredSource: sourceKey);

                if (requestVersion != _dailyLoadVersion)
                    return;

                if (resolvedSource != "kugou"
                    && TryBuildCustomCacheKeys(cfg.Url, out var keys)
                    && _dailyCache.TryGetFresh(keys[resolvedSource], out var fallbackCached)
                    && fallbackCached != null)
                {
                    await ApplyDailyRecommendationsAsync(requestVersion, fallbackCached.Response, fallbackCached.Subtitle);
                    return;
                }
            }

            if (outcome.Error != null)
                ShowToast("自定义每日推荐", $"请求失败，已回退酷狗原生：{outcome.Error.Message}", NotificationType.Warning);
            else
                ShowToast("自定义每日推荐", "当前来源暂无数据，已回退到酷狗原生推荐", NotificationType.Warning);

            await LoadNativeDailyRecommendationsAsync(requestVersion, nativeCacheKey, forceRefresh: false);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (requestVersion == _dailyLoadVersion)
                    IsDailyRecommendationsLoading = false;
            });
        }
    }

    private async Task LoadNativeDailyRecommendationsAsync(
        int requestVersion,
        string nativeCacheKey,
        bool forceRefresh)
    {
        if (!forceRefresh && _dailyCache.TryGetFresh(nativeCacheKey, out var cached) && cached != null)
        {
            _logger.LogInformation("命中每日推荐本地缓存。key={CacheKey}, count={Count}", nativeCacheKey, cached.Response.Songs.Count);
            await ApplyDailyRecommendationsAsync(requestVersion, cached.Response, cached.Subtitle);
            return;
        }

        _logger.LogInformation("正在获取酷狗原生每日推荐... force={Force}", forceRefresh);
        await Dispatcher.UIThread.InvokeAsync(() => IsDailyRecommendationsLoading = true);
        try
        {
            var response = await _discoveryClient.GetRecommendedSongsAsync();
            if (response?.Songs is { Count: > 0 })
                _dailyCache.Save(nativeCacheKey, DefaultDailySubtitle, response);

            if (requestVersion != _dailyLoadVersion || response?.Songs is not { Count: > 0 })
                return;

            await ApplyDailyRecommendationsAsync(requestVersion, response, DefaultDailySubtitle);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取每日推荐失败");
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (requestVersion == _dailyLoadVersion)
                    IsDailyRecommendationsLoading = false;
            });
        }
    }

    private CancellationTokenSource ResetDailyProbeCancellation()
    {
        CancelAndDisposeDailyProbe();
        var cts = new CancellationTokenSource();
        _dailyProbeCancellation = cts;
        return cts;
    }

    private void CancelAndDisposeDailyProbe()
    {
        var cts = Interlocked.Exchange(ref _dailyProbeCancellation, null);
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private async Task ApplyDailyRecommendationsAsync(int requestVersion, DailyRecommendResponse response, string subtitle)
    {
        var songs = response.Songs
            .AsValueEnumerable().Select(item => new SongItem
            {
                Name = item.Name,
                Singer = item.SingerName,
                Hash = item.Hash,
                AlbumId = item.AlbumId,
                AlbumAudioId = item.MixSongId,
                AlbumName = item.AlbumName,
                AudioId = item.AudioId,
                Singers = item.Singers,
                Cover = string.IsNullOrWhiteSpace(item.SizableCover) ? DefaultCover : item.SizableCover,
                DurationSeconds = item.Duration
            }).ToArray();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (requestVersion != _dailyLoadVersion)
                return;

            DailyRecommendSubtitle = string.IsNullOrWhiteSpace(subtitle) ? DefaultDailySubtitle : subtitle;
            // A cache hit can supersede an in-flight network request for another source.
            IsDailyRecommendationsLoading = false;
            Songs.Clear();
            Songs.AddRange(songs);
        });
    }

    private async Task LoadPersonalFmPreviewAsync(bool restartIfActive, bool showEmptyToast)
    {
        CancelAndDisposeFmPreviewLoad();
        OnPropertyChanged(nameof(CanUsePersonalFm));
        OnPropertyChanged(nameof(FmEmptyText));
        OnPropertyChanged(nameof(FmActionHint));
        OnPropertyChanged(nameof(FmStatusCaption));

        if (!CanUsePersonalFm)
        {
            PersonalFmSongs.Clear();
            CurrentFmPreviewSong = null;
            IsFmActive = false;
            OnPropertyChanged(nameof(FmCardSubtitle));
            return;
        }

        var requestVersion = Interlocked.Increment(ref _fmPreviewRequestVersion);
        var cts = new CancellationTokenSource();
        _fmPreviewLoadCancellation = cts;
        IsFmLoading = true;

        try
        {
            var songs = await _player.FetchPersonalFmPreviewAsync(SelectedFmMode, SelectedFmSongPoolId, cts.Token);
            if (requestVersion != _fmPreviewRequestVersion || cts.IsCancellationRequested)
                return;

            PersonalFmSongs.Clear();
            PersonalFmSongs.AddRange(songs);
            CurrentFmPreviewSong = PersonalFmSongs.AsValueEnumerable().FirstOrDefault();

            if (restartIfActive && PersonalFmSongs.Count > 0)
            {
                await _player.StartPersonalFmAsync(PersonalFmSongs.AsValueEnumerable().ToList(), SelectedFmMode, SelectedFmSongPoolId,
                    CurrentFmPreviewSong);
                SyncFmStateFromPlayer();
            }
            else
            {
                IsFmActive = _player.IsPersonalFmSessionActive &&
                             (_fmUiOptions.EnableHeartbeatInMainFm ||
                              _player.CurrentPersonalFmMode != PersonalFmMode.NeteaseHeartbeat);
            }

            if (showEmptyToast && PersonalFmSongs.Count == 0)
            {
                var title = SelectedFmMode == PersonalFmMode.NeteaseHeartbeat ? "心动模式" : "私人 FM";
                var msg = SelectedFmMode == PersonalFmMode.NeteaseHeartbeat
                    ? "网易云心动模式暂时没有新的推荐"
                    : "暂时没有新的私人 FM 推荐";
                ShowToast(title, msg, NotificationType.Information);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载私人 FM 预览失败");
            if (SelectedFmMode == PersonalFmMode.NeteaseHeartbeat)
                ShowToast("心动模式", $"加载网易云心动推荐失败：{ex.Message}", NotificationType.Warning);
            else
                ShowToast("私人 FM", "加载私人 FM 失败，请稍后再试", NotificationType.Error);
        }
        finally
        {
            if (_fmPreviewLoadCancellation == cts)
                _fmPreviewLoadCancellation = null;

            cts.Dispose();
            IsFmLoading = false;
            OnPropertyChanged(nameof(FmCardSubtitle));
            OnPropertyChanged(nameof(FmPlayIconPath));
        }
    }

    private async Task AdvanceHeartbeatPreviewAsync(bool markCurrentDisliked)
    {
        if (markCurrentDisliked && CurrentFmPreviewSong != null)
            _player.MarkNeteaseHeartbeatDisliked(CurrentFmPreviewSong);

        if (PersonalFmSongs.Count > 0)
        {
            var currentIndex = CurrentFmPreviewSong != null ? PersonalFmSongs.IndexOf(CurrentFmPreviewSong) : 0;
            PersonalFmSongs.RemoveAt(currentIndex >= 0 ? currentIndex : 0);
            if (PersonalFmSongs.Count > 0)
            {
                CurrentFmPreviewSong = PersonalFmSongs[0];
                return;
            }
        }

        await LoadPersonalFmPreviewAsync(restartIfActive: false, showEmptyToast: true);
    }

    private async Task<bool> StartHomeHeartbeatCoreAsync()
    {
        if (HomeHeartbeatSongs.Count == 0)
            await LoadHomeHeartbeatPreviewAsync(showErrorToast: true);

        if (HomeHeartbeatSongs.Count == 0)
            return false;

        var queue = new List<SongItem>(HomeHeartbeatSongs.Count);
        foreach (var item in HomeHeartbeatSongs)
            queue.Add(item);

        await _player.StartPersonalFmAsync(
            queue,
            PersonalFmMode.NeteaseHeartbeat,
            PersonalFmSongPoolId.Taste,
            HomeHeartbeatPreviewSong ?? queue[0]);
        SyncFmStateFromPlayer();
        return _player.IsPersonalFmSessionActive &&
               _player.CurrentPersonalFmMode == PersonalFmMode.NeteaseHeartbeat;
    }

    private async Task LoadHomeHeartbeatPreviewAsync(bool showErrorToast)
    {
        CancelAndDisposeHomeHeartbeatLoad();
        if (!IsHomeHeartbeatMode || !CanUsePersonalFm)
        {
            HomeHeartbeatSongs.Clear();
            HomeHeartbeatPreviewSong = null;
            IsHomeHeartbeatActive = false;
            RaiseHomeFmPropertiesChanged();
            return;
        }

        var requestVersion = Interlocked.Increment(ref _homeHeartbeatRequestVersion);
        var cts = new CancellationTokenSource();
        _homeHeartbeatLoadCancellation = cts;
        IsHomeHeartbeatLoading = true;

        try
        {
            var songs = await _player.FetchPersonalFmPreviewAsync(
                PersonalFmMode.NeteaseHeartbeat,
                PersonalFmSongPoolId.Taste,
                cts.Token);
            if (requestVersion != _homeHeartbeatRequestVersion || cts.IsCancellationRequested)
                return;

            HomeHeartbeatSongs.Clear();
            HomeHeartbeatSongs.AddRange(songs);
            HomeHeartbeatPreviewSong = HomeHeartbeatSongs.Count > 0 ? HomeHeartbeatSongs[0] : null;
            IsHomeHeartbeatActive = _player.IsPersonalFmSessionActive &&
                                    _player.CurrentPersonalFmMode == PersonalFmMode.NeteaseHeartbeat;

            if (showErrorToast && HomeHeartbeatSongs.Count == 0)
                ShowToast("心动模式", "网易云心动模式暂时没有新的推荐", NotificationType.Information);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载移动端首页网易云心动预览失败");
            if (showErrorToast)
                ShowToast("心动模式", $"加载网易云心动推荐失败：{ex.Message}", NotificationType.Warning);
        }
        finally
        {
            if (_homeHeartbeatLoadCancellation == cts)
                _homeHeartbeatLoadCancellation = null;

            cts.Dispose();
            IsHomeHeartbeatLoading = false;
            RaiseHomeFmPropertiesChanged();
        }
    }

    private void HandleNeteaseBindingChanged()
    {
        var currentVersion = _localRecService.GetNeteaseCredentialVersion();
        var wasBound = _lastNeteaseCredentialVersion > 0;
        var isBound = currentVersion > 0;
        var credentialChanged = currentVersion != _lastNeteaseCredentialVersion;
        _lastNeteaseCredentialVersion = currentVersion;

        if (!credentialChanged)
            return;

        OnPropertyChanged(nameof(IsNeteaseBound));
        OnPropertyChanged(nameof(IsHeartbeatModeSelected));
        RaiseHomeFmPropertiesChanged();

        if (_fmUiOptions.EnableHeartbeatInMainFm)
        {
            if (isBound)
            {
                if (!wasBound && !IsFmActive)
                {
                    SelectedFmMode = PersonalFmMode.NeteaseHeartbeat;
                    _ = LoadPersonalFmPreviewAsync(restartIfActive: false, showEmptyToast: false);
                }
                else if (wasBound && SelectedFmMode == PersonalFmMode.NeteaseHeartbeat && !IsFmActive)
                {
                    _ = LoadPersonalFmPreviewAsync(restartIfActive: false, showEmptyToast: false);
                }
            }
            else
            {
                if (_player.IsPersonalFmSessionActive && _player.CurrentPersonalFmMode == PersonalFmMode.NeteaseHeartbeat)
                    _player.ClearPersonalFmSession();

                if (SelectedFmMode == PersonalFmMode.NeteaseHeartbeat)
                {
                    SelectedFmMode = PersonalFmMode.Normal;
                    _ = LoadPersonalFmPreviewAsync(restartIfActive: false, showEmptyToast: false);
                }
            }
        }
        else
        {
            if (!isBound)
            {
                CancelAndDisposeHomeHeartbeatLoad();
                HomeHeartbeatSongs.Clear();
                HomeHeartbeatPreviewSong = null;
                IsHomeHeartbeatActive = false;
                if (_player.IsPersonalFmSessionActive && _player.CurrentPersonalFmMode == PersonalFmMode.NeteaseHeartbeat)
                    _player.ClearPersonalFmSession();
                RaiseHomeFmPropertiesChanged();
            }
            else if (!IsHomeHeartbeatActive)
            {
                _ = LoadHomeHeartbeatPreviewAsync(showErrorToast: false);
            }
        }
    }

    private void RaiseHomeFmPropertiesChanged()
    {
        OnPropertyChanged(nameof(IsHomeHeartbeatMode));
        OnPropertyChanged(nameof(IsHomeHeartbeatPlaying));
        OnPropertyChanged(nameof(HomeFmCardTitle));
        OnPropertyChanged(nameof(HomeFmCardTagline));
        OnPropertyChanged(nameof(HomeFmPreviewCover));
        OnPropertyChanged(nameof(IsHomeFmCardPlaying));
        OnPropertyChanged(nameof(IsHomeFmCardLoading));
    }

    private void SyncFmStateFromPlayer()
    {
        if (_isDisposed)
            return;

        void Update()
        {
            if (_isDisposed)
                return;

            var sessionActive = _player.IsPersonalFmSessionActive;
            var sessionIsHeartbeat = sessionActive && _player.CurrentPersonalFmMode == PersonalFmMode.NeteaseHeartbeat;

            if (!_fmUiOptions.EnableHeartbeatInMainFm && sessionIsHeartbeat)
            {
                // Mobile: Home Heartbeat is playing; keep Tab 1 ("漫游") strictly isolated as KuGou Personal FM.
                IsFmActive = false;
                IsHomeHeartbeatActive = true;
                HomeHeartbeatSongs.Clear();
                HomeHeartbeatSongs.AddRange(_player.GetPersonalFmDisplaySongs(5));
                HomeHeartbeatPreviewSong = HomeHeartbeatSongs.Count > 0 ? HomeHeartbeatSongs[0] : null;
            }
            else
            {
                IsHomeHeartbeatActive = false;
                IsFmActive = sessionActive;
                if (IsFmActive)
                {
                    SelectedFmMode = _player.CurrentPersonalFmMode;
                    SelectedFmSongPoolId = _player.CurrentPersonalFmSongPoolId;
                    PersonalFmSongs.Clear();
                    PersonalFmSongs.AddRange(_player.GetPersonalFmDisplaySongs(5));
                    CurrentFmPreviewSong = PersonalFmSongs.AsValueEnumerable().FirstOrDefault();
                }
            }

            OnPropertyChanged(nameof(IsFmPlaying));
            OnPropertyChanged(nameof(FmPlayIconPath));
            OnPropertyChanged(nameof(FmCardTitle));
            OnPropertyChanged(nameof(FmCardTagline));
            OnPropertyChanged(nameof(FmCardSubtitle));
            OnPropertyChanged(nameof(FmEmptyText));
            OnPropertyChanged(nameof(ShowFmLoginState));
            OnPropertyChanged(nameof(ShowFmEmptyState));
            OnPropertyChanged(nameof(ShowFmSongs));
            OnPropertyChanged(nameof(CanEditFmConfiguration));
            OnPropertyChanged(nameof(ShowFmControls));
            OnPropertyChanged(nameof(ShowCompactFmPreview));
            OnPropertyChanged(nameof(FmStatusCaption));
            OnPropertyChanged(nameof(CompactFmPreviewSongsText));
            RaiseHomeFmPropertiesChanged();
        }

        if (Dispatcher.UIThread.CheckAccess())
            Update();
        else
            Dispatcher.UIThread.Post(Update);
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isDisposed)
            return;

        if (e.PropertyName is not (nameof(PlayerViewModel.IsPlayingAudio) or nameof(PlayerViewModel.CurrentPlayingSong)))
            return;

        OnPropertyChanged(nameof(IsFmPlaying));
        OnPropertyChanged(nameof(FmPlayIconPath));
        OnPropertyChanged(nameof(IsHomeHeartbeatPlaying));
        OnPropertyChanged(nameof(IsHomeFmCardPlaying));
    }

    partial void OnSelectedFmModeChanged(PersonalFmMode value)
    {
        OnPropertyChanged(nameof(IsHeartbeatModeSelected));
        OnPropertyChanged(nameof(FmCardTitle));
        OnPropertyChanged(nameof(FmModeShortLabel));
        OnPropertyChanged(nameof(FmSongPoolButtonText));
        OnPropertyChanged(nameof(FmCardTagline));
        OnPropertyChanged(nameof(FmCardSubtitle));
        OnPropertyChanged(nameof(FmStatusCaption));
        OnPropertyChanged(nameof(FmDislikeTooltip));
        OnPropertyChanged(nameof(FmRefreshTooltip));
        OnPropertyChanged(nameof(HomeFmCardTagline));
    }

    partial void OnSelectedFmSongPoolIdChanged(PersonalFmSongPoolId value)
    {
        OnPropertyChanged(nameof(FmSongPoolButtonText));
        OnPropertyChanged(nameof(FmCardTagline));
        OnPropertyChanged(nameof(FmCardSubtitle));
        OnPropertyChanged(nameof(HomeFmCardTagline));
    }

    partial void OnCurrentFmPreviewSongChanged(SongItem? value)
    {
        OnPropertyChanged(nameof(FmCardSubtitle));
        OnPropertyChanged(nameof(HomeFmPreviewCover));
    }

    private void CancelAndDisposeHomeHeartbeatLoad()
    {
        var cts = Interlocked.Exchange(ref _homeHeartbeatLoadCancellation, null);
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private void CancelAndDisposeFmPreviewLoad()
    {
        var cts = Interlocked.Exchange(ref _fmPreviewLoadCancellation, null);
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _messenger.UnregisterAll(this);
        _player.PersonalFmStateChanged -= SyncFmStateFromPlayer;
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        CancelAndDisposeFmPreviewLoad();
        CancelAndDisposeHomeHeartbeatLoad();
        CancelAndDisposeDailyProbe();
    }

    private void ShowToast(string title, string content, NotificationType type)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _toastManager.CreateToast()
                .OfType(type)
                .WithTitle(title)
                .WithContent(content)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
        });
    }

    private void RaiseFmCollectionStateChanged()
    {
        OnPropertyChanged(nameof(UpcomingFmSongs));
        OnPropertyChanged(nameof(HasPersonalFmSongs));
        OnPropertyChanged(nameof(ShowFmEmptyState));
        OnPropertyChanged(nameof(ShowFmSongs));
        OnPropertyChanged(nameof(ShowFmControls));
        OnPropertyChanged(nameof(ShowCompactFmPreview));
        OnPropertyChanged(nameof(FmStatusCaption));
        OnPropertyChanged(nameof(CompactFmPreviewSongsText));
    }
}
