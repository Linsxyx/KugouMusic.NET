using System;
using Avalonia;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;

namespace KugouAvaloniaPlayer.ViewModels;

// P1 跨端核心能力投影：睡眠定时、单曲/全局歌词时间轴偏移、音频设备断开自动暂停。
public partial class PlayerViewModel
{
    private readonly LyricOffsetStore _lyricOffsets;
    private SleepTimerService? _sleepTimer;
    private SleepTimerSnapshot _sleepTimerSnapshot = SleepTimerSnapshot.Off;

    [ObservableProperty]
    public partial bool IsSleepTimerActive { get; set; }

    [ObservableProperty]
    public partial string SleepTimerBadgeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SleepTimerSummaryText { get; set; } = "关闭";

    [ObservableProperty]
    public partial bool SleepTimerFadeOutEnabled { get; set; } = true;

    [ObservableProperty]
    public partial SleepTimerMode CurrentSleepTimerMode { get; set; } = SleepTimerMode.Off;

    [ObservableProperty]
    public partial int GlobalLyricOffsetMs { get; set; }

    [ObservableProperty]
    public partial int CurrentTrackLyricOffsetMs { get; set; }

    public int EffectiveLyricOffsetMs => GlobalLyricOffsetMs + CurrentTrackLyricOffsetMs;

    public string CurrentTrackLyricOffsetDisplay => LyricOffsetStore.FormatOffsetSeconds(CurrentTrackLyricOffsetMs);

    public string GlobalLyricOffsetDisplay => LyricOffsetStore.FormatOffsetSeconds(GlobalLyricOffsetMs);

    public SleepTimerService? SleepTimer => _sleepTimer;

    public LyricOffsetStore LyricOffsetStore => _lyricOffsets;

    private void InitializeP1Features()
    {
        _sleepTimer = new SleepTimerService(
            _engine,
            dispatch: static action =>
            {
                if (Application.Current is not null)
                    Dispatcher.UIThread.Post(action);
                else
                    action();
            });
        _sleepTimer.StateChanged += OnSleepTimerStateChanged;
        _sleepTimer.Triggered += OnSleepTimerTriggered;
        ApplySleepTimerSnapshot(_sleepTimer.GetSnapshot());

        GlobalLyricOffsetMs = _lyricOffsets.GetGlobalOffsetMs();
        _lyricOffsets.OffsetChanged += OnLyricOffsetStoreChanged;
        _engine.OutputDeviceDisconnectedPaused += OnEngineOutputDeviceDisconnectedPaused;
        RefreshCurrentTrackLyricOffset();
    }

    private void DisposeP1Features()
    {
        _engine.OutputDeviceDisconnectedPaused -= OnEngineOutputDeviceDisconnectedPaused;
        _lyricOffsets.OffsetChanged -= OnLyricOffsetStoreChanged;
        if (_sleepTimer != null)
        {
            _sleepTimer.StateChanged -= OnSleepTimerStateChanged;
            _sleepTimer.Triggered -= OnSleepTimerTriggered;
            _sleepTimer.Dispose();
            _sleepTimer = null;
        }
    }

    public void SetPauseOnOutputDeviceDisconnect(bool enabled)
    {
        _engine.SetPauseOnOutputDeviceDisconnect(enabled);
        if (SettingsManager.Settings.PauseOnOutputDeviceDisconnect != enabled)
        {
            SettingsManager.Settings.PauseOnOutputDeviceDisconnect = enabled;
            SettingsManager.Save();
        }
    }

    public void SetGlobalLyricOffsetMs(int offsetMs)
    {
        var saved = _lyricOffsets.SetGlobalOffsetMs(offsetMs);
        GlobalLyricOffsetMs = saved;
        NotifyLyricOffsetUpdated();
    }

    [RelayCommand]
    private void AdjustCurrentTrackLyricOffset(int deltaMs)
    {
        var key = ResolveCurrentLyricOffsetTrackKey();
        if (string.IsNullOrWhiteSpace(key))
            return;

        CurrentTrackLyricOffsetMs = _lyricOffsets.AdjustTrackOffsetMs(key, deltaMs);
        NotifyLyricOffsetUpdated();
    }

    [RelayCommand]
    private void ResetCurrentTrackLyricOffset()
    {
        var key = ResolveCurrentLyricOffsetTrackKey();
        if (string.IsNullOrWhiteSpace(key))
            return;

        CurrentTrackLyricOffsetMs = _lyricOffsets.ResetTrackOffset(key);
        NotifyLyricOffsetUpdated();
    }

    [RelayCommand]
    private void SetSleepTimerMinutes(int minutes)
    {
        if (_sleepTimer == null)
            return;

        if (minutes <= 0)
        {
            _sleepTimer.Cancel();
            return;
        }

        _sleepTimer.StartCountdown(
            TimeSpan.FromMinutes(minutes),
            finishCurrentTrack: false,
            fadeOut: SleepTimerFadeOutEnabled);
    }

    [RelayCommand]
    private void SetSleepTimerAfterCurrentTrack()
    {
        _sleepTimer?.StartAfterCurrentTrack(fadeOut: SleepTimerFadeOutEnabled);
    }

    [RelayCommand]
    private void ToggleSleepTimerFadeOut()
    {
        var next = !SleepTimerFadeOutEnabled;
        SleepTimerFadeOutEnabled = next;
        _sleepTimer?.SetFadeOutEnabled(next);
    }

    [RelayCommand]
    private void CancelSleepTimer()
    {
        _sleepTimer?.Cancel();
    }

    public void SetSleepTimerCountdown(TimeSpan duration, bool finishCurrentTrack = false)
    {
        _sleepTimer?.StartCountdown(duration, finishCurrentTrack, fadeOut: SleepTimerFadeOutEnabled);
    }

    public string? FormatCurrentLyricsAsLrc() => _lyricsService.FormatAsLrc();

    public void PauseForPeerHandoff()
    {
        if (!IsPlayingAudio && !_engine.IsPlaying)
            return;

        _engine.Pause(PlaybackPauseReason.User);
        _toastManager.CreateToast()
            .OfType(NotificationType.Information)
            .WithTitle("已切换播放端")
            .WithContent("检测到另一端已开始播放，桌面端已自动暂停。")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    private void RefreshCurrentTrackLyricOffset()
    {
        var key = ResolveCurrentLyricOffsetTrackKey();
        CurrentTrackLyricOffsetMs = string.IsNullOrWhiteSpace(key) ? 0 : _lyricOffsets.GetTrackOffsetMs(key);
        NotifyLyricOffsetUpdated();
    }

    private string ResolveCurrentLyricOffsetTrackKey()
    {
        var song = DisplayedPlayingSong ?? CurrentPlayingSong;
        if (song == null)
            return string.Empty;

        return LyricOffsetStore.BuildTrackKey(song.ToTrack());
    }

    private void OnLyricOffsetStoreChanged(string? changedKey)
    {
        void Apply()
        {
            if (changedKey == null)
                GlobalLyricOffsetMs = _lyricOffsets.GetGlobalOffsetMs();
            else if (string.Equals(changedKey, ResolveCurrentLyricOffsetTrackKey(), StringComparison.Ordinal))
                CurrentTrackLyricOffsetMs = _lyricOffsets.GetTrackOffsetMs(changedKey);

            NotifyLyricOffsetUpdated();
        }

        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(Apply);
        else
            Apply();
    }

    private void NotifyLyricOffsetUpdated()
    {
        OnPropertyChanged(nameof(EffectiveLyricOffsetMs));
        OnPropertyChanged(nameof(CurrentTrackLyricOffsetDisplay));
        OnPropertyChanged(nameof(GlobalLyricOffsetDisplay));
        OnPropertyChanged(nameof(EffectiveLyricPosition));
        OnPropertyChanged(nameof(EffectiveLyricPositionSeconds));
        OnPropertyChanged(nameof(FloatingLyricPosition));
        SyncCurrentLyricFromPosition(CurrentPlaybackPositionSeconds * 1000.0);
    }

    private void OnSleepTimerStateChanged(SleepTimerSnapshot snapshot)
    {
        ApplySleepTimerSnapshot(snapshot);
    }

    private void ApplySleepTimerSnapshot(SleepTimerSnapshot snapshot)
    {
        _sleepTimerSnapshot = snapshot;
        CurrentSleepTimerMode = snapshot.Mode;
        IsSleepTimerActive = snapshot.IsActive;
        SleepTimerFadeOutEnabled = snapshot.FadeOutEnabled;
        SleepTimerBadgeText = snapshot.FormatBadge();
        SleepTimerSummaryText = snapshot.Mode switch
        {
            SleepTimerMode.Off => "关闭",
            SleepTimerMode.AfterCurrentTrack => "播完当前曲停止",
            SleepTimerMode.CountdownThenFinishTrack when snapshot.Remaining <= TimeSpan.Zero => "播完当前曲停止",
            SleepTimerMode.CountdownThenFinishTrack => $"{snapshot.FormatBadge()} 后播完当前曲停",
            _ => $"{snapshot.FormatBadge()} 后暂停"
        };
    }

    private void OnSleepTimerTriggered(SleepTimerMode mode)
    {
        _toastManager.CreateToast()
            .OfType(NotificationType.Information)
            .WithTitle("睡眠定时已触发")
            .WithContent(mode == SleepTimerMode.AfterCurrentTrack
                ? "当前歌曲播放完毕，已自动暂停。"
                : "定时时间已到，已自动暂停播放。")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    private void OnEngineOutputDeviceDisconnectedPaused()
    {
        _toastManager.CreateToast()
            .OfType(NotificationType.Warning)
            .WithTitle("输出设备已断开")
            .WithContent("已自动暂停播放，防止外放。")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }
}
