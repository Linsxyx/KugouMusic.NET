using System.Runtime.CompilerServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Controls.Player;

// The player outlives the Android activity. Never hold the activity or its visual tree in the timer.
// Delegates actual countdown, track-end interception, and fade-out to KaMusic.Core's SleepTimerService
// while preserving foreground-only UI countdown refresh and background suspension on mobile platforms.
public sealed class PlayerSleepTimer : ObservableObject
{
    private static readonly ConditionalWeakTable<PlayerViewModel, PlayerSleepTimer> Timers = new();
    private static readonly Lock ActiveTimersGate = new();
    private static readonly List<WeakReference<PlayerSleepTimer>> ActiveTimers = [];
    private static bool _backgroundSuspended;

    private readonly WeakReference<PlayerViewModel> _player;
    private SleepTimerSnapshot _snapshot = SleepTimerSnapshot.Off;
    private IDisposable? _countdown;

    private PlayerSleepTimer(PlayerViewModel player)
    {
        _player = new(player);
        var core = player.SleepTimer;
        if (core != null)
        {
            _snapshot = core.GetSnapshot();
            core.StateChanged += OnCoreStateChanged;
        }

        lock (ActiveTimersGate)
            ActiveTimers.Add(new WeakReference<PlayerSleepTimer>(this));
    }

    public static PlayerSleepTimer For(PlayerViewModel player) => Timers.GetValue(player, static p => new(p));

    public static void SetBackgroundSuspended(bool suspended)
    {
        List<PlayerSleepTimer> live;
        lock (ActiveTimersGate)
        {
            if (_backgroundSuspended == suspended)
                return;
            _backgroundSuspended = suspended;
            live = new List<PlayerSleepTimer>(ActiveTimers.Count);
            for (var i = ActiveTimers.Count - 1; i >= 0; i--)
            {
                if (ActiveTimers[i].TryGetTarget(out var timer))
                    live.Add(timer);
                else
                    ActiveTimers.RemoveAt(i);
            }
        }

        foreach (var timer in live)
            timer.ApplyBackgroundSuspended(suspended);
    }

    public SleepTimerMode Mode => _snapshot.Mode;
    public bool FadeOutEnabled => _snapshot.FadeOutEnabled;
    public bool IsScheduled => _snapshot.IsActive;

    public DateTime Deadline => _snapshot.EndsAtUtc?.ToLocalTime().DateTime ?? default;

    public string Label => _snapshot.IsActive ? _snapshot.FormatBadge() : string.Empty;

    public string HeaderText => _snapshot.Mode switch
    {
        SleepTimerMode.AfterCurrentTrack => "播完当前曲后暂停",
        SleepTimerMode.CountdownThenFinishTrack when _snapshot.Remaining <= TimeSpan.Zero => "播完当前曲后暂停",
        SleepTimerMode.CountdownThenFinishTrack => $"约 {Deadline:HH:mm} 播完当前曲暂停",
        SleepTimerMode.Countdown when _snapshot.EndsAtUtc.HasValue => $"将在 {Deadline:HH:mm} 暂停",
        _ => "定时暂停"
    };

    public void Schedule(TimeSpan delay)
    {
        if (!_player.TryGetTarget(out var player) || player.SleepTimer is not { } core)
            return;

        player.SetSleepTimerCountdown(delay, finishCurrentTrack: false);
        SyncFromCore(core);
    }

    public void ScheduleAfterCurrentTrack()
    {
        if (!_player.TryGetTarget(out var player) || player.SleepTimer is not { } core)
            return;

        player.SetSleepTimerAfterCurrentTrackCommand.Execute(null);
        SyncFromCore(core);
    }

    public void ToggleFadeOut()
    {
        if (!_player.TryGetTarget(out var player) || player.SleepTimer is not { } core)
            return;

        player.ToggleSleepTimerFadeOutCommand.Execute(null);
        SyncFromCore(core);
    }

    public void Cancel()
    {
        if (_player.TryGetTarget(out var player))
        {
            player.CancelSleepTimerCommand.Execute(null);
            _snapshot = player.SleepTimer?.GetSnapshot() ?? SleepTimerSnapshot.Off;
        }
        else
        {
            _snapshot = SleepTimerSnapshot.Off;
        }

        StopCountdown();
        RaiseStateProperties();
    }

    private void SyncFromCore(SleepTimerService core)
    {
        _snapshot = core.GetSnapshot();
        if (_snapshot.IsActive && !_backgroundSuspended)
            StartCountdown();
        else
            StopCountdown();
        RaiseStateProperties();
    }

    private void OnCoreStateChanged(SleepTimerSnapshot snapshot)
    {
        _snapshot = snapshot;
        if (!_snapshot.IsActive)
            StopCountdown();
        else if (!_backgroundSuspended)
            StartCountdown();

        if (_backgroundSuspended)
            return;

        RaiseStateProperties();
    }

    private void ApplyBackgroundSuspended(bool suspended)
    {
        if (suspended)
        {
            StopCountdown();
            return;
        }

        if (_player.TryGetTarget(out var player) && player.SleepTimer is { } core)
            _snapshot = core.GetSnapshot();
        else
            _snapshot = SleepTimerSnapshot.Off;

        void ResumeUi()
        {
            if (_snapshot.IsActive && !_backgroundSuspended)
                StartCountdown();
            else
                StopCountdown();

            RaiseStateProperties();
        }

        if (Dispatcher.UIThread.CheckAccess())
            ResumeUi();
        else
            Dispatcher.UIThread.Post(ResumeUi);
    }

    private void StartCountdown()
    {
        if (_countdown != null || !IsScheduled)
            return;

        _countdown = DispatcherTimer.Run(() =>
        {
            if (_backgroundSuspended || !IsScheduled)
            {
                _countdown = null;
                return false;
            }

            if (_player.TryGetTarget(out var player) && player.SleepTimer is { } core)
                _snapshot = core.GetSnapshot();
            else
                _snapshot = SleepTimerSnapshot.Off;

            RaiseStateProperties();
            return IsScheduled;
        }, TimeSpan.FromSeconds(1));
    }

    private void StopCountdown()
    {
        _countdown?.Dispose();
        _countdown = null;
    }

    private void RaiseStateProperties()
    {
        OnPropertyChanged(nameof(Mode));
        OnPropertyChanged(nameof(FadeOutEnabled));
        OnPropertyChanged(nameof(IsScheduled));
        OnPropertyChanged(nameof(Deadline));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(HeaderText));
    }
}
