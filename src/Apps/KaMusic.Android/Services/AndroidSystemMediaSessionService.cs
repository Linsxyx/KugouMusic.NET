using System.ComponentModel;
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
    private const string CustomActionToggleFavorite = "com.kamusic.action.TOGGLE_FAVORITE";
    private const string CustomActionToggleFloatingLyric = "com.kamusic.action.TOGGLE_FLOATING_LYRIC";
    private const long Actions = PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionPlayPause |
                                 PlaybackState.ActionSkipToNext | PlaybackState.ActionSkipToPrevious |
                                 PlaybackState.ActionSeekTo | PlaybackState.ActionStop;

    // The application, session and player survive activity recreation. Android
    // delivers service, receiver and session callbacks on this same main thread.
    internal static AndroidSystemMediaSessionService? Current { get; private set; }
    private MediaSession? _session;
    private PlayerViewModel? _player;
    private AndroidAudioFocusManager? _focus;
    private Action<SystemAudioEvent>? _audioEventHandler;
    private PlaybackPauseReason _lastPauseReason;
    private PlaybackPreparation? _preparation;
    private CancellationTokenSource? _artworkLoad;
    private Bitmap? _artwork;
    private long _duration;
    private long _position;
    private long _publishedAt;
    private long _publishedPosition;
    private float _speed;
    private bool _changingTrack;

    internal MediaSession.Token Token => _session!.SessionToken!;
    internal SongItem? Song { get; private set; }
    internal bool IsLiked { get; private set; }
    internal bool CanFavorite => !string.IsNullOrWhiteSpace(Song?.Hash);
    internal string FavoriteTitle => IsLiked ? "取消收藏" : "收藏";
    internal int FavoriteIcon => IsLiked
        ? Resource.Drawable.ic_notification_favorite
        : Resource.Drawable.ic_notification_favorite_border;
    internal bool IsFloatingLyricEnabled => AndroidFloatingLyricService.Instance.IsEnabled;
    internal string FloatingLyricTitle => IsFloatingLyricEnabled ? "关闭悬浮歌词" : "开启悬浮歌词";
    internal int FloatingLyricIcon => IsFloatingLyricEnabled
        ? Resource.Drawable.ic_notification_lyric
        : Resource.Drawable.ic_notification_lyric_off;
    internal Bitmap? Artwork => _artwork is { Handle: not 0, IsRecycled: false } ? _artwork : null;
    internal bool Playing { get; private set; }
    internal bool IsPreparingPlayback => _preparation != null;
    internal bool Active => _session?.Active == true;
    public bool IsSupported => true;

    public void Initialize(object? platformHost, PlayerViewModel playerViewModel)
    {
        if (_session != null)
            return;
        _player = playerViewModel;
        IsLiked = _player.IsLiked;
        _focus = new AndroidAudioFocusManager(OnAudioEvent);
        _session = new MediaSession(Application.Context, "KaMusic");
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            _session.SetFlags(MediaSessionFlags.HandlesMediaButtons | MediaSessionFlags.HandlesTransportControls);
        _session.SetCallback(new TransportCallback(this));
        AndroidMediaPlaybackService.CreateNotificationChannel();
        _session.SetSessionActivity(AndroidMediaPlaybackService.OpenPlayer());
        Current = this;
        AndroidFloatingLyricService.Instance.StateChanged += OnFloatingLyricStateChanged;
        AndroidFloatingLyricService.Instance.AttachSession(_player);
        _ = UpdateSongAsync(_player.DisplayedPlayingSong);
        UpdateTimeline(_player.CurrentPositionSeconds, _player.TotalDurationSeconds);
        UpdatePlaybackState(_player.IsPlayingAudio);
    }

    public void SetAudioEventHandler(Action<SystemAudioEvent>? handler) => _audioEventHandler = handler;

    public void SetPauseReason(PlaybackPauseReason reason)
    {
        _lastPauseReason = reason;
        // A user pause or disconnect during a transient interruption won't
        // cause another IsPlayingAudio change, but must still abandon focus.
        if (!Playing && reason is not (PlaybackPauseReason.None or PlaybackPauseReason.AudioFocusTransient))
        {
            if (reason == PlaybackPauseReason.SystemStop || Song == null)
                StopSession();
            else
                DetachPreparedOrForeground(keepFocusForTransient: false);
        }
    }

    private void DetachPreparedOrForeground(bool keepFocusForTransient)
    {
        _preparation?.Focus.TrySetResult(false);
        _preparation = null;
        _focus?.Release(keepForTransientFocus: keepFocusForTransient);
        if (AndroidMediaPlaybackService.IsForegroundActive)
            AndroidMediaPlaybackService.Pause(this, changingTrack: false);
        else if (_session != null)
            PublishState();
    }

    private void OnAudioEvent(SystemAudioEvent audioEvent)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnAudioEvent(audioEvent));
            return;
        }
        if (_session == null)
            return;

        if (audioEvent != SystemAudioEvent.AudioFocusGained && IsPreparingPlayback && !Playing)
        {
            var keepTransient = audioEvent == SystemAudioEvent.AudioFocusLostTransient;
            DetachPreparedOrForeground(keepFocusForTransient: keepTransient);
        }
        if (_audioEventHandler != null)
            _audioEventHandler(audioEvent);
        else if (audioEvent == SystemAudioEvent.AudioFocusGained)
        {
            // Without a registered player handler there is no automatic resume.
            if (!Playing && !IsPreparingPlayback)
                _focus?.Release();
        }
        else
        {
            SetPauseReason(audioEvent switch
            {
                SystemAudioEvent.RouteDisconnected => PlaybackPauseReason.RouteDisconnect,
                SystemAudioEvent.AudioFocusLostTransient => PlaybackPauseReason.AudioFocusTransient,
                _ => PlaybackPauseReason.AudioFocusLoss
            });
            Pause();
        }
    }

    private sealed class PlaybackPreparation
    {
        internal readonly TaskCompletionSource<bool> Focus = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters;
        internal bool Accepted;
    }

    public async Task<bool> PrepareForPlaybackAsync(CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => PrepareForPlaybackAsync(cancellationToken));
        if (cancellationToken.IsCancellationRequested || _session == null || _focus == null)
            return false;

        var pending = _preparation;
        if (pending == null)
        {
            if (_focus.IsHeld)
                return true;
            if (AndroidMediaPlaybackService.IsForegroundActive)
                return _focus.Acquire();

            _preparation = pending = new PlaybackPreparation();
            _session.Active = true;
            AndroidMediaPlaybackService.Start(this);
        }

        // Each caller may cancel independently. Only the last unused wait
        // tears down a service launched solely for this preparation.
        pending.Waiters++;
        try
        {
            if (!await pending.Focus.Task.WaitAsync(TimeSpan.FromMilliseconds(1500), cancellationToken) ||
                cancellationToken.IsCancellationRequested || pending != _preparation || _focus?.IsHeld != true)
                return false;
            pending.Accepted = true;
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return false; }
        finally
        {
            if (--pending.Waiters == 0 && pending == _preparation)
            {
                _preparation = null;
                if (!pending.Accepted && !Playing)
                {
                    if (Song == null)
                        StopSession();
                    else
                        DetachPreparedOrForeground(keepFocusForTransient: false);
                }
            }
        }
    }

    public bool TryPrepareForPlaybackSync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(TryPrepareForPlaybackSync);
        // A top activity may obtain focus directly, even before promotion.
        return _focus?.Acquire() == true;
    }

    public Task UpdateSongAsync(SongItem? song)
    {
        if (_session == null)
            return Task.CompletedTask;

        var couldFavorite = CanFavorite;
        var wasLiked = IsLiked;
        if (Song != null)
            Song.PropertyChanged -= OnSongChanged;
        Song = song;
        IsLiked = song != null && _player?.IsLiked == true;
        if (couldFavorite != CanFavorite || wasLiked != IsLiked)
            PublishState();
        _duration = Milliseconds(song?.DurationSeconds ?? 0);
        if (song != null)
        {
            song.PropertyChanged += OnSongChanged;
            // Keep foreground priority while PlaySongAsync resets the old deck.
            _changingTrack = Playing;
            Dispatcher.UIThread.Post(() => _changingTrack = false);
        }
        return ReloadArtworkAsync();
    }

    private void OnFloatingLyricStateChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnFloatingLyricStateChanged);
            return;
        }
        if (_session == null)
            return;

        PublishState();
        AndroidMediaPlaybackService.Refresh(this);
    }

    public void UpdateFavoriteState(bool isLiked)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => UpdateFavoriteState(isLiked));
            return;
        }
        if (_session == null || IsLiked == isLiked)
            return;

        IsLiked = isLiked;
        PublishState();
        AndroidMediaPlaybackService.Refresh(this);
    }

    private void OnSongChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SongItem.Cover))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(sender, Song))
                _ = ReloadArtworkAsync();
        });
    }

    private void CancelArtworkLoad()
    {
        _artworkLoad?.Cancel();
        _artworkLoad?.Dispose();
        _artworkLoad = null;
    }

    private async Task ReloadArtworkAsync()
    {
        CancelArtworkLoad();
        ReplaceArtwork(null);
        var source = Song?.Cover;
        if (string.IsNullOrWhiteSpace(source))
            return;

        _artworkLoad = new CancellationTokenSource();
        var token = _artworkLoad.Token;
        try
        {
            var bitmap = await AndroidArtwork.LoadAsync(source, token);
            if (token.IsCancellationRequested || _session == null || Song?.Cover != source)
            {
                bitmap?.Dispose();
                return;
            }
            if (bitmap != null)
                ReplaceArtwork(bitmap);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "Cannot load media artwork");
        }
    }

    private void ReplaceArtwork(Bitmap? bitmap)
    {
        // Keep the old native handle alive until both consumers have been updated.
        using var previous = _artwork;
        _artwork = bitmap;
        if (Song == null)
        {
            _session?.SetMetadata(null);
            StopSession();
            return;
        }
        PublishMetadata();
        AndroidMediaPlaybackService.Refresh(this);
    }

    private void PublishMetadata()
    {
        if (_session == null || Song == null)
            return;
        using var metadata = new MediaMetadata.Builder();
        metadata.PutString(MediaMetadata.MetadataKeyTitle, Song.DisplayTitle);
        metadata.PutString(MediaMetadata.MetadataKeyDisplayTitle, Song.DisplayTitle);
        metadata.PutString(MediaMetadata.MetadataKeyArtist, Song.Singer);
        metadata.PutString(MediaMetadata.MetadataKeyAlbumArtist, Song.Singer);
        metadata.PutString(MediaMetadata.MetadataKeyDisplaySubtitle, Song.Singer);
        metadata.PutString(MediaMetadata.MetadataKeyAlbum, Song.AlbumName);
        metadata.PutLong(MediaMetadata.MetadataKeyDuration, _duration);
        if (Artwork is { } artwork)
        {
            metadata.PutBitmap(MediaMetadata.MetadataKeyAlbumArt, artwork);
            metadata.PutBitmap(MediaMetadata.MetadataKeyArt, artwork);
            metadata.PutBitmap(MediaMetadata.MetadataKeyDisplayIcon, artwork);
        }
        if (AndroidArtwork.TryNormalizeRemoteUrl(Song.Cover) is { } url)
        {
            metadata.PutString(MediaMetadata.MetadataKeyAlbumArtUri, url);
            metadata.PutString(MediaMetadata.MetadataKeyArtUri, url);
            metadata.PutString(MediaMetadata.MetadataKeyDisplayIconUri, url);
        }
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
            _lastPauseReason = PlaybackPauseReason.None;
            _session.Active = true;
            AndroidFloatingLyricService.Instance.OnSessionActive();
            PublishState();
            AndroidMediaPlaybackService.Start(this);
        }
        else
        {
            if (IsPreparingPlayback)
            {
                DetachPreparedOrForeground(keepFocusForTransient: _lastPauseReason == PlaybackPauseReason.AudioFocusTransient);
                return;
            }
            _focus?.Release(keepForTransientFocus: _lastPauseReason == PlaybackPauseReason.AudioFocusTransient);
            PublishState();
            AndroidMediaPlaybackService.Pause(this, _changingTrack);
        }
    }

    internal void OnForeground()
    {
        // Android 15+ requires either the top activity or foreground playback
        // service before a background audio focus request can succeed.
        var acquired = _focus?.Acquire() == true;
        _preparation?.Focus.TrySetResult(acquired);
        if (Playing)
        {
            if (acquired)
                AndroidPlatformServices.Instance.RequestNotifications();
            else
                Pause();
        }
    }

    internal void OnForegroundFailed()
    {
        _preparation?.Focus.TrySetResult(false);
        if (Playing)
            Pause();
        else
            StopSession();
    }

    public void UpdateTimeline(double positionSeconds, double durationSeconds)
    {
        AndroidFloatingLyricService.Instance.UpdatePosition(positionSeconds);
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
        if (CanFavorite)
            builder.AddCustomAction(CustomActionToggleFavorite, FavoriteTitle, FavoriteIcon);
        builder.AddCustomAction(CustomActionToggleFloatingLyric, FloatingLyricTitle, FloatingLyricIcon);
        using var result = builder.Build();
        _session.SetPlaybackState(result);
    }

    internal void Pause() => Execute(Command.Pause);

    internal enum Command { Play, Pause, Previous, Next, Stop, Seek, ToggleFavorite, ToggleFloatingLyric }

    internal async void Execute(Command command, long position = 0)
    {
        if (_player is not IPlaybackCommands commands)
            return;
        try
        {
            switch (command)
            {
                case Command.Play when !_player.IsPlayingAudio:
                    if (_audioEventHandler != null)
                        _audioEventHandler(SystemAudioEvent.SystemMediaPlayRequested);
                    else
                        commands.TogglePlayPause();
                    break;
                case Command.Pause when IsPreparingPlayback && !_player.IsPlayingAudio:
                    StopSession();
                    break;
                case Command.Pause when _player.IsPlayingAudio:
                    commands.TogglePlayPause();
                    break;
                case Command.Next:
                    await commands.PlayNextAsync();
                    break;
                case Command.Previous:
                    await commands.PlayPreviousAsync();
                    break;
                case Command.ToggleFavorite when CanFavorite && _player.ToggleLikeCommand.CanExecute(null):
                    await _player.ToggleLikeCommand.ExecuteAsync(null);
                    break;
                case Command.ToggleFloatingLyric:
                    AndroidFloatingLyricService.Instance.ToggleFromSystemMedia();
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
        _preparation?.Focus.TrySetResult(false);
        _preparation = null;
        _lastPauseReason = PlaybackPauseReason.SystemStop;
        Playing = false;
        _focus?.Release();
        if (_session != null)
            _session.Active = false;
        PublishState();
        AndroidMediaPlaybackService.Stop();
        AndroidFloatingLyricService.Instance.OnSessionStopped();
    }

    public void Shutdown()
    {
        _audioEventHandler = null;
        if (_session == null)
            return;
        AndroidFloatingLyricService.Instance.StateChanged -= OnFloatingLyricStateChanged;
        AndroidFloatingLyricService.Instance.DetachSession();
        StopSession();
        Current = null;
        if (Song != null)
            Song.PropertyChanged -= OnSongChanged;
        CancelArtworkLoad();
        _session.SetCallback(null);
        _session.Release();
        _session.Dispose();
        _session = null;
        _player = null;
        Song = null;
        _artwork?.Dispose();
        _artwork = null;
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
        public override void OnCustomAction(string? action, Bundle? extras)
        {
            if (action == CustomActionToggleFavorite)
                owner.Execute(Command.ToggleFavorite);
            else if (action == CustomActionToggleFloatingLyric)
                owner.Execute(Command.ToggleFloatingLyric);
        }
    }
}
