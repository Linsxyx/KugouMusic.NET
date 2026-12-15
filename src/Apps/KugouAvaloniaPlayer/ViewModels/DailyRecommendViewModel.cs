using System;
using System.ComponentModel;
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

namespace KugouAvaloniaPlayer.ViewModels;

public partial class DailyRecommendViewModel : PageViewModelBase, IDisposable
{
    private const string DefaultCover = "avares://KugouAvaloniaPlayer/Assets/Default.webp";
    private const string DefaultDailySubtitle = "今天为你精选的好音乐";
    private static readonly string[] DailySourceOrder = ["all", "ytmusic", "netease", "qqmusic", "kugou"];
    private readonly RecommendClient _discoveryClient;
    private readonly CustomDailyRecommendClient _customDailyRecommendClient;
    private readonly DailyRecommendCacheService _dailyCache;
    private readonly IMessenger _messenger;
    private readonly ILogger<DailyRecommendViewModel> _logger;
    private readonly PlayerViewModel _player;
    private readonly ISongInteractionService _songInteractions;
    private readonly KgSessionManager _sessionManager;
    private readonly IKugouToastManager _toastManager;
    private CancellationTokenSource? _fmPreviewLoadCancellation;
    private bool _isDisposed;
    private bool _isSyncingDailySourceIndex;
    private int _fmPreviewRequestVersion;
    private int _dailyLoadVersion;

    [ObservableProperty]
    public partial SongItem? CurrentFmPreviewSong { get; set; }

    [ObservableProperty]
    public partial bool IsDailyRecommendationsLoading { get; set; }

    [ObservableProperty]
    public partial string DailyRecommendSubtitle { get; set; } = DefaultDailySubtitle;

    [ObservableProperty]
    public partial bool IsCustomDailySourceEnabled { get; set; }

    [ObservableProperty]
    public partial string SelectedDailySource { get; set; } = "all";

    [ObservableProperty]
    public partial int SelectedDailySourceIndex { get; set; }

    [ObservableProperty]
    public partial bool IsFmActive { get; set; }

    [ObservableProperty]
    public partial bool IsFmLoading { get; set; }

    [ObservableProperty]
    public partial PersonalFmMode SelectedFmMode { get; set; } = PersonalFmMode.Normal;

    [ObservableProperty]
    public partial PersonalFmSongPoolId SelectedFmSongPoolId { get; set; } = PersonalFmSongPoolId.Taste;

    public DailyRecommendViewModel(
        RecommendClient discoveryClient,
        CustomDailyRecommendClient customDailyRecommendClient,
        DailyRecommendCacheService dailyCache,
        IMessenger messenger,
        PlayerViewModel player,
        ISongInteractionService songInteractions,
        KgSessionManager sessionManager,
        IKugouToastManager toastManager,
        ILogger<DailyRecommendViewModel> logger)
    {
        _discoveryClient = discoveryClient;
        _customDailyRecommendClient = customDailyRecommendClient;
        _dailyCache = dailyCache;
        _messenger = messenger;
        _player = player;
        _songInteractions = songInteractions;
        _sessionManager = sessionManager;
        _toastManager = toastManager;
        _logger = logger;

        SyncCustomDailySettings(resetSelectedSource: true);
        _messenger.Register<CustomDailyRecommendSettingsChangedEvent>(this, static (recipient, message) =>
        {
            var vm = (DailyRecommendViewModel)recipient;
            Dispatcher.UIThread.Post(() =>
            {
                vm.SyncCustomDailySettings(resetSelectedSource: true);
                _ = vm.LoadDailyRecommendationsAsync(forceRefresh: true);
            });
        });

        _player.PersonalFmStateChanged += SyncFmStateFromPlayer;
        _player.PropertyChanged += OnPlayerPropertyChanged;
    }

    public override string DisplayName => "每日推荐";
    public override string Icon => "/Assets/Radio.svg";

    public AvaloniaList<SongItem> Songs { get; } = new();
    public AvaloniaList<SongItem> PersonalFmSongs { get; } = new();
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
    public bool IsFmPlaying => IsFmActive && _player.IsPlayingAudio;
    public string FmCardTitle => PersonalFmPresentation.GetTitle(SelectedFmMode);
    public string FmModeShortLabel => PersonalFmPresentation.GetModeLabel(SelectedFmMode);
    public string FmSongPoolButtonText => SelectedFmSongPoolId == PersonalFmSongPoolId.Style ? "风格" : "口味";
    public string FmCardTagline => $"{PersonalFmPresentation.GetModeLabel(SelectedFmMode)} · {PersonalFmPresentation.GetSongPoolLabel(SelectedFmSongPoolId)}";

    public string FmCardSubtitle
    {
        get
        {
            if (CurrentFmPreviewSong != null)
                return $"{CurrentFmPreviewSong.Name} · {CurrentFmPreviewSong.Singer}";

            if (!CanUsePersonalFm)
                return "登录后查看猜你喜欢和实时推荐";

            return $"{PersonalFmPresentation.GetSubtitle(SelectedFmMode)} · {PersonalFmPresentation.GetSongPoolLabel(SelectedFmSongPoolId)}";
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
            var previewNames = PersonalFmSongs
                .AsValueEnumerable().Skip(1)
                .Take(3)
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
        if (!IsCustomDailySourceEnabled || SelectedDailySource == "kugou")
            await LoadDailyRecommendationsAsync(forceRefresh: false);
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

        if (!CanUsePersonalFm)
        {
            PersonalFmSongs.Clear();
            CurrentFmPreviewSong = null;
            IsFmActive = false;
            RaiseFmCollectionStateChanged();
            _player.ClearPersonalFmSession();
            return;
        }

        await LoadPersonalFmPreviewAsync(false, false);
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

        SelectedFmMode = SelectedFmMode switch
        {
            PersonalFmMode.Peak => PersonalFmMode.Normal,
            PersonalFmMode.Normal => PersonalFmMode.Small,
            _ => PersonalFmMode.Peak
        };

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
        if (!IsFmActive || IsFmLoading)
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

        await LoadPersonalFmPreviewAsync(IsFmActive, true);
    }

    partial void OnSelectedDailySourceIndexChanged(int value)
    {
        if (_isSyncingDailySourceIndex)
            return;

        if (value < 0 || value >= DailySourceOrder.Length)
            return;

        var targetSource = DailySourceOrder[value];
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
        var enabled = cfg is { Enabled: true } && !string.IsNullOrWhiteSpace(cfg.Url);
        IsCustomDailySourceEnabled = enabled;

        if (!enabled)
        {
            SetDailySourceSilent("kugou");
            return;
        }

        if (resetSelectedSource)
            SetDailySourceSilent(CustomDailyRecommendClient.NormalizeSource(cfg!.DefaultSource));
    }

    private void SetDailySourceSilent(string sourceKey)
    {
        var normalized = CustomDailyRecommendClient.NormalizeSource(sourceKey);
        var idx = Array.IndexOf(DailySourceOrder, normalized);
        if (idx < 0)
            idx = 0;

        _isSyncingDailySourceIndex = true;
        try
        {
            SelectedDailySource = DailySourceOrder[idx];
            SelectedDailySourceIndex = idx;
        }
        finally
        {
            _isSyncingDailySourceIndex = false;
        }
    }

    private async Task LoadDailyRecommendationsAsync(bool forceRefresh = false)
    {
        var requestVersion = Interlocked.Increment(ref _dailyLoadVersion);
        SyncCustomDailySettings(resetSelectedSource: false);

        var cfg = SettingsManager.Settings.CustomDailyRecommend;
        var wantCustom = IsCustomDailySourceEnabled && cfg != null && SelectedDailySource != "kugou";
        var nativeCacheKey = DailyRecommendCachePolicy.BuildNativeKey(_sessionManager.Session.UserId);
        string? customCacheKey = null;

        if (wantCustom)
        {
            try
            {
                customCacheKey = DailyRecommendCachePolicy.BuildCustomKey(cfg!.Url, SelectedDailySource);
            }
            catch (ArgumentException)
            {
                wantCustom = false;
            }
        }

        var primaryCacheKey = wantCustom ? customCacheKey! : nativeCacheKey;
        if (!forceRefresh && _dailyCache.TryGetFresh(primaryCacheKey, out var cached) && cached != null)
        {
            _logger.LogInformation("命中每日推荐本地缓存。key={CacheKey}, count={Count}", primaryCacheKey, cached.Response.Songs.Count);
            await ApplyDailyRecommendationsAsync(requestVersion, cached.Response, cached.Subtitle);
            return;
        }

        _logger.LogInformation("正在获取每日推荐... source={Source}, force={Force}", SelectedDailySource, forceRefresh);
        await Dispatcher.UIThread.InvokeAsync(() => IsDailyRecommendationsLoading = true);
        try
        {
            DailyRecommendResponse? response = null;
            var usedCustomSource = false;
            var subtitle = DefaultDailySubtitle;

            if (wantCustom && cfg != null)
            {
                try
                {
                    var customResponse = await _customDailyRecommendClient.FetchAsync(
                        new CustomDailyRecommendOptions(cfg.Url, cfg.BearerToken, SelectedDailySource));

                    if (customResponse?.Songs is { Count: > 0 })
                    {
                        response = customResponse;
                        usedCustomSource = true;
                        subtitle = string.IsNullOrWhiteSpace(customResponse.SubTitle)
                            ? "来自自定义每日推荐源"
                            : customResponse.SubTitle;
                        if (customCacheKey != null)
                            _dailyCache.Save(customCacheKey, subtitle, customResponse);
                    }
                    else
                    {
                        _logger.LogWarning("自定义每日推荐源返回空列表，已回退到酷狗原生推荐。");
                        ShowToast("自定义每日推荐", "当前来源暂无数据，已回退到酷狗原生推荐", NotificationType.Warning);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "获取自定义每日推荐失败，已回退到酷狗原生推荐。");
                    ShowToast("自定义每日推荐", $"请求失败，已回退酷狗原生：{ex.Message}", NotificationType.Warning);
                }
            }

            if (!usedCustomSource)
            {
                if (!forceRefresh && _dailyCache.TryGetFresh(nativeCacheKey, out var nativeCached) && nativeCached != null)
                {
                    response = nativeCached.Response;
                    subtitle = string.IsNullOrWhiteSpace(nativeCached.Subtitle) ? DefaultDailySubtitle : nativeCached.Subtitle;
                }
                else
                {
                    response = await _discoveryClient.GetRecommendedSongsAsync();
                    subtitle = DefaultDailySubtitle;
                    if (response?.Songs is { Count: > 0 })
                        _dailyCache.Save(nativeCacheKey, subtitle, response);
                }
            }

            if (requestVersion != _dailyLoadVersion || response?.Songs == null)
                return;

            await ApplyDailyRecommendationsAsync(requestVersion, response, subtitle);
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
            RaiseFmCollectionStateChanged();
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
            RaiseFmCollectionStateChanged();

            if (restartIfActive && PersonalFmSongs.Count > 0)
            {
                await _player.StartPersonalFmAsync(PersonalFmSongs.AsValueEnumerable().ToList(), SelectedFmMode, SelectedFmSongPoolId,
                    CurrentFmPreviewSong);
                SyncFmStateFromPlayer();
            }
            else
            {
                IsFmActive = _player.IsPersonalFmSessionActive;
            }

            if (showEmptyToast && PersonalFmSongs.Count == 0)
                ShowToast("私人 FM", "暂时没有新的私人 FM 推荐", NotificationType.Information);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载私人 FM 预览失败");
            ShowToast("私人 FM", "加载私人 FM 失败，请稍后再试", NotificationType.Error);
        }
        finally
        {
            if (_fmPreviewLoadCancellation == cts)
                _fmPreviewLoadCancellation = null;

            cts.Dispose();
            IsFmLoading = false;
            OnPropertyChanged(nameof(FmEmptyText));
            OnPropertyChanged(nameof(FmCardSubtitle));
            OnPropertyChanged(nameof(FmPlayIconPath));
            OnPropertyChanged(nameof(ShowFmLoginState));
            OnPropertyChanged(nameof(ShowFmEmptyState));
            OnPropertyChanged(nameof(ShowFmSongs));
            OnPropertyChanged(nameof(CanEditFmConfiguration));
            OnPropertyChanged(nameof(ShowFmControls));
            OnPropertyChanged(nameof(ShowCompactFmPreview));
            OnPropertyChanged(nameof(FmStatusCaption));
            OnPropertyChanged(nameof(CompactFmPreviewSongsText));
        }
    }

    private void SyncFmStateFromPlayer()
    {
        if (_isDisposed)
            return;

        void Update()
        {
            if (_isDisposed)
                return;

            IsFmActive = _player.IsPersonalFmSessionActive;
            if (IsFmActive)
            {
                SelectedFmMode = _player.CurrentPersonalFmMode;
                SelectedFmSongPoolId = _player.CurrentPersonalFmSongPoolId;
                PersonalFmSongs.Clear();
                PersonalFmSongs.AddRange(_player.GetPersonalFmDisplaySongs(5));
                CurrentFmPreviewSong = PersonalFmSongs.AsValueEnumerable().FirstOrDefault();
                RaiseFmCollectionStateChanged();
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
    }

    partial void OnSelectedFmModeChanged(PersonalFmMode value)
    {
        OnPropertyChanged(nameof(FmCardTitle));
        OnPropertyChanged(nameof(FmModeShortLabel));
        OnPropertyChanged(nameof(FmCardTagline));
        OnPropertyChanged(nameof(FmCardSubtitle));
        OnPropertyChanged(nameof(FmStatusCaption));
    }

    partial void OnSelectedFmSongPoolIdChanged(PersonalFmSongPoolId value)
    {
        OnPropertyChanged(nameof(FmSongPoolButtonText));
        OnPropertyChanged(nameof(FmCardTagline));
        OnPropertyChanged(nameof(FmCardSubtitle));
    }

    partial void OnCurrentFmPreviewSongChanged(SongItem? value)
    {
        OnPropertyChanged(nameof(FmCardSubtitle));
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
        OnPropertyChanged(nameof(HasPersonalFmSongs));
        OnPropertyChanged(nameof(ShowFmEmptyState));
        OnPropertyChanged(nameof(ShowFmSongs));
        OnPropertyChanged(nameof(ShowFmControls));
        OnPropertyChanged(nameof(ShowCompactFmPreview));
        OnPropertyChanged(nameof(FmStatusCaption));
        OnPropertyChanged(nameof(CompactFmPreviewSongsText));
    }
}
