using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using SimpleAudio;
using KaMusic.Core.Playback;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    private const long WatchdogStallThresholdMs = 6000;
    private const long WatchdogStoppedThresholdMs = 1500;
    private const int MaxWatchdogRecoveryAttempts = 2;
    private const int MaxRemoteSourceRecoveryAttempts = 2;
    private bool _activeTrackIsLocal;
    private string? _activeTrackSourceUrl;
    private string _activeTrackQuality = string.Empty;
    private int _remoteSourceRecoveryAttempts;
    private int _isRecoveringRemoteSource;
    private double _remoteRecoveryPosition;

    private enum PlaybackEndState { None, Posted, Advancing }
    private volatile PlaybackEndState _playbackEnd;
    private int _pendingTrackChanges;
    private int _watchdogVersion;

    private bool IsWatchdogSuppressed =>
        _playbackEnd != PlaybackEndState.None || Volatile.Read(ref _pendingTrackChanges) != 0 ||
        IsSwitchingQuality || Volatile.Read(ref _disposeState) != 0;

    // FM 上报、等待播放锁、解析和加载可能嵌套或重叠。最后一个请求退出前不能恢复旧流。
    private readonly struct TrackChange : IDisposable
    {
        private readonly PlayerViewModel _owner;
        private readonly int _version;
        public bool IsCurrent => _owner.IsCurrentPlayRequest(_version);

        public TrackChange(PlayerViewModel owner)
        {
            _owner = owner;
            _version = Volatile.Read(ref owner._playRequestVersion);
            Interlocked.Increment(ref owner._pendingTrackChanges);
            owner.ResetPlaybackWatchdog();
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _owner._pendingTrackChanges) == 0 &&
                _owner._playbackEnd == PlaybackEndState.Advancing && Volatile.Read(ref _owner._disposeState) == 0)
            {
                // 队列耗尽、FM 无可用曲目或解析终止，旧流已经自然结束。
                _owner.StopAndReset();
            }
        }
    }

    private void OnPlaybackTimerTick(object? sender, EventArgs e)
    {
        if (_playbackEnd != PlaybackEndState.None)
            return;

        if (IsDraggingProgress || HasPendingSeek())
        {
            _historyService.ResetListeningPosition();
            return;
        }

        if (!IsWatchdogSuppressed && IsPlayingAudio && !_activeTrackIsLocal &&
            CurrentPlayingSong != null && _player.IsActiveRemoteUrlExpired)
        {
            _ = TryRecoverRemoteSourceAsync(CurrentPlayingSong, Volatile.Read(ref _playRequestVersion),
                CurrentPlaybackPositionSeconds);
            return;
        }

        if (_player.IsStopped)
        {
            HandleStoppedWhilePlayingWatchdog();
            return;
        }

        _watchdogStoppedSinceTick = 0;
        IsBuffering = _player.IsStalled;

        var pos = _player.GetPosition();
        _lastKnownPositionSeconds = pos.TotalSeconds;

        // Transition analysis consumes its telemetry once. A queue change
        // invalidates the pending profile and enables sampling again.
        var canRunTransition = IsSeamlessTransitionEnabled &&
            !_player.IsCrossfading &&
            !_player.IsActiveLiveStream &&
            TotalDurationSeconds > 0 &&
            !IsWatchdogSuppressed;
        var remainingSec = Math.Max(0, TotalDurationSeconds - pos.TotalSeconds);
        var needsTransitionPreload = canRunTransition && remainingSec <= PreloadWindowSec;
        var needsTransitionSamples = canRunTransition &&
            remainingSec <= AnalysisWindowSec &&
            !_autoTransitionStarted &&
            !_isAnalyzingTransition &&
            !_player.IsPreparedLiveStream &&
            (_preparingNextSong != null || _preparedNextSong != null) &&
            (_pendingTransitionProfile == null || _pendingTransitionSong != _preparedNextSong);

        var tickPolicy = ResolvePlaybackTickPolicy(needsTransitionPreload, needsTransitionSamples);
        ApplyPlaybackTimerInterval(tickPolicy.Interval);

        if (tickPolicy.SuppressUiPositionUpdates)
            _systemMediaSessionService.UpdateTimeline(pos.TotalSeconds, TotalDurationSeconds);
        else
            SetCurrentPositionSilently(pos.TotalSeconds);

        CheckPlaybackStallWatchdog(pos.TotalSeconds);
        _historyService.Tick(
            pos.TotalSeconds,
            PlaybackSpeed,
            IsPlayingAudio && !_player.IsPaused && !IsBuffering && !IsSwitchingQuality);

        var runVisualizer = IsNowPlayingVisualizerEnabled && !tickPolicy.SuppressVisualizer;
        if (runVisualizer || needsTransitionSamples)
        {
            var analysisSnapshot = _player.GetActiveAnalysisSnapshot();
            if (IsSeamlessTransitionEnabled)
                CaptureTailTelemetry(analysisSnapshot);
            if (runVisualizer)
                UpdateNowPlayingVisualizer(analysisSnapshot);
        }

        if (!_isDelayingVisualSwitch && tickPolicy.SyncLyrics)
        {
            var previousLine = CurrentLyricLine;
            SyncCurrentLyricFromPosition(pos.TotalMilliseconds);
            if (!ReferenceEquals(previousLine, CurrentLyricLine) && IsBackgroundSuspended)
                ApplyPlaybackTimerInterval(ResolvePlaybackTickPolicy(needsTransitionPreload, needsTransitionSamples).Interval);
        }

        if (_autoTransitionStarted &&
            !_player.IsCrossfading &&
            _pendingTransitionProfile == null &&
            _pendingTransitionSong == null &&
            _preparedNextTrack == null &&
            _preparedNextSong == null)
        {
            ResetTransitionPipeline(false);
        }

        if (!canRunTransition)
            return;

        var requestVersion = _playRequestVersion;
        var currentLoadCts = _loadCancellation;
        if (currentLoadCts == null || currentLoadCts.IsCancellationRequested)
            return;

        if (remainingSec <= PreloadWindowSec)
            _ = EnsurePreparedNextTrackAsync(requestVersion, currentLoadCts.Token);

        if (remainingSec <= AnalysisWindowSec)
            _ = EnsureTransitionAnalysisAsync(requestVersion, currentLoadCts.Token);

        TryStartAutoCrossfade(remainingSec, pos.TotalSeconds);
    }

    public void SetBackgroundExecutionState(
        bool isInBackground,
        bool isScreenInteractive = true,
        bool hasActiveFloatingLyrics = false)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        var wasSuspended = IsBackgroundSuspended;
        var wasSyncingLyrics = ResolveCurrentPlaybackTickPolicy().SyncLyrics;

        _isAppInBackground = isInBackground;
        _isScreenInteractive = isScreenInteractive;
        _hasActiveFloatingLyrics = hasActiveFloatingLyrics;

        var nowSuspended = IsBackgroundSuspended;
        var nextPolicy = ResolveCurrentPlaybackTickPolicy();
        ApplyPlaybackTimerInterval(nextPolicy.Interval);

        if (wasSuspended && !nowSuspended)
        {
            SyncForegroundPlaybackState();
            return;
        }

        if (!wasSuspended && nowSuspended)
        {
            _historyService.FlushListening();
            return;
        }

        if (nowSuspended && !wasSyncingLyrics && nextPolicy.SyncLyrics)
        {
            var posSeconds = ReadAuthoritativePositionSeconds();
            _lastKnownPositionSeconds = posSeconds;
            if (!_isDelayingVisualSwitch)
                SyncCurrentLyricFromPosition(posSeconds * 1000, preserveExistingText: true);
            _systemMediaSessionService.UpdateTimeline(posSeconds, TotalDurationSeconds);
            ApplyPlaybackTimerInterval(ResolveCurrentPlaybackTickPolicy().Interval);
        }
    }

    private void SyncForegroundPlaybackState()
    {
        var posSeconds = ReadAuthoritativePositionSeconds();
        _lastKnownPositionSeconds = posSeconds;
        if (!IsDraggingProgress && !HasPendingSeek())
        {
            SetCurrentPositionSilently(posSeconds);
            if (!_isDelayingVisualSwitch)
                SyncCurrentLyricFromPosition(posSeconds * 1000, preserveExistingText: true);
        }

        NowPlayingArtworkOpacity = 1;
        NowPlayingArtworkTranslateY = 0;
        NowPlayingLyricsOpacity = 1;
        NowPlayingLyricsTranslateY = 0;
    }

    private double ReadAuthoritativePositionSeconds()
    {
        if (!_player.IsStopped && (IsPlayingAudio || _player.IsPaused))
            return _player.GetPosition().TotalSeconds;
        return _lastKnownPositionSeconds;
    }

    private PlaybackTickPolicy ResolveCurrentPlaybackTickPolicy()
    {
        var canRunTransition = IsSeamlessTransitionEnabled &&
            !_player.IsCrossfading &&
            !_player.IsActiveLiveStream &&
            TotalDurationSeconds > 0 &&
            !IsWatchdogSuppressed;
        var remainingSec = Math.Max(0, TotalDurationSeconds - CurrentPlaybackPositionSeconds);
        var needsTransitionPreload = canRunTransition && remainingSec <= PreloadWindowSec;
        var needsTransitionSamples = canRunTransition &&
            remainingSec <= AnalysisWindowSec &&
            !_autoTransitionStarted &&
            !_isAnalyzingTransition &&
            !_player.IsPreparedLiveStream &&
            (_preparingNextSong != null || _preparedNextSong != null) &&
            (_pendingTransitionProfile == null || _pendingTransitionSong != _preparedNextSong);
        return ResolvePlaybackTickPolicy(needsTransitionPreload, needsTransitionSamples);
    }

    private PlaybackTickPolicy ResolvePlaybackTickPolicy(bool needsTransitionPreload, bool needsTransitionSamples)
    {
        var isWordLevel = CurrentLyricLine is { IsKrcWordLevel: true, Words.Count: > 0 };
        return PlaybackBackgroundPolicy.Resolve(
            _isAppInBackground,
            _isScreenInteractive,
            _hasActiveFloatingLyrics,
            isWordLevel,
            needsTransitionPreload,
            needsTransitionSamples);
    }

    private void ApplyPlaybackTimerInterval(TimeSpan interval)
    {
        if (_playbackTimer.Interval != interval)
            _playbackTimer.Interval = interval;
    }

    public void BeginProgressDrag()
    {
        IsDraggingProgress = true;
    }

    public void CancelProgressDrag()
    {
        IsDraggingProgress = false;
    }

    public void CommitProgressDrag(double targetSeconds)
    {
        if (!IsDraggingProgress)
            return;

        IsDraggingProgress = false;
        var clamped = ClampSeekSeconds(targetSeconds);
        ResetPlaybackWatchdog();
        SetCurrentPositionSilently(clamped);
        RequestSeek(clamped);
    }

    private void ResetPlaybackWatchdog()
    {
        Interlocked.Increment(ref _watchdogVersion);
        _watchdogLastPositionSeconds = -1;
        _watchdogStalledSinceTick = 0;
        _watchdogStoppedSinceTick = 0;
        _watchdogRecoveryAttempts = 0;
    }

    private void HandleStoppedWhilePlayingWatchdog()
    {
        if (!IsPlayingAudio || IsWatchdogSuppressed)
            return;

        var now = Environment.TickCount64;
        if (_watchdogStoppedSinceTick == 0)
        {
            _watchdogStoppedSinceTick = now;
            return;
        }

        if (now - _watchdogStoppedSinceTick < WatchdogStoppedThresholdMs)
            return;

        _watchdogStoppedSinceTick = now;
        if (_watchdogRecoveryAttempts < MaxWatchdogRecoveryAttempts)
        {
            _watchdogRecoveryAttempts++;
            TriggerBackgroundPlaybackRecovery("检测到音频意外停止");
        }
        else
        {
            PausePlayback(PlaybackPauseReason.SystemStop);
        }
    }

    private void CheckPlaybackStallWatchdog(double positionSeconds)
    {
        if (IsWatchdogSuppressed)
            return;

        if (!IsPlayingAudio || _player.IsPaused)
        {
            _watchdogStalledSinceTick = 0;
            _watchdogLastPositionSeconds = positionSeconds;
            return;
        }

        if (_remoteSourceRecoveryAttempts > 0 && positionSeconds > _remoteRecoveryPosition + 2)
            _remoteSourceRecoveryAttempts = 0;

        if (_watchdogLastPositionSeconds < 0 || Math.Abs(positionSeconds - _watchdogLastPositionSeconds) >= 0.005)
        {
            _watchdogLastPositionSeconds = positionSeconds;
            _watchdogStalledSinceTick = 0;
            _watchdogRecoveryAttempts = 0;
            return;
        }

        var now = Environment.TickCount64;
        if (_watchdogStalledSinceTick == 0)
        {
            _watchdogStalledSinceTick = now;
            return;
        }

        if (now - _watchdogStalledSinceTick < WatchdogStallThresholdMs ||
            _watchdogRecoveryAttempts >= MaxWatchdogRecoveryAttempts)
        {
            return;
        }

        _watchdogStalledSinceTick = now;
        _watchdogRecoveryAttempts++;
        TriggerBackgroundPlaybackRecovery("检测到音频播放进度持续停滞");
    }

    private void TriggerBackgroundPlaybackRecovery(string reason)
    {
        var playVersion = Volatile.Read(ref _playRequestVersion);
        var watchdogVersion = Volatile.Read(ref _watchdogVersion);
        if (IsWatchdogSuppressed || !IsPlayingAudio ||
            Interlocked.CompareExchange(ref _isWatchdogRecovering, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (IsWatchdogSuppressed || !IsPlayingAudio || _player.IsPaused ||
                    playVersion != Volatile.Read(ref _playRequestVersion) ||
                    watchdogVersion != Volatile.Read(ref _watchdogVersion))
                {
                    return;
                }

                var failed = _player.IsActiveRemoteSourceFailed;
                var recovered = !failed && _player.TryRecoverPlayback();
                _logger.LogWarning("{Reason}，尝试恢复音频输出: recovered={Recovered}", reason, recovered);
                if (!recovered)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsCurrentPlayRequest(playVersion) || watchdogVersion != Volatile.Read(ref _watchdogVersion) ||
                            IsWatchdogSuppressed || !IsPlayingAudio || _activeTrackIsLocal ||
                            CurrentPlayingSong == null || (!failed && _activeTrackSourceUrl == null))
                            return;

                        _ = TryRecoverRemoteSourceAsync(CurrentPlayingSong, playVersion, CurrentPlaybackPositionSeconds);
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

    private void SetActiveTrack(bool isLocal, string? source, string quality, bool recovering = false)
    {
        _activeTrackIsLocal = isLocal;
        _activeTrackSourceUrl = source;
        _activeTrackQuality = quality;
        if (!recovering)
            _remoteSourceRecoveryAttempts = 0;
    }

    private async Task TryRecoverRemoteSourceAsync(SongItem song, int expectedPlayVersion, double resumePositionSeconds)
    {
        bool CanRecover() => IsCurrentPlayRequest(expectedPlayVersion) && IsPlayingAudio &&
            ReferenceEquals(CurrentPlayingSong, song) && _playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance);

        if (!CanRecover() || _activeTrackIsLocal || _playbackEnd != PlaybackEndState.None ||
            Volatile.Read(ref _pendingTrackChanges) != 0 ||
            Interlocked.CompareExchange(ref _isRecoveringRemoteSource, 1, 0) != 0)
            return;

        using var change = new TrackChange(this);
        await _playSongLock.WaitAsync();
        try
        {
            if (!CanRecover())
                return;
            if (_remoteSourceRecoveryAttempts >= MaxRemoteSourceRecoveryAttempts)
            {
                PausePlayback(PlaybackPauseReason.SystemStop);
                return;
            }

            _remoteSourceRecoveryAttempts++;
            var expired = _player.IsActiveRemoteUrlExpired;
            var originalUrl = _activeTrackSourceUrl;
            var quality = string.IsNullOrWhiteSpace(_activeTrackQuality) ? MusicQuality : _activeTrackQuality;
            var rank = AudioQuality.GetRank(quality);
            var token = BeginLoad(expectedPlayVersion);
            IsBuffering = true;
            _playbackTimer.Stop();
            ResetTransitionPipeline(true);
            ClearPendingSeeks();
            _player.Pause();
            if (!string.IsNullOrWhiteSpace(originalUrl) && RemoteAudioCache.IsHttpUrl(originalUrl))
                RemoteAudioCache.Evict(originalUrl);

            // Ordered 按音质升序排列，临时降一档不改用户偏好。
            string[] candidates = rank > 0 ? [quality, AudioQuality.Ordered[rank - 1]] : [quality];
            foreach (var candidate in candidates)
            {
                var source = await ResolvePlaybackSourceAsync(song, token, candidate);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (!source.Success || string.IsNullOrWhiteSpace(source.Source) ||
                    (expired && string.Equals(originalUrl, source.Source, StringComparison.Ordinal)))
                    continue;

                var loaded = await _playbackCoordinator.LoadAsync(source.Source, song.Name, 1.0f,
                    GetAudioLoadTimeout(source.IsLocal), token);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (!loaded)
                    continue;

                ConfigureLoadedTrack(song, source, candidate, expectedPlayVersion, token, resumePositionSeconds, recovering: true);
                _remoteRecoveryPosition = CurrentPositionSeconds;
                var prepared = await _systemMediaSessionService.PrepareForPlaybackAsync(token);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (!prepared)
                    break;
                TryStartPreparedPlayback(PlaybackTriggerSource.AutoAdvance);
                return;
            }

            PausePlayback(PlaybackPauseReason.SystemStop);
        }
        catch (OperationCanceledException) when (!change.IsCurrent)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "恢复远程音源失败");
            if (CanRecover())
                PausePlayback(PlaybackPauseReason.SystemStop);
        }
        finally
        {
            Interlocked.Exchange(ref _isRecoveringRemoteSource, 0);
            _playSongLock.Release();
        }
    }

    private void SetCurrentPositionSilently(double seconds)
    {
        _lastKnownPositionSeconds = seconds;
        _suppressSeekOnPositionChange = true;
        try
        {
            CurrentPositionSeconds = seconds;
        }
        finally
        {
            _suppressSeekOnPositionChange = false;
        }
    }

    private double ClampSeekSeconds(double targetSeconds)
    {
        if (double.IsNaN(targetSeconds) || double.IsInfinity(targetSeconds))
            return 0;

        var maxSeconds = TotalDurationSeconds > 0
            ? TotalDurationSeconds
            : Math.Max(0, targetSeconds);
        return Math.Clamp(targetSeconds, 0, maxSeconds);
    }

    private void RequestSeek(double targetSeconds)
    {
        _systemMediaSessionService.UpdateTimeline(targetSeconds, TotalDurationSeconds);
        SyncCurrentLyricFromPosition(targetSeconds * 1000);

        if (_player.IsStopped)
            return;

        if (_player.IsCrossfading)
        {
            _player.AbortCrossfade();
            ResetTransitionPipeline(false);
        }

        ScheduleSeek(TimeSpan.FromSeconds(targetSeconds));
    }

    private void ScheduleSeek(TimeSpan target)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        var playVersion = Volatile.Read(ref _playRequestVersion);
        var shouldStartWorker = false;
        lock (_seekGate)
        {
            _pendingSeekTarget = target;
            _pendingSeekPlayVersion = playVersion;
            _seekSequence++;
            if (!_isSeekWorkerRunning)
            {
                _isSeekWorkerRunning = true;
                shouldStartWorker = true;
            }
        }

        if (shouldStartWorker)
            _ = Task.Run(ProcessPendingSeeksAsync);
    }

    private void ProcessPendingSeeksAsync()
    {
        while (true)
        {
            TimeSpan target;
            int playVersion;
            long sequence;

            lock (_seekGate)
            {
                if (!_pendingSeekTarget.HasValue)
                {
                    _isSeekWorkerRunning = false;
                    return;
                }

                target = _pendingSeekTarget.Value;
                playVersion = _pendingSeekPlayVersion;
                sequence = _seekSequence;
            }

            if (Volatile.Read(ref _disposeState) != 0 ||
                playVersion != Volatile.Read(ref _playRequestVersion))
            {
                lock (_seekGate)
                {
                    if (_seekSequence == sequence)
                    {
                        _pendingSeekTarget = null;
                        _isSeekWorkerRunning = false;
                        return;
                    }
                }

                continue;
            }

            try
            {
                _player.SetPosition(target);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "后台跳转音频进度失败: {Target}", target);
            }

            lock (_seekGate)
            {
                if (_seekSequence == sequence)
                {
                    _pendingSeekTarget = null;
                    _isSeekWorkerRunning = false;
                    return;
                }
            }
        }
    }

    private bool HasPendingSeek()
    {
        lock (_seekGate)
        {
            return _isSeekWorkerRunning || _pendingSeekTarget.HasValue;
        }
    }

    private void ClearPendingSeeks()
    {
        lock (_seekGate)
        {
            _seekSequence++;
            _pendingSeekTarget = null;
        }
    }

    partial void OnCurrentPositionSecondsChanged(double value)
    {
        if (IsDraggingProgress)
            return;

        _systemMediaSessionService.UpdateTimeline(value, TotalDurationSeconds);

        if (_suppressSeekOnPositionChange)
            return;

        RequestSeek(ClampSeekSeconds(value));
    }

    [RelayCommand]
    private void SeekToLyricLine(TimeSpan position)
    {
        var targetSeconds = ClampSeekSeconds(position.TotalSeconds);
        IsDraggingProgress = false;
        SetCurrentPositionSilently(targetSeconds);
        RequestSeek(targetSeconds);
    }

    partial void OnMusicVolumeChanged(float value)
    {
        _player.SetVolume(value);
        if (SettingsManager.Settings.MusicVolume == value)
            return;

        SettingsManager.Settings.MusicVolume = value;
        SettingsManager.Save();
    }

    partial void OnPlaybackSpeedChanged(float value)
    {
        var normalized = Math.Clamp(value, 0.5f, 2.0f);
        _player.SetPlaybackSpeed(normalized);
        if (SettingsManager.Settings.PlaybackSpeed != normalized)
        {
            SettingsManager.Settings.PlaybackSpeed = normalized;
            SettingsManager.Save();
        }

        var selection = FormatPlaybackSpeedSelection(normalized);
        if (!string.Equals(PlaybackSpeedSelection, selection, StringComparison.Ordinal))
            SetPlaybackSpeedSelectionSilently(selection);
    }

    partial void OnDisplayedPlayingSongChanged(SongItem? value)
    {
        BeginNowPlayingSongTransition();
        _ = _systemMediaSessionService.UpdateSongAsync(value);
        _systemMediaSessionService.UpdateTimeline(CurrentPlaybackPositionSeconds, TotalDurationSeconds);
    }

    partial void OnIsLikedChanged(bool value)
    {
        _systemMediaSessionService.UpdateFavoriteState(value);
    }

    partial void OnIsPlayingAudioChanged(bool value)
    {
        _systemMediaSessionService.UpdatePlaybackState(value);
    }

    partial void OnTotalDurationSecondsChanged(double value)
    {
        _systemMediaSessionService.UpdateTimeline(CurrentPlaybackPositionSeconds, value);
    }

    partial void OnMusicQualityChanged(string value)
    {
        if (SettingsManager.Settings.MusicQuality != value)
        {
            SettingsManager.Settings.MusicQuality = value;
            SettingsManager.Save();
        }

        if (!string.Equals(QualitySelection, value, StringComparison.OrdinalIgnoreCase))
            SetQualitySelectionSilently(value);
    }

    partial void OnQualitySelectionChanged(string value)
    {
        if (_isSyncingQualitySelection)
            return;

        if (string.IsNullOrWhiteSpace(value))
            return;

        if (string.Equals(value, MusicQuality, StringComparison.OrdinalIgnoreCase))
            return;

        _ = SwitchQualityAsync(value);
    }

    partial void OnPlaybackSpeedSelectionChanged(string value)
    {
        if (_isSyncingPlaybackSpeedSelection)
            return;

        if (!TryParsePlaybackSpeedSelection(value, out var speed))
            return;

        if (Math.Abs(PlaybackSpeed - speed) < 0.001f)
            return;

        PlaybackSpeed = speed;
    }

    [RelayCommand]
    private void SetPlaybackSpeedOption(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        PlaybackSpeedSelection = value;
    }

    private void SetQualitySelectionSilently(string value)
    {
        if (string.Equals(QualitySelection, value, StringComparison.OrdinalIgnoreCase))
            return;

        _isSyncingQualitySelection = true;
        try
        {
            QualitySelection = value;
        }
        finally
        {
            _isSyncingQualitySelection = false;
        }
    }

    private void RevertQualitySelectionToCurrentQuality()
    {
        SetQualitySelectionSilently(MusicQuality);
    }

    private void SetPlaybackSpeedSelectionSilently(string value)
    {
        if (string.Equals(PlaybackSpeedSelection, value, StringComparison.Ordinal))
            return;

        _isSyncingPlaybackSpeedSelection = true;
        try
        {
            PlaybackSpeedSelection = value;
        }
        finally
        {
            _isSyncingPlaybackSpeedSelection = false;
        }
    }

    private static string FormatPlaybackSpeedSelection(float speed)
    {
        var normalized = Math.Clamp(speed, 0.5f, 2.0f);
        if (Math.Abs(normalized - MathF.Round(normalized)) < 0.001f)
            return MathF.Round(normalized).ToString("0", CultureInfo.InvariantCulture) + "x";

        return normalized.ToString("0.##", CultureInfo.InvariantCulture) + "x";
    }

    private static bool TryParsePlaybackSpeedSelection(string? value, out float speed)
    {
        speed = 1.0f;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var normalized = value.Trim();
        if (normalized.EndsWith("x", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^1];

        return float.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out speed);
    }

    public async Task LoadLikeListAsync()
    {
        await _favoriteService.LoadLikeListAsync();
        await Dispatcher.UIThread.Resume();
        var song = DisplayedPlayingSong ?? CurrentPlayingSong;
        IsLiked = song != null && _favoriteService.IsLiked(song.Hash);
    }

    public void ApplyCustomEQ(float[] gains)
    {
        _audioEffectsService.ApplyCustomEQ(gains);
        OnPropertyChanged(nameof(MusicQuality));
    }

    public void UpdateAudioEffects(string preset, bool surround)
    {
        _audioEffectsService.UpdateAudioEffects(preset, surround);
    }

    public void SetSeamlessTransitionEnabled(bool enabled)
    {
        if (IsSeamlessTransitionEnabled == enabled)
            return;

        IsSeamlessTransitionEnabled = enabled;
        if (!enabled)
        {
            _player.AbortCrossfade();
            ResetTransitionPipeline(true);
        }
    }

    public void SetPreserveOutro(bool enabled) => PreserveOutro = enabled;

    public void SetNowPlayingVisualizerEnabled(bool enabled)
    {
        if (IsNowPlayingVisualizerEnabled == enabled)
            return;

        IsNowPlayingVisualizerEnabled = enabled;
        if (!enabled)
            ResetVisualizerBars();
    }

    public void SetVolumeNormalizationEnabled(bool enabled)
    {
        if (enabled)
            _ = _audioEffectsService.SetVolumeNormalizationEnabledAsync(CurrentPlayingSong);
        else
            _audioEffectsService.DisableVolumeNormalization();

        // A track prepared while normalization was off has no measured gain yet.
        RefreshPreparedNormalization();
    }

    public bool SetOutputDevice(int deviceId)
    {
        return _player.SetOutputDevice(deviceId);
    }

    public void SetChannelMode(AudioChannelMode mode)
    {
        _player.SetChannelMode(mode);
    }

    public async Task<bool> SwitchQualityAsync(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality) || !QualityOptions.Contains(quality, StringComparer.OrdinalIgnoreCase))
        {
            RevertQualitySelectionToCurrentQuality();
            return false;
        }

        if (string.Equals(MusicQuality, quality, StringComparison.OrdinalIgnoreCase))
            return true;

        var currentSong = CurrentPlayingSong;
        if (currentSong == null)
        {
            MusicQuality = quality;
            return true;
        }

        var playVersion = Volatile.Read(ref _playRequestVersion);
        bool IsCurrent() => IsCurrentPlayRequest(playVersion) && ReferenceEquals(currentSong, CurrentPlayingSong) &&
            _playbackEnd == PlaybackEndState.None;

        await _playSongLock.WaitAsync();
        var replacingStream = false;
        try
        {
            if (!IsCurrent())
                return false;

            IsSwitchingQuality = true;
            ResetPlaybackWatchdog();
            var token = BeginLoad(playVersion);
            var sourceInfo = await ResolvePlaybackSourceAsync(currentSong, token, quality);
            if (!IsCurrent() || token.IsCancellationRequested)
                return false;

            if (sourceInfo.IsLocal)
            {
                MusicQuality = quality;
                return true;
            }

            if (!sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
            {
                _toastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("切换音质失败")
                    .WithContent(GetQualitySwitchFailureMessage(sourceInfo.FailureReason))
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Queue();
                return false;
            }

            var wasPlaying = IsPlayingAudio;
            var resumePosition = CurrentPlaybackPositionSeconds;
            replacingStream = true;
            ResetTransitionPipeline(true);
            _playbackTimer.Stop();
            _player.Stop();

            var loaded = await _playbackCoordinator.LoadAsync(sourceInfo.Source, currentSong.Name, 1.0f,
                GetAudioLoadTimeout(sourceInfo.IsLocal), token);
            if (!IsCurrent() || token.IsCancellationRequested)
                return false;
            if (!loaded)
            {
                PausePlayback(PlaybackPauseReason.SystemStop);
                _toastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("切换音质失败")
                    .WithContent("新的音频流加载失败。")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Queue();
                return false;
            }

            ConfigureLoadedTrack(currentSong, sourceInfo, quality, playVersion, token, resumePosition);
            if (wasPlaying && IsPlayingAudio)
            {
                var prepared = await _systemMediaSessionService.PrepareForPlaybackAsync(token);
                if (!IsCurrent() || token.IsCancellationRequested || !IsPlayingAudio ||
                    !_playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance))
                    return false;
                if (!prepared)
                {
                    PausePlayback(PlaybackPauseReason.AudioFocusLoss);
                    return false;
                }
                if (!TryStartPreparedPlayback(PlaybackTriggerSource.AutoAdvance))
                    return false;
            }

            MusicQuality = quality;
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
                PausePlayback(PlaybackPauseReason.SystemStop);
            _logger.LogError(ex, "切换音质失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("切换音质失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
            return false;
        }
        finally
        {
            if (Volatile.Read(ref _disposeState) == 0)
            {
                RevertQualitySelectionToCurrentQuality();
                IsSwitchingQuality = false;
            }
            _playSongLock.Release();
        }
    }

    private void SyncCurrentLyricFromPosition(double currentMs, bool preserveExistingText = false)
    {
        var activeLine = _lyricsService.SyncLyrics(currentMs);
        var activeIndex = activeLine == null ? -1 : _lyricsService.CurrentLyricIndex;
        var nextLine = _lyricsService.GetLineAt(activeIndex + 1);

        if (activeLine == CurrentLyricLine &&
            activeIndex == CurrentLyricIndex &&
            nextLine == NextLyricLine)
            return;

        CurrentLyricLine = activeLine;
        CurrentLyricIndex = activeIndex;
        NextLyricLine = nextLine;
    }

    private static string GetQualitySwitchFailureMessage(PlaybackSourceFailureReason reason)
    {
        return reason switch
        {
            PlaybackSourceFailureReason.LoginRequired => "登录后才能切换在线播放音质。",
            PlaybackSourceFailureReason.EmptyUrl => "没有获取到新的播放地址。",
            _ => "当前音质暂不可用，已保持原音质。"
        };
    }

    private void ResetVisualizerBars()
    {
        _visualizerService.Reset();
    }

    private void UpdateNowPlayingVisualizer(AudioAnalysisSnapshot snapshot)
    {
        _visualizerService.Update(snapshot);
    }
}
