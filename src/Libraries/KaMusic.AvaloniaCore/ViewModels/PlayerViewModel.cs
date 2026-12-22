using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using ZLinq;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaLyrics;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using Microsoft.Extensions.Logging;
using SimpleAudio;
using KaMusic.Core.History;
using KaMusic.Core.Playback;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel : ViewModelBase, IPlaybackCommands, IDisposable
{
    private const int MaxConsecutiveFailures = 5;
    private const float VolumeStep = 0.05f;
    private static readonly string[] PlaybackSpeedOptionLabels = ["0.5x", "0.75x", "1x", "1.25x", "1.5x", "2x"];
    private const double AnalysisWindowSec = 15.0;
    private const double FallbackMixDurationSec = 6.8;
    private const double FallbackMixEntrySec = 4.6;
    private const double PreloadWindowSec = 18.0;
    private TimeSpan SeamlessVisualSwitchDelay => PreserveOutro
        ? TimeSpan.FromMilliseconds(175)
        : TimeSpan.FromSeconds(2);
    private const int TailTelemetryCapacity = 320;
    private static readonly TimeSpan LocalAudioLoadTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RemoteAudioLoadTimeout = TimeSpan.FromSeconds(60);
    private readonly PlaybackAudioEffectsService _audioEffectsService;
    private readonly FavoritePlaylistService _favoriteService;
    private readonly PlaybackHistoryService _historyService;
    private readonly ILogger<PlayerViewModel> _logger;
    private readonly LyricsService _lyricsService;
    private readonly PersonalFmService _personalFmService;
    private readonly PlaybackQueueCacheService _queueCacheService;
    private readonly DispatcherTimer _playbackTimer;
    private readonly IPlaybackCoordinator _playbackCoordinator;
    private readonly IPlaybackSourceRecoveryService _playbackSourceRecoveryService;
    private readonly ISystemMediaSessionService _systemMediaSessionService;
    private readonly PlaybackVisualizerService _visualizerService;

    private readonly PlaybackGuard _playbackGuard = new();
    private readonly DualTrackAudioPlayer _player;
    private bool _isAppInBackground;
    private bool _isScreenInteractive = true;
    private bool _hasActiveFloatingLyrics;
    private double _lastKnownPositionSeconds;
    private CancellationTokenSource? _queueCacheSaveCancellation;
    // 在途请求仍会在 finally 释放信号量，不能与 WaitAsync/Release 并发 Dispose。
    private readonly SemaphoreSlim _playSongLock = new(1, 1);

    private readonly PlaybackQueueManager _queueManager;
    private readonly List<PlaybackTelemetryPoint> _tailTelemetry = [];
    private readonly IKugouToastManager _toastManager;
    private readonly ITransitionAnalysisService _transitionAnalysisService;
    private TransitionProfile? _activeTransitionProfile;
    private string? _analysisFailureSongKey;
    private bool _autoTransitionStarted;
    private CancellationTokenSource? _delayedVisualSwitchCancellation;
    [ObservableProperty]
    public partial SongItem? DisplayedPlayingSong { get; set; }

    private bool _isDelayingVisualSwitch;
    private int _lyricsLoadVersion;

    private int _consecutiveFailures;
    private bool _isRestoringCachedQueue;

    [ObservableProperty]
    public partial LyricLineViewModel? CurrentLyricLine { get; set; }

    [ObservableProperty]
    public partial int CurrentLyricIndex { get; set; } = -1;

    [ObservableProperty]
    public partial LyricLineViewModel? NextLyricLine { get; set; }

    [ObservableProperty]
    public partial SongItem? CurrentPlayingSong { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentPosition))]
    public partial double CurrentPositionSeconds { get; set; }

    private int _disposeState;
    private readonly object _seekGate = new();
    private TimeSpan? _pendingSeekTarget;
    private int _pendingSeekPlayVersion;
    private long _seekSequence;
    private bool _isSeekWorkerRunning;
    private bool _suppressSeekOnPositionChange;
    private double _watchdogLastPositionSeconds = -1;
    private long _watchdogStalledSinceTick;
    private long _watchdogStoppedSinceTick;
    private int _watchdogRecoveryAttempts;
    private int _isWatchdogRecovering;
    private bool _isAnalyzingTransition;
    [ObservableProperty]
    public partial bool IsBuffering { get; set; }

    [ObservableProperty]
    public partial bool IsDraggingProgress { get; set; }

    [ObservableProperty]
    public partial bool IsLiked { get; set; }

    [ObservableProperty]
    public partial bool IsNowPlayingVisualizerEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsPlayingAudio { get; set; }

    private SongItem? _preparingNextSong;
    [ObservableProperty]
    public partial bool IsSeamlessTransitionEnabled { get; set; }

    public bool PreserveOutro { get; private set; }

    [ObservableProperty]
    public partial bool IsSwitchingQuality { get; set; }

    private bool _isSyncingQualitySelection;
    private CancellationTokenSource? _loadCancellation;
    [ObservableProperty]
    public partial string MusicQuality { get; set; } = AudioQuality.Default;

    [ObservableProperty]
    public partial float PlaybackSpeed { get; set; } = 1.0f;

    [ObservableProperty]
    public partial double NowPlayingArtworkOpacity { get; set; } = 1;

    [ObservableProperty]
    public partial double NowPlayingArtworkTranslateY { get; set; }

    [ObservableProperty]
    public partial double NowPlayingLyricsOpacity { get; set; } = 1;

    [ObservableProperty]
    public partial double NowPlayingLyricsTranslateY { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMuted))]
    public partial float MusicVolume { get; set; }

    private float _memorizedVolume;

    public bool IsMuted => MusicVolume == 0;

    public void ToggleMute(bool? isMute = null) {
        isMute ??= !IsMuted;
        if (isMute is true) {
            if (MusicVolume != 0)
                _memorizedVolume = MusicVolume;
            MusicVolume = 0;
        } else
            MusicVolume = _memorizedVolume;
    }

    private TransitionProfile? _pendingTransitionProfile;
    private SongItem? _pendingTransitionSong;
    [ObservableProperty]
    public partial string? PreparedNextCover { get; set; }

    private int _playRequestVersion;
    private bool _preparedNextIsLocal;
    private SongItem? _preparedNextSong;
    private string? _preparedNextSource;
    private PreparedTrack? _preparedNextTrack;
    private string? _prepareFailureSongKey;
    [ObservableProperty]
    public partial string PlaybackSpeedSelection { get; set; } = "1x";
    [ObservableProperty]
    public partial string QualitySelection { get; set; } = AudioQuality.Default;

    [ObservableProperty]
    public partial double TotalDurationSeconds { get; set; }

    private CancellationTokenSource? _transitionWorkCancellation;
    private bool _isSyncingPlaybackSpeedSelection;

    public PlayerViewModel(
        IKugouToastManager toastManager, ILogger<PlayerViewModel> logger,
        PlaybackQueueManager queueManager, LyricsService lyricsService, FavoritePlaylistService favoriteService,
        PlaybackHistoryService historyService,
        PersonalFmService personalFmService, PlaybackQueueCacheService queueCacheService,
        PlaybackAudioEffectsService audioEffectsService,
        PlaybackVisualizerService visualizerService,
        ITransitionAnalysisService transitionAnalysisService,
        IPlaybackSourceRecoveryService playbackSourceRecoveryService,
        IPlaybackCoordinator playbackCoordinator, ISystemMediaSessionService systemMediaSessionService)
    {
        _toastManager = toastManager;
        _logger = logger;
        _queueManager = queueManager;
        _lyricsService = lyricsService;
        _favoriteService = favoriteService;
        _historyService = historyService;
        _personalFmService = personalFmService;
        _queueCacheService = queueCacheService;
        _audioEffectsService = audioEffectsService;
        _visualizerService = visualizerService;
        _transitionAnalysisService = transitionAnalysisService;
        _playbackSourceRecoveryService = playbackSourceRecoveryService;
        _playbackCoordinator = playbackCoordinator;
        _systemMediaSessionService = systemMediaSessionService;

        _player = playbackCoordinator.Player;
        _player.PlaybackEnded += OnPlaybackEnded;
        MusicQuality = SettingsManager.Settings.MusicQuality;
        PlaybackSpeed = Math.Clamp(SettingsManager.Settings.PlaybackSpeed, 0.5f, 2.0f);
        IsSeamlessTransitionEnabled = SettingsManager.Settings.EnableSeamlessTransition;
        PreserveOutro = SettingsManager.Settings.PreserveOutro;
        IsNowPlayingVisualizerEnabled = SettingsManager.Settings.EnableNowPlayingVisualizer;
        MusicVolume = Math.Clamp(SettingsManager.Settings.MusicVolume, 0f, 1f);
        QualitySelection = MusicQuality;
        PlaybackSpeedSelection = FormatPlaybackSpeedSelection(PlaybackSpeed);
        _player.SetChannelMode(SettingsManager.Settings.AudioChannelMode);
        UpdateAudioEffects(SettingsManager.Settings.EQPreset, SettingsManager.Settings.EnableSurround);
        _audioEffectsService.Initialize(SettingsManager.Settings.EnableVolumeNormalization);

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _playbackTimer.Tick += OnPlaybackTimerTick;
        _systemMediaSessionService.SetAudioEventHandler(HandleSystemAudioEvent);

        _queueManager.PlaybackQueue.CollectionChanged += OnPlaybackQueueCollectionChanged;
        _personalFmService.StateChanged += OnPersonalFmServiceStateChanged;
        PersonalFmStateChanged += SyncDisplayPlaybackQueue;
        SyncDisplayPlaybackQueue();
    }

    public AvaloniaList<SongItem> PlaybackQueue => _queueManager.PlaybackQueue;
    public AvaloniaList<SongItem> DisplayPlaybackQueue { get; } = new();
    public AvaloniaList<LyricLineViewModel> LyricLines => _lyricsService.LyricLines;
    public AvaloniaList<LyricLine> RenderLyricLines => _lyricsService.RenderLyricLines;
    public VisualizerBandState[] NowPlayingVisualizerBars => _visualizerService.Bars;
    public event Action? VisualizerUpdated
    {
        add => _visualizerService.Updated += value;
        remove => _visualizerService.Updated -= value;
    }
    public string[] QualityOptions { get; } = AudioQuality.Ordered.AsValueEnumerable().ToArray();
    public string[] PlaybackSpeedOptions { get; } = PlaybackSpeedOptionLabels;
    public int DisplayPlaybackQueueCount => DisplayPlaybackQueue.Count;
    public bool HasDisplayPlaybackQueue => DisplayPlaybackQueue.Count > 0;
    public TimeSpan CurrentPosition => TimeSpan.FromSeconds(CurrentPositionSeconds);

    public bool IsRepeatOneMode => _queueManager.IsRepeatOneMode;
    public bool IsShuffleMode => _queueManager.IsShuffleMode;
    public bool IsBackgroundSuspended => _isAppInBackground || !_isScreenInteractive;
    public double CurrentPlaybackPositionSeconds => IsBackgroundSuspended ? _lastKnownPositionSeconds : CurrentPositionSeconds;

    public void FlushListeningHistory() => _historyService.FlushListening();

    public void ChangeVolume(float delta)
    {
        MusicVolume = Math.Clamp(MusicVolume + delta, 0f, 1f);
    }

    public void IncreaseVolume()
    {
        ChangeVolume(VolumeStep);
    }

    public void DecreaseVolume()
    {
        ChangeVolume(-VolumeStep);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) == 1) return;

        _systemMediaSessionService.SetAudioEventHandler(null);
        CancelAndDisposeLoadCancellation();
        CancelAndDisposeLyricsLoadCancellation();
        CancelAndDisposeDelayedVisualSwitchCancellation();
        CancelAndDisposeTransitionCancellation();
        CancelAndDisposeQueueCacheSaveCancellation();
        ClearPendingSeeks();
        ClearPersonalFmSession();
        _playbackTimer.Stop();
        _playbackTimer.Tick -= OnPlaybackTimerTick;
        _player.PlaybackEnded -= OnPlaybackEnded;
        _queueManager.PlaybackQueue.CollectionChanged -= OnPlaybackQueueCollectionChanged;
        _personalFmService.StateChanged -= OnPersonalFmServiceStateChanged;
        PersonalFmStateChanged -= SyncDisplayPlaybackQueue;
        _queueManager.Clear();
        _lyricsService.Clear();
        GC.SuppressFinalize(this);
    }

    public async Task PlaySongAsync(SongItem? song, IList<SongItem>? contextList = null,
        bool preservePersonalFmSession = false, PlaybackTriggerSource triggerSource = PlaybackTriggerSource.User)
    {
        if (song == null || Volatile.Read(ref _disposeState) != 0) return;
        if (!_playbackGuard.CanStartPlayback(triggerSource))
        {
            if (IsPlayingAudio || _player.IsPlaying)
                PausePlayback(PlaybackPauseReason.RouteDisconnect);
            return;
        }

        var requestVersion = Interlocked.Increment(ref _playRequestVersion);
        CancelAndDisposeLoadCancellation();
        using var change = new TrackChange(this);
        if (!preservePersonalFmSession && IsPersonalFmSessionActive)
            ClearPersonalFmSession();

        await _playSongLock.WaitAsync();

        try
        {
            if (!IsCurrentPlayRequest(requestVersion)) return;

            if (_consecutiveFailures >= MaxConsecutiveFailures)
            {
                _toastManager.CreateToast()
                    .OfType(NotificationType.Error)
                    .WithTitle("熔断保护")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .WithContent("连续多次失败，停止播放，建议重新登录")
                    .Queue();
                _consecutiveFailures = 0;
                return;
            }

            CancelAndDisposeDelayedVisualSwitchCancellation();
            var token = BeginLoad(requestVersion);
            var quality = MusicQuality;
            var sourceInfo = await ResolvePlaybackSourceAsync(song, token, quality);
            if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested) return;

            if (!sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
            {
                ShowPlaybackSourceFailure(sourceInfo.FailureReason);
                CancelAndDisposeLoadCancellation();
                if (sourceInfo.FailureReason == PlaybackSourceFailureReason.LoginRequired)
                    return;

                HandlePlayError(
                    song,
                    requestVersion,
                    "获取 URL 失败",
                    GetPlaybackSourceFailureDetail(sourceInfo.FailureReason));
                return;
            }

            _queueManager.SetupQueue(song, contextList);
            ResetTransitionPipeline(true);
            ResetTailTelemetry();

            if (CurrentPlayingSong != null) CurrentPlayingSong.IsPlaying = false;
            CurrentPlayingSong = song;
            CurrentPlayingSong.IsPlaying = true;
            // 单曲循环时属性值不变，也要先通知系统媒体会话进入切歌宽限期。
            if (IsPlayingAudio && ReferenceEquals(DisplayedPlayingSong, song))
                _ = _systemMediaSessionService.UpdateSongAsync(song);
            else
                DisplayedPlayingSong = song;

            IsLiked = _favoriteService.IsLiked(song.Hash);

            StopAndReset(switchingTrack: true);

            StartLyricsLoad(song, sourceInfo.IsLocal);

            if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested) return;

            var loadSuccess =
                await _playbackCoordinator.LoadAsync(
                    sourceInfo.Source,
                    song.Name,
                    normalizationGain: 1.0f,
                    GetAudioLoadTimeout(sourceInfo.IsLocal),
                    token);

            if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested)
            {
                if (loadSuccess)
                    _player.Stop();
                return;
            }

            if (loadSuccess)
            {
                ConfigureLoadedTrack(song, sourceInfo, quality, requestVersion, token);
                var prepared = await _systemMediaSessionService.PrepareForPlaybackAsync(token);
                if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested ||
                    !_playbackGuard.CanStartPlayback(triggerSource))
                    return;

                if (!prepared)
                {
                    PausePlayback(PlaybackPauseReason.AudioFocusLoss);
                    return;
                }

                if (!TryStartPreparedPlayback(triggerSource))
                {
                    HandlePlayError(
                        song,
                        requestVersion,
                        "音频流启动播放失败",
                        _player.LastErrorDetail ?? "播放器启动输出失败");
                    return;
                }

                _consecutiveFailures = 0;
                _historyService.OnTrackStarted(song);

                // 下一首预加载由 OnPlaybackTimerTick 在剩余时间进入 PreloadWindowSec（18s）时按需触发，
                // 避免歌曲刚开播就过早申请并闲置下一首远程流导致签名过期或连接断流。
            }
            else
            {
                HandlePlayError(
                    song,
                    requestVersion,
                    "获取到 URL 但播放失败",
                    _player.LastErrorDetail ?? "播放器未提供错误详情");
            }
        }
        catch (OperationCanceledException) when (!change.IsCurrent)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "播放出错");
            if (change.IsCurrent)
                StopAndReset();
        }
        finally
        {
            _playSongLock.Release();
        }
    }

    private bool IsCurrentPlayRequest(int version) =>
        version == Volatile.Read(ref _playRequestVersion) && Volatile.Read(ref _disposeState) == 0;

    // 在发布 CTS 前取出令牌，避免快速切歌/退出释放 CTS 后再访问 Token。
    private CancellationToken BeginLoad(int version)
    {
        CancelAndDisposeLoadCancellation();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        Volatile.Write(ref _loadCancellation, cts);
        if (!IsCurrentPlayRequest(version))
        {
            CancelAndDisposeLoadCancellation();
            token.ThrowIfCancellationRequested();
        }
        return token;
    }

    private void ConfigureLoadedTrack(SongItem song, PlaybackSourceResult source, string quality,
        int version, CancellationToken token, double? resumePosition = null, bool recovering = false)
    {
        SetActiveTrack(source.IsLocal, source.Source, quality, recovering);
        var activeSource = _player.ActiveSource ?? source.Source!;
        var hasCachedGain = _audioEffectsService.TryGetCachedNormalizationGain(activeSource, source.IsLocal, out var gain);
        _player.SetActiveNormalizationGain(gain);
        _player.SetVolume(MusicVolume);
        TotalDurationSeconds = song.DurationSeconds > 0 ? song.DurationSeconds : _player.GetDuration().TotalSeconds;
        if (resumePosition is { } position)
        {
            var safePosition = double.IsFinite(position)
                ? Math.Clamp(position, 0, Math.Max(TotalDurationSeconds - 0.25, 0))
                : 0;
            _player.SetPosition(TimeSpan.FromSeconds(safePosition));
            SetCurrentPositionSilently(safePosition);
            SyncCurrentLyricFromPosition(safePosition * 1000, preserveExistingText: true);
        }

        if (!hasCachedGain && !_player.IsActiveLiveStream)
            _ = ApplyActiveNormalizationInBackgroundAsync(version, activeSource, source.IsLocal, song.DurationSeconds, token);
    }

    private bool TryStartPreparedPlayback(PlaybackTriggerSource source)
    {
        if (!_player.Play())
        {
            PausePlayback(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
            return false;
        }

        _playbackGuard.OnPlaybackStarted(source);
        ResetPlaybackWatchdog();
        IsBuffering = false;
        IsPlayingAudio = true;
        ApplyPlaybackTimerInterval(ResolveCurrentPlaybackTickPolicy().Interval);
        _playbackTimer.Start();
        return true;
    }

    private async Task ApplyActiveNormalizationInBackgroundAsync(
        int requestVersion,
        string source,
        bool isLocal,
        double durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var gain = await _audioEffectsService.ResolveNormalizationGainAsync(
                source,
                isLocal,
                durationSeconds,
                cancellationToken);
            if (requestVersion != _playRequestVersion || cancellationToken.IsCancellationRequested ||
                !_audioEffectsService.IsVolumeNormalizationEnabled ||
                !string.Equals(source, _player.ActiveSource, StringComparison.Ordinal))
                return;

            _player.SetActiveNormalizationGain(gain);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "后台应用当前歌曲音量平衡失败");
        }
    }

    private void CancelAndDisposeLoadCancellation()
    {
        CancelPendingResume();
        var cts = Interlocked.Exchange(ref _loadCancellation, null);
        if (cts == null) return;

        try
        {
            cts.Cancel();
            _playbackCoordinator.InvalidatePendingLoads();
        }
        catch (ObjectDisposedException)
        {
            // 已被其他路径释放时忽略，保证退出流程稳定
        }

        cts.Dispose();
    }

    private void CancelAndDisposeDelayedVisualSwitchCancellation()
    {
        _isDelayingVisualSwitch = false;
        var cts = Interlocked.Exchange(ref _delayedVisualSwitchCancellation, null);
        if (cts == null) return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private void CancelAndDisposeTransitionCancellation()
    {
        var cts = Interlocked.Exchange(ref _transitionWorkCancellation, null);
        if (cts == null) return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private void HandlePlayError(SongItem song, int requestVersion, string failureStage, string detail)
    {
        _consecutiveFailures++;
        _logger.LogWarning(
            "{FailureStage} ({ConsecutiveFailures}/{MaxConsecutiveFailures}): {SongName}. Detail={Detail}",
            failureStage,
            _consecutiveFailures,
            MaxConsecutiveFailures,
            song.Name,
            detail);
        _toastManager.CreateToast()
            .OfType(NotificationType.Warning)
            .WithTitle(failureStage)
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .WithContent($"{song.Name}")
            .Queue();
        var retry = new TrackChange(this);
        Dispatcher.UIThread.Post(() =>
        {
            using var change = retry;
            if (!IsCurrentPlayRequest(requestVersion))
                return;

            var currentIndex = PlaybackQueue.IndexOf(song);
            if (currentIndex >= 0)
            {
                PlaybackQueue.RemoveAt(currentIndex);
                _logger.LogInformation("已从队列中移除失败歌曲: {SongName}", song.Name);
            }
            if (PlaybackQueue.Count > 0)
            {
                _ = PlayNextAsync(PlaybackTriggerSource.AutoAdvance);
            }
            else
            {
                StopAndReset();
                _toastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("播放失败")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .WithContent("队列中没有可播放的歌曲")
                    .Queue();
            }
        });
    }

    private static string GetPlaybackSourceFailureDetail(PlaybackSourceFailureReason reason)
    {
        return reason switch
        {
            PlaybackSourceFailureReason.Unavailable => "播放地址接口返回不可用",
            PlaybackSourceFailureReason.EmptyUrl => "播放地址接口未返回有效 URL",
            PlaybackSourceFailureReason.LoginRequired => "需要登录后才能获取播放地址",
            _ => $"未知音源解析错误: {reason}"
        };
    }

    private void ShowPlaybackSourceFailure(PlaybackSourceFailureReason reason)
    {
        if (reason != PlaybackSourceFailureReason.LoginRequired)
            return;

        _toastManager.CreateToast()
            .OfType(NotificationType.Warning)
            .WithTitle("请先登录")
            .WithContent("登录后才能播放音乐")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    async Task IPlaybackCommands.PlayAsync(
        SongItem song,
        IReadOnlyList<SongItem>? context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contextList = context as IList<SongItem>
                          ?? context?.AsValueEnumerable().ToList();
        await PlaySongAsync(song, contextList);
    }

    void IPlaybackCommands.TogglePlayPause() => TogglePlayPause();

    async Task IPlaybackCommands.PlayPreviousAsync(
        bool preservePlaybackState,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (preservePlaybackState)
            await ChangeTrackPreservingPlaybackStateAsync(playNext: false);
        else
            await PlayPrevious();
    }

    async Task IPlaybackCommands.PlayNextAsync(
        bool preservePlaybackState,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (preservePlaybackState)
            await ChangeTrackPreservingPlaybackStateAsync(playNext: true);
        else
            await PlayNext();
    }

    void IPlaybackCommands.Stop() => StopAndReset();

    void IPlaybackCommands.AddToNext(SongItem song)
    {
        if (!AddSongToPersonalFmNext(song) && song == CurrentPlayingSong)
        {
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("添加失败")
                .WithContent("当前正在播放的歌曲不能添加到下一首")
                .Dismiss()
                .After(TimeSpan.FromSeconds(3))
                .Dismiss()
                .ByClicking()
                .Queue();
            return;
        }

        _queueManager.AddToNext(song, CurrentPlayingSong);
    }

    private static TimeSpan GetAudioLoadTimeout(bool isLocal)
    {
        return isLocal ? LocalAudioLoadTimeout : RemoteAudioLoadTimeout;
    }

}
