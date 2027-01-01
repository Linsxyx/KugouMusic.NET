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
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core.Recommendations;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class DailyRecommendViewModel : PageViewModelBase, ILoadErrorState, IDisposable
{
    private const string DefaultCover = CoverAssets.Default;
    private const string DefaultDailySubtitle = DailyRecommendOrchestrator.DefaultNativeSubtitle;
    private const string DefaultLoadErrorTitle = "每日推荐加载失败";
    private const string DefaultLoadErrorMessage = "请检查网络连接后重试";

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
    private readonly DailyRecommendOrchestrator _orchestrator;
    private CancellationTokenSource? _dailyLoadCancellation;
    private bool _isDisposed;
    private bool _isSyncingDailySourceIndex;
    private int _dailyLoadVersion;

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
    public partial bool HasLoadError { get; set; }

    [ObservableProperty]
    public partial string LoadErrorTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LoadErrorMessage { get; set; } = string.Empty;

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
        _logger = logger;

        _orchestrator = new DailyRecommendOrchestrator(
            () => _discoveryClient,
            () => _customDailyRecommendClient,
            () => _localRecService,
            () => _dailyCache,
            () => _sessionManager,
            new LoggerForwarder<DailyRecommendOrchestrator>(_logger));

        PersonalFm = new PersonalFmCardViewModel(
            _player,
            () => _sessionManager,
            () => _localRecService,
            () => _toastManager,
            fmUiOptions,
            _logger);
        PersonalFm.PropertyChanged += OnPersonalFmPropertyChanged;

        SyncCustomDailySettings(resetSelectedSource: true);
        _localRecService.TriggerBackgroundWarmupIfNeeded();
        _messenger.Register<CustomDailyRecommendSettingsChangedEvent>(this, static (recipient, message) =>
        {
            var vm = (DailyRecommendViewModel)recipient;
            Dispatcher.UIThread.Post(() =>
            {
                vm.SyncCustomDailySettings(resetSelectedSource: true);
                vm.PersonalFm.HandleNeteaseBindingChanged();
                _ = vm.LoadDailyRecommendationsAsync(forceRefresh: true);
            });
        });
    }

    public override string DisplayName => "每日推荐";
    public override string Icon => "/Assets/Radio.svg";

    public PersonalFmCardViewModel PersonalFm { get; }
    public AvaloniaList<SongItem> Songs { get; } = new();
    public AvaloniaList<DailyRecommendSourceOption> AvailableDailySources { get; } = new();
    public bool ShowDailySourceSwitcher => IsCustomDailySourceEnabled && AvailableDailySources.Count > 1;
    public PlayerViewModel Player => _player;

    public void ClearLoadError()
    {
        HasLoadError = false;
        LoadErrorTitle = string.Empty;
        LoadErrorMessage = string.Empty;
    }

    internal void SetLoadError(string title, string? message)
    {
        LoadErrorTitle = string.IsNullOrWhiteSpace(title) ? DefaultLoadErrorTitle : title;
        LoadErrorMessage = string.IsNullOrWhiteSpace(message) ? DefaultLoadErrorMessage : message;
        HasLoadError = true;
    }

    [RelayCommand]
    private Task PlayAll() =>
        Songs.Count == 0
            ? Task.CompletedTask
            : ((IPlaybackCommands)_player).PlayCollectionAsync(Songs);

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
    private void ViewSongSinger(SingerLite? singer)
    {
        if (singer != null)
            _songInteractions.NavigateToSinger(singer);
    }

    [RelayCommand]
    private void ViewSongAlbum(SongItem? song)
    {
        if (song != null)
            _songInteractions.NavigateToAlbum(song);
    }

    public async Task LoadContentAsync()
    {
        await LoadDailyRecommendationsAsync();
        await PersonalFm.LoadInitialPreviewsAsync();
    }

    public async Task OnAuthStateChangedAsync()
    {
        await PersonalFm.OnAuthStateChangedAsync();
        if (!PersonalFm.CanUsePersonalFm)
            return;

        if (!IsCustomDailySourceEnabled || SelectedDailySource == "kugou")
            await LoadDailyRecommendationsAsync(forceRefresh: false);
    }

    public static DailyRecommendSourceOption[] BuildAvailableSources(IReadOnlySet<string>? availableCustomSources) =>
        ToSourceOptions(DailyRecommendOrchestrator.BuildAvailableSourceKeys(availableCustomSources));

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
        var sync = _orchestrator.SyncSettings(
            ReadSourceConfig(),
            SelectedDailySource,
            IsCustomDailySourceEnabled,
            resetSelectedSource);

        IsCustomDailySourceEnabled = sync.IsCustomEnabled;
        if (!sync.IsCustomEnabled)
            CancelAndDisposeDailyLoad();

        ApplyAvailableSources(
            ToSourceOptions(sync.AvailableSourceKeys),
            sync.SelectedSource,
            sync.ResolveToAvailable);
    }

    private async Task LoadDailyRecommendationsAsync(bool forceRefresh = false)
    {
        var requestVersion = Interlocked.Increment(ref _dailyLoadVersion);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            SyncCustomDailySettings(resetSelectedSource: false);
            ClearLoadError();
        });

        var loadCts = ResetDailyLoadCancellation();
        var requestedSource = CustomDailyRecommendClient.NormalizeSource(SelectedDailySource);
        var loadFinished = 0;

        var callbacks = new DailyRecommendLoadCallbacks
        {
            OnImmediateDataAsync = (response, subtitle) =>
                ApplyDailyRecommendationsAsync(requestVersion, response, subtitle),
            OnStreamingProgress = (response, subtitle) =>
            {
                if (_isDisposed || loadCts.IsCancellationRequested || requestVersion != _dailyLoadVersion ||
                    Volatile.Read(ref loadFinished) != 0)
                    return;

                Dispatcher.UIThread.Post(() =>
                {
                    if (_isDisposed || requestVersion != _dailyLoadVersion || Volatile.Read(ref loadFinished) != 0)
                        return;

                    ApplySongsImmediateOnUiThread(response, subtitle);
                });
            },
            OnAvailableSourcesResolvedAsync = (keys, preferredSource, resolveToAvailable) =>
                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_isDisposed)
                        return SelectedDailySource;

                    ApplyAvailableSources(ToSourceOptions(keys), preferredSource, resolveToAvailable);
                    return SelectedDailySource;
                }).GetTask(),
            OnLoadingStateChanged = (loading, subtitle) =>
            {
                if (_isDisposed || requestVersion != _dailyLoadVersion || Volatile.Read(ref loadFinished) != 0)
                    return;

                void ApplyLoading()
                {
                    if (_isDisposed || requestVersion != _dailyLoadVersion || Volatile.Read(ref loadFinished) != 0)
                        return;

                    IsDailyRecommendationsLoading = loading;
                    if (!string.IsNullOrWhiteSpace(subtitle))
                        DailyRecommendSubtitle = subtitle;
                }

                if (Dispatcher.UIThread.CheckAccess())
                    ApplyLoading();
                else
                    Dispatcher.UIThread.Post(ApplyLoading);
            },
            GetCurrentSelectedSource = () =>
                requestVersion == _dailyLoadVersion ? requestedSource : SelectedDailySource
        };

        try
        {
            var result = await _orchestrator.LoadAsync(
                ReadSourceConfig(),
                requestedSource,
                forceRefresh,
                probeAllCustomSources: true,
                callbacks,
                loadCts.Token);

            if (_isDisposed || loadCts.IsCancellationRequested || requestVersion != _dailyLoadVersion)
                return;

            if (result.FallbackNotice is { } notice)
                ShowToast(notice.Title, notice.Message, NotificationType.Warning);

            if (!result.AppliedViaImmediateCache && result.Response?.Songs is { Count: > 0 })
            {
                await ApplyDailyRecommendationsAsync(requestVersion, result.Response, result.Subtitle);
            }
            else if (!result.AppliedViaImmediateCache &&
                     result.Response?.Songs is not { Count: > 0 } &&
                     result.Error is { } loadError)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!_isDisposed && requestVersion == _dailyLoadVersion)
                        SetLoadError(DefaultLoadErrorTitle, loadError.Message);
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取每日推荐失败");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_isDisposed && requestVersion == _dailyLoadVersion)
                    SetLoadError(DefaultLoadErrorTitle, ex.Message);
            });
        }
        finally
        {
            Volatile.Write(ref loadFinished, 1);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (requestVersion == _dailyLoadVersion)
                    IsDailyRecommendationsLoading = false;
            });
        }
    }

    private static DailyRecommendSourceConfig? ReadSourceConfig()
    {
        var cfg = SettingsManager.Settings.CustomDailyRecommend;
        if (cfg == null)
            return null;

        return new DailyRecommendSourceConfig(
            cfg.Enabled,
            cfg.IsLocalMode,
            cfg.Url ?? string.Empty,
            cfg.BearerToken ?? string.Empty,
            cfg.DefaultSource ?? "all");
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

    private void ApplySongsImmediateOnUiThread(DailyRecommendResponse response, string subtitle)
    {
        var songs = MapSongs(response);
        if (songs.Length > 0)
            ClearLoadError();
        DailyRecommendSubtitle = string.IsNullOrWhiteSpace(subtitle) ? DefaultDailySubtitle : subtitle;
        IsDailyRecommendationsLoading = false;
        Songs.Clear();
        Songs.AddRange(songs);
    }

    private async Task ApplyDailyRecommendationsAsync(int requestVersion, DailyRecommendResponse response, string subtitle)
    {
        var songs = MapSongs(response);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (requestVersion != _dailyLoadVersion)
                return;

            if (songs.Length > 0)
                ClearLoadError();
            DailyRecommendSubtitle = string.IsNullOrWhiteSpace(subtitle) ? DefaultDailySubtitle : subtitle;
            IsDailyRecommendationsLoading = false;
            Songs.Clear();
            Songs.AddRange(songs);
        });
    }

    internal static SongItem[] MapSongs(DailyRecommendResponse response)
    {
        if (response.Songs.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var mapped = new List<SongItem>(response.Songs.Count);
        foreach (var item in response.Songs)
        {
            var dedupKey = !string.IsNullOrWhiteSpace(item.Hash)
                ? $"hash:{item.Hash.Trim().ToUpperInvariant()}"
                : item.MixSongId > 0
                    ? $"mix:{item.MixSongId}"
                    : null;
            if (dedupKey is not null && !seen.Add(dedupKey))
                continue;

            mapped.Add(new SongItem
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
            });
        }

        return mapped.ToArray();
    }

    private static DailyRecommendSourceOption[] ToSourceOptions(IReadOnlyList<string> keys)
    {
        var options = new DailyRecommendSourceOption[keys.Count];
        for (var i = 0; i < keys.Count; i++)
            options[i] = DailyRecommendSourceOption.Find(keys[i]);
        return options;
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

    private CancellationTokenSource ResetDailyLoadCancellation()
    {
        CancelAndDisposeDailyLoad();
        var cts = new CancellationTokenSource();
        _dailyLoadCancellation = cts;
        return cts;
    }

    private void CancelAndDisposeDailyLoad()
    {
        var cts = Interlocked.Exchange(ref _dailyLoadCancellation, null);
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

    private void OnPersonalFmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isDisposed && !string.IsNullOrEmpty(e.PropertyName))
            OnPropertyChanged(e.PropertyName);
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _messenger.UnregisterAll(this);
        PersonalFm.PropertyChanged -= OnPersonalFmPropertyChanged;
        PersonalFm.Dispose();
        CancelAndDisposeDailyLoad();
        GC.SuppressFinalize(this);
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
}
