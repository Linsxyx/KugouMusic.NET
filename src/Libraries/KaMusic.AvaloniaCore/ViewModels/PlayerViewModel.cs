using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using AvaloniaLyrics;
using CommunityToolkit.Mvvm.ComponentModel;
using KaMusic.Core.Playback;
using KuGou.Net.Abstractions;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel : ViewModelBase, IPlaybackCommands, IDisposable
{
    private const float VolumeStep = 0.05f;
    private static readonly string[] PlaybackSpeedOptionLabels = ["0.5x", "0.75x", "1x", "1.25x", "1.5x", "2x"];

    private TimeSpan SeamlessVisualSwitchDelay => PreserveOutro
        ? TimeSpan.FromMilliseconds(175)
        : TimeSpan.FromSeconds(2);

    private readonly PlaybackEngine _engine;
    private readonly FavoritePlaylistService _favoriteService;
    private readonly ILogger<PlayerViewModel> _logger;
    private readonly LyricsService _lyricsService;
    private readonly PersonalFmService _personalFmService;
    private readonly DispatcherTimer _playbackTimer;
    private readonly ISystemMediaSessionService _systemMediaSessionService;
    private readonly PlaybackVisualizerService _visualizerService;
    private readonly PlaybackQueueManager _queueManager;
    private readonly IKugouToastManager _toastManager;

    private readonly Lock _visualizerEventLock = new();
    private Action? _visualizerUpdatedHandlers;
    private int _visualizerSubscriberCount;
    private bool? _explicitVisualizerConsumerActive;

    private bool _isAppInBackground;
    private bool _isScreenInteractive = true;
    private bool _hasActiveFloatingLyrics;
    private bool _hasBackgroundLineLyricConsumer;
    private bool _hasBackgroundInterpolatedLyricConsumer;
    private bool _isTrayPlaybackPanelActive;
    private double _lastKnownPositionSeconds;
    private CancellationTokenSource? _queueCacheSaveCancellation;
    private CancellationTokenSource? _delayedVisualSwitchCancellation;
    private bool _isDelayingVisualSwitch;
    private int _lyricsLoadVersion;
    private bool _isRestoringCachedQueue;
    private bool _isSyncingFromEngine;
    private bool _preserveLyricsOnNextStop;
    private int _disposeState;
    private enum PositionUpdateSource { User, Sync, Timer }
    private PositionUpdateSource _positionUpdateSource;
    private bool _isSyncingQualitySelection;
    private bool _isSyncingPlaybackSpeedSelection;
    private float _memorizedVolume;

    internal PlaybackEngine Engine => _engine;
    internal PlaybackWatchdog Watchdog => _engine.Watchdog;
    internal RemoteSourceRecoveryState RemoteRecovery => _engine.RemoteRecovery;
    internal PlaybackGuard Guard => _engine.Guard;

    [ObservableProperty]
    public partial SongItem? DisplayedPlayingSong { get; set; }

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

    [ObservableProperty]
    public partial bool IsSeamlessTransitionEnabled { get; set; }

    public bool PreserveOutro { get; private set; }

    [ObservableProperty]
    public partial bool IsSwitchingQuality { get; set; }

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

    public bool IsMuted => MusicVolume == 0;

    public void ToggleMute(bool? isMute = null)
    {
        isMute ??= !IsMuted;
        if (isMute is true)
        {
            if (MusicVolume != 0)
                _memorizedVolume = MusicVolume;
            MusicVolume = 0;
        }
        else
        {
            MusicVolume = _memorizedVolume;
        }
    }

    [ObservableProperty]
    public partial string? PreparedNextCover { get; set; }

    [ObservableProperty]
    public partial string PlaybackSpeedSelection { get; set; } = "1x";

    [ObservableProperty]
    public partial string QualitySelection { get; set; } = AudioQuality.Default;

    [ObservableProperty]
    public partial double TotalDurationSeconds { get; set; }

    public PlayerViewModel(
        PlaybackEngine engine,
        IKugouToastManager toastManager,
        ILogger<PlayerViewModel> logger,
        PlaybackQueueManager queueManager,
        LyricsService lyricsService,
        FavoritePlaylistService favoriteService,
        PersonalFmService personalFmService,
        PlaybackVisualizerService visualizerService,
        ISystemMediaSessionService systemMediaSessionService,
        KaMusic.Core.Lyrics.LyricOffsetStore? lyricOffsets = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _toastManager = toastManager ?? throw new ArgumentNullException(nameof(toastManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _queueManager = queueManager ?? throw new ArgumentNullException(nameof(queueManager));
        _lyricsService = lyricsService ?? throw new ArgumentNullException(nameof(lyricsService));
        _favoriteService = favoriteService ?? throw new ArgumentNullException(nameof(favoriteService));
        _personalFmService = personalFmService ?? throw new ArgumentNullException(nameof(personalFmService));
        _visualizerService = visualizerService ?? throw new ArgumentNullException(nameof(visualizerService));
        _systemMediaSessionService = systemMediaSessionService ?? throw new ArgumentNullException(nameof(systemMediaSessionService));
        _lyricOffsets = lyricOffsets ?? new KaMusic.Core.Lyrics.LyricOffsetStore();

        _queueManager.BindEngine(_engine);
        _engine.SetHostHooks(new PlaybackHostHooks(
            PrepareForPlaybackAsync: ct => _systemMediaSessionService.PrepareForPlaybackAsync(ct),
            TryPrepareForPlaybackSync: () => _systemMediaSessionService.TryPrepareForPlaybackSync(),
            DispatchCallback: static action =>
            {
                if (Application.Current is not null)
                    Dispatcher.UIThread.Post(action);
                else
                    _ = Task.Run(action);
            }));

        SubscribeEngineEvents();

        MusicQuality = SettingsManager.Settings.MusicQuality;
        PlaybackSpeed = Math.Clamp(SettingsManager.Settings.PlaybackSpeed, 0.5f, 2.0f);
        IsSeamlessTransitionEnabled = SettingsManager.Settings.EnableSeamlessTransition;
        PreserveOutro = SettingsManager.Settings.PreserveOutro;
        IsNowPlayingVisualizerEnabled = SettingsManager.Settings.EnableNowPlayingVisualizer;
        MusicVolume = Math.Clamp(SettingsManager.Settings.MusicVolume, 0f, 1f);
        QualitySelection = MusicQuality;
        PlaybackSpeedSelection = FormatPlaybackSpeedSelection(PlaybackSpeed);

        _engine.SetQualityPreference(MusicQuality);
        _engine.SetPlaybackSpeed(PlaybackSpeed);
        _engine.SetSeamlessTransitionEnabled(IsSeamlessTransitionEnabled);
        _engine.SetPreserveOutro(PreserveOutro);
        _engine.SetVolume(MusicVolume);
        _engine.SetChannelMode(SettingsManager.Settings.AudioChannelMode);
        _engine.SetPauseOnOutputDeviceDisconnect(SettingsManager.Settings.PauseOnOutputDeviceDisconnect);
        UpdateAudioEffects(SettingsManager.Settings.EQPreset, SettingsManager.Settings.EnableSurround);
        _engine.AudioEffects.Initialize(SettingsManager.Settings.EnableVolumeNormalization);
        InitializeP1Features();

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

    /// <summary>
    ///     当前是否存在活跃的可视化频谱消费者。默认 <c>false</c>，当可视化控件挂载订阅或宿主调用
    ///     <see cref="SetVisualizerConsumerActive" /> 时切换，避免最小化/后台窗口空跑 62.5Hz FFT2048。
    /// </summary>
    public bool HasVisualizerConsumer =>
        _explicitVisualizerConsumerActive ?? Volatile.Read(ref _visualizerSubscriberCount) > 0;

    public event Action? VisualizerUpdated
    {
        add
        {
            if (value == null)
                return;

            lock (_visualizerEventLock)
            {
                var before = _visualizerUpdatedHandlers?.GetInvocationList().Length ?? 0;
                _visualizerUpdatedHandlers += value;
                var after = _visualizerUpdatedHandlers?.GetInvocationList().Length ?? 0;
                Volatile.Write(ref _visualizerSubscriberCount, after);
                if (before == 0 && after > 0)
                    _visualizerService.Updated += OnVisualizerServiceUpdated;
            }
        }
        remove
        {
            if (value == null)
                return;

            lock (_visualizerEventLock)
            {
                var before = _visualizerUpdatedHandlers?.GetInvocationList().Length ?? 0;
                _visualizerUpdatedHandlers -= value;
                var after = _visualizerUpdatedHandlers?.GetInvocationList().Length ?? 0;
                Volatile.Write(ref _visualizerSubscriberCount, after);
                if (before > 0 && after == 0)
                    _visualizerService.Updated -= OnVisualizerServiceUpdated;
            }
        }
    }

    public string[] QualityOptions { get; } = AudioQuality.Ordered.AsValueEnumerable().ToArray();
    public string[] PlaybackSpeedOptions { get; } = PlaybackSpeedOptionLabels;
    public int DisplayPlaybackQueueCount => DisplayPlaybackQueue.Count;
    public bool HasDisplayPlaybackQueue => DisplayPlaybackQueue.Count > 0;
    public int CurrentWholeSeconds => (int)CurrentPositionSeconds;
    public TimeSpan CurrentPosition => TimeSpan.FromSeconds(CurrentPositionSeconds);
    public TimeSpan EffectiveLyricPosition =>
        TimeSpan.FromMilliseconds(KaMusic.Core.Lyrics.LyricClock.ApplyOffset(CurrentPositionSeconds * 1000.0, EffectiveLyricOffsetMs));
    public double EffectiveLyricPositionSeconds => EffectiveLyricPosition.TotalSeconds;

    public bool IsRepeatOneMode => _engine.IsRepeatOneMode;
    public bool IsShuffleMode => _engine.IsShuffleMode;
    public bool IsBackgroundSuspended => _isAppInBackground || !_isScreenInteractive;
    public double CurrentPlaybackPositionSeconds => IsBackgroundSuspended ? _lastKnownPositionSeconds : CurrentPositionSeconds;
    public TimeSpan FloatingLyricPosition =>
        TimeSpan.FromMilliseconds(KaMusic.Core.Lyrics.LyricClock.ApplyOffset(CurrentPlaybackPositionSeconds * 1000.0, EffectiveLyricOffsetMs));

    public void FlushListeningHistory() => _engine.FlushListeningHistory();

    public void ChangeVolume(float delta) => MusicVolume = Math.Clamp(MusicVolume + delta, 0f, 1f);

    public void IncreaseVolume() => ChangeVolume(VolumeStep);

    public void DecreaseVolume() => ChangeVolume(-VolumeStep);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) == 1)
            return;

        _systemMediaSessionService.SetAudioEventHandler(null);
        DisposeP1Features();
        UnsubscribeEngineEvents();
        _engine.SetHostHooks(null);
        CancelAndDisposeLyricsLoadCancellation();
        CancelAndDisposeDelayedVisualSwitchCancellation();
        CancelAndDisposeQueueCacheSaveCancellation();
        _playbackTimer.Stop();
        _playbackTimer.Tick -= OnPlaybackTimerTick;
        _queueManager.PlaybackQueue.CollectionChanged -= OnPlaybackQueueCollectionChanged;
        _personalFmService.StateChanged -= OnPersonalFmServiceStateChanged;
        PersonalFmStateChanged -= SyncDisplayPlaybackQueue;

        lock (_visualizerEventLock)
        {
            _visualizerUpdatedHandlers = null;
            Volatile.Write(ref _visualizerSubscriberCount, 0);
            _visualizerService.Updated -= OnVisualizerServiceUpdated;
        }

        _queueManager.UnbindEngine();
        _engine.Dispose();
        _lyricsService.Clear();
        GC.SuppressFinalize(this);
    }

    public async Task PlaySongAsync(
        SongItem? song,
        IList<SongItem>? contextList = null,
        bool preservePersonalFmSession = false,
        PlaybackTriggerSource triggerSource = PlaybackTriggerSource.User)
    {
        if (song == null || Volatile.Read(ref _disposeState) != 0)
            return;

        CancelAndDisposeDelayedVisualSwitchCancellation();

        if (ReferenceEquals(contextList, PlaybackQueue))
            contextList = null;

        PlaybackQueueEntry selectedEntry;
        IReadOnlyList<PlaybackQueueEntry>? contextEntries = null;
        if (contextList is { Count: > 0 })
        {
            contextEntries = _queueManager.BuildEntriesForContext(contextList, song, out selectedEntry);
        }
        else
        {
            selectedEntry = _queueManager.TryFindExistingEntry(song) ?? _queueManager.GetOrCreateEntry(song);
        }

        await _engine.PlayEntryAsync(selectedEntry, contextEntries, preservePersonalFmSession, triggerSource);
    }

    private void SubscribeEngineEvents()
    {
        _engine.TrackTransitioned += OnEngineTrackTransitioned;
        _engine.PlaybackStateChanged += OnEnginePlaybackStateChanged;
        _engine.PlaybackStopped += OnEnginePlaybackStopped;
        _engine.PauseReasonChanged += OnEnginePauseReasonChanged;
        _engine.BufferingChanged += OnEngineBufferingChanged;
        _engine.QualityChanged += OnEngineQualityChanged;
        _engine.QualitySwitchingChanged += OnEngineQualitySwitchingChanged;
        _engine.PreparedNextChanged += OnEnginePreparedNextChanged;
        _engine.PositionAdjusted += OnEnginePositionAdjusted;
        _engine.Diagnostic += OnEngineDiagnostic;
    }

    private void UnsubscribeEngineEvents()
    {
        _engine.TrackTransitioned -= OnEngineTrackTransitioned;
        _engine.PlaybackStateChanged -= OnEnginePlaybackStateChanged;
        _engine.PlaybackStopped -= OnEnginePlaybackStopped;
        _engine.PauseReasonChanged -= OnEnginePauseReasonChanged;
        _engine.BufferingChanged -= OnEngineBufferingChanged;
        _engine.QualityChanged -= OnEngineQualityChanged;
        _engine.QualitySwitchingChanged -= OnEngineQualitySwitchingChanged;
        _engine.PreparedNextChanged -= OnEnginePreparedNextChanged;
        _engine.PositionAdjusted -= OnEnginePositionAdjusted;
        _engine.Diagnostic -= OnEngineDiagnostic;
    }

    private void OnVisualizerServiceUpdated() => _visualizerUpdatedHandlers?.Invoke();

    private void OnEngineTrackTransitioned(PlaybackTrackTransition e) => RunIfActiveOnUiThread(() =>
    {
        var song = e.CurrentEntry != null ? _queueManager.ResolveSong(e.CurrentEntry) : null;
        if (e.Kind == PlaybackTrackTransitionKind.MetadataUpdated)
            return;

        switch (e.Kind)
        {
            case PlaybackTrackTransitionKind.Play:
                CancelAndDisposeDelayedVisualSwitchCancellation();
                ApplyCurrentSongProjection(song);
                if (song != null)
                {
                    TotalDurationSeconds = _engine.TotalDurationSeconds > 0
                        ? _engine.TotalDurationSeconds
                        : song.DurationSeconds;
                    // 单曲循环时属性值不变，也要先通知系统媒体会话进入切歌宽限期。
                    if (IsPlayingAudio && ReferenceEquals(DisplayedPlayingSong, song))
                        _ = _systemMediaSessionService.UpdateSongAsync(song);
                    else
                        DisplayedPlayingSong = song;

                    StartLyricsLoad(song, e.IsLocal);
                }
                else
                {
                    DisplayedPlayingSong = null;
                }

                break;

            case PlaybackTrackTransitionKind.AutoCrossfade:
                ApplyCurrentSongProjection(song);
                ClearLyricsForPendingSongSwitch();
                IsDraggingProgress = false;
                SetCurrentPositionSilently(0);
                TotalDurationSeconds = _engine.TotalDurationSeconds > 0
                    ? _engine.TotalDurationSeconds
                    : song?.DurationSeconds ?? 0;
                if (song != null)
                    BeginDelayedVisualSwitch(song, e.IsLocal);
                break;

            case PlaybackTrackTransitionKind.Restored:
                CancelAndDisposeDelayedVisualSwitchCancellation();
                ApplyCurrentSongProjection(song);
                DisplayedPlayingSong = song;
                TotalDurationSeconds = _engine.TotalDurationSeconds > 0
                    ? _engine.TotalDurationSeconds
                    : song?.DurationSeconds ?? 0;
                SetCurrentPositionSilently(_engine.CurrentPositionSeconds);
                SetPlayingAudioFromEngine(false);
                SyncDisplayPlaybackQueue();
                if (song != null)
                    StartLyricsLoad(song, song.IsLocalFile);
                break;
        }
    });

    private void ApplyCurrentSongProjection(SongItem? song)
    {
        _isSyncingFromEngine = true;
        try
        {
            if (CurrentPlayingSong != null && !ReferenceEquals(CurrentPlayingSong, song))
                CurrentPlayingSong.IsPlaying = false;

            CurrentPlayingSong = song;
            if (CurrentPlayingSong != null)
                CurrentPlayingSong.IsPlaying = true;

            IsLiked = song != null && _favoriteService.IsLiked(song.Hash);
        }
        finally
        {
            _isSyncingFromEngine = false;
        }
    }

    private void OnEnginePlaybackStateChanged(bool isPlaying) => RunIfActiveOnUiThread(() =>
    {
        if (isPlaying && _engine.TotalDurationSeconds > 0)
            TotalDurationSeconds = _engine.TotalDurationSeconds;

        SetPlayingAudioFromEngine(isPlaying);
        if (isPlaying)
        {
            ApplyPlaybackTimerInterval(ResolveCurrentPlaybackTickPolicy().Interval);
            StartPlaybackTimerIfAvailable();
        }
        else
        {
            _playbackTimer.Stop();
            ResetVisualizerBars();
        }
    });

    private void SetPlayingAudioFromEngine(bool isPlaying)
    {
        _isSyncingFromEngine = true;
        try
        {
            IsPlayingAudio = isPlaying;
        }
        finally
        {
            _isSyncingFromEngine = false;
        }
    }

    private void OnEnginePlaybackStopped(bool switchingTrack) => RunIfActiveOnUiThread(() =>
    {
        IsBuffering = false;
        IsDraggingProgress = false;
        _playbackTimer.Stop();
        SetCurrentPositionSilently(0);
        ResetVisualizerBars();

        if (switchingTrack)
            return;

        var preserveLyrics = _preserveLyricsOnNextStop;
        _preserveLyricsOnNextStop = false;
        var hadDelayedVisualSwitch = _isDelayingVisualSwitch;
        CancelAndDisposeDelayedVisualSwitchCancellation();

        if (preserveLyrics)
        {
            SyncCurrentLyricFromPosition(0);
            if (hadDelayedVisualSwitch)
                CompleteNowPlayingLyricsTransition();
        }
        else
        {
            _onlineLyricsPending = false;
            CancelAndDisposeLyricsLoadCancellation();
            CurrentLyricLine = null;
            CurrentLyricIndex = -1;
            NextLyricLine = null;
            _lyricsService.Clear();
            Interlocked.Increment(ref _lyricsLoadVersion);
            CompleteNowPlayingLyricsTransition();
        }
    });

    private void OnEnginePauseReasonChanged(PlaybackPauseReason reason) =>
        RunIfActiveOnUiThread(() => _systemMediaSessionService.SetPauseReason(reason));

    private void OnEngineBufferingChanged(bool isBuffering) =>
        RunIfActiveOnUiThread(() => IsBuffering = isBuffering);

    private void OnEngineQualityChanged(string quality) => RunIfActiveOnUiThread(() =>
    {
        _isSyncingFromEngine = true;
        try
        {
            MusicQuality = quality;
        }
        finally
        {
            _isSyncingFromEngine = false;
        }
    });

    private void OnEngineQualitySwitchingChanged(bool isSwitching) => RunIfActiveOnUiThread(() =>
    {
        IsSwitchingQuality = isSwitching;
        if (!isSwitching)
            RevertQualitySelectionToCurrentQuality();
    });

    private void OnEnginePositionAdjusted(double seconds) => RunIfActiveOnUiThread(() =>
    {
        if (_engine.TotalDurationSeconds > 0)
            TotalDurationSeconds = _engine.TotalDurationSeconds;

        SetCurrentPositionSilently(seconds);
        if (!_isDelayingVisualSwitch)
            SyncCurrentLyricFromPosition(seconds * 1000, preserveExistingText: true);
    });

    private void OnEngineDiagnostic(PlaybackDiagnosticEvent diagnostic) => RunIfActiveOnUiThread(() =>
    {
        var notificationType = diagnostic.Severity switch
        {
            PlaybackDiagnosticSeverity.Error => NotificationType.Error,
            PlaybackDiagnosticSeverity.Warning => NotificationType.Warning,
            _ => NotificationType.Information
        };

        var toast = _toastManager.CreateToast()
            .OfType(notificationType)
            .WithTitle(diagnostic.Title)
            .WithContent(diagnostic.Message)
            .Dismiss().After(TimeSpan.FromSeconds(3));

        if (diagnostic.Kind == PlaybackDiagnosticKind.LoginRequired)
            toast = toast.Dismiss().ByClicking();

        toast.Queue();
    });

    private void StartPlaybackTimerIfAvailable()
    {
        if (Application.Current is not null)
            _playbackTimer.Start();
    }

    private void RunIfActiveOnUiThread(Action action)
    {
        RunOnUiThread(() =>
        {
            if (Volatile.Read(ref _disposeState) == 0)
                action();
        });
    }

    private static void RunOnUiThread(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private void CancelAndDisposeDelayedVisualSwitchCancellation()
    {
        _isDelayingVisualSwitch = false;
        var cts = Interlocked.Exchange(ref _delayedVisualSwitchCancellation, null);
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

    void IPlaybackCommands.Stop() => _engine.Stop();

    void IPlaybackCommands.AddToNext(SongItem song)
    {
        if (!IsPersonalFmSessionActive && ReferenceEquals(song, CurrentPlayingSong))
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

        if (IsPersonalFmSessionActive)
            song.PlaybackSource = SongPlaybackSource.PersonalFm;

        var entry = _queueManager.TryFindExistingEntry(song) ?? _queueManager.GetOrCreateEntry(song);
        _engine.AddEntryToNext(entry);
    }
}
