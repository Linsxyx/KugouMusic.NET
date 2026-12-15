using System.Runtime.CompilerServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Controls.Player;

// The player outlives the Android activity. Never hold the activity or its visual tree in the timer.
public sealed class PlayerSleepTimer : ObservableObject
{
    private static readonly ConditionalWeakTable<PlayerViewModel, PlayerSleepTimer> Timers = new();
    private readonly WeakReference<PlayerViewModel> _player;
    private IDisposable? _scheduled;
    private IDisposable? _countdown;

    private PlayerSleepTimer(PlayerViewModel player) => _player = new(player);

    public static PlayerSleepTimer For(PlayerViewModel player) => Timers.GetValue(player, static p => new(p));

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
        _countdown?.Dispose();
        Deadline = DateTime.Now + delay;
        _scheduled = DispatcherTimer.RunOnce(Pause, delay);
        _countdown = DispatcherTimer.Run(() =>
        {
            OnPropertyChanged(nameof(Label));
            return IsScheduled;
        }, TimeSpan.FromSeconds(1));
        OnPropertyChanged(nameof(IsScheduled));
        OnPropertyChanged(nameof(Label));
    }

    public void Cancel()
    {
        _scheduled?.Dispose();
        _scheduled = null;
        _countdown?.Dispose();
        _countdown = null;
        OnPropertyChanged(nameof(IsScheduled));
        OnPropertyChanged(nameof(Label));
    }

    private void Pause()
    {
        Cancel();
        if (_player.TryGetTarget(out var player) && player.IsPlayingAudio)
            player.TogglePlayPauseCommand.Execute(null);
    }
}
