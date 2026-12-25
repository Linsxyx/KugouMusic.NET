using System.ComponentModel;
using Avalonia.Threading;
using Foundation;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using MediaPlayer;
using Serilog;
using UIKit;

namespace KaMusic.iOS.Services;

internal sealed class IosSystemMediaSessionService(IosAudioSessionManager audio) : ISystemMediaSessionService
{
    private readonly List<(MPRemoteCommand Command, NSObject Target)> _targets = [];
    private PlayerViewModel? _player;
    private SongItem? _song;
    private CancellationTokenSource? _load;
    private MPMediaItemArtwork? _artwork;
    private UIImage? _artworkImage;
    private bool _playing;
    private double _duration, _position, _publishedPosition;
    private float _rate;
    private long _publishedAt;

    public bool IsSupported => true;

    public void Initialize(object? platformHost, PlayerViewModel playerViewModel)
    {
        if (_player != null) return;
        _player = playerViewModel;
        audio.Observe(_player);
        var center = MPRemoteCommandCenter.Shared;
        Bind(center.PlayCommand, Command.Play);
        Bind(center.PauseCommand, Command.Pause);
        Bind(center.TogglePlayPauseCommand, Command.Toggle);
        Bind(center.NextTrackCommand, Command.Next);
        Bind(center.PreviousTrackCommand, Command.Previous);
        Bind(center.ChangePlaybackPositionCommand, Command.Seek);
        _ = UpdateSongAsync(_player.DisplayedPlayingSong);
        UpdateTimeline(_player.CurrentPositionSeconds, _player.TotalDurationSeconds);
        UpdatePlaybackState(_player.IsPlayingAudio);
    }

    private enum Command { Play, Pause, Toggle, Next, Previous, Seek }

    private void Bind(MPRemoteCommand command, Command action)
    {
        command.Enabled = true;
        var target = command.AddTarget(e =>
        {
            var seconds = (e as MPChangePlaybackPositionCommandEvent)?.PositionTime ?? 0;
            Dispatcher.UIThread.Post(() => Execute(action, seconds));
            return MPRemoteCommandHandlerStatus.Success;
        });
        _targets.Add((command, target));
    }

    private async void Execute(Command action, double seconds)
    {
        if (_player is not IPlaybackCommands commands) return;
        try
        {
            switch (action)
            {
                case Command.Play when !_player.IsPlayingAudio:
                case Command.Pause when _player.IsPlayingAudio:
                case Command.Toggle:
                    commands.TogglePlayPause();
                    break;
                case Command.Next:
                    await commands.PlayNextAsync();
                    break;
                case Command.Previous:
                    await commands.PlayPreviousAsync();
                    break;
                case Command.Seek when double.IsFinite(seconds):
                    _player.SeekToLyricLineCommand.Execute(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, _duration)));
                    break;
            }
        }
        catch (Exception error)
        {
            Log.Warning(error, "iOS playback command {Action} failed", action);
        }
    }

    public Task UpdateSongAsync(SongItem? song)
    {
        if (_player == null) return Task.CompletedTask;
        if (_song != null) _song.PropertyChanged -= SongChanged;
        _song = song;
        if (song != null) song.PropertyChanged += SongChanged;
        _duration = Seconds(song?.DurationSeconds ?? 0);
        _position = 0;
        return ReloadArtworkAsync();
    }

    private void SongChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SongItem.Cover)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(sender, _song)) _ = ReloadArtworkAsync();
        });
    }

    private void ClearArtwork()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = null;

        var previousArtwork = _artwork;
        var previousImage = _artworkImage;
        _artwork = null;
        _artworkImage = null;

        if (previousArtwork != null || previousImage != null)
            Publish();

        previousArtwork?.Dispose();
        previousImage?.Dispose();
    }

    private async Task ReloadArtworkAsync()
    {
        ClearArtwork();
        Publish();
        var source = _song?.Cover;
        if (string.IsNullOrWhiteSpace(source)) return;
        _load = new CancellationTokenSource();
        var token = _load.Token;
        try
        {
            var image = await IosArtwork.LoadAsync(source, token);
            if (image == null) return;
            if (token.IsCancellationRequested || _song?.Cover != source)
            {
                image.Dispose();
                return;
            }

            var previousArtwork = _artwork;
            var previousImage = _artworkImage;
            _artworkImage = image;
            _artwork = new MPMediaItemArtwork(image.Size, _ => image);
            Publish();
            previousArtwork?.Dispose();
            previousImage?.Dispose();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warning(error, "Cannot load iOS media artwork");
        }
    }

    public void UpdatePlaybackState(bool isPlaying)
    {
        if (_player == null) return;
        if (isPlaying && !_playing) audio.Activate();
        _playing = isPlaying;
        Publish();
    }

    private static double Seconds(double value) => double.IsFinite(value) && value > 0 ? value : 0;
    private float Rate => _playing ? _player!.PlaybackSpeed : 0;

    public void UpdateTimeline(double positionSeconds, double durationSeconds)
    {
        if (_player == null) return;
        _position = Seconds(positionSeconds);
        var duration = Seconds(durationSeconds);
        var elapsed = Environment.TickCount64 - _publishedAt;
        var expected = _publishedPosition + elapsed * _rate / 1000;
        if (_duration != duration || Rate != _rate || elapsed >= 5000 ||
            Math.Abs(expected - _position) > (_playing ? 0.35 : 0))
        {
            _duration = duration;
            Publish();
        }
    }

    private void Publish()
    {
        _publishedAt = Environment.TickCount64;
        _publishedPosition = _position;
        _rate = Rate;
        MPNowPlayingInfoCenter.DefaultCenter.NowPlaying = _song == null ? null! : new MPNowPlayingInfo
        {
            Title = _song.DisplayTitle,
            Artist = _song.Singer,
            AlbumTitle = _song.AlbumName,
            PlaybackDuration = _duration,
            ElapsedPlaybackTime = _position,
            PlaybackRate = _rate,
            Artwork = _artwork
        };
    }

    public void Shutdown()
    {
        if (_player == null) return;
        foreach (var (command, target) in _targets)
        {
            command.RemoveTarget(target);
            target.Dispose();
        }
        _targets.Clear();
        _ = UpdateSongAsync(null);
        _player = null;
        audio.Dispose();
    }

    public void Dispose() => Shutdown();
}
