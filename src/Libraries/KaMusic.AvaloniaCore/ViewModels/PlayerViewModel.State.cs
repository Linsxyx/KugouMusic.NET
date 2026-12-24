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
    private enum PlaybackEndState { None, Posted, Advancing }
    private volatile PlaybackEndState _playbackEnd;
    private int _pendingTrackChanges;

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

        if (!IsWatchdogSuppressed && IsPlayingAudio && !_remoteRecovery.IsActiveLocal &&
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

        _watchdog.ClearStoppedMarker();
        IsBuffering = _player.IsStalled;

        var pos = _player.GetPosition();
        _lastKnownPositionSeconds = pos.TotalSeconds;

        // Transition analysis consumes its telemetry once. A queue change
        // invalidates the pending profile and enables sampling again.
        var remainingSec = Math.Max(0, TotalDurationSeconds - pos.TotalSeconds);
        var (canRunTransition, needsTransitionPreload, needsTransitionSamples) =
            _transitionController.EvaluateWindow(
                IsSeamlessTransitionEnabled,
                IsWatchdogSuppressed,
                TotalDurationSeconds,
                remainingSec);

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

        _transitionController.TryCompleteFinishedCrossfade();

        if (!canRunTransition)
            return;

        var requestVersion = _playRequestVersion;
        var currentLoadCts = _loadCancellation;
        if (currentLoadCts == null || currentLoadCts.IsCancellationRequested)
            return;

        if (needsTransitionPreload)
            _ = EnsurePreparedNextTrackAsync(requestVersion, currentLoadCts.Token);

        if (remainingSec <= SeamlessTransitionPlanner.AnalysisWindowSec)
            _ = EnsureTransitionAnalysisAsync(requestVersion, currentLoadCts.Token);

        TryStartAutoCrossfade(remainingSec, pos.TotalSeconds);
    }

    public void SetBackgroundExecutionState(
        bool isInBackground,
        bool isScreenInteractive = true,
        bool hasActiveFloatingLyrics = false,
        bool hasBackgroundLineLyricConsumer = false)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        var wasSuspended = IsBackgroundSuspended;
        var wasSyncingLyrics = ResolveCurrentPlaybackTickPolicy().SyncLyrics;

        _isAppInBackground = isInBackground;
        _isScreenInteractive = isScreenInteractive;
        _hasActiveFloatingLyrics = hasActiveFloatingLyrics;
        _hasBackgroundLineLyricConsumer = hasBackgroundLineLyricConsumer;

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
        if ((!_player.IsStopped && (IsPlayingAudio || _player.IsPaused)) || _resumeLoadedOutputTrack)
            return _player.GetPosition().TotalSeconds;
        return _lastKnownPositionSeconds;
    }

    private PlaybackTickPolicy ResolveCurrentPlaybackTickPolicy()
    {
        var remainingSec = Math.Max(0, TotalDurationSeconds - CurrentPlaybackPositionSeconds);
        var (_, needsTransitionPreload, needsTransitionSamples) =
            _transitionController.EvaluateWindow(
                IsSeamlessTransitionEnabled,
                IsWatchdogSuppressed,
                TotalDurationSeconds,
                remainingSec);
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
            needsTransitionSamples,
            _hasBackgroundLineLyricConsumer);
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

    private void ResetPlaybackWatchdog() => _watchdog.Reset();

    private void HandleStoppedWhilePlayingWatchdog()
    {
        var decision = _watchdog.EvaluateStoppedWhilePlaying(IsPlayingAudio, IsWatchdogSuppressed);
        if (decision == WatchdogDecision.TriggerRecovery)
            TriggerBackgroundPlaybackRecovery("检测到音频意外停止");
        else if (decision == WatchdogDecision.PauseStopped)
            PausePlayback(PlaybackPauseReason.SystemStop);
    }

    private void CheckPlaybackStallWatchdog(double positionSeconds)
    {
        if (!IsWatchdogSuppressed && IsPlayingAudio && !_player.IsPaused)
            _remoteRecovery.ResetAttemptsIfProgressed(positionSeconds);

        var decision = _watchdog.EvaluateProgressStall(
            positionSeconds,
            IsPlayingAudio,
            _player.IsPaused,
            IsWatchdogSuppressed);
        if (decision == WatchdogDecision.TriggerRecovery)
            TriggerBackgroundPlaybackRecovery("检测到音频播放进度持续停滞");
    }

    private void TriggerBackgroundPlaybackRecovery(string reason)
    {
        var playVersion = Volatile.Read(ref _playRequestVersion);
        var watchdogVersion = _watchdog.Version;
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
                    watchdogVersion != _watchdog.Version)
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
                        if (!IsCurrentPlayRequest(playVersion) || watchdogVersion != _watchdog.Version ||
                            IsWatchdogSuppressed || !IsPlayingAudio || _remoteRecovery.IsActiveLocal ||
                            CurrentPlayingSong == null || (!failed && _remoteRecovery.ActiveSourceUrl == null))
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

    private void SetActiveTrack(bool isLocal, string? source, string quality, bool recovering = false) =>
        _remoteRecovery.SetActiveTrack(isLocal, source, quality, recovering);

    private async Task TryRecoverRemoteSourceAsync(SongItem song, int expectedPlayVersion, double resumePositionSeconds)
    {
        bool CanRecover() => IsCurrentPlayRequest(expectedPlayVersion) && IsPlayingAudio &&
            ReferenceEquals(CurrentPlayingSong, song) && _playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance);

        if (!CanRecover() || _remoteRecovery.IsActiveLocal || _playbackEnd != PlaybackEndState.None ||
            Volatile.Read(ref _pendingTrackChanges) != 0 || !_remoteRecovery.TryBeginRecovery())
            return;

        using var change = new TrackChange(this);
        await _playSongLock.WaitAsync();
        try
        {
            if (!CanRecover())
                return;
            if (_remoteRecovery.HasReachedAttemptLimit)
            {
                PausePlayback(PlaybackPauseReason.SystemStop);
                return;
            }

            _remoteRecovery.RecordAttempt();
            var expired = _player.IsActiveRemoteUrlExpired;
            var originalUrl = _remoteRecovery.ActiveSourceUrl;
            var token = BeginLoad(expectedPlayVersion);
            IsBuffering = true;
            _playbackTimer.Stop();
            ResetTransitionPipeline(true);
            ClearPendingSeeks();
            _player.Pause();
            if (!string.IsNullOrWhiteSpace(originalUrl) && RemoteAudioCache.IsHttpUrl(originalUrl))
                RemoteAudioCache.Evict(originalUrl);

            foreach (var candidate in _remoteRecovery.BuildQualityCandidates(MusicQuality))
            {
                var source = await ResolvePlaybackSourceAsync(song, token, candidate);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (RemoteSourceRecoveryState.ShouldRejectCandidate(source, expired, originalUrl))
                    continue;

                var loaded = await _playbackCoordinator.LoadAsync(source.Source!, song.Name, 1.0f,
                    GetAudioLoadTimeout(source.IsLocal), token);
                if (!CanRecover() || token.IsCancellationRequested)
                    return;
                if (!loaded)
                    continue;

                ConfigureLoadedTrack(song, source, candidate, expectedPlayVersion, token, resumePositionSeconds, recovering: true);
                _remoteRecovery.MarkRecoveryPosition(CurrentPositionSeconds);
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
            _remoteRecovery.EndRecovery();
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

        if (_player.IsStopped && !_resumeLoadedOutputTrack)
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

        _seekScheduler.Schedule(target);
    }

    private bool HasPendingSeek() => _seekScheduler.HasPending;

    private void ClearPendingSeeks() => _seekScheduler.Clear();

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
