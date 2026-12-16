using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using SimpleAudio;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    private const long WatchdogStallThresholdMs = 6000;
    private const long WatchdogStoppedThresholdMs = 1500;
    private const int MaxWatchdogRecoveryAttempts = 2;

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
        public bool IsCurrent => _version == Volatile.Read(ref _owner._playRequestVersion) &&
                                 Volatile.Read(ref _owner._disposeState) == 0;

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

        if (_player.IsStopped)
        {
            HandleStoppedWhilePlayingWatchdog();
            return;
        }

        _watchdogStoppedSinceTick = 0;
        IsBuffering = _player.IsStalled;

        var pos = _player.GetPosition();
        SetCurrentPositionSilently(pos.TotalSeconds);
        CheckPlaybackStallWatchdog(pos.TotalSeconds);
        _historyService.Tick(
            pos.TotalSeconds,
            PlaybackSpeed,
            IsPlayingAudio && !_player.IsPaused && !IsBuffering && !IsSwitchingQuality);

        // The FFT snapshot is only consumed by the visualizer and by transition
        // telemetry inside the analysis window; skip the BASS FFT otherwise.
        var remainingSec = Math.Max(0, TotalDurationSeconds - pos.TotalSeconds);
        if (IsNowPlayingVisualizerEnabled || (IsSeamlessTransitionEnabled && remainingSec <= AnalysisWindowSec))
        {
            var analysisSnapshot = _player.GetActiveAnalysisSnapshot();
            if (IsSeamlessTransitionEnabled)
                CaptureTailTelemetry(analysisSnapshot);
            if (IsNowPlayingVisualizerEnabled)
                UpdateNowPlayingVisualizer(analysisSnapshot);
        }

        if (!_isDelayingVisualSwitch)
        {
            SyncCurrentLyricFromPosition(pos.TotalMilliseconds);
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

        if (!IsSeamlessTransitionEnabled ||
            _player.IsCrossfading ||
            _player.IsActiveLiveStream ||
            TotalDurationSeconds <= 0 ||
            IsWatchdogSuppressed)
            return;

        var requestVersion = _playRequestVersion;
        var currentLoadCts = _loadCancellation;
        if (currentLoadCts == null || currentLoadCts.IsCancellationRequested)
            return;

        if (remainingSec <= PreloadWindowSec)
            _ = EnsurePreparedNextTrackAsync(requestVersion, currentLoadCts.Token);

        if (remainingSec <= AnalysisWindowSec)
            _ = EnsureTransitionAnalysisAsync(requestVersion, currentLoadCts.Token);

        TryStartAutoCrossfade(remainingSec);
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
            IsBuffering = false;
            IsPlayingAudio = false;
            _playbackTimer.Stop();
            ResetVisualizerBars();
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

                var recovered = _player.TryRecoverPlayback();
                _logger.LogWarning("{Reason}，尝试恢复音频输出: recovered={Recovered}", reason, recovered);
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

    private void SetCurrentPositionSilently(double seconds)
    {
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
        SettingsManager.Settings.MusicVolume = value;
        SettingsManager.Save();
    }

    partial void OnPlaybackSpeedChanged(float value)
    {
        var normalized = Math.Clamp(value, 0.5f, 2.0f);
        _player.SetPlaybackSpeed(normalized);
        SettingsManager.Settings.PlaybackSpeed = normalized;
        SettingsManager.Save();

        var selection = FormatPlaybackSpeedSelection(normalized);
        if (!string.Equals(PlaybackSpeedSelection, selection, StringComparison.Ordinal))
            SetPlaybackSpeedSelectionSilently(selection);
    }

    partial void OnDisplayedPlayingSongChanged(SongItem? value)
    {
        BeginNowPlayingSongTransition();
        _ = _systemMediaSessionService.UpdateSongAsync(value);
        _systemMediaSessionService.UpdateTimeline(CurrentPositionSeconds, TotalDurationSeconds);
    }

    partial void OnIsPlayingAudioChanged(bool value)
    {
        _systemMediaSessionService.UpdatePlaybackState(value);
    }

    partial void OnTotalDurationSecondsChanged(double value)
    {
        _systemMediaSessionService.UpdateTimeline(CurrentPositionSeconds, value);
    }

    partial void OnMusicQualityChanged(string value)
    {
        SettingsManager.Settings.MusicQuality = value;
        SettingsManager.Save();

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

        await _playSongLock.WaitAsync();
        IsSwitchingQuality = true;
        ResetPlaybackWatchdog();
        try
        {
            currentSong = CurrentPlayingSong;
            if (currentSong == null)
            {
                MusicQuality = quality;
                return true;
            }

            var currentLoadCts = new CancellationTokenSource();
            var sourceInfo = await _playbackSourceRecoveryService.ResolveWithRecoveryAsync(
                currentSong,
                quality,
                currentLoadCts.Token);
            if (_playbackEnd != PlaybackEndState.None)
            {
                currentLoadCts.Dispose();
                RevertQualitySelectionToCurrentQuality();
                return false;
            }

            if (sourceInfo.IsLocal)
            {
                currentLoadCts.Dispose();
                MusicQuality = quality;
                return true;
            }

            if (!sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
            {
                currentLoadCts.Dispose();
                RevertQualitySelectionToCurrentQuality();
                _toastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("切换音质失败")
                    .WithContent(GetQualitySwitchFailureMessage(sourceInfo.FailureReason))
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Queue();
                return false;
            }

            var wasPlaying = _player.IsPlaying;
            var resumePosition = CurrentPositionSeconds;

            CancelAndDisposeLoadCancellation();
            ResetTransitionPipeline(true);
            _loadCancellation = currentLoadCts;

            _playbackTimer.Stop();
            _player.Stop();

            var loadSuccess = await _playbackCoordinator.LoadAsync(
                sourceInfo.Source,
                currentSong.Name,
                normalizationGain: 1.0f,
                GetAudioLoadTimeout(sourceInfo.IsLocal),
                currentLoadCts.Token);
            if (!loadSuccess)
            {
                RevertQualitySelectionToCurrentQuality();
                _toastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("切换音质失败")
                    .WithContent("新的音频流加载失败。")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Queue();
                return false;
            }

            var activeSource = _player.ActiveSource ?? sourceInfo.Source;
            var hasCachedGain = _audioEffectsService.TryGetCachedNormalizationGain(
                activeSource,
                sourceInfo.IsLocal,
                out var cachedGain);
            _player.SetActiveNormalizationGain(cachedGain);

            MusicQuality = quality;
            _player.SetVolume(MusicVolume);
            TotalDurationSeconds =
                currentSong.DurationSeconds > 0 ? currentSong.DurationSeconds : _player.GetDuration().TotalSeconds;

            var safePosition = Math.Clamp(resumePosition, 0, Math.Max(TotalDurationSeconds - 0.25, 0));
            _player.SetPosition(TimeSpan.FromSeconds(safePosition));
            SetCurrentPositionSilently(safePosition);

            SyncCurrentLyricFromPosition(safePosition * 1000, preserveExistingText: true);

            if (wasPlaying && IsPlayingAudio)
            {
                _player.Play();
                ResetPlaybackWatchdog();
                _playbackTimer.Start();
                IsPlayingAudio = true;
            }
            else
            {
                IsPlayingAudio = false;
            }

            if (!hasCachedGain && !_player.IsActiveLiveStream)
            {
                _ = ApplyActiveNormalizationInBackgroundAsync(
                    _playRequestVersion,
                    activeSource,
                    sourceInfo.IsLocal,
                    currentSong.DurationSeconds,
                    currentLoadCts.Token);
            }

            return true;
        }
        catch (Exception ex)
        {
            RevertQualitySelectionToCurrentQuality();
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
            IsSwitchingQuality = false;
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
