using Android.App;
using Android.Graphics;
using Android.Media;
using Android.Media.Session;
using Avalonia.Threading;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;

namespace KaMusic.Android.Services;

internal sealed class AndroidSystemMediaSessionService : ISystemMediaSessionService
{
    private const long Actions = PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionPlayPause |
                                 PlaybackState.ActionSkipToNext | PlaybackState.ActionSkipToPrevious |
                                 PlaybackState.ActionSeekTo | PlaybackState.ActionStop;

    // The application, session and player survive activity recreation. Android
    // delivers service, receiver and session callbacks on this same main thread.
    internal static AndroidSystemMediaSessionService? Current { get; private set; }
    private MediaSession? _session;
    private PlayerViewModel? _player;
    private AndroidAudioFocusManager? _focus;
    private CancellationTokenSource? _artworkLoad;
    private long _duration;
    private long _position;
    private long _publishedAt;
    private long _publishedPosition;
    private float _speed;
    private bool _changingTrack;

    internal MediaSession.Token Token => _session!.SessionToken!;
    internal SongItem? Song { get; private set; }
    internal Bitmap? Artwork { get; private set; }
    internal bool Playing { get; private set; }
    internal bool Active => _session?.Active == true;
    public bool IsSupported => true;

    public void Initialize(object? platformHost, PlayerViewModel playerViewModel)
    {
        if (_session != null)
            return;
        _player = playerViewModel;
        _focus = new AndroidAudioFocusManager(Pause);
        _session = new MediaSession(Application.Context, "KaMusic");
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            _session.SetFlags(MediaSessionFlags.HandlesMediaButtons | MediaSessionFlags.HandlesTransportControls);
        _session.SetCallback(new TransportCallback(this));
        _session.SetSessionActivity(AndroidMediaPlaybackService.OpenPlayer());
        Current = this;
        _ = UpdateSongAsync(_player.DisplayedPlayingSong);
        UpdateTimeline(_player.CurrentPositionSeconds, _player.TotalDurationSeconds);
        UpdatePlaybackState(_player.IsPlayingAudio);
    }

    public async Task UpdateSongAsync(SongItem? song)
    {
        if (_session == null)
            return;
        _artworkLoad?.Cancel();
        _artworkLoad?.Dispose();
        _artworkLoad = null;
        Artwork?.Dispose();
        Artwork = null;
        Song = song;
        _duration = Milliseconds(song?.DurationSeconds ?? 0);
        if (song == null)
        {
            _session.SetMetadata(null);
            StopSession();
            return;
        }

        // PlaySongAsync replaces the displayed track just before resetting the
        // old deck. Keep foreground priority during that asynchronous load.
        _changingTrack = Playing;
        Dispatcher.UIThread.Post(() => _changingTrack = false);
        PublishMetadata();
        AndroidMediaPlaybackService.Refresh(this);
        if (string.IsNullOrWhiteSpace(song.Cover))
            return;
        _artworkLoad = new CancellationTokenSource();
        var token = _artworkLoad.Token;
        try
        {
            var bitmap = await AndroidArtwork.LoadAsync(song.Cover, token);
            if (token.IsCancellationRequested || _session == null)
            {
                bitmap?.Dispose();
                return;
            }
            if (bitmap == null)
                return;
            Artwork = bitmap;
            PublishMetadata();
            AndroidMediaPlaybackService.Refresh(this);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot load media artwork");
        }
    }

    private void PublishMetadata()
    {
        if (_session == null || Song == null)
            return;
        using var metadata = new MediaMetadata.Builder();
        metadata.PutString(MediaMetadata.MetadataKeyTitle, Song.DisplayTitle);
        metadata.PutString(MediaMetadata.MetadataKeyArtist, Song.Singer);
        metadata.PutString(MediaMetadata.MetadataKeyAlbum, Song.AlbumName);
        metadata.PutLong(MediaMetadata.MetadataKeyDuration, _duration);
        if (Artwork != null)
            metadata.PutBitmap(MediaMetadata.MetadataKeyAlbumArt, Artwork);
        using var result = metadata.Build();
        _session.SetMetadata(result);
    }

    public void UpdatePlaybackState(bool isPlaying)
    {
        if (_session == null)
            return;
        Playing = isPlaying;
        if (isPlaying)
        {
            _session.Active = true;
            PublishState();
            AndroidMediaPlaybackService.Start(this);
        }
        else
        {
            _focus?.Release();
            PublishState();
            AndroidMediaPlaybackService.Pause(this, _changingTrack);
        }
    }

    internal void OnForeground()
    {
        // Android 15+ requires either the top activity or foreground playback
        // service before a background audio focus request can succeed.
        if (_focus?.Acquire() != true)
            Pause();
        else
            AndroidPlatformServices.Instance.RequestNotifications();
    }

    public void UpdateTimeline(double positionSeconds, double durationSeconds)
    {
        _position = Milliseconds(positionSeconds);
        var duration = Milliseconds(durationSeconds);
        if (_duration != duration)
        {
            _duration = duration;
            PublishMetadata();
        }
        // Android interpolates progress from the timestamp and playback speed.
        // Publish seeks/speed changes immediately, not every playback timer tick.
        var elapsed = Environment.TickCount64 - _publishedAt;
        var expected = _publishedPosition + elapsed * _speed;
        if (elapsed > 5000 || Math.Abs(expected - _position) > 350 ||
            _speed != (Playing ? _player?.PlaybackSpeed : 0) || !Playing)
            PublishState();
    }

    private static long Milliseconds(double seconds) => double.IsFinite(seconds) && seconds > 0 ? (long)(seconds * 1000) : 0;

    private void PublishState()
    {
        if (_session == null)
            return;
        _publishedAt = Environment.TickCount64;
        _publishedPosition = _position;
        _speed = Playing ? _player!.PlaybackSpeed : 0;
        var state = Playing ? PlaybackStateCode.Playing : Active ? PlaybackStateCode.Paused : PlaybackStateCode.Stopped;
        using var builder = new PlaybackState.Builder();
        builder.SetActions(Actions);
        builder.SetState(state, _position, _speed);
        using var result = builder.Build();
        _session.SetPlaybackState(result);
    }

    internal void Pause() => Execute(Command.Pause);

    internal enum Command { Play, Pause, Previous, Next, Stop, Seek }

    internal async void Execute(Command command, long position = 0)
    {
        if (_player is not IPlaybackCommands commands)
            return;
        try
        {
            switch (command)
            {
                case Command.Play when !_player.IsPlayingAudio:
                case Command.Pause when _player.IsPlayingAudio:
                    commands.TogglePlayPause();
                    break;
                case Command.Next:
                    await commands.PlayNextAsync();
                    break;
                case Command.Previous:
                    await commands.PlayPreviousAsync();
                    break;
                case Command.Seek:
                    _player.SeekToLyricLineCommand.Execute(TimeSpan.FromMilliseconds(Math.Clamp(position, 0, _duration)));
                    break;
                case Command.Stop:
                    // Stop resets IsPlayingAudio synchronously. Remove the foreground
                    // notification first so that reset cannot enqueue a paused one.
                    StopSession();
                    commands.Stop();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Android playback command {Command} failed", command);
        }
    }

    private void StopSession()
    {
        Playing = false;
        _focus?.Release();
        if (_session != null)
            _session.Active = false;
        PublishState();
        AndroidMediaPlaybackService.Stop();
    }

    public void Shutdown()
    {
        if (_session == null)
            return;
        StopSession();
        Current = null;
        _artworkLoad?.Cancel();
        _artworkLoad?.Dispose();
        _artworkLoad = null;
        _session.SetCallback(null);
        _session.Release();
        _session.Dispose();
        _session = null;
        _player = null;
        Song = null;
        Artwork?.Dispose();
        Artwork = null;
        _focus?.Dispose();
        _focus = null;
    }

    public void Dispose() => Shutdown();

    private sealed class TransportCallback(AndroidSystemMediaSessionService owner) : MediaSession.Callback
    {
        public override void OnPlay() => owner.Execute(Command.Play);
        public override void OnPause() => owner.Pause();
        public override void OnSkipToNext() => owner.Execute(Command.Next);
        public override void OnSkipToPrevious() => owner.Execute(Command.Previous);
        public override void OnSeekTo(long pos) => owner.Execute(Command.Seek, pos);
        public override void OnStop() => owner.Execute(Command.Stop);
    }
}
