using System.Runtime.CompilerServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Controls.Player;

// The player outlives the Android activity. Never hold the activity or its visual tree in the timer.
public sealed class PlayerSleepTimer : ObservableObject
{
    private static readonly ConditionalWeakTable<PlayerViewModel, PlayerSleepTimer> Timers = new();
    private static readonly Lock ActiveTimersGate = new();
    private static readonly List<WeakReference<PlayerSleepTimer>> ActiveTimers = [];
    private static bool _backgroundSuspended;

    private readonly WeakReference<PlayerViewModel> _player;
    private IDisposable? _scheduled;
    private IDisposable? _countdown;

    private PlayerSleepTimer(PlayerViewModel player)
    {
        _player = new(player);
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

    public DateTime Deadline { get; private set; }
    public string Label
    {
        get
        {
            if (!IsScheduled) return string.Empty;
            var seconds = (int)Math.Max(0, Math.Ceiling((Deadline - DateTime.Now).TotalSeconds));
            return $"{seconds / 60:00}:{seconds % 60:00}";
        }
    }

    public bool IsScheduled => _scheduled != null;

    public void Schedule(TimeSpan delay)
    {
        _scheduled?.Dispose();
        StopCountdown();
        Deadline = DateTime.Now + delay;
        _scheduled = DispatcherTimer.RunOnce(Pause, delay);
        if (!_backgroundSuspended)
            StartCountdown();
        OnPropertyChanged(nameof(IsScheduled));
        OnPropertyChanged(nameof(Label));
    }

    public void Cancel()
    {
        _scheduled?.Dispose();
        _scheduled = null;
        StopCountdown();
        OnPropertyChanged(nameof(IsScheduled));
        OnPropertyChanged(nameof(Label));
    }

    private void ApplyBackgroundSuspended(bool suspended)
    {
        if (!IsScheduled)
            return;

        if (suspended)
        {
            StopCountdown();
            return;
        }

        OnPropertyChanged(nameof(Label));
        StartCountdown();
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

            OnPropertyChanged(nameof(Label));
            return IsScheduled;
        }, TimeSpan.FromSeconds(1));
    }

    private void StopCountdown()
    {
        _countdown?.Dispose();
        _countdown = null;
    }

    private void Pause()
    {
        Cancel();
        if (_player.TryGetTarget(out var player) && player.IsPlayingAudio)
            player.TogglePlayPauseCommand.Execute(null);
    }
}
