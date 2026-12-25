using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Radio;
using KaMusic.Core.Recommendations;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

/// <summary>
///     私人 FM 与网易云心动卡片 ViewModel：独立管理桌面端私人 FM（含四模式循环）与移动端首页心动模式卡片状态。
/// </summary>
public partial class PersonalFmCardViewModel : ObservableObject, IDisposable
{
    private readonly PlayerViewModel _player;
    private readonly Func<KgSessionManager> _sessionManagerProvider;
    private readonly Func<LocalDailyRecommendService> _localRecServiceProvider;
    private readonly Func<IKugouToastManager> _toastManagerProvider;
    private readonly PersonalFmUiOptions _fmUiOptions;
    private readonly ILogger _logger;
    private CancellationTokenSource? _fmPreviewLoadCancellation;
    private CancellationTokenSource? _homeHeartbeatLoadCancellation;
    private bool _isDisposed;
    private int _fmPreviewRequestVersion;
    private int _homeHeartbeatRequestVersion;
    private long _lastNeteaseCredentialVersion;

    [ObservableProperty]
    public partial SongItem? CurrentFmPreviewSong { get; set; }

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

    public PersonalFmCardViewModel(
        PlayerViewModel player,
        KgSessionManager sessionManager,
        LocalDailyRecommendService localRecService,
        IKugouToastManager toastManager,
        PersonalFmUiOptions fmUiOptions,
        ILogger logger)
        : this(
            player,
            () => sessionManager,
            () => localRecService,
            () => toastManager,
            fmUiOptions,
            logger)
    {
    }

    internal PersonalFmCardViewModel(
        PlayerViewModel player,
        Func<KgSessionManager> sessionManagerProvider,
        Func<LocalDailyRecommendService> localRecServiceProvider,
        Func<IKugouToastManager> toastManagerProvider,
        PersonalFmUiOptions fmUiOptions,
        ILogger logger)
    {
        _player = player;
        _sessionManagerProvider = sessionManagerProvider;
        _localRecServiceProvider = localRecServiceProvider;
        _toastManagerProvider = toastManagerProvider;
        _fmUiOptions = fmUiOptions;
        _logger = logger;

        _lastNeteaseCredentialVersion = _localRecServiceProvider().GetNeteaseCredentialVersion();
        if (_fmUiOptions.EnableHeartbeatInMainFm && _lastNeteaseCredentialVersion > 0)
            SelectedFmMode = PersonalFmMode.NeteaseHeartbeat;

        PersonalFmSongs.CollectionChanged += (_, _) => RaiseFmCollectionStateChanged();
        _player.PersonalFmStateChanged += SyncFmStateFromPlayer;
        _player.PropertyChanged += OnPlayerPropertyChanged;
    }

    public AvaloniaList<SongItem> PersonalFmSongs { get; } = new();
    public AvaloniaList<SongItem> HomeHeartbeatSongs { get; } = new();

    public PersonalFmSongPoolOption[] FmSongPoolOptions { get; } =
    [
        new(PersonalFmSongPoolId.Taste, "根据口味"),
        new(PersonalFmSongPoolId.Style, "根据风格")
    ];

    public bool CanUsePersonalFm
    {
        get
        {
            var session = _sessionManagerProvider().Session;
            return !string.IsNullOrWhiteSpace(session.Token) && session.UserId != "0";
        }
    }

    public bool HasPersonalFmSongs => PersonalFmSongs.Count > 0;
    public bool ShowFmLoginState => !CanUsePersonalFm && !IsFmLoading;
    public bool ShowFmEmptyState => CanUsePersonalFm && !IsFmLoading && !HasPersonalFmSongs;
    public bool ShowFmSongs => CanUsePersonalFm && !IsFmLoading && HasPersonalFmSongs;
    public bool CanEditFmConfiguration => !IsFmLoading;
    public bool ShowFmControls => CanUsePersonalFm && !IsFmLoading && HasPersonalFmSongs;
    public bool ShowCompactFmPreview => ShowFmSongs && PersonalFmSongs.Count > 1;
    public SongItem[] UpcomingFmSongs => PersonalFmSongs.AsValueEnumerable().Skip(1).Take(3).ToArray();
    public bool IsNeteaseBound => _localRecServiceProvider().IsNeteaseBound();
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

    public async Task LoadInitialPreviewsAsync()
    {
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

    public void HandleNeteaseBindingChanged()
    {
        var currentVersion = _localRecServiceProvider().GetNeteaseCredentialVersion();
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
        _player.PersonalFmStateChanged -= SyncFmStateFromPlayer;
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        CancelAndDisposeFmPreviewLoad();
        CancelAndDisposeHomeHeartbeatLoad();
        GC.SuppressFinalize(this);
    }

    private void ShowToast(string title, string content, NotificationType type)
    {
        var toastManager = _toastManagerProvider();
        Dispatcher.UIThread.Post(() =>
        {
            toastManager.CreateToast()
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
