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
    private DateTime? _deadline;

    private PlayerSleepTimer(PlayerViewModel player) => _player = new(player);

    public static PlayerSleepTimer For(PlayerViewModel player) => Timers.GetValue(player, static p => new(p));

    public string Label => _deadline?.ToString("HH:mm") ?? "定时";
    public bool IsScheduled => _scheduled != null;

    public void Schedule(TimeSpan delay)
    {
        _scheduled?.Dispose();
        _deadline = DateTime.Now + delay;
        _scheduled = DispatcherTimer.RunOnce(Pause, delay);
        OnPropertyChanged(nameof(Label));
    }

    public void Cancel()
    {
        _scheduled?.Dispose();
        _scheduled = null;
        _deadline = null;
        OnPropertyChanged(nameof(Label));
    }

    private void Pause()
    {
        Cancel();
        if (_player.TryGetTarget(out var player) && player.IsPlayingAudio)
            player.TogglePlayPauseCommand.Execute(null);
    }
}
