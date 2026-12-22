using KaMusic.Core.Contracts;
using KaMusic.Core.History;
using KaMusic.Core.Radio;
using KuGou.Net.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;

namespace KaMusic.Core.Playback;

/// <summary>
///     单通道播放引擎（基于 <see cref="Track" />）：
///     统一编排队列、音源解析与降档恢复、无缝过渡、串行 Seek、停滞看门狗、听歌历史与私人 FM，
///     供 CLI、后台服务及无头集成测试直接复用。
/// </summary>
public sealed class PlaybackEngine : IDisposable
{
    public const int MaxConsecutiveFailures = 5;
    private static readonly TimeSpan LocalAudioLoadTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RemoteAudioLoadTimeout = TimeSpan.FromSeconds(60);

    private readonly IPlaybackCoordinator _coordinator;
    private readonly DualTrackAudioPlayer _player;
    private readonly ITrackSourceRecoveryService _sourceRecovery;
    private readonly PlaybackQueue _queue;
    private readonly PlaybackQueueCacheStore _queueCacheStore;
    private readonly PlaybackHistoryService _historyService;
    private readonly PersonalFmEngine _personalFm;
    private readonly PlaybackAudioEffectsController _audioEffects;
    private readonly SeamlessTransitionController _transitionController;
    private readonly PlaybackGuard _playbackGuard = new();
    private readonly PlaybackWatchdog _watchdog;
    private readonly SeekScheduler _seekScheduler;
    private readonly RemoteSourceRecoveryState _remoteRecovery = new();
    private readonly ILogger<PlaybackEngine> _logger;
    private readonly SemaphoreSlim _playLock = new(1, 1);

    private CancellationTokenSource? _loadCancellation;
    private int _playRequestVersion;
    private int _consecutiveFailures;
    private int _pendingTrackChanges;
    private int _isWatchdogRecovering;
    private int _disposeState;
    private volatile PlaybackEndState _playbackEnd;

    private Track? _currentTrack;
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

    private enum PlaybackEndState { None, Advancing }

    public PlaybackEngine(
        IPlaybackCoordinator coordinator,
        ITrackSourceRecoveryService sourceRecovery,
        PlaybackQueueCacheStore queueCacheStore,
        PlaybackHistoryService historyService,
        PersonalFmEngine personalFm,
        ITransitionAnalysisService? transitionAnalysisService = null,
        PlaybackWatchdog? watchdog = null,
        PlaybackQueue? queue = null,
        ILogger<PlaybackEngine>? logger = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _player = coordinator.Player;
        _sourceRecovery = sourceRecovery ?? throw new ArgumentNullException(nameof(sourceRecovery));
        _queueCacheStore = queueCacheStore ?? throw new ArgumentNullException(nameof(queueCacheStore));
        _historyService = historyService ?? throw new ArgumentNullException(nameof(historyService));
        _personalFm = personalFm ?? throw new ArgumentNullException(nameof(personalFm));
        _queue = queue ?? new PlaybackQueue();
        _watchdog = watchdog ?? new PlaybackWatchdog();
        _logger = logger ?? NullLogger<PlaybackEngine>.Instance;

        _audioEffects = new PlaybackAudioEffectsController(_coordinator);
        _transitionController = new SeamlessTransitionController(
            () => _coordinator,
            _audioEffects,
            transitionAnalysisService ?? new ManagedBassTransitionAnalysisService(),
            (track, ct) => _sourceRecovery.ResolveWithRecoveryAsync(track, _musicQuality, ct).WaitAsync(ct),
            GetAudioLoadTimeout,
            _logger);
        _seekScheduler = new SeekScheduler(
            target => _player.SetPosition(target),
            () => Volatile.Read(ref _playRequestVersion),
            _logger);

        _player.PlaybackEnded += OnPlaybackEnded;
        _personalFm.StateChanged += OnPersonalFmStateChanged;
    }

    public event Action<Track?>? TrackChanged;
    public event Action<bool>? PlaybackStateChanged;
    public event Action? QueueChanged;
    public event Action? PersonalFmStateChanged;
    public event Action<Track, PlaybackSourceFailureReason>? SourceFailure;
    public event Action<Track, string, string>? PlaybackError;
    public event Action? CircuitBreakerTripped;

    public DualTrackAudioPlayer Player => _player;
    public PlaybackQueue Queue => _queue;
    public PlaybackGuard Guard => _playbackGuard;
    public PlaybackWatchdog Watchdog => _watchdog;
    public PlaybackAudioEffectsController AudioEffects => _audioEffects;
    public PersonalFmEngine PersonalFm => _personalFm;

    public Track? CurrentTrack => _currentTrack;
    public bool IsPlaying => _isPlaying;
    public bool IsBuffering => _isBuffering;
    public bool IsSwitchingQuality => _isSwitchingQuality;
    public double CurrentPositionSeconds => _currentPositionSeconds;
    public double TotalDurationSeconds => _totalDurationSeconds;
    public float Volume => _volume;
    public float PlaybackSpeed => _playbackSpeed;
    public string MusicQuality => _musicQuality;
    public bool IsSeamlessTransitionEnabled => _isSeamlessTransitionEnabled;
    public bool PreserveOutro => _preserveOutro;
    public bool IsPersonalFmActive => _personalFm.IsActive;
    public bool IsRepeatOneMode => _queue.IsRepeatOneMode;
    public bool IsShuffleMode => _queue.IsShuffleMode;
    public IReadOnlyList<Track> DisplayQueue => _personalFm.IsActive ? _personalFm.GetQueueTracks() : _queue.Items;

    private bool IsWatchdogSuppressed =>
        _playbackEnd != PlaybackEndState.None ||
        Volatile.Read(ref _pendingTrackChanges) != 0 ||
        _isSwitchingQuality ||
        Volatile.Read(ref _disposeState) != 0;

    public async Task<bool> PlayAsync(
        Track? track,
        IReadOnlyList<Track>? context = null,
        bool preservePersonalFm = false,
        PlaybackTriggerSource triggerSource = PlaybackTriggerSource.User)
    {
        if (track == null || Volatile.Read(ref _disposeState) != 0)
            return false;

        if (!_playbackGuard.CanStartPlayback(triggerSource))
        {
            if (_isPlaying || _player.IsPlaying)
                Pause(PlaybackPauseReason.RouteDisconnect);
            return false;
        }

        var requestVersion = Interlocked.Increment(ref _playRequestVersion);
        CancelAndDisposeLoadCancellation();
        using var scope = new TrackChangeScope(this);

        if (!preservePersonalFm && _personalFm.IsActive)
            _personalFm.Clear();

        await _playLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsCurrentPlayRequest(requestVersion))
                return false;

            if (_consecutiveFailures >= MaxConsecutiveFailures)
            {
                _consecutiveFailures = 0;
                CircuitBreakerTripped?.Invoke();
                return false;
            }

            var token = BeginLoad(requestVersion);
            var quality = _musicQuality;
            var sourceInfo = await ResolveSourceAsync(track, quality, token).ConfigureAwait(false);
            if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested)
                return false;

            if (!sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
            {
                SourceFailure?.Invoke(track, sourceInfo.FailureReason);
                CancelAndDisposeLoadCancellation();
                if (sourceInfo.FailureReason == PlaybackSourceFailureReason.LoginRequired)
                    return false;

                HandlePlayFailure(track, requestVersion, "获取 URL 失败", sourceInfo.FailureReason.ToString());
                return false;
            }

            if (sourceInfo.ResolvedAlbumAudioId > 0 && track.AlbumAudioId <= 0)
                track = track with { AlbumAudioId = sourceInfo.ResolvedAlbumAudioId };

            if (!_personalFm.IsActive)
            {
                _queue.Setup(track, context);
                QueueChanged?.Invoke();
            }

            _transitionController.Reset(cancelPreparedTrack: true);
            _transitionController.ResetTailTelemetry();
            SetCurrentTrack(track);
            StopAndResetCore(switchingTrack: true);

            var loadSuccess = await _coordinator.LoadAsync(
                sourceInfo.Source,
                track.Name,
                normalizationGain: 1.0f,
                GetAudioLoadTimeout(sourceInfo.IsLocal),
                token).ConfigureAwait(false);

            if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested)
            {
                if (loadSuccess)
                    _player.Stop();
                return false;
            }

            if (!loadSuccess)
            {
                HandlePlayFailure(track, requestVersion, "获取到 URL 但播放失败", _player.LastErrorDetail ?? "加载音频流失败");
                return false;
            }

            ConfigureLoadedTrack(track, sourceInfo, quality, requestVersion, token);
            if (!TryStartPreparedPlayback(triggerSource))
            {
                HandlePlayFailure(track, requestVersion, "音频流启动播放失败", _player.LastErrorDetail ?? "播放器启动输出失败");
                return false;
            }

            _consecutiveFailures = 0;
            _historyService.OnTrackStarted(track);
            return true;
        }
        catch (OperationCanceledException) when (!scope.IsCurrent)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PlaybackEngine 播放出错");
            if (scope.IsCurrent)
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
        if (_personalFm.IsActive)
            return PlayNextPersonalFmAsync(triggerSource == PlaybackTriggerSource.AutoAdvance);

        var next = _queue.GetNext(_currentTrack);
        return PlayAsync(next, preservePersonalFm: false, triggerSource: triggerSource);
    }

    public Task<bool> PlayPreviousAsync()
    {
        if (_personalFm.IsActive)
            return PlayPreviousPersonalFmAsync();

        var previous = _queue.GetPrevious(_currentTrack);
        return PlayAsync(previous);
    }

    public async Task<bool> StartPersonalFmAsync(
        IReadOnlyList<Track> tracks,
        PersonalFmMode mode,
        PersonalFmSongPoolId songPoolId,
        Track? startTrack = null)
    {
        using var scope = new TrackChangeScope(this);
        var request = await _personalFm.StartAsync(tracks, mode, songPoolId, startTrack).ConfigureAwait(false);
        if (!scope.IsCurrent || request == null)
            return false;

        return await PlayAsync(request.Track, request.ContextTracks, preservePersonalFm: true).ConfigureAwait(false);
    }

    public async Task<bool> PlayNextPersonalFmAsync(bool trackFinished = false)
    {
        using var scope = new TrackChangeScope(this);
        var isOverplay = trackFinished || (_totalDurationSeconds > 0 && _currentPositionSeconds >= Math.Max(0, _totalDurationSeconds - 2));
        var result = await _personalFm.PlayNextAsync(
            Math.Max(0, (int)Math.Floor(_currentPositionSeconds)),
            isOverplay,
            trackFinished).ConfigureAwait(false);
        if (!scope.IsCurrent || !result.Success || result.PlaybackRequest == null)
            return false;

        return await PlayAsync(
            result.PlaybackRequest.Track,
            result.PlaybackRequest.ContextTracks,
            preservePersonalFm: true,
            triggerSource: trackFinished ? PlaybackTriggerSource.AutoAdvance : PlaybackTriggerSource.User).ConfigureAwait(false);
    }

    public async Task<bool> PlayPreviousPersonalFmAsync()
    {
        using var scope = new TrackChangeScope(this);
        var request = await _personalFm.PlayPreviousAsync().ConfigureAwait(false);
        if (!scope.IsCurrent || request == null)
            return false;

        return await PlayAsync(request.Track, request.ContextTracks, preservePersonalFm: true).ConfigureAwait(false);
    }

    public async Task<bool> DislikeCurrentPersonalFmAsync()
    {
        using var scope = new TrackChangeScope(this);
        var result = await _personalFm.DislikeCurrentAsync().ConfigureAwait(false);
        if (!scope.IsCurrent || !result.Success || result.PlaybackRequest == null)
            return false;

        return await PlayAsync(result.PlaybackRequest.Track, result.PlaybackRequest.ContextTracks, preservePersonalFm: true)
            .ConfigureAwait(false);
    }

    public void TogglePlayPause()
    {
        if (_isPlaying || _player.IsPlaying)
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

        if (cancelPendingChange && (Volatile.Read(ref _pendingTrackChanges) != 0 || _isSwitchingQuality))
        {
            Interlocked.Increment(ref _playRequestVersion);
            CancelAndDisposeLoadCancellation();
        }

        _playbackEnd = PlaybackEndState.None;
        _player.Pause();
        _isBuffering = false;
        SetPlayingState(false);
        _historyService.FlushListening();
        _watchdog.Reset();
    }

    public void Resume(PlaybackTriggerSource source = PlaybackTriggerSource.User)
    {
        if (Volatile.Read(ref _disposeState) != 0 || !_playbackGuard.CanStartPlayback(source) || _currentTrack == null)
            return;

        if (_player.IsStopped || !TryStartPreparedPlayback(source))
            _ = PlayAsync(_currentTrack, preservePersonalFm: _personalFm.IsActive, triggerSource: source);
    }

    public void Stop() => StopAndResetCore(switchingTrack: false);

    public void SeekTo(TimeSpan target)
    {
        if (Volatile.Read(ref _disposeState) != 0 || _player.IsStopped)
            return;

        var seconds = ClampSeekSeconds(target.TotalSeconds);
        _currentPositionSeconds = seconds;
        _watchdog.Reset();
        if (_player.IsCrossfading)
        {
            _player.AbortCrossfade();
            _transitionController.Reset(cancelPreparedTrack: false);
        }

        _seekScheduler.Schedule(TimeSpan.FromSeconds(seconds));
    }

    public void SeekRelative(TimeSpan delta) =>
        SeekTo(TimeSpan.FromSeconds(_currentPositionSeconds) + delta);

    public void SetVolume(float volume)
    {
        _volume = Math.Clamp(volume, 0f, 1f);
        _player.SetVolume(_volume);
    }

    public void SetPlaybackSpeed(float speed)
    {
        _playbackSpeed = Math.Clamp(speed, 0.5f, 2.0f);
        _player.SetPlaybackSpeed(_playbackSpeed);
    }

    public void SetSeamlessTransitionEnabled(bool enabled)
    {
        if (_isSeamlessTransitionEnabled == enabled)
            return;

        _isSeamlessTransitionEnabled = enabled;
        if (!enabled)
        {
            _player.AbortCrossfade();
            _transitionController.Reset(cancelPreparedTrack: true);
        }
    }

    public void SetPreserveOutro(bool enabled) => _preserveOutro = enabled;

    public void SetQualityPreference(string quality)
    {
        if (AudioQuality.IsKnown(quality))
            _musicQuality = quality;
    }

    public async Task<bool> SwitchQualityAsync(string quality)
    {
        if (!AudioQuality.IsKnown(quality))
            return false;

        if (string.Equals(_musicQuality, quality, StringComparison.OrdinalIgnoreCase))
            return true;

        var currentTrack = _currentTrack;
        if (currentTrack == null)
        {
            _musicQuality = quality;
            return true;
        }

        var playVersion = Volatile.Read(ref _playRequestVersion);
        bool IsCurrent() => IsCurrentPlayRequest(playVersion) && ReferenceEquals(currentTrack, _currentTrack) &&
                            _playbackEnd == PlaybackEndState.None;

        await _playLock.WaitAsync().ConfigureAwait(false);
        var replacingStream = false;
        try
        {
            if (!IsCurrent())
                return false;

            _isSwitchingQuality = true;
            _watchdog.Reset();
            var token = BeginLoad(playVersion);
            var sourceInfo = await ResolveSourceAsync(currentTrack, quality, token).ConfigureAwait(false);
            if (!IsCurrent() || token.IsCancellationRequested)
                return false;

            if (sourceInfo.IsLocal)
            {
                _musicQuality = quality;
                return true;
            }

            if (!sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
                return false;

            var wasPlaying = _isPlaying;
            var resumePosition = _currentPositionSeconds;
            replacingStream = true;
            _transitionController.Reset(cancelPreparedTrack: true);
            _player.Stop();

            var loaded = await _coordinator.LoadAsync(
                sourceInfo.Source,
                currentTrack.Name,
                normalizationGain: 1.0f,
                GetAudioLoadTimeout(sourceInfo.IsLocal),
                token).ConfigureAwait(false);
            if (!IsCurrent() || token.IsCancellationRequested)
                return false;

            if (!loaded)
            {
                Pause(PlaybackPauseReason.SystemStop);
                return false;
            }

            ConfigureLoadedTrack(currentTrack, sourceInfo, quality, playVersion, token, resumePosition);
            if (wasPlaying && _isPlaying && !TryStartPreparedPlayback(PlaybackTriggerSource.AutoAdvance))
                return false;

            _musicQuality = quality;
            return true;
        }
        catch (OperationCanceledException) when (!IsCurrent())
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PlaybackEngine 切换音质失败");
            if (IsCurrent() && replacingStream)
                Pause(PlaybackPauseReason.SystemStop);
            return false;
        }
        finally
        {
            _isSwitchingQuality = false;
            _playLock.Release();
        }
    }

    public bool ToggleShuffle()
    {
        var enabled = _queue.ToggleShuffle(_currentTrack);
        _transitionController.Reset(cancelPreparedTrack: true);
        QueueChanged?.Invoke();
        return enabled;
    }

    public bool ToggleRepeatOne()
    {
        var enabled = _queue.ToggleRepeatOne(_currentTrack);
        _transitionController.Reset(cancelPreparedTrack: true);
        QueueChanged?.Invoke();
        return enabled;
    }

    public void AddToNext(Track track)
    {
        if (_personalFm.IsActive && _personalFm.AddToNext(track))
        {
            _transitionController.Reset(cancelPreparedTrack: true);
            return;
        }

        _queue.AddToNext(track, _currentTrack);
        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingTrack(), _personalFm.IsActive);
        QueueChanged?.Invoke();
    }

    public void AddToEnd(IEnumerable<Track> tracks)
    {
        if (_personalFm.IsActive)
            _personalFm.Clear();

        _queue.AddToEnd(tracks as IReadOnlyList<Track> ?? tracks.ToList());
        QueueChanged?.Invoke();
    }

    public bool RemoveFromQueue(Track track)
    {
        var removed = _queue.Remove(track);
        if (removed)
        {
            _transitionController.InvalidateIfUpcomingChanged(GetUpcomingTrack(), _personalFm.IsActive);
            QueueChanged?.Invoke();
        }

        return removed;
    }

    public bool MoveQueueItem(int oldIndex, int newIndex)
    {
        if (_personalFm.IsActive || !_queue.Move(oldIndex, newIndex))
            return false;

        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingTrack(), isPersonalFmActive: false);
        QueueChanged?.Invoke();
        return true;
    }

    public void ClearQueue()
    {
        _personalFm.Clear();
        _queue.Clear();
        Stop();
        QueueChanged?.Invoke();
    }

    public void SaveQueueCache()
    {
        if (!_personalFm.IsActive)
            _queueCacheStore.Save(_queue.Items, _currentTrack);
    }

    public bool RestoreCachedQueue()
    {
        var snapshot = _queueCacheStore.Load();
        if (snapshot is not { Tracks.Count: > 0 })
            return false;

        _queue.Restore(snapshot.Tracks);
        var current = snapshot.Tracks.FirstOrDefault(track =>
                          string.Equals(PlaybackQueueCacheStore.BuildTrackKey(track), snapshot.CurrentTrackKey, StringComparison.Ordinal))
                      ?? snapshot.Tracks[0];
        SetCurrentTrack(current);
        _totalDurationSeconds = current.DurationSeconds;
        _currentPositionSeconds = 0;
        QueueChanged?.Invoke();
        return true;
    }

    /// <summary>
    ///     播放状态推进节拍：由宿主主循环或后台定时器定期调用，更新进度、看门狗、历史统计与无缝切歌。
    /// </summary>
    public void Tick()
    {
        if (Volatile.Read(ref _disposeState) != 0 || _playbackEnd != PlaybackEndState.None || _seekScheduler.HasPending)
            return;

        if (!IsWatchdogSuppressed && _isPlaying && !_remoteRecovery.IsActiveLocal &&
            _currentTrack != null && _player.IsActiveRemoteUrlExpired)
        {
            _ = TryRecoverRemoteSourceAsync(_currentTrack, Volatile.Read(ref _playRequestVersion), _currentPositionSeconds);
            return;
        }

        if (_player.IsStopped)
        {
            var stoppedDecision = _watchdog.EvaluateStoppedWhilePlaying(_isPlaying, IsWatchdogSuppressed);
            if (stoppedDecision == WatchdogDecision.TriggerRecovery)
                TriggerBackgroundRecovery("检测到音频意外停止");
            else if (stoppedDecision == WatchdogDecision.PauseStopped)
                Pause(PlaybackPauseReason.SystemStop);
            return;
        }

        _watchdog.ClearStoppedMarker();
        _isBuffering = _player.IsStalled;

        var pos = _player.GetPosition().TotalSeconds;
        _currentPositionSeconds = pos;
        _remoteRecovery.ResetAttemptsIfProgressed(pos);

        var stallDecision = _watchdog.EvaluateProgressStall(pos, _isPlaying, _player.IsPaused, IsWatchdogSuppressed);
        if (stallDecision == WatchdogDecision.TriggerRecovery)
            TriggerBackgroundRecovery("检测到音频播放进度持续停滞");

        _historyService.Tick(pos, _playbackSpeed, _isPlaying && !_player.IsPaused && !_isBuffering && !_isSwitchingQuality);

        var remainingSec = Math.Max(0, _totalDurationSeconds - pos);
        var (canRun, needsPreload, needsSamples) = _transitionController.EvaluateWindow(
            _isSeamlessTransitionEnabled,
            IsWatchdogSuppressed,
            _totalDurationSeconds,
            remainingSec);

        if (needsSamples)
            _transitionController.CaptureTailTelemetry(_player.GetActiveAnalysisSnapshot());

        _transitionController.TryCompleteFinishedCrossfade();
        if (!canRun)
            return;

        var requestVersion = Volatile.Read(ref _playRequestVersion);
        var loadCts = _loadCancellation;
        if (loadCts == null || loadCts.IsCancellationRequested)
            return;

        if (needsPreload)
            _ = _transitionController.EnsurePreparedNextAsync(
                GetUpcomingTrack(),
                requestVersion,
                () => Volatile.Read(ref _playRequestVersion),
                _isSeamlessTransitionEnabled,
                loadCts.Token);

        if (remainingSec <= SeamlessTransitionPlanner.AnalysisWindowSec)
            _ = _transitionController.EnsureTransitionAnalysisAsync(
                _currentTrack,
                _totalDurationSeconds,
                requestVersion,
                () => Volatile.Read(ref _playRequestVersion),
                loadCts.Token);

        if (_transitionController.TryStartAutoCrossfade(
                remainingSec,
                pos,
                _preserveOutro,
                GetUpcomingTrack(),
                _isPlaying,
                _playbackGuard,
                out var commit))
        {
            _playbackEnd = PlaybackEndState.None;
            _watchdog.Reset();
            _remoteRecovery.SetActiveTrack(commit.IsLocal, commit.Source, _musicQuality);
            _playbackGuard.OnPlaybackStarted(PlaybackTriggerSource.AutoAdvance);
            _personalFm.AdvanceForAutoTransition(commit.Track);
            _historyService.OnTrackCompleted();
            SetCurrentTrack(commit.Track);
            _seekScheduler.Clear();
            _currentPositionSeconds = 0;
            _totalDurationSeconds = commit.Track.DurationSeconds > 0
                ? commit.Track.DurationSeconds
                : _player.GetDuration().TotalSeconds;
            _historyService.OnTrackStarted(commit.Track);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        _player.PlaybackEnded -= OnPlaybackEnded;
        _personalFm.StateChanged -= OnPersonalFmStateChanged;
        CancelAndDisposeLoadCancellation();
        _transitionController.Dispose();
        _seekScheduler.Dispose();
        _personalFm.Clear();
        _queue.Clear();
        GC.SuppressFinalize(this);
    }

    private Track? GetUpcomingTrack()
    {
        if (_personalFm.IsActive)
            return _personalFm.UpcomingTrack;

        if (_currentTrack == null)
            return null;

        if (_queue.IsRepeatOneMode)
            return _currentTrack;

        if (_queue.Count <= 1)
            return null;

        var next = _queue.GetNext(_currentTrack);
        return ReferenceEquals(next, _currentTrack) ? null : next;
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

    private void CancelAndDisposeLoadCancellation()
    {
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

        _playbackGuard.OnPlaybackStarted(source);
        _watchdog.Reset();
        _isBuffering = false;
        SetPlayingState(true);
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
        if (!switchingTrack)
        {
            _playbackGuard.OnStopped();
            Interlocked.Increment(ref _playRequestVersion);
            CancelAndDisposeLoadCancellation();
            _remoteRecovery.SetActiveTrack(false, null, _musicQuality);
        }

        _isBuffering = false;
        _transitionController.Reset(cancelPreparedTrack: true);
        _transitionController.ResetTailTelemetry();
        _seekScheduler.Clear();
        _watchdog.Reset();
        _coordinator.InvalidatePendingLoads();
        _player.Stop();
        _playbackEnd = PlaybackEndState.None;
        _historyService.OnPlaybackStopped();
        _currentPositionSeconds = 0;
        SetPlayingState(false);
    }

    private void HandlePlayFailure(Track track, int requestVersion, string stage, string detail)
    {
        _consecutiveFailures++;
        _logger.LogWarning("{Stage} ({Failures}/{Max}): {Track}. Detail={Detail}",
            stage, _consecutiveFailures, MaxConsecutiveFailures, track.Name, detail);
        PlaybackError?.Invoke(track, stage, detail);

        if (!IsCurrentPlayRequest(requestVersion))
            return;

        if (!_personalFm.IsActive && _queue.Remove(track))
            QueueChanged?.Invoke();

        if (_personalFm.IsActive || _queue.Count > 0)
            _ = PlayNextAsync(PlaybackTriggerSource.AutoAdvance);
        else
            Stop();
    }

    private void TriggerBackgroundRecovery(string reason)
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
                if (!recovered && IsCurrentPlayRequest(playVersion) && watchdogVersion == _watchdog.Version &&
                    !IsWatchdogSuppressed && _isPlaying && !_remoteRecovery.IsActiveLocal &&
                    _currentTrack != null && (failed || _remoteRecovery.ActiveSourceUrl != null))
                {
                    _ = TryRecoverRemoteSourceAsync(_currentTrack, playVersion, _currentPositionSeconds);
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

    private async Task TryRecoverRemoteSourceAsync(Track track, int expectedPlayVersion, double resumePositionSeconds)
    {
        bool CanRecover() => IsCurrentPlayRequest(expectedPlayVersion) && _isPlaying &&
                             ReferenceEquals(_currentTrack, track) &&
                             _playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance);

        if (!CanRecover() || _remoteRecovery.IsActiveLocal || _playbackEnd != PlaybackEndState.None ||
            Volatile.Read(ref _pendingTrackChanges) != 0 || !_remoteRecovery.TryBeginRecovery())
            return;

        using var scope = new TrackChangeScope(this);
        await _playLock.WaitAsync().ConfigureAwait(false);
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
            _isBuffering = true;
            _transitionController.Reset(cancelPreparedTrack: true);
            _seekScheduler.Clear();
            _player.Pause();
            if (!string.IsNullOrWhiteSpace(originalUrl) && RemoteAudioCache.IsHttpUrl(originalUrl))
                RemoteAudioCache.Evict(originalUrl);

            foreach (var candidate in _remoteRecovery.BuildQualityCandidates(_musicQuality))
            {
                var source = await ResolveSourceAsync(track, candidate, token).ConfigureAwait(false);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (RemoteSourceRecoveryState.ShouldRejectCandidate(source, expired, originalUrl))
                    continue;

                var loaded = await _coordinator.LoadAsync(
                    source.Source!,
                    track.Name,
                    1.0f,
                    GetAudioLoadTimeout(source.IsLocal),
                    token).ConfigureAwait(false);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (!loaded)
                    continue;

                ConfigureLoadedTrack(track, source, candidate, expectedPlayVersion, token, resumePositionSeconds, recovering: true);
                _remoteRecovery.MarkRecoveryPosition(_currentPositionSeconds);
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

    private void OnPlaybackEnded()
    {
        if (_remoteRecovery.IsRecovering || Volatile.Read(ref _disposeState) != 0)
            return;

        _ = Task.Run(async () =>
        {
            if (!_isPlaying || Volatile.Read(ref _disposeState) != 0)
                return;

            if (!_remoteRecovery.IsActiveLocal && _currentTrack != null &&
                _player.IsActiveRemoteSourceFailed && Volatile.Read(ref _pendingTrackChanges) == 0)
            {
                await TryRecoverRemoteSourceAsync(_currentTrack, Volatile.Read(ref _playRequestVersion), _currentPositionSeconds)
                    .ConfigureAwait(false);
                return;
            }

            _playbackEnd = PlaybackEndState.Advancing;
            _historyService.OnTrackCompleted();
            if (Volatile.Read(ref _pendingTrackChanges) != 0)
                return;

            using var scope = new TrackChangeScope(this);
            if (!_personalFm.IsActive && _queue.IsRepeatOneMode)
                await PlayAsync(_currentTrack, triggerSource: PlaybackTriggerSource.AutoAdvance).ConfigureAwait(false);
            else
                await PlayNextAsync(PlaybackTriggerSource.AutoAdvance).ConfigureAwait(false);
        });
    }

    private void OnPersonalFmStateChanged() => PersonalFmStateChanged?.Invoke();

    private void SetCurrentTrack(Track? track)
    {
        _currentTrack = track;
        TrackChanged?.Invoke(track);
    }

    private void SetPlayingState(bool isPlaying)
    {
        if (_isPlaying == isPlaying)
            return;

        _isPlaying = isPlaying;
        PlaybackStateChanged?.Invoke(isPlaying);
    }

    private double ClampSeekSeconds(double targetSeconds)
    {
        if (double.IsNaN(targetSeconds) || double.IsInfinity(targetSeconds))
            return 0;

        var maxSeconds = _totalDurationSeconds > 0 ? _totalDurationSeconds : Math.Max(0, targetSeconds);
        return Math.Clamp(targetSeconds, 0, maxSeconds);
    }

    private static TimeSpan GetAudioLoadTimeout(bool isLocal) =>
        isLocal ? LocalAudioLoadTimeout : RemoteAudioLoadTimeout;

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
