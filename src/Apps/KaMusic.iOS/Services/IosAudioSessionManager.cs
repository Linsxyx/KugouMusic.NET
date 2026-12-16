using AVFoundation;
using Avalonia.Threading;
using Foundation;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;

namespace KaMusic.iOS.Services;

internal sealed class IosAudioSessionManager : IDisposable
{
    private readonly AVAudioSession _session = AVAudioSession.SharedInstance();
    private NSObject? _interruption, _route;
    private PlayerViewModel? _player;
    private SongItem? _resumeSong;

    internal bool Activate()
    {
        var error = _session.SetCategory(AVAudioSessionCategory.Playback) ?? _session.SetActive(true);
        if (error == null) return true;
        Log.Warning("Cannot activate playback session: {Error}", error.LocalizedDescription);
        return false;
    }

    internal void Observe(PlayerViewModel player)
    {
        _player = player;
        _interruption = AVAudioSession.Notifications.ObserveInterruption((_, args) =>
        {
            var began = args.InterruptionType == AVAudioSessionInterruptionType.Began;
            var resume = !began && args.Option.HasFlag(AVAudioSessionInterruptionOptions.ShouldResume);
            Dispatcher.UIThread.Post(() =>
            {
                if (_player is not IPlaybackCommands commands) return;
                if (began)
                {
                    _resumeSong = _player.IsPlayingAudio ? _player.DisplayedPlayingSong : null;
                    if (_player.IsPlayingAudio) commands.TogglePlayPause();
                    return;
                }
                if (resume && _resumeSong != null && _resumeSong == _player.DisplayedPlayingSong &&
                    !_player.IsPlayingAudio && Activate())
                    commands.TogglePlayPause();
                _resumeSong = null;
            });
        });
        _route = AVAudioSession.Notifications.ObserveRouteChange((_, args) =>
        {
            if (args.Reason != AVAudioSessionRouteChangeReason.OldDeviceUnavailable) return;
            Dispatcher.UIThread.Post(() =>
            {
                _resumeSong = null;
                if (_player is { IsPlayingAudio: true }) ((IPlaybackCommands)_player).TogglePlayPause();
            }, DispatcherPriority.Send);
        });
    }

    public void Dispose()
    {
        _interruption?.Dispose();
        _route?.Dispose();
        _player = null;
        _resumeSong = null;
        _session.SetActive(false);
    }
}
