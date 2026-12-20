using System;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    private const double MinimumSegmentSeconds = 0.5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SegmentLoopLabel), nameof(SegmentLoopHint), nameof(HasSegmentStart))]
    public partial double? SegmentStart { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SegmentLoopLabel), nameof(SegmentLoopHint))]
    public partial double? SegmentEnd { get; private set; }

    public bool HasSegmentStart => SegmentStart.HasValue;
    public string SegmentLoopLabel => SegmentEnd.HasValue ? "A↔B" : HasSegmentStart ? "A…" : "A-B";

    public string SegmentLoopHint => (SegmentStart, SegmentEnd) switch
    {
        (double a, double b) => $"循环 {LoopTime(a)} – {LoopTime(b)}，点击取消",
        (double a, _) => $"起点 {LoopTime(a)}，点击设置终点 B",
        _ => "片段循环，点击设置起点 A，或右键进度条选点"
    } + "\n[ 设起点    ] 设终点    \\ 取消";

    public static string LoopTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return $"{(int)t.TotalMinutes:00}:{t.Seconds:00}.{t.Milliseconds / 100}";
    }

    [RelayCommand]
    private void ToggleSegmentLoop()
    {
        if (SegmentEnd.HasValue)
            ClearSegmentLoop();
        else if (HasSegmentStart)
            SetSegmentEnd(CurrentPositionSeconds);
        else
            SetSegmentStart(CurrentPositionSeconds);
    }

    // The catalog duration can be rounded up past the end of the decoded stream.
    private double SegmentDuration => Math.Min(TotalDurationSeconds, _player.GetDuration().TotalSeconds);

    private bool CanMarkSegment(double seconds)
    {
        if (CurrentPlayingSong == null || _player.IsStopped || _player.IsActiveLiveStream ||
            !double.IsFinite(seconds) || seconds < 0 || !double.IsFinite(TotalDurationSeconds) || SegmentDuration <= 0)
            return SegmentWarning("请先播放可拖动进度的歌曲。");

        if (_player.IsCrossfading || IsWatchdogSuppressed || IsDraggingProgress)
            return SegmentWarning("请等切歌或拖动结束后再设点。");

        return true;
    }

    public bool SetSegmentStart(double seconds)
    {
        if (!CanMarkSegment(seconds))
            return false;
        if (seconds + MinimumSegmentSeconds > SegmentDuration)
            return SegmentWarning("起点距离歌尾至少需要 0.5 秒。");

        ClearSegmentLoop();
        ResetTransitionPipeline(true);
        SegmentStart = seconds;
        return true;
    }

    public bool SetSegmentEnd(double seconds)
    {
        if (!CanMarkSegment(seconds))
            return false;
        if (SegmentStart is not double start)
            return SegmentWarning("请先设置起点 A。");

        var end = Math.Min(seconds, SegmentDuration);
        if (end - start < MinimumSegmentSeconds)
            return SegmentWarning("终点 B 需要比起点 A 至少晚 0.5 秒。");

        if (!_player.SetSegmentLoop(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end)))
        {
            ResetSegmentLoop();
            return SegmentWarning("当前音源无法设置片段循环。");
        }

        SegmentEnd = end;
        ResetPlaybackWatchdog();
        _historyService.ResetListeningPosition();
        SetCurrentPositionSilently(start);
        RequestSeek(start);
        return true;
    }

    [RelayCommand]
    private void ClearSegmentLoop()
    {
        var wasLooping = SegmentEnd.HasValue;
        ResetSegmentLoop();
        // Discard an already mixed return to A, without changing the play/pause state.
        if (wasLooping && !_player.IsStopped)
            RequestSeek(CurrentPositionSeconds);
    }

    private void ResetSegmentLoop()
    {
        if (SegmentEnd.HasValue)
            _player.ClearSegmentLoop();
        SegmentEnd = null;
        SegmentStart = null;
    }

    private bool SegmentWarning(string message)
    {
        _toastManager.CreateToast().OfType(NotificationType.Warning)
            .WithTitle("A-B 片段循环").WithContent(message)
            .Dismiss().After(TimeSpan.FromSeconds(2)).Queue();
        return false;
    }
}
