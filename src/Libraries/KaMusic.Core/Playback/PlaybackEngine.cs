using KaMusic.Core.Contracts;
using KaMusic.Core.History;
using KaMusic.Core.Radio;
using KuGou.Net.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;

namespace KaMusic.Core.Playback;

/// <summary>
///     <see cref="PlaybackEngine" /> 行为配置：支持桌面/无人值守与 CLI 非阻塞主循环等不同宿主策略。
/// </summary>
public sealed record PlaybackEngineOptions
{
    public bool AutoAdvanceOnFailure { get; init; } = true;
    public bool RemoveOnFailure { get; init; } = true;
    public bool SetupQueueBeforeResolve { get; init; }
    public bool ReplaceQueueIfMissingWithoutContext { get; init; }
    public bool NonBlockingStopAndReset { get; init; }
    public bool SyncPersonalFmIntoQueue { get; init; }
    public TimeSpan LocalLoadTimeout { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan RemoteLoadTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public Func<Track, bool>? RequiresAuth { get; init; }
    public Func<bool>? IsAuthenticated { get; init; }
}

/// <summary>
///     单通道播放引擎（基于 <see cref="Track" /> 与 <see cref="PlaybackQueueEntry" />）：
///     统一编排队列、音源解析与降档恢复、无缝过渡、串行 Seek、停滞看门狗、听歌历史与私人 FM。
/// </summary>
public sealed class PlaybackEngine : IDisposable
{
    public const int MaxConsecutiveFailures = 5;

    private readonly IPlaybackCoordinator _coordinator;
    private readonly DualTrackAudioPlayer _player;
    private readonly ITrackSourceRecoveryService _sourceRecovery;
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
    private readonly ILogger<PlaybackEngine> _logger;
    private readonly SemaphoreSlim _playLock = new(1, 1);

    private CancellationTokenSource? _loadCancellation;
    private long _transitionCleanupSequence;
    private int _playRequestVersion;
    private int _consecutiveFailures;
    private int _pendingTrackChanges;
    private int _isWatchdogRecovering;
    private int _disposeState;
    private volatile PlaybackEndState _playbackEnd;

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

    private enum PlaybackEndState { None, Advancing }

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
            () => Volatile.Read(ref _playRequestVersion),
            _logger);

        _transitionController.PreparedNextChanged += OnPreparedNextEntryChanged;
        _player.PlaybackEnded += OnPlaybackEnded;
        if (_personalFm != null)
            _personalFm.StateChanged += OnPersonalFmStateChanged;
    }

    public event Action<Track?>? TrackChanged;
    public event Action<PlaybackQueueEntry?>? EntryChanged;
    public event Action<PlaybackQueueEntry>? TrackStarted;
    public event Action? TrackCompleted;
    public event Action<bool>? PlaybackStateChanged;
    public event Action? QueueChanged;
    public event Action? PersonalFmStateChanged;
    public event Action<PlaybackQueueEntry>? LoginRequired;
    public event Action<Track, PlaybackSourceFailureReason>? SourceFailure;
    public event Action<Track, string, string>? PlaybackError;
    public event Action<PlaybackQueueEntry?>? PreparedNextChanged;
    public event Action<PlaybackQueueEntry?, PlaybackQueueEntry>? AutoCrossfadeCompleted;
    public event Action? CircuitBreakerTripped;

    public DualTrackAudioPlayer Player => _player;
    public PlaybackQueue Queue => _queue;
    public PlaybackGuard Guard => _playbackGuard;
    public PlaybackWatchdog Watchdog => _watchdog;
    public PlaybackAudioEffectsController AudioEffects => _audioEffects;
    public PersonalFmEngine? PersonalFm => _personalFm;

    public PlaybackQueueEntry? CurrentEntry => _currentEntry;
    public Track? CurrentTrack => _currentEntry?.Track;
    public IReadOnlyList<PlaybackQueueEntry> QueueEntries => _queue.Entries;
    public bool IsPlaying => _isPlaying;
    public bool IsBuffering => _isBuffering;
    public bool IsSwitchingQuality => _isSwitchingQuality;
    public bool HasPendingSeek => _seekScheduler.HasPending;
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
    public IReadOnlyList<Track> DisplayQueue => _personalFm is { IsActive: true } && !_options.SyncPersonalFmIntoQueue
        ? _personalFm.GetQueueTracks()
        : _queue.Items;

    private bool IsWatchdogSuppressed =>
        _playbackEnd != PlaybackEndState.None ||
        Volatile.Read(ref _pendingTrackChanges) != 0 ||
        _isSwitchingQuality ||
        Volatile.Read(ref _disposeState) != 0;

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

    public async Task<bool> PlayEntryAsync(
        PlaybackQueueEntry? entry,
        IReadOnlyList<PlaybackQueueEntry>? context = null,
        bool preservePersonalFm = false,
        PlaybackTriggerSource triggerSource = PlaybackTriggerSource.User)
    {
        if (entry == null || Volatile.Read(ref _disposeState) != 0)
            return false;

        if (IsAuthRequired(entry.Track))
        {
            LoginRequired?.Invoke(entry);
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
            _personalFm.Clear();

        await _playLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsCurrentPlayRequest(requestVersion))
                return false;

            if (_options.AutoAdvanceOnFailure && _consecutiveFailures >= MaxConsecutiveFailures)
            {
                _consecutiveFailures = 0;
                CircuitBreakerTripped?.Invoke();
                return false;
            }

            var activeEntry = entry;
            if (_options.SetupQueueBeforeResolve)
            {
                activeEntry = ApplyQueueForPlay(entry, context, preservePersonalFm);
                ResetTransitionPipelineCore(cancelPreparedTrack: false);
                _transitionController.ResetTailTelemetry();
                SetCurrentEntry(activeEntry);
                _seekScheduler.Clear();

                if (_player.IsCrossfading || _player.HasPreparedTrack)
                {
                    await Task.Run(() =>
                    {
                        _player.AbortCrossfade();
                        _player.CancelPrepared();
                    }).ConfigureAwait(false);
                }

                if (!IsCurrentPlayRequest(requestVersion))
                    return false;
            }

            var token = BeginLoad(requestVersion);
            var quality = _musicQuality;
            var sourceInfo = await ResolveSourceAsync(activeEntry.Track, quality, token).ConfigureAwait(false);
            if (!IsCurrentPlayRequest(requestVersion) || token.IsCancellationRequested)
                return false;

            if (!sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
            {
                SourceFailure?.Invoke(activeEntry.Track, sourceInfo.FailureReason);
                CancelAndDisposeLoadCancellation();
                if (sourceInfo.FailureReason == PlaybackSourceFailureReason.LoginRequired)
                    return false;

                HandlePlayFailure(activeEntry, requestVersion, "获取 URL 失败", sourceInfo.FailureReason.ToString());
                return false;
            }

            var resolvedAlbumAudioId = sourceInfo.ResolvedAlbumAudioId;
            if (!_options.SetupQueueBeforeResolve)
            {
                activeEntry = ApplyQueueForPlay(activeEntry, context, preservePersonalFm);
                if (resolvedAlbumAudioId > 0 && activeEntry.Track.AlbumAudioId <= 0)
                {
                    var updatedTrack = activeEntry.Track with { AlbumAudioId = resolvedAlbumAudioId };
                    activeEntry = activeEntry with { Track = updatedTrack };
                    _queue.UpdateEntryTrack(activeEntry.Id, updatedTrack);
                }

                ResetTransitionPipelineCore(cancelPreparedTrack: true);
                _transitionController.ResetTailTelemetry();
                SetCurrentEntry(activeEntry);
                StopAndResetCore(switchingTrack: true);
            }
            else if (resolvedAlbumAudioId > 0 && activeEntry.Track.AlbumAudioId <= 0)
            {
                var updatedTrack = activeEntry.Track with { AlbumAudioId = resolvedAlbumAudioId };
                activeEntry = activeEntry with { Track = updatedTrack };
                _queue.UpdateEntryTrack(activeEntry.Id, updatedTrack);
                SetCurrentEntry(activeEntry);
            }

            var loadSuccess = await _coordinator.LoadAsync(
                sourceInfo.Source,
                activeEntry.Track.Name,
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
                HandlePlayFailure(activeEntry, requestVersion, "获取到 URL 但播放失败", _player.LastErrorDetail ?? "加载音频流失败");
                return false;
            }

            ConfigureLoadedTrack(activeEntry.Track, sourceInfo, quality, requestVersion, token);
            if (!TryStartPreparedPlayback(triggerSource))
            {
                HandlePlayFailure(activeEntry, requestVersion, "音频流启动播放失败", _player.LastErrorDetail ?? "播放器启动输出失败");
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
        var request = await _personalFm.StartAsync(tracks, mode, songPoolId, startTrack).ConfigureAwait(false);
        if (!scope.IsCurrent || request == null)
            return false;

        return await PlayPersonalFmRequestAsync(request, PlaybackTriggerSource.User).ConfigureAwait(false);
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
            trackFinished).ConfigureAwait(false);
        if (!scope.IsCurrent || !result.Success || result.PlaybackRequest == null)
            return false;

        return await PlayPersonalFmRequestAsync(
            result.PlaybackRequest,
            trackFinished ? PlaybackTriggerSource.AutoAdvance : PlaybackTriggerSource.User).ConfigureAwait(false);
    }

    public async Task<bool> PlayPreviousPersonalFmAsync()
    {
        if (_personalFm == null)
            return false;

        using var scope = new TrackChangeScope(this);
        var request = await _personalFm.PlayPreviousAsync().ConfigureAwait(false);
        if (!scope.IsCurrent || request == null)
            return false;

        return await PlayPersonalFmRequestAsync(request, PlaybackTriggerSource.User).ConfigureAwait(false);
    }

    public async Task<bool> DislikeCurrentPersonalFmAsync()
    {
        if (_personalFm == null)
            return false;

        using var scope = new TrackChangeScope(this);
        var result = await _personalFm.DislikeCurrentAsync().ConfigureAwait(false);
        if (!scope.IsCurrent || !result.Success || result.PlaybackRequest == null)
            return false;

        return await PlayPersonalFmRequestAsync(result.PlaybackRequest, PlaybackTriggerSource.User).ConfigureAwait(false);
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
        _historyService?.FlushListening();
        _watchdog.Reset();
    }

    public void Resume(PlaybackTriggerSource source = PlaybackTriggerSource.User)
    {
        if (Volatile.Read(ref _disposeState) != 0 || !_playbackGuard.CanStartPlayback(source))
            return;

        if (!_player.IsStopped && TryStartPreparedPlayback(source))
            return;

        if (_player.TryRecoverPlayback())
        {
            _playbackGuard.OnPlaybackStarted(source);
            _watchdog.Reset();
            _isBuffering = false;
            SetPlayingState(true);
            return;
        }

        if (_currentEntry != null)
            _ = PlayEntryAsync(_currentEntry, preservePersonalFm: IsPersonalFmActive, triggerSource: source);
    }

    public void Stop()
    {
        if (_options.NonBlockingStopAndReset)
        {
            _playbackGuard.OnStopped();
            Interlocked.Increment(ref _playRequestVersion);
            CancelAndDisposeLoadCancellation();
            _remoteRecovery.SetActiveTrack(false, null, _musicQuality);
            _isBuffering = false;
            ResetTransitionPipelineCore(cancelPreparedTrack: false);
            _transitionController.ResetTailTelemetry();
            _seekScheduler.Clear();
            _watchdog.Reset();
            _coordinator.InvalidatePendingLoads();
            _playbackEnd = PlaybackEndState.None;
            _historyService?.OnPlaybackStopped();
            _currentPositionSeconds = 0;
            SetPlayingState(false);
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
        if (Volatile.Read(ref _disposeState) != 0 || _player.IsStopped)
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
        if (Volatile.Read(ref _disposeState) != 0 || _player.IsStopped)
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
        if (Volatile.Read(ref _disposeState) != 0 || _player.IsStopped)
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
        _player.SetVolume(_volume);
    }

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

        _musicQuality = quality;
        ResetTransitionPipeline(cancelPreparedTrack: true);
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
            return true;
        }

        var playVersion = Volatile.Read(ref _playRequestVersion);
        bool IsCurrent() => IsCurrentPlayRequest(playVersion) && _currentEntry?.Id == currentEntry.Id &&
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
            var sourceInfo = await ResolveSourceAsync(currentEntry.Track, quality, token).ConfigureAwait(false);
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
            ResetTransitionPipelineCore(cancelPreparedTrack: true);
            _player.Stop();

            var loaded = await _coordinator.LoadAsync(
                sourceInfo.Source,
                currentEntry.Track.Name,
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

            ConfigureLoadedTrack(currentEntry.Track, sourceInfo, quality, playVersion, token, resumePosition);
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
        _queue.SetRepeatOneMode(enabled, _isPersonalFmQueue);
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
            QueueChanged?.Invoke();
            return entry;
        }

        var added = _queue.AddEntryToNext(entry);
        ResetTransitionPipeline(cancelPreparedTrack: true);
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
            QueueChanged?.Invoke();
            return;
        }

        _queue.AddToNext(track, CurrentTrack);
        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), IsPersonalFmActive);
        QueueChanged?.Invoke();
    }

    public void AddToEnd(IEnumerable<Track> tracks)
    {
        if (_personalFm is { IsActive: true })
            _personalFm.Clear();

        _isPersonalFmQueue = false;
        _queue.AddToEnd(tracks as IReadOnlyList<Track> ?? tracks.ToList());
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
        if (IsPersonalFmActive || !_queue.Move(oldIndex, newIndex))
            return false;

        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingEntry(), isPersonalFmActive: false);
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

    public void SaveQueueCache()
    {
        if (!IsPersonalFmActive)
            _queueCacheStore?.Save(_queue.Items, CurrentTrack, _queue.CurrentIndex);
    }

    public bool RestoreCachedQueue()
    {
        var snapshot = _queueCacheStore?.Load();
        if (snapshot is not { Tracks.Count: > 0 })
            return false;

        _queue.Restore(snapshot.Tracks);
        var currentIndex = PlaybackQueueCacheStore.ResolveCurrentIndex(
            _queue.Items,
            snapshot.CurrentTrackKey,
            snapshot.CurrentIndex);

        _queue.SelectIndex(currentIndex);
        var current = _queue.CurrentEntry;
        SetCurrentEntry(current);
        _totalDurationSeconds = current?.Track.DurationSeconds ?? 0;
        _currentPositionSeconds = 0;
        QueueChanged?.Invoke();
        return true;
    }

    /// <summary>
    ///     播放状态推进节拍：由宿主主循环或后台定时器定期调用，更新进度、看门狗、历史统计与无缝切歌。
    /// </summary>
    public void Tick(AudioAnalysisSnapshot? preReadAnalysis = null, bool runWatchdog = true)
    {
        if (Volatile.Read(ref _disposeState) != 0 || _playbackEnd != PlaybackEndState.None || _seekScheduler.HasPending)
            return;

        if (runWatchdog && !IsWatchdogSuppressed && _isPlaying && !_remoteRecovery.IsActiveLocal &&
            _currentEntry != null && _player.IsActiveRemoteUrlExpired)
        {
            _ = TryRecoverRemoteSourceAsync(_currentEntry, Volatile.Read(ref _playRequestVersion), _currentPositionSeconds);
            return;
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

            return;
        }

        _watchdog.ClearStoppedMarker();
        _isBuffering = _player.IsStalled;

        var pos = _player.GetPosition().TotalSeconds;
        _currentPositionSeconds = pos;
        _remoteRecovery.ResetAttemptsIfProgressed(pos);

        if (runWatchdog)
        {
            var stallDecision = _watchdog.EvaluateProgressStall(pos, _isPlaying, _player.IsPaused, IsWatchdogSuppressed);
            if (stallDecision == WatchdogDecision.TriggerRecovery)
                TriggerBackgroundRecovery("检测到音频播放进度持续停滞");
        }

        _historyService?.Tick(pos, _playbackSpeed, _isPlaying && !_player.IsPaused && !_isBuffering && !_isSwitchingQuality);

        var totalDuration = _totalDurationSeconds > 0 ? _totalDurationSeconds : _player.GetDuration().TotalSeconds;
        var remainingSec = Math.Max(0, totalDuration - pos);
        var transitionAllowed = _isSeamlessTransitionEnabled &&
                                !(_queue.IsRepeatOneMode && !_isPersonalFmQueue) &&
                                (IsPersonalFmActive || _queue.Count > 1);
        var (canRun, needsPreload, needsSamples) = _transitionController.EvaluateWindow(
            transitionAllowed,
            IsWatchdogSuppressed,
            totalDuration,
            remainingSec);

        if (needsSamples)
            _transitionController.CaptureTailTelemetry(preReadAnalysis ?? _player.GetActiveAnalysisSnapshot());

        _transitionController.TryCompleteFinishedCrossfade();
        if (!canRun)
            return;

        var requestVersion = Volatile.Read(ref _playRequestVersion);
        var loadCts = Volatile.Read(ref _loadCancellation);
        if (loadCts == null || loadCts.IsCancellationRequested)
            return;

        if (needsPreload)
            _ = _transitionController.EnsurePreparedNextAsync(
                GetUpcomingEntry(),
                requestVersion,
                () => Volatile.Read(ref _playRequestVersion),
                transitionAllowed,
                loadCts.Token);

        if (remainingSec <= SeamlessTransitionPlanner.AnalysisWindowSec)
            _ = _transitionController.EnsureTransitionAnalysisAsync(
                _currentEntry,
                totalDuration,
                requestVersion,
                () => Volatile.Read(ref _playRequestVersion),
                loadCts.Token);

        if (_transitionController.TryStartAutoCrossfade(
                remainingSec,
                pos,
                _preserveOutro,
                GetUpcomingEntry(),
                _isPlaying || _player.IsPlaying,
                _playbackGuard,
                out var commit))
        {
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
            SetCurrentEntry(commit.Track);
            _seekScheduler.Clear();
            _currentPositionSeconds = 0;
            _totalDurationSeconds = commit.Track.Track.DurationSeconds > 0
                ? commit.Track.Track.DurationSeconds
                : _player.GetDuration().TotalSeconds;
            if (_audioEffects.IsVolumeNormalizationEnabled && !commit.NormalizationReady && !_player.IsActiveLiveStream)
            {
                var activeSource = _player.ActiveSource ?? commit.Source;
                if (!string.IsNullOrWhiteSpace(activeSource))
                {
                    if (_audioEffects.TryGetCachedNormalizationGain(activeSource, commit.IsLocal, out var cachedGain))
                        _player.SetActiveNormalizationGain(cachedGain);
                    else
                        _ = ApplyActiveNormalizationInBackgroundAsync(
                            requestVersion,
                            activeSource,
                            commit.IsLocal,
                            commit.Track.Track.DurationSeconds,
                            loadCts.Token);
                }
            }
            NotifyTrackStarted(commit.Track);
            AutoCrossfadeCompleted?.Invoke(previous, commit.Track);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        _transitionController.PreparedNextChanged -= OnPreparedNextEntryChanged;
        _player.PlaybackEnded -= OnPlaybackEnded;
        if (_personalFm != null)
            _personalFm.StateChanged -= OnPersonalFmStateChanged;
        CancelAndDisposeLoadCancellation();
        _transitionController.Dispose();
        _seekScheduler.Dispose();
        _personalFm?.Clear();
        _queue.Clear();
        GC.SuppressFinalize(this);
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
            if (_options.SyncPersonalFmIntoQueue)
                return _queue.Entries.Count > 1 ? _queue.Entries[1] : null;

            return _personalFm.UpcomingTrack is { } upcoming ? PlaybackQueueEntry.Create(upcoming) : null;
        }

        if (_currentEntry == null)
            return null;

        if (_queue.IsRepeatOneMode)
            return _options.SyncPersonalFmIntoQueue ? null : _currentEntry;

        if (_queue.Count <= 1)
            return null;

        var next = _queue.GetNextEntry();
        return next == null || next.Id == _currentEntry.Id ? null : next;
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
        _historyService?.OnPlaybackStopped();
        _currentPositionSeconds = 0;
        SetPlayingState(false);
    }

    private void HandlePlayFailure(PlaybackQueueEntry entry, int requestVersion, string stage, string detail)
    {
        _consecutiveFailures++;
        _logger.LogWarning("{Stage} ({Failures}/{Max}): {Track}. Detail={Detail}",
            stage, _consecutiveFailures, MaxConsecutiveFailures, entry.Track.Name, detail);
        PlaybackError?.Invoke(entry.Track, stage, detail);

        if (!IsCurrentPlayRequest(requestVersion))
            return;

        if (!_options.AutoAdvanceOnFailure)
            return;

        var removedIndex = -1;
        if (_options.RemoveOnFailure && !IsPersonalFmActive)
        {
            removedIndex = _queue.IndexOfEntry(entry.Id);
            if (_queue.RemoveEntry(entry.Id))
                QueueChanged?.Invoke();
            else
                removedIndex = -1;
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
        }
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
                    _currentEntry != null && (failed || _remoteRecovery.ActiveSourceUrl != null))
                {
                    _ = TryRecoverRemoteSourceAsync(_currentEntry, playVersion, _currentPositionSeconds);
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

    private async Task TryRecoverRemoteSourceAsync(PlaybackQueueEntry entry, int expectedPlayVersion, double resumePositionSeconds)
    {
        bool CanRecover() => IsCurrentPlayRequest(expectedPlayVersion) && _isPlaying &&
                             _currentEntry?.Id == entry.Id &&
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
            ResetTransitionPipelineCore(cancelPreparedTrack: true);
            _seekScheduler.Clear();
            _player.Pause();
            if (!string.IsNullOrWhiteSpace(originalUrl) && RemoteAudioCache.IsHttpUrl(originalUrl))
                RemoteAudioCache.Evict(originalUrl);

            foreach (var candidate in _remoteRecovery.BuildQualityCandidates(_musicQuality))
            {
                var source = await ResolveSourceAsync(entry.Track, candidate, token).ConfigureAwait(false);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (RemoteSourceRecoveryState.ShouldRejectCandidate(source, expired, originalUrl))
                    continue;

                var loaded = await _coordinator.LoadAsync(
                    source.Source!,
                    entry.Track.Name,
                    1.0f,
                    GetAudioLoadTimeout(source.IsLocal),
                    token).ConfigureAwait(false);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (!loaded)
                    continue;

                ConfigureLoadedTrack(entry.Track, source, candidate, expectedPlayVersion, token, resumePositionSeconds, recovering: true);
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

            if (!_remoteRecovery.IsActiveLocal && _currentEntry != null &&
                _player.IsActiveRemoteSourceFailed && Volatile.Read(ref _pendingTrackChanges) == 0)
            {
                await TryRecoverRemoteSourceAsync(_currentEntry, Volatile.Read(ref _playRequestVersion), _currentPositionSeconds)
                    .ConfigureAwait(false);
                return;
            }

            _playbackEnd = PlaybackEndState.Advancing;
            NotifyTrackCompleted();
            if (Volatile.Read(ref _pendingTrackChanges) != 0)
                return;

            using var scope = new TrackChangeScope(this);
            await PlayNextAsync(PlaybackTriggerSource.AutoAdvance).ConfigureAwait(false);
        });
    }

    private void OnPersonalFmStateChanged() => PersonalFmStateChanged?.Invoke();

    private void OnPreparedNextEntryChanged(PlaybackQueueEntry? entry) => PreparedNextChanged?.Invoke(entry);

    private void SetCurrentEntry(PlaybackQueueEntry? entry)
    {
        _currentEntry = entry;
        EntryChanged?.Invoke(entry);
        TrackChanged?.Invoke(entry?.Track);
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
