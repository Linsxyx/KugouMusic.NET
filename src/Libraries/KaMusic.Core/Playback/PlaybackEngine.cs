using System.Diagnostics;
using KaMusic.Core.Contracts;
using KaMusic.Core.History;
using KaMusic.Core.Radio;
using KuGou.Net.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;

namespace KaMusic.Core.Playback;

/// <summary>
///     <see cref="PlaybackEngine" /> 行为配置：支持桌面/移动 GUI 宿主与 CLI 非阻塞主循环等不同策略。
/// </summary>
public sealed record PlaybackEngineOptions
{
    public bool AutoAdvanceOnFailure { get; init; } = true;
    public bool RemoveOnFailure { get; init; } = true;
    public bool SetupQueueBeforeResolve { get; init; }
    public bool ReplaceQueueIfMissingWithoutContext { get; init; }
    public bool NonBlockingStopAndReset { get; init; }
    public bool SyncPersonalFmIntoQueue { get; init; }
    public bool AllowSeamlessTransitionInRepeatOne { get; init; }
    public bool CaptureSynchronizationContext { get; init; }
    public TimeSpan LocalLoadTimeout { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan RemoteLoadTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public Func<Track, bool>? RequiresAuth { get; init; }
    public Func<bool>? IsAuthenticated { get; init; }

    /// <summary>
    ///     桌面与移动端 GUI 宿主的统一默认配置。
    /// </summary>
    public static PlaybackEngineOptions CreateGuiDefault() => new()
    {
        AutoAdvanceOnFailure = true,
        RemoveOnFailure = true,
        SetupQueueBeforeResolve = false,
        ReplaceQueueIfMissingWithoutContext = false,
        NonBlockingStopAndReset = false,
        SyncPersonalFmIntoQueue = true,
        AllowSeamlessTransitionInRepeatOne = true,
        CaptureSynchronizationContext = true,
        LocalLoadTimeout = TimeSpan.FromSeconds(12),
        RemoteLoadTimeout = TimeSpan.FromSeconds(60)
    };
}

/// <summary>
///     零 UI 依赖的宿主钩子：允许桌面/移动宿主接入系统音频焦点与主线程派发，CLI 可保持为空。
/// </summary>
public sealed record PlaybackHostHooks(
    Func<CancellationToken, Task<bool>>? PrepareForPlaybackAsync = null,
    Func<bool>? TryPrepareForPlaybackSync = null,
    Action<Action>? DispatchCallback = null);

public enum PlaybackTrackTransitionKind
{
    Play,
    AutoCrossfade,
    Restored,
    MetadataUpdated
}

public sealed record PlaybackTrackTransition(
    PlaybackQueueEntry? PreviousEntry,
    PlaybackQueueEntry? CurrentEntry,
    PlaybackTrackTransitionKind Kind,
    bool IsLocal,
    string? Source = null);

public enum PlaybackDiagnosticSeverity
{
    Info,
    Warning,
    Error
}

public enum PlaybackDiagnosticKind
{
    LoginRequired,
    SourceUnavailable,
    LoadFailed,
    StartFailed,
    CircuitBreakerTripped,
    QueueExhausted,
    QualitySwitchFailed,
    PersonalFmUnavailable,
    OutputRouteRecoveryFailed
}

public sealed record PlaybackDiagnosticEvent(
    PlaybackDiagnosticKind Kind,
    PlaybackDiagnosticSeverity Severity,
    string Title,
    string Message,
    Track? Track = null,
    PlaybackSourceFailureReason? FailureReason = null);

public readonly record struct PlaybackOutputBackendSwitchResult(bool Changed, string? Error)
{
    public static PlaybackOutputBackendSwitchResult Unchanged => new(false, null);
    public static PlaybackOutputBackendSwitchResult Succeeded => new(true, null);
    public static PlaybackOutputBackendSwitchResult Failed(string error) => new(false, error);
}

public sealed record PlaybackOutputRouteChange(
    bool IsBackendSwitch,
    int? OutputDeviceId = null);

public readonly record struct PlaybackTickResult(
    bool Processed,
    bool IsStopped,
    bool IsBuffering,
    double PositionSeconds,
    double TotalDurationSeconds,
    bool NeedsTransitionPreload,
    bool NeedsTransitionSamples,
    bool AutoCrossfadeTriggered);

/// <summary>
///     播放引擎队列与播放上下文快照（供安全清空队列后一键撤回恢复）。
/// </summary>
public sealed record PlaybackEngineQueueSnapshot(
    PlaybackQueueSnapshot QueueSnapshot,
    Guid? CurrentEntryId,
    double PositionSeconds,
    bool WasPlaying,
    bool WasPersonalFmQueue)
{
    public bool IsEmpty => QueueSnapshot.IsEmpty;
}

/// <summary>
///     单通道播放引擎（基于 <see cref="Track" /> 与 <see cref="PlaybackQueueEntry" />）：
///     统一编排队列、音源解析与降档恢复、无缝过渡、串行 Seek、停滞看门狗、输出路由切换、听歌历史与私人 FM。
/// </summary>
public sealed class PlaybackEngine : IDisposable
{
    public const int MaxConsecutiveFailures = 5;

    private IPlaybackCoordinator _coordinator;
    private readonly DualTrackAudioPlayer _player;
    private ITrackSourceRecoveryService _sourceRecovery;
    private readonly PlaybackQueue _queue;
    private readonly PlaybackQueueCacheStore? _queueCacheStore;
    private readonly PlaybackHistoryService? _historyService;
    private readonly PersonalFmEngine? _personalFm;
    private readonly PlaybackAudioEffectsController _audioEffects;
    private readonly SeamlessTransitionController<PlaybackQueueEntry> _transitionController;
    private readonly PlaybackGuard _playbackGuard = new();
    private readonly PlaybackWatchdog _watchdog;
    private readonly SeekScheduler _seekScheduler;
    private readonly RemoteSourceRecoveryState _remoteRecovery = new();
    private readonly PlaybackEngineOptions _options;
    private ILogger<PlaybackEngine> _logger;
    private readonly SemaphoreSlim _playLock = new(1, 1);

    private PlaybackHostHooks? _hostHooks;
    private CancellationTokenSource? _loadCancellation;
    private CancellationTokenSource? _resumeCancellation;
    private long _transitionCleanupSequence;
    private int _playRequestVersion;
    private readonly Func<int> _getPlayRequestVersion;
    private int _consecutiveFailures;
    private int _pendingTrackChanges;
    private int _isWatchdogRecovering;
    private int _disposeState;
    private volatile PlaybackEndState _playbackEnd;
    private bool _resumeLoadedOutputTrack;

    private PlaybackQueueEntry? _currentEntry;
    private bool _isPersonalFmQueue;
    private bool _isPlaying;
    private bool _isBuffering;
    private bool _isSwitchingQuality;
    private double _currentPositionSeconds;
    private double _totalDurationSeconds;
    private float _volume = 0.8f;
    private float _playbackSpeed = 1.0f;
    private string _musicQuality = AudioQuality.Default;
    private bool _isSeamlessTransitionEnabled = true;
    private bool _preserveOutro;

    private enum PlaybackEndState { None, Posted, Advancing }

    public PlaybackEngine(
        IPlaybackCoordinator coordinator,
        ITrackSourceRecoveryService sourceRecovery,
        PlaybackQueueCacheStore? queueCacheStore,
        PlaybackHistoryService? historyService,
        PersonalFmEngine? personalFm,
        ITransitionAnalysisService? transitionAnalysisService = null,
        PlaybackWatchdog? watchdog = null,
        PlaybackQueue? queue = null,
        PlaybackEngineOptions? options = null,
        ILogger<PlaybackEngine>? logger = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _getPlayRequestVersion = () => PlayRequestVersion;
        _player = coordinator.Player;
        _sourceRecovery = sourceRecovery ?? throw new ArgumentNullException(nameof(sourceRecovery));
        _queueCacheStore = queueCacheStore;
        _historyService = historyService;
        _personalFm = personalFm;
        _queue = queue ?? new PlaybackQueue();
        _watchdog = watchdog ?? new PlaybackWatchdog();
        _options = options ?? new PlaybackEngineOptions();
        _logger = logger ?? NullLogger<PlaybackEngine>.Instance;

        _audioEffects = new PlaybackAudioEffectsController(_coordinator);
        _transitionController = new SeamlessTransitionController<PlaybackQueueEntry>(
            () => _coordinator,
            _audioEffects,
            transitionAnalysisService ?? new ManagedBassTransitionAnalysisService(),
            static entry => entry.Track,
            (entry, ct) => ResolveSourceAsync(entry.Track, _musicQuality, ct),
            GetAudioLoadTimeout,
            _logger);
        _seekScheduler = new SeekScheduler(
            ApplySeekTarget,
            _getPlayRequestVersion,
            _logger);

        _queue.Changed += OnQueueCoreChanged;
        _transitionController.PreparedNextChanged += OnPreparedNextEntryChanged;
        _player.PlaybackEnded += OnPlaybackEnded;
        _player.OutputDeviceDisconnectedPaused += OnOutputDeviceDisconnectedPaused;
        if (_personalFm != null)
            _personalFm.StateChanged += OnPersonalFmStateChanged;
    }

    public event Action<Track?>? TrackChanged;
    public event Action<PlaybackQueueEntry?>? EntryChanged;
    public event Action<PlaybackTrackTransition>? TrackTransitioned;
    public event Action<PlaybackQueueEntry>? TrackStarted;
    public event Action? TrackCompleted;
    public event Action<bool>? PlaybackStateChanged;
    public event Action<bool>? PlaybackStopped;
    public event Action<PlaybackPauseReason>? PauseReasonChanged;
    public event Action? OutputDeviceDisconnectedPaused;
    public event Action<float>? VolumeChanged;
    public Func<bool>? ShouldPauseInsteadOfAutoAdvance { get; set; }
    public Func<bool>? ShouldSuppressAutoCrossfade { get; set; }
    public event Action<bool>? BufferingChanged;
    public event Action<string>? QualityChanged;
    public event Action<bool>? QualitySwitchingChanged;
    public event Action? QueueChanged;
    public event Action<PlaybackQueueChange>? QueueChangedDetailed;
    public event Action? PersonalFmStateChanged;
    public event Action<PlaybackQueueEntry>? LoginRequired;
    public event Action<Track, PlaybackSourceFailureReason>? SourceFailure;
    public event Action<Track, string, string>? PlaybackError;
    public event Action<PlaybackDiagnosticEvent>? Diagnostic;
    public event Action<PlaybackQueueEntry?>? PreparedNextChanged;
    public event Action<PlaybackQueueEntry?, PlaybackQueueEntry>? AutoCrossfadeCompleted;
    public event Action<PlaybackOutputRouteChange>? OutputRouteChanged;
    public event Action<double>? PositionAdjusted;
    public event Action? CircuitBreakerTripped;

    public DualTrackAudioPlayer Player => _player;
    public PlaybackQueue Queue => _queue;
    public PlaybackGuard Guard => _playbackGuard;
    public PlaybackWatchdog Watchdog => _watchdog;
    public RemoteSourceRecoveryState RemoteRecovery => _remoteRecovery;
    public PlaybackAudioEffectsController AudioEffects => _audioEffects;
    public PersonalFmEngine? PersonalFm => _personalFm;

    public PlaybackQueueEntry? CurrentEntry => _currentEntry;
    public Track? CurrentTrack => _currentEntry?.Track;
    public IReadOnlyList<PlaybackQueueEntry> QueueEntries => _queue.Entries;
    public bool IsPlaying => _isPlaying;
    public bool IsBuffering => _isBuffering;
    public bool IsSwitchingQuality => _isSwitchingQuality;
    public bool IsPendingResume => Volatile.Read(ref _resumeCancellation) != null;
    public bool HasLoadedOutputTrackToResume => _resumeLoadedOutputTrack;
    public bool HasPendingSeek => _seekScheduler.HasPending;
    public int PlayRequestVersion => Volatile.Read(ref _playRequestVersion);
    public double CurrentPositionSeconds => _currentPositionSeconds;
    public double TotalDurationSeconds => _totalDurationSeconds;
    public float Volume => _volume;
    public float PlaybackSpeed => _playbackSpeed;
    public string MusicQuality => _musicQuality;
    public bool IsSeamlessTransitionEnabled => _isSeamlessTransitionEnabled;
    public bool PreserveOutro => _preserveOutro;
    public bool IsPersonalFmActive => _personalFm is { IsActive: true };
    public bool IsPersonalFmQueue => _isPersonalFmQueue;
    public bool IsRepeatOneMode => _queue.IsRepeatOneMode;
    public bool IsShuffleMode => _queue.IsShuffleMode;
    public bool IsAdvancingOrEnded => _playbackEnd != PlaybackEndState.None;
    public IReadOnlyList<Track> DisplayQueue => _personalFm is { IsActive: true } && !_options.SyncPersonalFmIntoQueue
        ? _personalFm.GetQueueTracks()
        : _queue.Items;

    private bool CaptureContext => _options.CaptureSynchronizationContext;

    private bool IsWatchdogSuppressed =>
        _playbackEnd != PlaybackEndState.None ||
        Volatile.Read(ref _pendingTrackChanges) != 0 ||
        _isSwitchingQuality ||
        Volatile.Read(ref _disposeState) != 0;

    public void SetHostHooks(PlaybackHostHooks? hooks) => Volatile.Write(ref _hostHooks, hooks);

    public Task<bool> PlayAsync(
        Track? track,
        IReadOnlyList<Track>? context = null,
        bool preservePersonalFm = false,
        PlaybackTriggerSource triggerSource = PlaybackTriggerSource.User)
    {
        if (track == null)
            return Task.FromResult(false);

        if (context is { Count: > 0 })
        {
            var entries = new List<PlaybackQueueEntry>(context.Count);
            PlaybackQueueEntry? selected = null;
            PlaybackQueueEntry? fallbackSelected = null;
            foreach (var item in context)
            {
                var entry = PlaybackQueueEntry.Create(item);
                if (selected == null && ReferenceEquals(item, track))
                    selected = entry;
                else if (fallbackSelected == null && item.HasSameIdentity(track))
                    fallbackSelected = entry;
                entries.Add(entry);
            }

            return PlayEntryAsync(
                selected ?? fallbackSelected ?? PlaybackQueueEntry.Create(track),
                entries,
                preservePersonalFm,
                triggerSource);
        }

        return PlayEntryAsync(PlaybackQueueEntry.Create(track), null, preservePersonalFm, triggerSource);
    }

    public Task<bool> PlayEntryAsync(
        PlaybackQueueEntry? entry,
        IReadOnlyList<PlaybackQueueEntry>? context = null,
        bool preservePersonalFm = false,
        PlaybackTriggerSource triggerSource = PlaybackTriggerSource.User) =>
        PlayEntryCoreAsync(entry, context, preservePersonalFm, triggerSource, startPositionSeconds: null);

    public Task<bool> ReplaceQueueAndPlayAsync(
        PlaybackQueueEntry selectedEntry,
        IReadOnlyList<PlaybackQueueEntry> entries,
        PlaybackTriggerSource triggerSource = PlaybackTriggerSource.User)
    {
        ArgumentNullException.ThrowIfNull(selectedEntry);
        ArgumentNullException.ThrowIfNull(entries);

        if (Volatile.Read(ref _disposeState) != 0)
            return Task.FromResult(false);

        if (_personalFm is { IsActive: true })
            _personalFm.Clear();

        _isPersonalFmQueue = false;
        var activeEntry = _queue.SetupEntries(selectedEntry, entries, isPersonalFm: false);
        ResetTransitionPipeline(cancelPreparedTrack: true);
        QueueChanged?.Invoke();

        return PlayEntryAsync(activeEntry, context: null, preservePersonalFm: false, triggerSource: triggerSource);
    }

    private async Task<bool> PlayEntryCoreAsync(
        PlaybackQueueEntry? entry,
        IReadOnlyList<PlaybackQueueEntry>? context,
        bool preservePersonalFm,
        PlaybackTriggerSource triggerSource,
        double? startPositionSeconds)
    {
        if (entry == null || Volatile.Read(ref _disposeState) != 0)
            return false;

        if (IsAuthRequired(entry.Track))
        {
            LoginRequired?.Invoke(entry);
            EmitDiagnostic(
                PlaybackDiagnosticKind.LoginRequired,
                PlaybackDiagnosticSeverity.Warning,
                "请先登录",
                "登录后才能播放音乐",
                entry.Track,
                PlaybackSourceFailureReason.LoginRequired);
            return false;
        }

        if (!_playbackGuard.CanStartPlayback(triggerSource))
        {
            if (_isPlaying || _player.IsPlaying)
                Pause(PlaybackPauseReason.RouteDisconnect);
            return false;
        }

        var requestVersion = Interlocked.Increment(ref _playRequestVersion);
        CancelAndDisposeLoadCancellation();
        using var scope = new TrackChangeScope(this);

        if (!preservePersonalFm && _personalFm is { IsActive: true })
        {
            _personalFm.Clear();
            _isPersonalFmQueue = false;
        }

        await _playLock.WaitAsync().ConfigureAwait(CaptureContext);
        try
        {
            if (!IsCurrentPlayRequest(requestVersion))
                return false;

            if (_options.AutoAdvanceOnFailure && _consecutiveFailures >= MaxConsecutiveFailures)
            {
                _consecutiveFailures = 0;
                CircuitBreakerTripped?.Invoke();
                EmitDiagnostic(
                    PlaybackDiagnosticKind.CircuitBreakerTripped,
                    PlaybackDiagnosticSeverity.Error,
                    "熔断保护",
                    "连续多次失败，停止播放，建议重新登录");
                return false;
            }

            var activeEntry = entry;
            if (_options.SetupQueueBeforeResolve)
            {
                activeEntry = ApplyQueueForPlay(entry, context, preservePersonalFm);
                ResetTransitionPipelineCore(cancelPreparedTrack: false);
                _transitionController.ResetTailTelemetry();
                SetCurrentEntry(activeEntry, PlaybackTrackTransitionKind.Play, activeEntry.Track.IsLocalFile);
                _seekScheduler.Clear();

                if (_player.IsCrossfading || _player.HasPreparedTrack)
                {
                    await Task.Run(() =>
                    {
                        _player.AbortCrossfade();
                        _player.CancelPrepared();
                    }).ConfigureAwait(CaptureContext);
                }

                if (!IsCurrentPlayRequest(requestVersion))
                    return false;
            }

            var token = BeginLoad(requestVersion);
            var quality = _musicQuality;
            var sourceInfo = await ResolveSourceAsync(activeEntry.Track, quality, token).ConfigureAwait(CaptureContext);
            if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested)
                return false;

            if (!sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
            {
                SourceFailure?.Invoke(activeEntry.Track, sourceInfo.FailureReason);
                CancelAndDisposeLoadCancellation();
                if (sourceInfo.FailureReason == PlaybackSourceFailureReason.LoginRequired)
                {
                    EmitDiagnostic(
                        PlaybackDiagnosticKind.LoginRequired,
                        PlaybackDiagnosticSeverity.Warning,
                        "请先登录",
                        "登录后才能播放音乐",
                        activeEntry.Track,
                        sourceInfo.FailureReason);
                    return false;
                }

                HandlePlayFailure(
                    activeEntry,
                    requestVersion,
                    PlaybackDiagnosticKind.SourceUnavailable,
                    "获取 URL 失败",
                    GetPlaybackSourceFailureDetail(sourceInfo.FailureReason),
                    sourceInfo.FailureReason);
                return false;
            }

            var resolvedAlbumAudioId = sourceInfo.ResolvedAlbumAudioId;
            if (!_options.SetupQueueBeforeResolve)
            {
                activeEntry = ApplyQueueForPlay(activeEntry, context, preservePersonalFm);
                if (resolvedAlbumAudioId > 0 && activeEntry.Track.AlbumAudioId <= 0)
                {
                    var updatedTrack = activeEntry.Track with { AlbumAudioId = resolvedAlbumAudioId };
                    activeEntry = _queue.UpdateEntryTrack(activeEntry.Id, updatedTrack) ?? activeEntry with { Track = updatedTrack };
                }

                ResetTransitionPipelineCore(cancelPreparedTrack: false);
                _transitionController.ResetTailTelemetry();
                SetCurrentEntry(activeEntry, PlaybackTrackTransitionKind.Play, sourceInfo.IsLocal, sourceInfo.Source);
                ResetPlaybackStateForSwitch();
                await StopPlayerOnBackgroundAsync().ConfigureAwait(CaptureContext);
            }
            else if (resolvedAlbumAudioId > 0 && activeEntry.Track.AlbumAudioId <= 0)
            {
                var updatedTrack = activeEntry.Track with { AlbumAudioId = resolvedAlbumAudioId };
                activeEntry = _queue.UpdateEntryTrack(activeEntry.Id, updatedTrack) ?? activeEntry with { Track = updatedTrack };
                SetCurrentEntry(activeEntry, PlaybackTrackTransitionKind.MetadataUpdated, sourceInfo.IsLocal, sourceInfo.Source);
            }

            if (Volatile.Read(ref _disposeState) != 0 || !IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested)
                return false;

            var loadSuccess = await _coordinator.LoadAsync(
                sourceInfo.Source,
                activeEntry.Track.Name,
                normalizationGain: 1.0f,
                GetAudioLoadTimeout(sourceInfo.IsLocal),
                token).ConfigureAwait(CaptureContext);

            if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested)
            {
                if (loadSuccess)
                    await StopPlayerOnBackgroundAsync().ConfigureAwait(CaptureContext);
                return false;
            }

            if (!loadSuccess)
            {
                HandlePlayFailure(
                    activeEntry,
                    requestVersion,
                    PlaybackDiagnosticKind.LoadFailed,
                    "获取到 URL 但播放失败",
                    _player.LastErrorDetail ?? "加载音频流失败");
                return false;
            }

            ConfigureLoadedTrack(
                activeEntry.Track,
                sourceInfo,
                quality,
                requestVersion,
                token,
                resumePosition: startPositionSeconds);

            var hostHooks = Volatile.Read(ref _hostHooks);
            if (hostHooks?.PrepareForPlaybackAsync != null)
            {
                var prepared = await hostHooks.PrepareForPlaybackAsync(token).ConfigureAwait(CaptureContext);
                if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested ||
                    !_playbackGuard.CanStartPlayback(triggerSource))
                    return false;

                if (!prepared)
                {
                    Pause(PlaybackPauseReason.AudioFocusLoss);
                    return false;
                }
            }

            if (!TryStartPreparedPlayback(triggerSource))
            {
                HandlePlayFailure(
                    activeEntry,
                    requestVersion,
                    PlaybackDiagnosticKind.StartFailed,
                    "音频流启动播放失败",
                    _player.LastErrorDetail ?? "播放器启动输出失败");
                return false;
            }

            _consecutiveFailures = 0;
            NotifyTrackStarted(activeEntry);
            return true;
        }
        catch (OperationCanceledException) when (!scope.IsCurrent)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PlaybackEngine 播放出错");
            if (scope.IsCurrent && !_options.SetupQueueBeforeResolve)
                Stop();
            return false;
        }
        finally
        {
            _playLock.Release();
        }
    }

    public Task<bool> PlayNextAsync(PlaybackTriggerSource triggerSource = PlaybackTriggerSource.User)
    {
        var trackFinished = triggerSource == PlaybackTriggerSource.AutoAdvance;
        if (_personalFm is { IsActive: true })
            return PlayNextPersonalFmAsync(trackFinished);

        var next = _queue.GetNextEntry(respectRepeatOne: trackFinished);
        return PlayEntryAsync(next, preservePersonalFm: false, triggerSource: triggerSource);
    }

    public Task<bool> PlayPreviousAsync()
    {
        if (_personalFm is { IsActive: true })
            return PlayPreviousPersonalFmAsync();

        var previous = _queue.GetPreviousEntry();
        return PlayEntryAsync(previous);
    }

    public async Task<bool> StartPersonalFmAsync(
        IReadOnlyList<Track> tracks,
        PersonalFmMode mode,
        PersonalFmSongPoolId songPoolId,
        Track? startTrack = null)
    {
        if (_personalFm == null)
            return false;

        using var scope = new TrackChangeScope(this);
        var request = await _personalFm.StartAsync(tracks, mode, songPoolId, startTrack).ConfigureAwait(CaptureContext);
        if (!scope.IsCurrent || request == null)
            return false;

        return await PlayPersonalFmRequestAsync(request, PlaybackTriggerSource.User).ConfigureAwait(CaptureContext);
    }

    public async Task<bool> PlayNextPersonalFmAsync(bool trackFinished = false)
    {
        if (_personalFm == null)
            return false;

        using var scope = new TrackChangeScope(this);
        var isOverplay = trackFinished || HasCurrentTrackReachedTail();
        var result = await _personalFm.PlayNextAsync(
            Math.Max(0, (int)Math.Floor(_currentPositionSeconds)),
            isOverplay,
            trackFinished).ConfigureAwait(CaptureContext);
        if (!string.IsNullOrWhiteSpace(result.UnavailableMessage))
        {
            EmitDiagnostic(
                PlaybackDiagnosticKind.PersonalFmUnavailable,
                PlaybackDiagnosticSeverity.Warning,
                "私人 FM",
                result.UnavailableMessage);
        }

        if (!scope.IsCurrent || !result.Success || result.PlaybackRequest == null)
            return false;

        return await PlayPersonalFmRequestAsync(
            result.PlaybackRequest,
            trackFinished ? PlaybackTriggerSource.AutoAdvance : PlaybackTriggerSource.User).ConfigureAwait(CaptureContext);
    }

    public async Task<bool> PlayPreviousPersonalFmAsync()
    {
        if (_personalFm == null)
            return false;

        using var scope = new TrackChangeScope(this);
        var request = await _personalFm.PlayPreviousAsync().ConfigureAwait(CaptureContext);
        if (!scope.IsCurrent || request == null)
            return false;

        return await PlayPersonalFmRequestAsync(request, PlaybackTriggerSource.User).ConfigureAwait(CaptureContext);
    }

    public async Task<bool> DislikeCurrentPersonalFmAsync()
    {
        if (_personalFm == null)
            return false;

        using var scope = new TrackChangeScope(this);
        var result = await _personalFm.DislikeCurrentAsync().ConfigureAwait(CaptureContext);
        if (!string.IsNullOrWhiteSpace(result.UnavailableMessage))
        {
            EmitDiagnostic(
                PlaybackDiagnosticKind.PersonalFmUnavailable,
                PlaybackDiagnosticSeverity.Warning,
                "私人 FM",
                result.UnavailableMessage);
        }

        if (!scope.IsCurrent || !result.Success || result.PlaybackRequest == null)
            return false;

        return await PlayPersonalFmRequestAsync(result.PlaybackRequest, PlaybackTriggerSource.User).ConfigureAwait(CaptureContext);
    }

    public async Task<bool> RunWithPersonalFmRequestAsync(
        Func<Task<(PlaybackQueueEntry Selected, IReadOnlyList<PlaybackQueueEntry> Context)?>> prepareRequest,
        PlaybackTriggerSource source = PlaybackTriggerSource.User)
    {
        ArgumentNullException.ThrowIfNull(prepareRequest);
        using var scope = new TrackChangeScope(this);
        var request = await prepareRequest().ConfigureAwait(CaptureContext);
        if (!scope.IsCurrent || request == null)
            return false;

        return await PlayEntryAsync(
            request.Value.Selected,
            request.Value.Context,
            preservePersonalFm: true,
            triggerSource: source).ConfigureAwait(CaptureContext);
    }

    public void ClearPersonalFmSession()
    {
        _personalFm?.Clear();
        _isPersonalFmQueue = false;
    }

    public void TogglePlayPause()
    {
        if (_isPlaying || _player.IsPlaying || IsPendingResume)
            Pause(PlaybackPauseReason.User);
        else
            Resume(PlaybackTriggerSource.User);
    }

    public void Pause(PlaybackPauseReason reason = PlaybackPauseReason.User, bool cancelPendingChange = true)
    {
        switch (reason)
        {
            case PlaybackPauseReason.User:
                _playbackGuard.OnUserPaused();
                break;
            case PlaybackPauseReason.RouteDisconnect:
                _playbackGuard.OnRouteDisconnected();
                break;
            case PlaybackPauseReason.AudioFocusLoss:
            case PlaybackPauseReason.AudioFocusTransient:
                _playbackGuard.OnAudioFocusLost(reason == PlaybackPauseReason.AudioFocusTransient, _isPlaying || _player.IsPlaying);
                break;
            case PlaybackPauseReason.SystemStop:
                _playbackGuard.OnStopped();
                break;
        }

        PauseReasonChanged?.Invoke(reason);
        CancelPendingResume();
        if (cancelPendingChange && (Volatile.Read(ref _pendingTrackChanges) != 0 || _isSwitchingQuality))
        {
            Interlocked.Increment(ref _playRequestVersion);
            CancelAndDisposeLoadCancellation();
        }

        _playbackEnd = PlaybackEndState.None;
        _player.Pause();
        SetBuffering(false);
        SetPlayingState(false);
        _historyService?.FlushListening();
        _watchdog.Reset();
    }

    public void Resume(PlaybackTriggerSource source = PlaybackTriggerSource.User)
    {
        if (Volatile.Read(ref _disposeState) != 0 || !_playbackGuard.CanStartPlayback(source) || IsPendingResume)
            return;

        var hostHooks = Volatile.Read(ref _hostHooks);
        if (_player.IsStopped && !_resumeLoadedOutputTrack)
        {
            if (hostHooks == null && _player.TryRecoverPlayback())
            {
                _playbackGuard.OnPlaybackStarted(source);
                _watchdog.Reset();
                SetBuffering(false);
                SetPlayingState(true);
                return;
            }

            if (_currentEntry != null)
                _ = PlayEntryAsync(_currentEntry, preservePersonalFm: IsPersonalFmActive, triggerSource: source);
            return;
        }

        if (hostHooks?.TryPrepareForPlaybackSync != null && !hostHooks.TryPrepareForPlaybackSync())
        {
            _ = ResumeAfterPrepareAsync(source);
            return;
        }

        if (!TryStartPreparedPlayback(source) && _currentEntry != null)
            _ = PlayEntryAsync(_currentEntry, preservePersonalFm: IsPersonalFmActive, triggerSource: source);
    }

    public async Task<bool> ResumeOrStartAsync(PlaybackTriggerSource source = PlaybackTriggerSource.User)
    {
        if (Volatile.Read(ref _disposeState) != 0 || !_playbackGuard.CanStartPlayback(source) || _currentEntry == null)
            return false;

        if (_isPlaying)
            return true;

        var hostHooks = Volatile.Read(ref _hostHooks);
        if (!_player.IsStopped || _resumeLoadedOutputTrack)
        {
            if ((hostHooks?.TryPrepareForPlaybackSync == null || hostHooks.TryPrepareForPlaybackSync()) &&
                TryStartPreparedPlayback(source))
                return true;

            if (hostHooks?.PrepareForPlaybackAsync != null &&
                await hostHooks.PrepareForPlaybackAsync(CancellationToken.None).ConfigureAwait(CaptureContext) &&
                TryStartPreparedPlayback(source))
                return true;
        }

        await PlayEntryAsync(_currentEntry, preservePersonalFm: IsPersonalFmActive, triggerSource: source)
            .ConfigureAwait(CaptureContext);
        return _isPlaying;
    }

    public bool TryResumeOnAudioFocusGain()
    {
        if (_playbackGuard.ConsumeResumeOnAudioFocusGain() && !_isPlaying && _currentEntry != null)
        {
            Resume(PlaybackTriggerSource.AudioFocusResume);
            return true;
        }

        return false;
    }

    public void Stop()
    {
        if (_options.NonBlockingStopAndReset)
        {
            _resumeLoadedOutputTrack = false;
            _playbackGuard.OnStopped();
            PauseReasonChanged?.Invoke(PlaybackPauseReason.SystemStop);
            Interlocked.Increment(ref _playRequestVersion);
            CancelAndDisposeLoadCancellation();
            _remoteRecovery.SetActiveTrack(false, null, _musicQuality);
            SetBuffering(false);
            ResetTransitionPipelineCore(cancelPreparedTrack: false);
            _transitionController.ResetTailTelemetry();
            _seekScheduler.Clear();
            _watchdog.Reset();
            _coordinator.InvalidatePendingLoads();
            _playbackEnd = PlaybackEndState.None;
            _historyService?.OnPlaybackStopped();
            _currentPositionSeconds = 0;
            SetPlayingState(false);
            PlaybackStopped?.Invoke(false);
            _ = Task.Run(async () =>
            {
                if (Volatile.Read(ref _disposeState) != 0)
                    return;

                await _playLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _disposeState) == 0)
                        _player.Stop();
                }
                finally
                {
                    _playLock.Release();
                }
            });
            return;
        }

        StopAndResetCore(switchingTrack: false);
    }

    public TimeSpan? SeekToRatio(double ratio)
    {
        if (Volatile.Read(ref _disposeState) != 0 || (_player.IsStopped && !_resumeLoadedOutputTrack))
            return null;

        var duration = GetEffectiveDuration();
        if (duration <= TimeSpan.Zero)
            return null;

        var target = TimeSpan.FromSeconds(duration.TotalSeconds * Math.Clamp(ratio, 0.0, 1.0));
        SeekTo(target);
        return target;
    }

    public TimeSpan? SeekRelative(TimeSpan delta)
    {
        if (Volatile.Read(ref _disposeState) != 0 || (_player.IsStopped && !_resumeLoadedOutputTrack))
            return null;

        var playVersion = Volatile.Read(ref _playRequestVersion);
        var duration = GetEffectiveDuration();
        var current = _seekScheduler.TryGetPendingTarget(playVersion, out var pending)
            ? pending
            : _player.GetPosition();
        var target = current + delta;
        if (duration > TimeSpan.Zero)
            target = TimeSpan.FromSeconds(Math.Clamp(target.TotalSeconds, 0, duration.TotalSeconds));
        else if (target < TimeSpan.Zero)
            target = TimeSpan.Zero;

        SeekTo(target);
        return target;
    }

    public void SeekTo(TimeSpan target)
    {
        if (Volatile.Read(ref _disposeState) != 0 || (_player.IsStopped && !_resumeLoadedOutputTrack))
            return;

        var seconds = ClampSeekSeconds(target.TotalSeconds);
        _currentPositionSeconds = seconds;
        _watchdog.Reset();
        if (_options.NonBlockingStopAndReset)
        {
            ResetTransitionPipelineCore(cancelPreparedTrack: false);
        }
        else if (_player.IsCrossfading)
        {
            _player.AbortCrossfade();
            _transitionController.Reset(cancelPreparedTrack: false);
        }

        _seekScheduler.Schedule(TimeSpan.FromSeconds(seconds));
    }

    public void SetVolume(float volume)
    {
        _volume = Math.Clamp(volume, 0f, 1f);
        _player.SetFadeGain(1.0f);
        _player.SetVolume(_volume);
        VolumeChanged?.Invoke(_volume);
    }

    public void SetFadeGain(float gain) => _player.SetFadeGain(gain);

    public float FadeGain => _player.FadeGain;

    public bool PauseOnOutputDeviceDisconnect => _player.PauseOnOutputDeviceDisconnect;

    public void SetPauseOnOutputDeviceDisconnect(bool enabled) =>
        _player.SetPauseOnOutputDeviceDisconnect(enabled);

    public void SetPlaybackSpeed(float speed)
    {
        _playbackSpeed = Math.Clamp(speed, 0.5f, 2.0f);
        _player.SetPlaybackSpeed(_playbackSpeed);
    }

    public void SetSurround(bool enabled) => _player.SetSurround(enabled);

    public void SetChannelMode(AudioChannelMode mode) => _player.SetChannelMode(mode);

    public void SetEq(float[] gains) => _player.SetEQ(gains);

    public void ApplyProcessingProfile(AudioProcessingProfile profile)
    {
        _volume = profile.Volume;
        _playbackSpeed = profile.PlaybackSpeed;
        _player.ApplyProcessingProfile(profile);
    }

    public bool SetOutputDevice(int deviceId)
    {
        var changed = _player.SetOutputDevice(deviceId);
        if (changed)
            OutputRouteChanged?.Invoke(new PlaybackOutputRouteChange(IsBackendSwitch: false, OutputDeviceId: deviceId));
        return changed;
    }

    /// <summary>
    ///     在播放锁内切换底层音频输出后端（ASIO/WASAPI/CoreAudio），存在活动音轨时重载并恢复当前进度与播放状态；失败时回滚。
    /// </summary>
    public async Task<string?> SwitchAudioOutputBackendAsync(
        Func<PlaybackOutputBackendSwitchResult> applyBackend,
        Func<string?> rollbackBackend)
    {
        ArgumentNullException.ThrowIfNull(applyBackend);
        ArgumentNullException.ThrowIfNull(rollbackBackend);

        if (Volatile.Read(ref _disposeState) != 0)
            return "播放器已关闭。";

        using var scope = new TrackChangeScope(this);
        await _playLock.WaitAsync().ConfigureAwait(CaptureContext);
        try
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return "播放器已关闭。";

            var playVersion = Volatile.Read(ref _playRequestVersion);
            var currentEntry = _currentEntry;
            bool IsCurrent() =>
                IsCurrentPlayRequest(playVersion) && currentEntry?.Id == _currentEntry?.Id;

            var applyResult = await Task.Run(applyBackend).ConfigureAwait(CaptureContext);
            if (!string.IsNullOrWhiteSpace(applyResult.Error))
                return applyResult.Error;
            if (!applyResult.Changed)
                return null;

            if (!IsCurrent())
                return null;

            var source = _player.ActiveSource;
            if (source == null)
            {
                OutputRouteChanged?.Invoke(new PlaybackOutputRouteChange(IsBackendSwitch: true));
                return null;
            }

            var wasPlaying = _isPlaying;
            var normalizationGain = _player.ActiveNormalizationGain;
            var wasLive = _player.IsActiveLiveStream;
            var isLocal = !RemoteAudioCache.IsHttpUrl(source);
            var songName = currentEntry?.Track.Name ?? source;
            var timeout = GetAudioLoadTimeout(isLocal);
            var token = BeginLoad(playVersion);

            ResetTransitionPipelineCore(cancelPreparedTrack: true);
            _seekScheduler.Clear();
            _player.Pause();
            var position = _player.GetPosition();
            _historyService?.ResetListeningPosition();

            var switched = false;
            string? switchError;
            try
            {
                switched = await _coordinator.LoadAsync(source, songName, normalizationGain, timeout, token)
                    .ConfigureAwait(CaptureContext);
                if (!IsCurrent() || token.IsCancellationRequested)
                {
                    if (switched)
                        await StopPlayerOnBackgroundAsync().ConfigureAwait(CaptureContext);
                    return null;
                }

                if (switched && await RestoreOutputPlaybackAsync(position, wasLive, wasPlaying, playVersion, currentEntry, token)
                        .ConfigureAwait(CaptureContext))
                {
                    OutputRouteChanged?.Invoke(new PlaybackOutputRouteChange(IsBackendSwitch: true));
                    return null;
                }

                switchError = _player.LastErrorDetail ?? "切换输出时无法重新载入当前音轨。";
            }
            catch (OperationCanceledException) when (!IsCurrent() || token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "切换音频输出后端失败");
                switchError = "切换输出时无法重新载入当前音轨。";
            }

            var restoreError = await Task.Run(rollbackBackend).ConfigureAwait(CaptureContext);
            if (!string.IsNullOrWhiteSpace(restoreError))
                switchError = $"{switchError} {restoreError}";

            if (!IsCurrent())
                return switchError;

            if (switched)
            {
                try
                {
                    var rollbackToken = BeginLoad(playVersion);
                    var reloaded = await _coordinator.LoadAsync(source, songName, normalizationGain, timeout, rollbackToken)
                        .ConfigureAwait(CaptureContext);
                    if (!IsCurrent() || rollbackToken.IsCancellationRequested)
                    {
                        if (reloaded)
                            await StopPlayerOnBackgroundAsync().ConfigureAwait(CaptureContext);
                        return switchError;
                    }

                    if (!reloaded || !await RestoreOutputPlaybackAsync(
                            position, wasLive, wasPlaying, playVersion, currentEntry, rollbackToken)
                            .ConfigureAwait(CaptureContext))
                    {
                        Pause(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "恢复音频输出后端失败");
                    if (IsCurrent())
                        Pause(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
                }
            }
            else if (wasPlaying && _player.ActiveSource != null)
            {
                if (!TryStartPreparedPlayback(PlaybackTriggerSource.AutoAdvance))
                    Pause(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
            }
            else if (_player.ActiveSource == null)
            {
                Pause(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
            }

            return switchError;
        }
        finally
        {
            _playLock.Release();
        }
    }

    public Task SetVolumeNormalizationEnabledAsync(bool enabled)
    {
        Task task;
        if (enabled)
            task = _audioEffects.EnableVolumeNormalizationAsync(CurrentTrack);
        else
        {
            _audioEffects.DisableVolumeNormalization();
            task = Task.CompletedTask;
        }

        _transitionController.RefreshPreparedNormalization(_getPlayRequestVersion);
        return task;
    }

    public void SetSeamlessTransitionEnabled(bool enabled)
    {
        if (_isSeamlessTransitionEnabled == enabled)
            return;

        _isSeamlessTransitionEnabled = enabled;
        if (!enabled)
            ResetTransitionPipeline(cancelPreparedTrack: true);
    }

    public void SetPreserveOutro(bool enabled) => _preserveOutro = enabled;

    public void SetQualityPreference(string quality)
    {
        if (!AudioQuality.IsKnown(quality))
            return;

        if (string.Equals(_musicQuality, quality, StringComparison.OrdinalIgnoreCase))
            return;

        _musicQuality = quality;
        ResetTransitionPipeline(cancelPreparedTrack: true);
        QualityChanged?.Invoke(_musicQuality);
    }

    public async Task<bool> SwitchQualityAsync(string quality)
    {
        if (!AudioQuality.IsKnown(quality))
            return false;

        if (string.Equals(_musicQuality, quality, StringComparison.OrdinalIgnoreCase))
            return true;

        var currentEntry = _currentEntry;
        if (currentEntry == null)
        {
            _musicQuality = quality;
            QualityChanged?.Invoke(_musicQuality);
            return true;
        }

        var playVersion = Volatile.Read(ref _playRequestVersion);
        bool IsCurrent() => IsCurrentPlayRequest(playVersion) && _currentEntry?.Id == currentEntry.Id &&
                            _playbackEnd == PlaybackEndState.None;

        await _playLock.WaitAsync().ConfigureAwait(CaptureContext);
        var replacingStream = false;
        try
        {
            if (!IsCurrent())
                return false;

            SetQualitySwitching(true);
            _watchdog.Reset();
            var token = BeginLoad(playVersion);
            var sourceInfo = await ResolveSourceAsync(currentEntry.Track, quality, token).ConfigureAwait(CaptureContext);
            if (!IsCurrent() || token.IsCancellationRequested)
                return false;

            if (sourceInfo.IsLocal)
            {
                _musicQuality = quality;
                QualityChanged?.Invoke(_musicQuality);
                return true;
            }

            if (!sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
            {
                EmitDiagnostic(
                    PlaybackDiagnosticKind.QualitySwitchFailed,
                    PlaybackDiagnosticSeverity.Warning,
                    "切换音质失败",
                    GetQualitySwitchFailureMessage(sourceInfo.FailureReason),
                    currentEntry.Track,
                    sourceInfo.FailureReason);
                return false;
            }

            var wasPlaying = _isPlaying;
            var resumePosition = _currentPositionSeconds;
            replacingStream = true;
            ResetTransitionPipelineCore(cancelPreparedTrack: false);
            await StopPlayerOnBackgroundAsync().ConfigureAwait(CaptureContext);
            if (Volatile.Read(ref _disposeState) != 0 || !IsCurrent() || token.IsCancellationRequested)
                return false;

            var loaded = await _coordinator.LoadAsync(
                sourceInfo.Source,
                currentEntry.Track.Name,
                normalizationGain: 1.0f,
                GetAudioLoadTimeout(sourceInfo.IsLocal),
                token).ConfigureAwait(CaptureContext);
            if (!IsCurrent() || token.IsCancellationRequested)
                return false;

            if (!loaded)
            {
                Pause(PlaybackPauseReason.SystemStop);
                EmitDiagnostic(
                    PlaybackDiagnosticKind.QualitySwitchFailed,
                    PlaybackDiagnosticSeverity.Warning,
                    "切换音质失败",
                    "新的音频流加载失败。",
                    currentEntry.Track);
                return false;
            }

            ConfigureLoadedTrack(currentEntry.Track, sourceInfo, quality, playVersion, token, resumePosition);
            if (wasPlaying && _isPlaying)
            {
                var hostHooks = Volatile.Read(ref _hostHooks);
                if (hostHooks?.PrepareForPlaybackAsync != null)
                {
                    var prepared = await hostHooks.PrepareForPlaybackAsync(token).ConfigureAwait(CaptureContext);
                    if (!IsCurrent() || token.IsCancellationRequested || !_isPlaying ||
                        !_playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance))
                        return false;

                    if (!prepared)
                    {
                        Pause(PlaybackPauseReason.AudioFocusLoss);
                        return false;
                    }
                }

                if (!TryStartPreparedPlayback(PlaybackTriggerSource.AutoAdvance))
                    return false;
            }

            _musicQuality = quality;
            QualityChanged?.Invoke(_musicQuality);
            return true;
        }
        catch (OperationCanceledException) when (!IsCurrent())
        {
            return false;
        }
        catch (Exception ex)
        {
            if (!IsCurrent())
                return false;

            if (replacingStream)
                Pause(PlaybackPauseReason.SystemStop);

            _logger.LogError(ex, "PlaybackEngine 切换音质失败");
            EmitDiagnostic(
                PlaybackDiagnosticKind.QualitySwitchFailed,
                PlaybackDiagnosticSeverity.Error,
                "切换音质失败",
                ex.Message,
                currentEntry.Track);
            return false;
        }
        finally
        {
            SetQualitySwitching(false);
            _playLock.Release();
        }
    }

    public bool ToggleShuffle()
    {
        var enabled = _queue.ToggleShuffle(CurrentTrack, _isPersonalFmQueue);
        ResetTransitionPipeline(cancelPreparedTrack: true);
        QueueChanged?.Invoke();
        return enabled;
    }

    public bool ToggleRepeatOne()
    {
        var enabled = _queue.ToggleRepeatOne(CurrentTrack, _isPersonalFmQueue);
        ResetTransitionPipeline(cancelPreparedTrack: true);
        QueueChanged?.Invoke();
        return enabled;
    }

    public void SetShuffleMode(bool enabled)
    {
        _queue.SetShuffleMode(enabled, CurrentTrack, _isPersonalFmQueue);
        ResetTransitionPipeline(cancelPreparedTrack: true);
        QueueChanged?.Invoke();
    }

    public void SetRepeatOneMode(bool enabled)
    {
        _queue.SetRepeatOneMode(enabled, _isPersonalFmQueue, CurrentTrack);
        ResetTransitionPipeline(cancelPreparedTrack: true);
        QueueChanged?.Invoke();
    }

    public PlaybackQueueEntry? AddEntryToNext(PlaybackQueueEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (_personalFm is { IsActive: true } && _personalFm.AddToNext(entry.Track))
        {
            if (_options.SyncPersonalFmIntoQueue)
                SyncPersonalFmQueueEntries(currentId: _currentEntry?.Id, insertedEntry: entry);

            ResetTransitionPipeline(cancelPreparedTrack: true);
            TriggerPreloadIfActive();
            QueueChanged?.Invoke();
            return entry;
        }

        var added = _queue.AddEntryToNext(entry);
        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), IsPersonalFmActive);
        QueueChanged?.Invoke();
        return added;
    }

    public void AddToNext(Track track)
    {
        if (_personalFm is { IsActive: true } && _personalFm.AddToNext(track))
        {
            if (_options.SyncPersonalFmIntoQueue)
                SyncPersonalFmQueueEntries(currentId: _currentEntry?.Id);

            ResetTransitionPipeline(cancelPreparedTrack: true);
            TriggerPreloadIfActive();
            QueueChanged?.Invoke();
            return;
        }

        _queue.AddToNext(track, CurrentTrack);
        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), IsPersonalFmActive);
        QueueChanged?.Invoke();
    }

    public void AddEntriesToEnd(IReadOnlyList<PlaybackQueueEntry> entries)
    {
        if (entries.Count == 0)
            return;

        if (_personalFm is { IsActive: true })
            _personalFm.Clear();

        _isPersonalFmQueue = false;
        _queue.AddEntriesToEnd(entries);
        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), isPersonalFmActive: false);
        QueueChanged?.Invoke();
    }

    public void AddToEnd(IEnumerable<Track> tracks)
    {
        if (_personalFm is { IsActive: true })
            _personalFm.Clear();

        _isPersonalFmQueue = false;
        _queue.AddToEnd(tracks as IReadOnlyList<Track> ?? tracks.ToList());
        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), isPersonalFmActive: false);
        QueueChanged?.Invoke();
    }

    public bool RemoveFromQueueAt(int index, bool allowRemovingCurrent = false)
    {
        if (index < 0 || index >= _queue.Count)
            return false;

        if (!allowRemovingCurrent && index == _queue.CurrentIndex)
            return false;

        if (!_queue.RemoveAt(index))
            return false;

        if (_options.NonBlockingStopAndReset)
            ResetTransitionPipeline(cancelPreparedTrack: true);
        else
            _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), IsPersonalFmActive);

        QueueChanged?.Invoke();
        return true;
    }

    public bool RemoveEntryFromQueue(Guid entryId, bool allowRemovingCurrent = true)
    {
        if (!allowRemovingCurrent && _currentEntry?.Id == entryId)
            return false;

        if (!_queue.RemoveEntry(entryId))
            return false;

        if (_options.NonBlockingStopAndReset)
            ResetTransitionPipeline(cancelPreparedTrack: true);
        else
            _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), IsPersonalFmActive);

        QueueChanged?.Invoke();
        return true;
    }

    public async Task<bool> RemoveEntryAndAdvanceIfCurrentAsync(Guid entryId)
    {
        var isCurrent = _currentEntry?.Id == entryId;
        PlaybackQueueEntry? nextEntry = null;
        if (isCurrent && _queue.Count > 1)
            nextEntry = _queue.GetNextEntry(respectRepeatOne: false);

        var removed = RemoveEntryFromQueue(entryId, allowRemovingCurrent: true);
        if (!removed && !isCurrent)
            return false;

        if (isCurrent)
        {
            if (_queue.Count == 0)
                Stop();
            else if (nextEntry != null)
                await PlayEntryAsync(nextEntry).ConfigureAwait(CaptureContext);
        }

        return true;
    }

    public bool RemoveFromQueue(Track track)
    {
        var removed = _queue.Remove(track);
        if (removed)
        {
            _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), IsPersonalFmActive);
            QueueChanged?.Invoke();
        }

        return removed;
    }

    public bool MoveQueueItem(int oldIndex, int newIndex)
    {
        if (IsPersonalFmActive)
            return false;

        var previousUpcoming = GetUpcomingEntry();
        if (!_queue.Move(oldIndex, newIndex))
            return false;

        var currentUpcoming = GetUpcomingEntry();
        _transitionController.InvalidateIfUpcomingChanged(currentUpcoming, isPersonalFmActive: false);
        if (!ReferenceEquals(previousUpcoming, currentUpcoming))
            TriggerPreloadIfActive();

        QueueChanged?.Invoke();
        return true;
    }

    public void ClearQueue()
    {
        _personalFm?.Clear();
        _isPersonalFmQueue = false;
        _queue.Clear();
        Stop();
        QueueChanged?.Invoke();
    }

    public PlaybackEngineQueueSnapshot CaptureQueueSnapshot() => new(
        QueueSnapshot: _queue.CaptureSnapshot(),
        CurrentEntryId: _currentEntry?.Id,
        PositionSeconds: _currentPositionSeconds,
        WasPlaying: _isPlaying,
        WasPersonalFmQueue: _isPersonalFmQueue);

    public bool RestoreQueueSnapshot(PlaybackEngineQueueSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.IsEmpty)
            return false;

        if (!_queue.RestoreSnapshot(snapshot.QueueSnapshot))
            return false;

        _isPersonalFmQueue = false;
        if (snapshot.CurrentEntryId is { } entryId)
            _queue.SelectEntry(entryId);

        var current = _queue.CurrentEntry;
        _totalDurationSeconds = current?.Track.DurationSeconds ?? 0;
        _currentPositionSeconds = Math.Clamp(snapshot.PositionSeconds, 0, Math.Max(_totalDurationSeconds, 0));
        SetCurrentEntry(current, PlaybackTrackTransitionKind.Restored, current?.Track.IsLocalFile == true);
        PositionAdjusted?.Invoke(_currentPositionSeconds);
        QueueChanged?.Invoke();
        return true;
    }

    public async Task<bool> RestoreQueueSnapshotAsync(
        PlaybackEngineQueueSnapshot? snapshot,
        bool resumePlaybackIfWasPlaying = true)
    {
        if (!RestoreQueueSnapshot(snapshot))
            return false;

        if (resumePlaybackIfWasPlaying && snapshot!.WasPlaying && _currentEntry != null)
        {
            var startPos = snapshot.PositionSeconds > 0.5 ? snapshot.PositionSeconds : (double?)null;
            await PlayEntryCoreAsync(
                _currentEntry,
                context: null,
                preservePersonalFm: false,
                triggerSource: PlaybackTriggerSource.User,
                startPositionSeconds: startPos).ConfigureAwait(CaptureContext);
        }

        return true;
    }

    public void SaveQueueCache()
    {
        if (!IsPersonalFmActive)
            _queueCacheStore?.Save(_queue.Items, CurrentTrack, _queue.CurrentIndex);
    }

    public Task<PlaybackQueueTrackSnapshot?> LoadCachedQueueSnapshotAsync() =>
        _queueCacheStore == null
            ? Task.FromResult<PlaybackQueueTrackSnapshot?>(null)
            : Task.Run(_queueCacheStore.Load);

    public bool RestoreCachedQueue()
    {
        var snapshot = _queueCacheStore?.Load();
        return TryApplyCachedQueueSnapshot(snapshot);
    }

    public bool TryApplyCachedQueueSnapshot(PlaybackQueueTrackSnapshot? snapshot, int? expectedPlayVersion = null)
    {
        if (snapshot is not { Tracks.Count: > 0 })
            return false;

        if (expectedPlayVersion.HasValue && !IsCurrentPlayRequest(expectedPlayVersion.Value))
            return false;

        if (expectedPlayVersion.HasValue && (_currentEntry != null || _queue.Count != 0 || IsPersonalFmActive))
            return false;

        _queue.Restore(snapshot.Tracks);
        var currentIndex = PlaybackQueueCacheStore.ResolveCurrentIndex(
            _queue.Items,
            snapshot.CurrentTrackKey,
            snapshot.CurrentIndex);

        _queue.SelectIndex(currentIndex);
        StopAndResetCore(switchingTrack: false);

        var current = _queue.CurrentEntry;
        _totalDurationSeconds = current?.Track.DurationSeconds ?? 0;
        _currentPositionSeconds = 0;
        SetCurrentEntry(current, PlaybackTrackTransitionKind.Restored, current?.Track.IsLocalFile == true);
        PositionAdjusted?.Invoke(0);
        QueueChanged?.Invoke();
        return true;
    }

    public (bool CanRun, bool NeedsPreload, bool NeedsSamples) EvaluateTransitionWindow(double? positionSeconds = null)
    {
        var pos = positionSeconds ?? _currentPositionSeconds;
        var totalDuration = _totalDurationSeconds > 0 ? _totalDurationSeconds : _player.GetDuration().TotalSeconds;
        var remainingSec = Math.Max(0, totalDuration - pos);
        var transitionAllowed = IsTransitionAllowed();
        return _transitionController.EvaluateWindow(
            transitionAllowed,
            IsWatchdogSuppressed,
            totalDuration,
            remainingSec);
    }

    public bool ShouldSkipTick(bool isDraggingProgress = false) =>
        Volatile.Read(ref _disposeState) != 0 ||
        _playbackEnd != PlaybackEndState.None ||
        isDraggingProgress ||
        _seekScheduler.HasPending;

    public void ResetListeningPosition() => _historyService?.ResetListeningPosition();

    public void FlushListeningHistory() => _historyService?.FlushListening();

    public void NotifyExternalQueueMutation()
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), IsPersonalFmActive);
        QueueChanged?.Invoke();
    }

    internal void SyncExternalCurrentEntry(PlaybackQueueEntry? entry)
    {
        _currentEntry = entry;
        if (entry != null)
            _queue.SelectEntry(entry.Id);
    }

    internal void SyncExternalPlayingState(bool isPlaying)
    {
        _isPlaying = isPlaying;
    }

    internal void SetCurrentPositionForHost(double positionSeconds)
    {
        _currentPositionSeconds = positionSeconds;
    }

    internal void CheckStallWatchdog(double positionSeconds) =>
        ObserveProgress(positionSeconds, _player.IsPaused, runWatchdog: true);

    private void ObserveProgress(double positionSeconds, bool paused, bool runWatchdog)
    {
        if (!IsWatchdogSuppressed && _isPlaying && !paused)
            _remoteRecovery.ResetAttemptsIfProgressed(positionSeconds);

        if (!runWatchdog)
            return;

        var stallDecision = _watchdog.EvaluateProgressStall(positionSeconds, _isPlaying, paused, IsWatchdogSuppressed);
        if (stallDecision == WatchdogDecision.TriggerRecovery)
            TriggerBackgroundRecovery("检测到音频播放进度持续停滞");
    }

    internal Task EnsurePreparedNextAsync(int requestVersion, CancellationToken cancellationToken) =>
        _transitionController.EnsurePreparedNextAsync(
            GetUpcomingEntry(),
            requestVersion,
            _getPlayRequestVersion,
            _isSeamlessTransitionEnabled,
            cancellationToken);

    internal bool TryStartAutoCrossfade(double remainingSec, double positionSec)
    {
        if (!_transitionController.TryStartAutoCrossfade(
                remainingSec,
                positionSec,
                _preserveOutro,
                GetUpcomingEntry(),
                _isPlaying || _player.IsPlaying,
                _playbackGuard,
                out var commit))
        {
            return false;
        }

        var previous = _currentEntry;
        _playbackEnd = PlaybackEndState.None;
        _watchdog.Reset();
        _remoteRecovery.SetActiveTrack(commit.IsLocal, commit.Source, _musicQuality);
        _playbackGuard.OnPlaybackStarted(PlaybackTriggerSource.AutoAdvance);

        if (_personalFm is { IsActive: true } && _personalFm.AdvanceForAutoTransition(commit.Track.Track))
        {
            if (_options.SyncPersonalFmIntoQueue)
                SyncPersonalFmQueueEntries(currentId: commit.Track.Id);
        }
        else
        {
            _queue.SelectEntry(commit.Track.Id);
        }

        NotifyTrackCompleted();
        _seekScheduler.Clear();
        _currentPositionSeconds = 0;
        _totalDurationSeconds = commit.Track.Track.DurationSeconds > 0
            ? commit.Track.Track.DurationSeconds
            : _player.GetDuration().TotalSeconds;
        SetCurrentEntry(commit.Track, PlaybackTrackTransitionKind.AutoCrossfade, commit.IsLocal, commit.Source);

        if (_audioEffects.IsVolumeNormalizationEnabled && !commit.NormalizationReady && !_player.IsActiveLiveStream)
        {
            var activeSource = _player.ActiveSource ?? commit.Source;
            if (!string.IsNullOrWhiteSpace(activeSource))
            {
                if (_audioEffects.TryGetCachedNormalizationGain(activeSource, commit.IsLocal, out var cachedGain))
                {
                    _player.SetActiveNormalizationGain(cachedGain);
                }
                else
                {
                    var loadCts = Volatile.Read(ref _loadCancellation);
                    var loadToken = loadCts != null ? loadCts.Token : CancellationToken.None;
                    _ = ApplyActiveNormalizationInBackgroundAsync(
                        Volatile.Read(ref _playRequestVersion),
                        activeSource,
                        commit.IsLocal,
                        commit.Track.Track.DurationSeconds,
                        loadToken);
                }
            }
        }

        NotifyTrackStarted(commit.Track);
        AutoCrossfadeCompleted?.Invoke(previous, commit.Track);
        return true;
    }

    /// <summary>
    ///     播放状态推进节拍：由宿主主循环或后台定时器定期调用，更新进度、看门狗、历史统计与无缝切歌。
    /// </summary>
    public PlaybackTickResult Tick(
        AudioAnalysisSnapshot? preReadAnalysis = null,
        bool runWatchdog = true,
        bool isDraggingProgress = false)
    {
        if (Volatile.Read(ref _disposeState) != 0 || _playbackEnd != PlaybackEndState.None)
            return default;

        if (isDraggingProgress || _seekScheduler.HasPending)
        {
            _historyService?.ResetListeningPosition();
            return default;
        }

        if (runWatchdog && !IsWatchdogSuppressed && _isPlaying && !_remoteRecovery.IsActiveLocal &&
            _currentEntry != null && _player.IsActiveRemoteUrlExpired)
        {
            _ = TryRecoverRemoteSourceAsync(_currentEntry, Volatile.Read(ref _playRequestVersion), _currentPositionSeconds);
            return default;
        }

        if (_player.IsStopped)
        {
            if (runWatchdog)
            {
                var stoppedDecision = _watchdog.EvaluateStoppedWhilePlaying(_isPlaying, IsWatchdogSuppressed);
                if (stoppedDecision == WatchdogDecision.TriggerRecovery)
                    TriggerBackgroundRecovery("检测到音频意外停止");
                else if (stoppedDecision == WatchdogDecision.PauseStopped)
                    Pause(PlaybackPauseReason.SystemStop);
            }

            return new PlaybackTickResult(
                Processed: true,
                IsStopped: true,
                IsBuffering: _isBuffering,
                PositionSeconds: _currentPositionSeconds,
                TotalDurationSeconds: _totalDurationSeconds,
                NeedsTransitionPreload: false,
                NeedsTransitionSamples: false,
                AutoCrossfadeTriggered: false);
        }

        _watchdog.ClearStoppedMarker();
        SetBuffering(_player.IsStalled);

        var pos = _player.GetPosition().TotalSeconds;
        _currentPositionSeconds = pos;
        var paused = _player.IsPaused;
        ObserveProgress(pos, paused, runWatchdog);

        _historyService?.Tick(pos, _playbackSpeed, _isPlaying && !paused && !_isBuffering && !_isSwitchingQuality);

        var totalDuration = _totalDurationSeconds > 0 ? _totalDurationSeconds : _player.GetDuration().TotalSeconds;
        var remainingSec = Math.Max(0, totalDuration - pos);
        var transitionAllowed = IsTransitionAllowed();
        var (canRun, needsPreload, needsSamples) = _transitionController.EvaluateWindow(
            transitionAllowed,
            IsWatchdogSuppressed,
            totalDuration,
            remainingSec);

        if (needsSamples)
            _transitionController.CaptureTailTelemetry(preReadAnalysis ?? _player.GetActiveAnalysisSnapshot());

        _transitionController.TryCompleteFinishedCrossfade();

        var crossfadeTriggered = false;
        if (canRun)
        {
            var requestVersion = Volatile.Read(ref _playRequestVersion);
            var loadCts = Volatile.Read(ref _loadCancellation);
            if (loadCts != null && !loadCts.IsCancellationRequested)
            {
                if (needsPreload)
                    _ = EnsurePreparedNextAsync(requestVersion, loadCts.Token);

                if (remainingSec <= SeamlessTransitionPlanner.AnalysisWindowSec)
                    _ = _transitionController.EnsureTransitionAnalysisAsync(
                        _currentEntry,
                        totalDuration,
                        requestVersion,
                        _getPlayRequestVersion,
                        loadCts.Token);

                if (_transitionController.PreparedNextTrack != null)
                    crossfadeTriggered = TryStartAutoCrossfade(remainingSec, pos);
            }
        }

        return new PlaybackTickResult(
            Processed: true,
            IsStopped: false,
            IsBuffering: _isBuffering,
            PositionSeconds: _currentPositionSeconds,
            TotalDurationSeconds: totalDuration,
            NeedsTransitionPreload: needsPreload,
            NeedsTransitionSamples: needsSamples,
            AutoCrossfadeTriggered: crossfadeTriggered);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        Volatile.Write(ref _hostHooks, null);
        _queue.Changed -= OnQueueCoreChanged;
        _transitionController.PreparedNextChanged -= OnPreparedNextEntryChanged;
        _player.PlaybackEnded -= OnPlaybackEnded;
        _player.OutputDeviceDisconnectedPaused -= OnOutputDeviceDisconnectedPaused;
        if (_personalFm != null)
            _personalFm.StateChanged -= OnPersonalFmStateChanged;
        CancelAndDisposeLoadCancellation();
        _transitionController.Dispose();
        _seekScheduler.Dispose();
        _personalFm?.Clear();
        _queue.Clear();
        GC.SuppressFinalize(this);
    }

    private void OnOutputDeviceDisconnectedPaused()
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        DispatchToHost(() =>
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            Pause(PlaybackPauseReason.RouteDisconnect);
            OutputDeviceDisconnectedPaused?.Invoke();
        });
    }

    private bool IsTransitionAllowed()
    {
        if (!_isSeamlessTransitionEnabled)
            return false;

        if (ShouldSuppressAutoCrossfade?.Invoke() == true)
            return false;

        if (_options.AllowSeamlessTransitionInRepeatOne)
            return IsPersonalFmActive || _queue.Count > 1 || _queue.IsRepeatOneMode;

        return !(_queue.IsRepeatOneMode && !_isPersonalFmQueue) &&
               (IsPersonalFmActive || _queue.Count > 1);
    }

    private PlaybackQueueEntry ApplyQueueForPlay(
        PlaybackQueueEntry entry,
        IReadOnlyList<PlaybackQueueEntry>? context,
        bool preservePersonalFm)
    {
        if (!IsPersonalFmActive || _options.SyncPersonalFmIntoQueue)
        {
            _isPersonalFmQueue = preservePersonalFm && IsPersonalFmActive;
            var active = _queue.SetupEntries(
                entry,
                context,
                isPersonalFm: _isPersonalFmQueue,
                replaceIfMissingWithoutContext: _options.ReplaceQueueIfMissingWithoutContext);
            QueueChanged?.Invoke();
            return active;
        }

        return entry;
    }

    private Task<bool> PlayPersonalFmRequestAsync(PersonalFmTrackRequest request, PlaybackTriggerSource source)
    {
        var entries = new List<PlaybackQueueEntry>(request.ContextTracks.Count);
        PlaybackQueueEntry? selected = null;
        foreach (var track in request.ContextTracks)
        {
            var entry = PlaybackQueueEntry.Create(track);
            if (selected == null && track.HasSameIdentity(request.Track))
                selected = entry;
            entries.Add(entry);
        }

        return PlayEntryAsync(
            selected ?? PlaybackQueueEntry.Create(request.Track),
            entries,
            preservePersonalFm: true,
            triggerSource: source);
    }

    private void SyncPersonalFmQueueEntries(Guid? currentId = null, PlaybackQueueEntry? insertedEntry = null)
    {
        if (_personalFm == null)
            return;

        var tracks = _personalFm.GetQueueTracks();
        var existingByTrack = _queue.Entries.ToList();
        var entries = new List<PlaybackQueueEntry>(tracks.Count);

        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            if (i == 0 && currentId.HasValue)
            {
                entries.Add(new PlaybackQueueEntry(currentId.Value, track));
                continue;
            }

            if (insertedEntry != null && track.HasSameIdentity(insertedEntry.Track))
            {
                entries.Add(insertedEntry with { Track = track });
                insertedEntry = null;
                continue;
            }

            var reusedIdx = existingByTrack.FindIndex(e => e.Track.HasSameIdentity(track));
            if (reusedIdx >= 0)
            {
                entries.Add(existingByTrack[reusedIdx] with { Track = track });
                existingByTrack.RemoveAt(reusedIdx);
            }
            else
            {
                entries.Add(PlaybackQueueEntry.Create(track));
            }
        }

        _isPersonalFmQueue = true;
        _queue.RestoreEntries(entries, entries.Count > 0 ? 0 : -1);
    }

    private PlaybackQueueEntry? GetUpcomingEntry()
    {
        if (_personalFm is { IsActive: true })
        {
            if (_options.SyncPersonalFmIntoQueue && _queue.Entries.Count > 1)
                return _queue.Entries[1];

            return _personalFm.UpcomingTrack is { } upcoming ? PlaybackQueueEntry.Create(upcoming) : null;
        }

        if (_currentEntry == null)
            return null;

        if (_queue.IsRepeatOneMode)
            return _options.AllowSeamlessTransitionInRepeatOne ? _currentEntry : null;

        if (_queue.Count <= 1)
            return null;

        var next = _queue.GetNextEntry();
        return next == null || next.Id == _currentEntry.Id ? null : next;
    }

    private void TriggerPreloadIfActive()
    {
        var loadCts = Volatile.Read(ref _loadCancellation);
        if (loadCts is { IsCancellationRequested: false })
            _ = EnsurePreparedNextAsync(Volatile.Read(ref _playRequestVersion), loadCts.Token);
    }

    private bool IsAuthRequired(Track track) =>
        _options.RequiresAuth != null &&
        _options.IsAuthenticated != null &&
        _options.RequiresAuth(track) &&
        !_options.IsAuthenticated();

    private bool HasCurrentTrackReachedTail()
    {
        var duration = GetEffectiveDuration();
        if (duration <= TimeSpan.Zero)
            return false;

        return _player.GetPosition().TotalSeconds >= Math.Max(0, duration.TotalSeconds - 2);
    }

    private TimeSpan GetEffectiveDuration()
    {
        var duration = _player.GetDuration();
        if (duration <= TimeSpan.Zero && _currentEntry?.Track.DurationSeconds > 0)
            return TimeSpan.FromSeconds(_currentEntry.Track.DurationSeconds);
        return duration;
    }

    private Task<PlaybackSourceResult> ResolveSourceAsync(Track track, string quality, CancellationToken token) =>
        _sourceRecovery.ResolveWithRecoveryAsync(track, quality, token).WaitAsync(token);

    private bool IsCurrentPlayRequest(int version) =>
        version == Volatile.Read(ref _playRequestVersion) && Volatile.Read(ref _disposeState) == 0;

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

    private void CancelPendingResume()
    {
        var cts = Interlocked.Exchange(ref _resumeCancellation, null);
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ResumeAfterPrepareAsync(PlaybackTriggerSource source)
    {
        var version = Volatile.Read(ref _playRequestVersion);
        var hostHooks = Volatile.Read(ref _hostHooks);
        if (hostHooks?.PrepareForPlaybackAsync == null)
            return;

        using var cts = new CancellationTokenSource();
        _resumeCancellation = cts;
        try
        {
            var prepared = await hostHooks.PrepareForPlaybackAsync(cts.Token).ConfigureAwait(CaptureContext);
            if (cts.IsCancellationRequested || !IsCurrentPlayRequest(version) || _isPlaying ||
                _currentEntry == null || !_playbackGuard.CanStartPlayback(source))
                return;

            if (!prepared)
                Pause(PlaybackPauseReason.AudioFocusLoss);
            else if (!TryStartPreparedPlayback(source))
                _ = PlayEntryAsync(_currentEntry, preservePersonalFm: IsPersonalFmActive, triggerSource: source);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "恢复播放失败");
            if (!cts.IsCancellationRequested && IsCurrentPlayRequest(version))
                Pause(PlaybackPauseReason.SystemStop);
        }
        finally
        {
            Interlocked.CompareExchange(ref _resumeCancellation, null, cts);
        }
    }

    private void CancelAndDisposeLoadCancellation()
    {
        CancelPendingResume();
        var cts = Interlocked.Exchange(ref _loadCancellation, null);
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
            _coordinator.InvalidatePendingLoads();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private void ResetTransitionPipeline(bool cancelPreparedTrack)
    {
        var cleanupSeq = ResetTransitionPipelineCore(cancelPreparedTrack: cancelPreparedTrack && !_options.NonBlockingStopAndReset);
        if (cancelPreparedTrack && _options.NonBlockingStopAndReset)
            ScheduleCancelPrepared(Volatile.Read(ref _playRequestVersion), cleanupSeq);
    }

    private long ResetTransitionPipelineCore(bool cancelPreparedTrack)
    {
        _transitionController.Reset(cancelPreparedTrack);
        return Interlocked.Increment(ref _transitionCleanupSequence);
    }

    private void ScheduleCancelPrepared(int playVersion, long cleanupSeq)
    {
        if (!_player.IsCrossfading && !_player.HasPreparedTrack)
            return;

        _ = Task.Run(async () =>
        {
            if (Volatile.Read(ref _disposeState) != 0 ||
                playVersion != Volatile.Read(ref _playRequestVersion) ||
                cleanupSeq != Volatile.Read(ref _transitionCleanupSequence))
                return;

            await _playLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposeState) != 0 ||
                    playVersion != Volatile.Read(ref _playRequestVersion) ||
                    cleanupSeq != Volatile.Read(ref _transitionCleanupSequence))
                    return;

                _player.AbortCrossfade();
                _player.CancelPrepared();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "后台清理过渡预加载流失败");
            }
            finally
            {
                _playLock.Release();
            }
        });
    }

    private void ApplySeekTarget(TimeSpan target)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        if (!_options.NonBlockingStopAndReset)
        {
            _player.SetPosition(target);
            _historyService?.ResetListeningPosition();
            return;
        }

        _playLock.Wait();
        try
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            _player.AbortCrossfade();
            _player.CancelPrepared();
            _player.SetPosition(target);
            _historyService?.ResetListeningPosition();
        }
        finally
        {
            _playLock.Release();
        }
    }

    private void ConfigureLoadedTrack(
        Track track,
        PlaybackSourceResult source,
        string quality,
        int version,
        CancellationToken token,
        double? resumePosition = null,
        bool recovering = false)
    {
        _remoteRecovery.SetActiveTrack(source.IsLocal, source.Source, quality, recovering);
        var activeSource = _player.ActiveSource ?? source.Source!;
        var hasCachedGain = _audioEffects.TryGetCachedNormalizationGain(activeSource, source.IsLocal, out var gain);
        _player.SetActiveNormalizationGain(gain);
        _player.SetVolume(_volume);
        _player.SetPlaybackSpeed(_playbackSpeed);
        _totalDurationSeconds = track.DurationSeconds > 0 ? track.DurationSeconds : _player.GetDuration().TotalSeconds;
        if (resumePosition is { } pos)
        {
            var safePos = double.IsFinite(pos) ? Math.Clamp(pos, 0, Math.Max(_totalDurationSeconds - 0.25, 0)) : 0;
            _player.SetPosition(TimeSpan.FromSeconds(safePos));
            _currentPositionSeconds = safePos;
            PositionAdjusted?.Invoke(safePos);
        }

        if (!hasCachedGain && !_player.IsActiveLiveStream)
            _ = ApplyActiveNormalizationInBackgroundAsync(version, activeSource, source.IsLocal, track.DurationSeconds, token);
    }

    private bool TryStartPreparedPlayback(PlaybackTriggerSource source)
    {
        if (!_player.Play())
        {
            Pause(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
            return false;
        }

        _resumeLoadedOutputTrack = false;
        _playbackGuard.OnPlaybackStarted(source);
        _watchdog.Reset();
        SetBuffering(false);
        SetPlayingState(true);
        return true;
    }

    private async Task<bool> RestoreOutputPlaybackAsync(
        TimeSpan position,
        bool wasLive,
        bool wasPlaying,
        int playVersion,
        PlaybackQueueEntry? currentEntry,
        CancellationToken cancellationToken)
    {
        if (!wasLive)
        {
            _player.SetPosition(position);
            _currentPositionSeconds = _player.GetPosition().TotalSeconds;
            PositionAdjusted?.Invoke(_currentPositionSeconds);
            _transitionController.ResetTailTelemetry();

            if (_audioEffects.IsVolumeNormalizationEnabled && currentEntry != null)
            {
                var activeSource = _player.ActiveSource;
                if (!string.IsNullOrWhiteSpace(activeSource))
                {
                    var isLocal = !string.IsNullOrWhiteSpace(currentEntry.Track.LocalFilePath) &&
                                  LocalMediaAccess.Exists(currentEntry.Track.LocalFilePath);
                    if (_audioEffects.TryGetCachedNormalizationGain(activeSource, isLocal, out var cachedGain))
                    {
                        _player.SetActiveNormalizationGain(cachedGain);
                    }
                    else
                    {
                        _ = ApplyActiveNormalizationInBackgroundAsync(
                            playVersion,
                            activeSource,
                            isLocal,
                            currentEntry.Track.DurationSeconds,
                            cancellationToken);
                    }
                }
            }
        }

        _resumeLoadedOutputTrack = !wasPlaying;
        if (_resumeLoadedOutputTrack)
            return true;

        if (!_playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance))
        {
            Pause(PlaybackPauseReason.RouteDisconnect, cancelPendingChange: false);
            return true;
        }

        var hostHooks = Volatile.Read(ref _hostHooks);
        if (hostHooks?.PrepareForPlaybackAsync != null)
        {
            var prepared = await hostHooks.PrepareForPlaybackAsync(cancellationToken).ConfigureAwait(CaptureContext);
            if (!IsCurrentPlayRequest(playVersion) || currentEntry?.Id != _currentEntry?.Id ||
                cancellationToken.IsCancellationRequested)
                return false;

            if (!prepared)
            {
                Pause(PlaybackPauseReason.AudioFocusLoss, cancelPendingChange: false);
                return true;
            }
        }

        return TryStartPreparedPlayback(PlaybackTriggerSource.AutoAdvance);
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
            var gain = await _audioEffects.ResolveNormalizationGainAsync(source, isLocal, durationSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (requestVersion != Volatile.Read(ref _playRequestVersion) || cancellationToken.IsCancellationRequested ||
                !_audioEffects.IsVolumeNormalizationEnabled || !string.Equals(source, _player.ActiveSource, StringComparison.Ordinal))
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

    private void StopAndResetCore(bool switchingTrack)
    {
        PrepareStopAndResetCore(switchingTrack, cancelPreparedTrack: true);
        _player.Stop();
        CompleteStopAndResetState(switchingTrack);
    }

    private void ResetPlaybackStateForSwitch()
    {
        PrepareStopAndResetCore(switchingTrack: true, cancelPreparedTrack: false);
        CompleteStopAndResetState(switchingTrack: true);
    }

    private void PrepareStopAndResetCore(bool switchingTrack, bool cancelPreparedTrack)
    {
        _resumeLoadedOutputTrack = false;
        if (!switchingTrack)
        {
            _playbackGuard.OnStopped();
            PauseReasonChanged?.Invoke(PlaybackPauseReason.SystemStop);
            Interlocked.Increment(ref _playRequestVersion);
            CancelAndDisposeLoadCancellation();
            _remoteRecovery.SetActiveTrack(false, null, _musicQuality);
        }

        SetBuffering(false);
        _transitionController.Reset(cancelPreparedTrack: cancelPreparedTrack);
        _transitionController.ResetTailTelemetry();
        _seekScheduler.Clear();
        _watchdog.Reset();
        _coordinator.InvalidatePendingLoads();
    }

    private void CompleteStopAndResetState(bool switchingTrack)
    {
        _playbackEnd = PlaybackEndState.None;
        _historyService?.OnPlaybackStopped();
        _currentPositionSeconds = 0;
        SetPlayingState(false);
        PlaybackStopped?.Invoke(switchingTrack);
    }

    private static readonly TimeSpan SlowStopWarningThreshold = TimeSpan.FromSeconds(5);

    private bool HasPlayerWorkToStop() =>
        !_player.IsStopped ||
        _player.HasPreparedTrack ||
        _player.IsCrossfading ||
        !string.IsNullOrWhiteSpace(_player.ActiveSource);

    private Task StopPlayerOnBackgroundAsync()
    {
        if (!HasPlayerWorkToStop())
            return Task.CompletedTask;

        // 将 Bass.ChannelPause / Bass.ChannelStop / Bass.StreamFree 与自定义流 Dispose 移出 UI 主线程，
        // 避免 Android 主线程切歌卡死（ANR）；若后台停流异常耗时，则记录当前停流阶段便于排查。
        return RunPlayerStopWithSlowStageLoggingAsync();
    }

    private async Task RunPlayerStopWithSlowStageLoggingAsync()
    {
        var startedAt = Stopwatch.GetTimestamp();
        var stopTask = Task.Run(_player.Stop);
        using var delayCts = new CancellationTokenSource();
        var warningDelay = Task.Delay(SlowStopWarningThreshold, delayCts.Token);
        var firstCompleted = await Task.WhenAny(stopTask, warningDelay).ConfigureAwait(false);
        if (ReferenceEquals(firstCompleted, stopTask))
        {
            delayCts.Cancel();
            await stopTask.ConfigureAwait(false);
            return;
        }

        _logger.LogWarning(
            "后台停止音频流耗时超过 {ThresholdSeconds:F1}s，当前停流阶段={StopStage}",
            SlowStopWarningThreshold.TotalSeconds,
            _player.ActiveStopStage);

        await stopTask.ConfigureAwait(false);
        _logger.LogWarning(
            "后台停止音频流最终完成，总耗时={ElapsedSeconds:F2}s",
            Stopwatch.GetElapsedTime(startedAt).TotalSeconds);
    }

    private void HandlePlayFailure(
        PlaybackQueueEntry entry,
        int requestVersion,
        PlaybackDiagnosticKind diagnosticKind,
        string stage,
        string detail,
        PlaybackSourceFailureReason? failureReason = null)
    {
        _consecutiveFailures++;
        _logger.LogWarning("{Stage} ({Failures}/{Max}): {Track}. Detail={Detail}",
            stage, _consecutiveFailures, MaxConsecutiveFailures, entry.Track.Name, detail);
        PlaybackError?.Invoke(entry.Track, stage, detail);
        EmitDiagnostic(diagnosticKind, PlaybackDiagnosticSeverity.Warning, stage, entry.Track.Name, entry.Track, failureReason);

        if (!IsCurrentPlayRequest(requestVersion))
            return;

        if (!_options.AutoAdvanceOnFailure)
            return;

        var retryScope = new TrackChangeScope(this);
        DispatchToHost(() =>
        {
            using var scope = retryScope;
            if (!IsCurrentPlayRequest(requestVersion))
                return;

            var removedIndex = -1;
            if (_options.RemoveOnFailure && !IsPersonalFmActive)
            {
                removedIndex = _queue.IndexOfEntry(entry.Id);
                if (_queue.RemoveEntry(entry.Id))
                {
                    _logger.LogInformation("已从队列中移除失败歌曲: {SongName}", entry.Track.Name);
                    QueueChanged?.Invoke();
                }
                else
                {
                    removedIndex = -1;
                }
            }

            if (IsPersonalFmActive)
            {
                _ = PlayNextAsync(PlaybackTriggerSource.AutoAdvance);
            }
            else if (_queue.Count > 0)
            {
                if (removedIndex >= 0)
                {
                    var next = _queue.Entries[removedIndex % _queue.Count];
                    _ = PlayEntryAsync(next, preservePersonalFm: false, triggerSource: PlaybackTriggerSource.AutoAdvance);
                }
                else
                {
                    _ = PlayNextAsync(PlaybackTriggerSource.AutoAdvance);
                }
            }
            else
            {
                Stop();
                EmitDiagnostic(
                    PlaybackDiagnosticKind.QueueExhausted,
                    PlaybackDiagnosticSeverity.Warning,
                    "播放失败",
                    "队列中没有可播放的歌曲");
            }
        });
    }

    internal void TriggerBackgroundRecovery(string reason)
    {
        var playVersion = Volatile.Read(ref _playRequestVersion);
        var watchdogVersion = _watchdog.Version;
        if (IsWatchdogSuppressed || !_isPlaying || Interlocked.CompareExchange(ref _isWatchdogRecovering, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                if (IsWatchdogSuppressed || !_isPlaying || _player.IsPaused ||
                    playVersion != Volatile.Read(ref _playRequestVersion) ||
                    watchdogVersion != _watchdog.Version)
                    return;

                var failed = _player.IsActiveRemoteSourceFailed;
                var recovered = !failed && _player.TryRecoverPlayback();
                _logger.LogWarning("{Reason}，尝试恢复音频输出: recovered={Recovered}", reason, recovered);
                if (!recovered)
                {
                    DispatchToHost(() =>
                    {
                        if (!IsCurrentPlayRequest(playVersion) || watchdogVersion != _watchdog.Version ||
                            IsWatchdogSuppressed || !_isPlaying || _remoteRecovery.IsActiveLocal ||
                            _currentEntry == null || (!failed && _remoteRecovery.ActiveSourceUrl == null))
                            return;

                        _ = TryRecoverRemoteSourceAsync(_currentEntry, playVersion, _currentPositionSeconds);
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "后台恢复音频输出失败");
            }
            finally
            {
                Interlocked.Exchange(ref _isWatchdogRecovering, 0);
            }
        });
    }

    internal async Task TryRecoverRemoteSourceAsync(PlaybackQueueEntry entry, int expectedPlayVersion, double resumePositionSeconds)
    {
        bool CanRecover() => IsCurrentPlayRequest(expectedPlayVersion) && _isPlaying &&
                             _currentEntry?.Id == entry.Id &&
                             _playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance);

        if (!CanRecover() || _remoteRecovery.IsActiveLocal || _playbackEnd != PlaybackEndState.None ||
            Volatile.Read(ref _pendingTrackChanges) != 0 || !_remoteRecovery.TryBeginRecovery())
            return;

        using var scope = new TrackChangeScope(this);
        await _playLock.WaitAsync().ConfigureAwait(CaptureContext);
        try
        {
            if (!CanRecover())
                return;

            if (_remoteRecovery.HasReachedAttemptLimit)
            {
                Pause(PlaybackPauseReason.SystemStop);
                return;
            }

            _remoteRecovery.RecordAttempt();
            var expired = _player.IsActiveRemoteUrlExpired;
            var originalUrl = _remoteRecovery.ActiveSourceUrl;
            var token = BeginLoad(expectedPlayVersion);
            SetBuffering(true);
            ResetTransitionPipelineCore(cancelPreparedTrack: true);
            _seekScheduler.Clear();
            _player.Pause();
            if (!string.IsNullOrWhiteSpace(originalUrl) && RemoteAudioCache.IsHttpUrl(originalUrl))
                RemoteAudioCache.Evict(originalUrl);

            foreach (var candidate in _remoteRecovery.BuildQualityCandidates(_musicQuality))
            {
                var source = await ResolveSourceAsync(entry.Track, candidate, token).ConfigureAwait(CaptureContext);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (RemoteSourceRecoveryState.ShouldRejectCandidate(source, expired, originalUrl))
                    continue;

                var loaded = await _coordinator.LoadAsync(
                    source.Source!,
                    entry.Track.Name,
                    1.0f,
                    GetAudioLoadTimeout(source.IsLocal),
                    token).ConfigureAwait(CaptureContext);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (!loaded)
                    continue;

                ConfigureLoadedTrack(entry.Track, source, candidate, expectedPlayVersion, token, resumePositionSeconds, recovering: true);
                _remoteRecovery.MarkRecoveryPosition(_currentPositionSeconds);

                var hostHooks = Volatile.Read(ref _hostHooks);
                if (hostHooks?.PrepareForPlaybackAsync != null)
                {
                    var prepared = await hostHooks.PrepareForPlaybackAsync(token).ConfigureAwait(CaptureContext);
                    if (!CanRecover() || token.IsCancellationRequested)
                        return;
                    if (!prepared)
                        break;
                }

                TryStartPreparedPlayback(PlaybackTriggerSource.AutoAdvance);
                return;
            }

            Pause(PlaybackPauseReason.SystemStop);
        }
        catch (OperationCanceledException) when (!scope.IsCurrent)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "恢复远程音源失败");
            if (CanRecover())
                Pause(PlaybackPauseReason.SystemStop);
        }
        finally
        {
            _remoteRecovery.EndRecovery();
            _playLock.Release();
        }
    }

    internal void HandlePlaybackEnded() => OnPlaybackEnded();

    private void OnPlaybackEnded()
    {
        if (_remoteRecovery.IsRecovering || Volatile.Read(ref _disposeState) != 0)
            return;

        // BASS 回调先阻止后台恢复，保持状态直到派发并启动下一首或回退停止。
        _playbackEnd = PlaybackEndState.Posted;
        DispatchToHost(async () =>
        {
            if (_playbackEnd != PlaybackEndState.Posted || Volatile.Read(ref _disposeState) != 0)
                return;

            if (!_isPlaying)
            {
                _playbackEnd = PlaybackEndState.None;
                return;
            }

            // 失效的渐进流也会产生 EOF，不能记为播完或跳过当前歌曲。
            if (!_remoteRecovery.IsActiveLocal && _currentEntry != null &&
                _player.IsActiveRemoteSourceFailed && Volatile.Read(ref _pendingTrackChanges) == 0)
            {
                if (_isSwitchingQuality)
                {
                    Interlocked.Increment(ref _playRequestVersion);
                    CancelAndDisposeLoadCancellation();
                }

                _playbackEnd = PlaybackEndState.None;
                await TryRecoverRemoteSourceAsync(_currentEntry, Volatile.Read(ref _playRequestVersion), _currentPositionSeconds)
                    .ConfigureAwait(CaptureContext);
                return;
            }

            _playbackEnd = PlaybackEndState.Advancing;
            NotifyTrackCompleted();
            if (Volatile.Read(ref _pendingTrackChanges) != 0)
                return;

            if (ShouldPauseInsteadOfAutoAdvance?.Invoke() == true)
            {
                _playbackEnd = PlaybackEndState.None;
                Pause(PlaybackPauseReason.SleepTimer);
                return;
            }

            using var scope = new TrackChangeScope(this);
            if (!IsPersonalFmActive && _queue.IsRepeatOneMode)
                await PlayEntryAsync(_currentEntry, preservePersonalFm: false, triggerSource: PlaybackTriggerSource.AutoAdvance)
                    .ConfigureAwait(CaptureContext);
            else
                await PlayNextAsync(PlaybackTriggerSource.AutoAdvance).ConfigureAwait(CaptureContext);
        });
    }

    private void DispatchToHost(Action work)
    {
        var dispatch = Volatile.Read(ref _hostHooks)?.DispatchCallback;
        if (dispatch != null)
            dispatch(work);
        else
            _ = Task.Run(work);
    }

    private void OnQueueCoreChanged(PlaybackQueueChange args) => QueueChangedDetailed?.Invoke(args);

    private void OnPersonalFmStateChanged() => PersonalFmStateChanged?.Invoke();

    private void OnPreparedNextEntryChanged(PlaybackQueueEntry? entry) => PreparedNextChanged?.Invoke(entry);

    private void SetCurrentEntry(
        PlaybackQueueEntry? entry,
        PlaybackTrackTransitionKind kind,
        bool isLocal = false,
        string? source = null)
    {
        var previous = _currentEntry;
        _currentEntry = entry;
        EntryChanged?.Invoke(entry);
        TrackChanged?.Invoke(entry?.Track);
        TrackTransitioned?.Invoke(new PlaybackTrackTransition(previous, entry, kind, isLocal, source));
    }

    private void NotifyTrackStarted(PlaybackQueueEntry entry)
    {
        _historyService?.OnTrackStarted(entry.Track);
        TrackStarted?.Invoke(entry);
    }

    private void NotifyTrackCompleted()
    {
        _historyService?.OnTrackCompleted();
        TrackCompleted?.Invoke();
    }

    private void SetPlayingState(bool isPlaying)
    {
        if (_isPlaying == isPlaying)
            return;

        _isPlaying = isPlaying;
        PlaybackStateChanged?.Invoke(isPlaying);
    }

    private void SetBuffering(bool isBuffering)
    {
        if (_isBuffering == isBuffering)
            return;

        _isBuffering = isBuffering;
        BufferingChanged?.Invoke(isBuffering);
    }

    private void SetQualitySwitching(bool isSwitching)
    {
        if (_isSwitchingQuality == isSwitching)
            return;

        _isSwitchingQuality = isSwitching;
        QualitySwitchingChanged?.Invoke(isSwitching);
    }

    private void EmitDiagnostic(
        PlaybackDiagnosticKind kind,
        PlaybackDiagnosticSeverity severity,
        string title,
        string message,
        Track? track = null,
        PlaybackSourceFailureReason? failureReason = null)
    {
        Diagnostic?.Invoke(new PlaybackDiagnosticEvent(kind, severity, title, message, track, failureReason));
    }

    private static string GetPlaybackSourceFailureDetail(PlaybackSourceFailureReason reason) => reason switch
    {
        PlaybackSourceFailureReason.Unavailable => "播放地址接口返回不可用",
        PlaybackSourceFailureReason.EmptyUrl => "播放地址接口未返回有效 URL",
        PlaybackSourceFailureReason.LoginRequired => "需要登录后才能获取播放地址",
        _ => $"未知音源解析错误: {reason}"
    };

    private static string GetQualitySwitchFailureMessage(PlaybackSourceFailureReason reason) => reason switch
    {
        PlaybackSourceFailureReason.LoginRequired => "登录后才能切换在线播放音质。",
        PlaybackSourceFailureReason.EmptyUrl => "没有获取到新的播放地址。",
        _ => "当前音质暂不可用，已保持原音质。"
    };

    private double ClampSeekSeconds(double targetSeconds)
    {
        if (double.IsNaN(targetSeconds) || double.IsInfinity(targetSeconds))
            return 0;

        var maxSeconds = _totalDurationSeconds > 0 ? _totalDurationSeconds : Math.Max(0, targetSeconds);
        return Math.Clamp(targetSeconds, 0, maxSeconds);
    }

    private TimeSpan GetAudioLoadTimeout(bool isLocal) =>
        isLocal ? _options.LocalLoadTimeout : _options.RemoteLoadTimeout;

    private readonly struct TrackChangeScope : IDisposable
    {
        private readonly PlaybackEngine _owner;
        private readonly int _version;
        public bool IsCurrent => _owner.IsCurrentPlayRequest(_version);

        public TrackChangeScope(PlaybackEngine owner)
        {
            _owner = owner;
            _version = Volatile.Read(ref owner._playRequestVersion);
            Interlocked.Increment(ref owner._pendingTrackChanges);
            owner._watchdog.Reset();
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _owner._pendingTrackChanges) == 0 &&
                _owner._playbackEnd == PlaybackEndState.Advancing &&
                Volatile.Read(ref _owner._disposeState) == 0)
            {
                _owner.Stop();
            }
        }
    }
}
