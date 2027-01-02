using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using SimpleAudio;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    // Compact desktop sliders have a 0.1 s step. Keep the actual clock and all user input precise.
    public double CompactProgressSeconds
    {
        get => CurrentPositionSeconds;
        set => CurrentPositionSeconds = value;
    }

    private void OnPlaybackTimerTick(object? sender, EventArgs e)
    {
        if (_engine.ShouldSkipTick(IsDraggingProgress))
        {
            if (IsDraggingProgress || _engine.HasPendingSeek)
                _engine.ResetListeningPosition();
            return;
        }

        var (_, preNeedsPreload, preNeedsSamples) = _engine.EvaluateTransitionWindow();
        var tickPolicy = ResolvePlaybackTickPolicy(preNeedsPreload, preNeedsSamples);
        ApplyPlaybackTimerInterval(tickPolicy.Interval);

        var runVisualizer = IsNowPlayingVisualizerEnabled && HasVisualizerConsumer && !tickPolicy.SuppressVisualizer;
        AudioAnalysisSnapshot? analysisSnapshot = runVisualizer && !_engine.Player.IsStopped
            ? _engine.Player.GetActiveAnalysisSnapshot()
            : null;

        var tick = _engine.Tick(analysisSnapshot, runWatchdog: true, isDraggingProgress: IsDraggingProgress);
        if (!tick.Processed || tick.IsStopped)
            return;

        IsBuffering = tick.IsBuffering;

        tickPolicy = ResolvePlaybackTickPolicy(tick.NeedsTransitionPreload, tick.NeedsTransitionSamples);
        ApplyPlaybackTimerInterval(tickPolicy.Interval);

        if (tickPolicy.SuppressUiPositionUpdates)
        {
            SetLastKnownPosition(tick.PositionSeconds);
            _systemMediaSessionService.UpdateTimeline(tick.PositionSeconds, TotalDurationSeconds);
        }
        else
        {
            SetCurrentPositionSilently(tick.PositionSeconds, fromTimer: true);
        }

        if (runVisualizer && analysisSnapshot is { } snapshot)
            UpdateNowPlayingVisualizer(snapshot);

        if (!_isDelayingVisualSwitch && tickPolicy.SyncLyrics)
        {
            var previousLine = CurrentLyricLine;
            SyncCurrentLyricFromPosition(tick.PositionSeconds * 1000);
            if (!ReferenceEquals(previousLine, CurrentLyricLine) && IsBackgroundSuspended)
                ApplyPlaybackTimerInterval(ResolvePlaybackTickPolicy(tick.NeedsTransitionPreload, tick.NeedsTransitionSamples).Interval);
        }
    }

    private bool HasBackgroundPositionConsumer =>
        _hasActiveFloatingLyrics || _hasBackgroundInterpolatedLyricConsumer;

    public void SetBackgroundExecutionState(
        bool isInBackground,
        bool isScreenInteractive = true,
        bool hasActiveFloatingLyrics = false,
        bool hasBackgroundLineLyricConsumer = false,
        bool hasBackgroundInterpolatedLyricConsumer = false)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        var wasSuspended = IsBackgroundSuspended;
        var wasSyncingLyrics = ResolveCurrentPlaybackTickPolicy().SyncLyrics;
        var wasPositionConsumer = _isScreenInteractive && HasBackgroundPositionConsumer;

        _isAppInBackground = isInBackground;
        _isScreenInteractive = isScreenInteractive;
        _hasActiveFloatingLyrics = hasActiveFloatingLyrics;
        _hasBackgroundLineLyricConsumer = hasBackgroundLineLyricConsumer;
        _hasBackgroundInterpolatedLyricConsumer = hasBackgroundInterpolatedLyricConsumer;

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
            _engine.FlushListeningHistory();
            return;
        }

        var nowPositionConsumer = _isScreenInteractive && HasBackgroundPositionConsumer;
        if (nowSuspended && ((!wasSyncingLyrics && nextPolicy.SyncLyrics) || (!wasPositionConsumer && nowPositionConsumer)))
        {
            var posSeconds = ReadAuthoritativePositionSeconds();
            var positionChanged = _lastKnownPositionSeconds != posSeconds;
            SetLastKnownPosition(posSeconds);
            if (!positionChanged && nowPositionConsumer)
                OnPropertyChanged(nameof(FloatingLyricPosition));
            if (!_isDelayingVisualSwitch && nextPolicy.SyncLyrics)
                SyncCurrentLyricFromPosition(posSeconds * 1000, preserveExistingText: true);
            _systemMediaSessionService.UpdateTimeline(posSeconds, TotalDurationSeconds);
            ApplyPlaybackTimerInterval(ResolveCurrentPlaybackTickPolicy().Interval);
        }
    }

    public void SetTrayPlaybackPanelActive(bool isActive)
    {
        if (_isTrayPlaybackPanelActive == isActive || Volatile.Read(ref _disposeState) != 0)
            return;

        _isTrayPlaybackPanelActive = isActive;
        if (!IsBackgroundSuspended || !_isScreenInteractive)
            return;

        // 打开时立即对齐音频位置，不等下一次后台心跳，也不覆盖拖动预览或待执行的跳转。
        if (isActive && !IsDraggingProgress && !_engine.HasPendingSeek)
            SetCurrentPositionSilently(ReadAuthoritativePositionSeconds());

        ApplyPlaybackTimerInterval(ResolveCurrentPlaybackTickPolicy().Interval);
    }

    /// <summary>
    ///     由桌面/移动端宿主视图显式告知当前是否存在可见频谱消费者，用于最小化或关闭播放页时门控 62.5Hz FFT 计算。
    /// </summary>
    public void SetVisualizerConsumerActive(bool isActive)
    {
        var wasActive = HasVisualizerConsumer;
        _explicitVisualizerConsumerActive = isActive;
        if (wasActive && !isActive && Volatile.Read(ref _disposeState) == 0)
            ResetVisualizerBars();
    }

    private void SyncForegroundPlaybackState()
    {
        var posSeconds = ReadAuthoritativePositionSeconds();
        SetLastKnownPosition(posSeconds);
        if (!IsDraggingProgress && !_engine.HasPendingSeek)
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
        if ((!_engine.Player.IsStopped && (IsPlayingAudio || _engine.Player.IsPaused)) || _engine.HasLoadedOutputTrackToResume)
            return _engine.Player.GetPosition().TotalSeconds;
        return _lastKnownPositionSeconds;
    }

    private PlaybackTickPolicy ResolveCurrentPlaybackTickPolicy()
    {
        var (_, needsTransitionPreload, needsTransitionSamples) =
            _engine.EvaluateTransitionWindow(CurrentPlaybackPositionSeconds);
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
            _hasBackgroundLineLyricConsumer,
            hasVisiblePlaybackProgress: _isTrayPlaybackPanelActive,
            hasBackgroundInterpolatedLyricConsumer: _hasBackgroundInterpolatedLyricConsumer);
    }

    private void ApplyPlaybackTimerInterval(TimeSpan interval)
    {
        if (_playbackTimer.Interval != interval)
            _playbackTimer.Interval = interval;
    }

    public void BeginProgressDrag() => IsDraggingProgress = true;

    public void CancelProgressDrag() => IsDraggingProgress = false;

    public void CommitProgressDrag(double targetSeconds)
    {
        if (!IsDraggingProgress)
            return;

        IsDraggingProgress = false;
        var clamped = ClampSeekSeconds(targetSeconds);
        _engine.Watchdog.Reset();
        SetCurrentPositionSilently(clamped);
        RequestSeek(clamped);
    }

    private void SetLastKnownPosition(double seconds)
    {
        if (_lastKnownPositionSeconds == seconds)
            return;

        _lastKnownPositionSeconds = seconds;
        // 后台只校准可见悬浮歌词或原生插值歌词的逐字时钟，保持主窗口进度条和播放页暂停刷新。
        if (IsBackgroundSuspended && _isScreenInteractive && HasBackgroundPositionConsumer)
            OnPropertyChanged(nameof(FloatingLyricPosition));
    }

    private void SetCurrentPositionSilently(double seconds) => SetCurrentPositionSilently(seconds, fromTimer: false);

    private void SetCurrentPositionSilently(double seconds, bool fromTimer)
    {
        SetLastKnownPosition(seconds);
        _engine.SetCurrentPositionForHost(seconds);
        var previousSource = _positionUpdateSource;
        _positionUpdateSource = fromTimer ? PositionUpdateSource.Timer : PositionUpdateSource.Sync;
        try
        {
            CurrentPositionSeconds = seconds;
        }
        finally
        {
            _positionUpdateSource = previousSource;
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
        _engine.SeekTo(TimeSpan.FromSeconds(targetSeconds));
    }

    internal static bool ShouldRefreshCompactProgress(double oldValue, double newValue, double duration)
    {
        // Bound the visual lag to 1/2000 of the track, or one slider step for longer songs.
        var step = Math.Min(0.1, duration / 2000);
        return step <= 0 || newValue >= duration || newValue < oldValue ||
               Math.Floor(oldValue / step) != Math.Floor(newValue / step);
    }

    partial void OnCurrentPositionSecondsChanged(double oldValue, double newValue)
    {
        if (_positionUpdateSource != PositionUpdateSource.Timer ||
            ShouldRefreshCompactProgress(oldValue, newValue, TotalDurationSeconds))
            OnPropertyChanged(nameof(CompactProgressSeconds));

        if ((int)oldValue != (int)newValue)
            OnPropertyChanged(nameof(CurrentWholeSeconds));

        OnPropertyChanged(nameof(EffectiveLyricPosition));
        OnPropertyChanged(nameof(EffectiveLyricPositionSeconds));

        if (!IsBackgroundSuspended && HasBackgroundPositionConsumer)
            OnPropertyChanged(nameof(FloatingLyricPosition));

        if (IsDraggingProgress)
            return;

        _systemMediaSessionService.UpdateTimeline(newValue, TotalDurationSeconds);

        if (_positionUpdateSource != PositionUpdateSource.User)
            return;

        RequestSeek(ClampSeekSeconds(newValue));
    }

    public void SeekToPlaybackPosition(double seconds)
    {
        var targetSeconds = ClampSeekSeconds(seconds);
        IsDraggingProgress = false;
        SetCurrentPositionSilently(targetSeconds);
        RequestSeek(targetSeconds);
    }

    [RelayCommand]
    private void SeekToLyricLine(TimeSpan position)
    {
        var adjustedMs = KaMusic.Core.Lyrics.LyricClock.ToPlaybackPositionMs(
            position.TotalMilliseconds,
            EffectiveLyricOffsetMs);
        SeekToPlaybackPosition(adjustedMs / 1000.0);
    }

    partial void OnMusicVolumeChanged(float value)
    {
        _engine.SetVolume(value);
        if (SettingsManager.Settings.MusicVolume == value)
            return;

        SettingsManager.Settings.MusicVolume = value;
        SettingsManager.ScheduleSave();
    }

    partial void OnPlaybackSpeedChanged(float value)
    {
        var normalized = Math.Clamp(value, 0.5f, 2.0f);
        _engine.SetPlaybackSpeed(normalized);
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
        RefreshCurrentTrackLyricOffset();
        _ = _systemMediaSessionService.UpdateSongAsync(value);
        _systemMediaSessionService.UpdateTimeline(CurrentPlaybackPositionSeconds, TotalDurationSeconds);
    }

    partial void OnIsLikedChanged(bool value) => _systemMediaSessionService.UpdateFavoriteState(value);

    partial void OnIsPlayingAudioChanged(bool value)
    {
        if (!_isSyncingFromEngine)
            _engine.SyncExternalPlayingState(value);

        if (!value)
            OnPropertyChanged(nameof(CompactProgressSeconds));
        _systemMediaSessionService.UpdatePlaybackState(value);
    }

    partial void OnTotalDurationSecondsChanged(double value) =>
        _systemMediaSessionService.UpdateTimeline(CurrentPlaybackPositionSeconds, value);

    partial void OnMusicQualityChanged(string value)
    {
        if (!_isSyncingFromEngine)
            _engine.SetQualityPreference(value);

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
        if (_isSyncingQualitySelection || string.IsNullOrWhiteSpace(value))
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

    private void RevertQualitySelectionToCurrentQuality() => SetQualitySelectionSilently(MusicQuality);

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
        if (Application.Current is not null)
            await Dispatcher.UIThread.Resume();
        var song = DisplayedPlayingSong ?? CurrentPlayingSong;
        IsLiked = song != null && _favoriteService.IsLiked(song.Hash);
    }

    public void ApplyCustomEQ(float[] gains)
    {
        _engine.SetEq(gains);
        OnPropertyChanged(nameof(MusicQuality));
    }

    public void UpdateAudioEffects(string preset, bool surround)
    {
        var gains = preset == "自定义"
            ? SettingsManager.Settings.CustomEqGains
            : EqualizerPresets.GetGains(preset);

        _engine.AudioEffects.ApplyEqAndSurround(gains, surround);
    }

    public void SetSeamlessTransitionEnabled(bool enabled)
    {
        if (IsSeamlessTransitionEnabled == enabled)
            return;

        IsSeamlessTransitionEnabled = enabled;
        _engine.SetSeamlessTransitionEnabled(enabled);
    }

    public void SetPreserveOutro(bool enabled)
    {
        PreserveOutro = enabled;
        _engine.SetPreserveOutro(enabled);
    }

    public void SetNowPlayingVisualizerEnabled(bool enabled)
    {
        if (IsNowPlayingVisualizerEnabled == enabled)
            return;

        IsNowPlayingVisualizerEnabled = enabled;
        if (!enabled)
            ResetVisualizerBars();
    }

    public void SetVolumeNormalizationEnabled(bool enabled) =>
        _ = _engine.SetVolumeNormalizationEnabledAsync(enabled);

    public bool SetOutputDevice(int deviceId) => _engine.SetOutputDevice(deviceId);

    public void SetChannelMode(AudioChannelMode mode) => _engine.SetChannelMode(mode);

    public async Task<bool> SwitchQualityAsync(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality) || !QualityOptions.Contains(quality, StringComparer.OrdinalIgnoreCase))
        {
            RevertQualitySelectionToCurrentQuality();
            return false;
        }

        var succeeded = await _engine.SwitchQualityAsync(quality);
        if (!succeeded && Volatile.Read(ref _disposeState) == 0)
            RevertQualitySelectionToCurrentQuality();
        return succeeded;
    }

    private void SyncCurrentLyricFromPosition(double currentMs, bool preserveExistingText = false)
    {
        var effectiveMs = KaMusic.Core.Lyrics.LyricClock.ApplyOffset(currentMs, EffectiveLyricOffsetMs);
        var activeLine = _lyricsService.SyncLyrics(effectiveMs);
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

    private void ResetVisualizerBars() => _visualizerService.Reset();

    private void UpdateNowPlayingVisualizer(AudioAnalysisSnapshot snapshot) => _visualizerService.Update(snapshot);
}
