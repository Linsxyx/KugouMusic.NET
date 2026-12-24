using System.ComponentModel;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.Media.Session;
using Android.Views;
using Avalonia.Threading;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;
using KaMusic.Android.Widgets;
using KaMusic.Core.Playback;

namespace KaMusic.Android.Services;

internal sealed class AndroidSystemMediaSessionService : ISystemMediaSessionService
{
    private const string CustomActionToggleFavorite = "com.kamusic.action.TOGGLE_FAVORITE";
    private const string CustomActionToggleFloatingLyric = "com.kamusic.action.TOGGLE_FLOATING_LYRIC";
    private const long SeekStepMs = 10_000;
    private static readonly TimeSpan TrackTransitionGraceDuration = TimeSpan.FromSeconds(15);
    private const long Actions = PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionPlayPause |
                                 PlaybackState.ActionSkipToNext | PlaybackState.ActionSkipToPrevious |
                                 PlaybackState.ActionFastForward | PlaybackState.ActionRewind |
                                 PlaybackState.ActionSeekTo | PlaybackState.ActionStop;

    // The application, session and player survive activity recreation. Android
    // delivers service, receiver and session callbacks on this same main thread.
    internal static AndroidSystemMediaSessionService? Current { get; private set; }
    private readonly MediaButtonDispatcher _mediaButtons = new();
    private MediaSession? _session;
    private PlayerViewModel? _player;
    private AndroidAudioFocusManager? _focus;
    private DynamicMediaButtonReceiver? _dynamicMediaButtonReceiver;
    private Action<SystemAudioEvent>? _audioEventHandler;
    private PlaybackPauseReason _lastPauseReason;
    private PlaybackPreparation? _preparation;
    private CancellationTokenSource? _artworkLoad;
    private IDisposable? _pendingWidgetArtworkFallbackTimer;
    private Bitmap? _artwork;
    private long _duration;
    private long _position;
    private long _publishedAt;
    private long _publishedPosition;
    private float _speed;
    private bool _hasNotification;
    private bool _changingTrack;
    private bool _inTrackTransition;
    private int _pendingExternalTrackCommands;
    private IDisposable? _trackTransitionTimer;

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
    internal int PlayModeIndex => _player == null ? 0 : _player.IsRepeatOneMode ? 2 : _player.IsShuffleMode ? 1 : 0;
    internal string CurrentLyricText => _player?.CurrentLyricLine?.Content?.Trim() ?? string.Empty;
    internal long PositionMs => _position;
    internal long DurationMs => _duration;
    internal bool IsPreparingPlayback => _preparation != null;
    internal bool IsInTrackTransition => _inTrackTransition;
    internal bool HasNotification => _hasNotification;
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
#pragma warning disable CA1422
        // Keep media button & transport flags set across all Android versions:
        // several Android 8-11 car infotainment ROMs still check them explicitly.
        _session.SetFlags(MediaSessionFlags.HandlesMediaButtons | MediaSessionFlags.HandlesTransportControls);
#pragma warning restore CA1422
        using (var attributes = new AudioAttributes.Builder()!
                   .SetUsage(AudioUsageKind.Media)!
                   .SetContentType(AudioContentType.Music)!
                   .Build()!)
            _session.SetPlaybackToLocal(attributes);
        ConfigureMediaButtonReceiver(_session);
        _session.SetCallback(new TransportCallback(this));
        AndroidMediaPlaybackService.CreateNotificationChannel();
        _session.SetSessionActivity(AndroidMediaPlaybackService.OpenPlayer());
        RegisterDynamicMediaButtonReceiver();
        Current = this;
        AndroidMediaPlaybackService.AttachSessionToken(this);
        AndroidPlatformServices.Instance.AttachMediaSession(Token);
        AndroidFloatingLyricService.Instance.StateChanged += OnFloatingLyricStateChanged;
        AndroidFloatingLyricService.Instance.AttachSession(_player);
        _player.PropertyChanged += OnPlayerPropertyChanged;
        _ = UpdateSongAsync(_player.DisplayedPlayingSong);
        UpdateTimeline(_player.CurrentPositionSeconds, _player.TotalDurationSeconds);
        UpdatePlaybackState(_player.IsPlayingAudio);
        AndroidMusicWidgetUpdater.RefreshFromSession(this);
    }

    private static void ConfigureMediaButtonReceiver(MediaSession session)
    {
        using var component = new ComponentName(
            Application.Context,
            Java.Lang.Class.FromType(typeof(AndroidMediaButtonReceiver)));
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            session.SetMediaButtonBroadcastReceiver(component);
            return;
        }
        using var intent = new Intent(Intent.ActionMediaButton);
        intent.SetComponent(component);
        using var pending = PendingIntent.GetBroadcast(
            Application.Context,
            0,
            intent,
            PendingIntentFlags.UpdateCurrent);
#pragma warning disable CA1422
        session.SetMediaButtonReceiver(pending);
#pragma warning restore CA1422
    }

    private void RegisterDynamicMediaButtonReceiver()
    {
        _dynamicMediaButtonReceiver = new DynamicMediaButtonReceiver(this);
        using var filter = new IntentFilter(Intent.ActionMediaButton);
        filter.Priority = 999;
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            Application.Context.RegisterReceiver(_dynamicMediaButtonReceiver, filter, ReceiverFlags.Exported);
        else
            Application.Context.RegisterReceiver(_dynamicMediaButtonReceiver, filter);
    }

    internal bool HandleMediaButtonIntent(Intent? intent, bool isExplicitTarget)
    {
        if (_session == null || intent?.Action != Intent.ActionMediaButton)
            return false;
        var keyEvent = ExtractKeyEvent(intent);
        return keyEvent != null && HandleMediaKeyEvent(keyEvent, isExplicitTarget);
    }

    internal bool HandleMediaKeyEvent(KeyEvent? keyEvent, bool isExplicitTarget = true)
    {
        if (_session == null || keyEvent == null)
            return false;
        if (!AndroidMediaButtonLogic.IsMediaKeyCode((int)keyEvent.KeyCode))
            return false;
        if (!isExplicitTarget && !ShouldAcceptImplicitMediaButton())
            return false;

        var input = new MediaKeyInput(
            (int)keyEvent.KeyCode,
            (int)keyEvent.Action,
            keyEvent.RepeatCount,
            keyEvent.DownTime,
            keyEvent.EventTime,
            keyEvent.IsCanceled);

        MediaButtonDecision decision;
        lock (_mediaButtons)
            decision = _mediaButtons.Evaluate(input, Environment.TickCount64);
        if (!decision.Recognized)
            return false;

        if (decision.Command != MediaButtonCommand.None)
            DispatchMediaButtonCommand(decision.Command);
        return true;
    }

    private bool ShouldAcceptImplicitMediaButton() =>
        AndroidMediaButtonLogic.ShouldAcceptImplicitMediaButton(
            isPlaying: Playing,
            isPreparingPlayback: IsPreparingPlayback,
            isInTrackTransition: _inTrackTransition,
            isActivityResumed: AndroidPlatformServices.Instance.CurrentActivity != null,
            isSessionActive: Active,
            hasSong: Song != null,
            lostPermanentAudioFocus: _lastPauseReason == PlaybackPauseReason.AudioFocusLoss,
            isStoppedOrDisconnected: _lastPauseReason is PlaybackPauseReason.SystemStop or PlaybackPauseReason.RouteDisconnect);

    private void DispatchMediaButtonCommand(MediaButtonCommand command)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => DispatchMediaButtonCommand(command));
            return;
        }
        switch (command)
        {
            case MediaButtonCommand.Play:
                Execute(Command.Play);
                break;
            case MediaButtonCommand.Pause:
                Execute(Command.Pause);
                break;
            case MediaButtonCommand.PlayPause:
                Execute(Command.PlayPause);
                break;
            case MediaButtonCommand.Previous:
                Execute(Command.Previous);
                break;
            case MediaButtonCommand.Next:
                Execute(Command.Next);
                break;
            case MediaButtonCommand.Stop:
                Execute(Command.Stop);
                break;
            case MediaButtonCommand.FastForward:
                Execute(Command.FastForward);
                break;
            case MediaButtonCommand.Rewind:
                Execute(Command.Rewind);
                break;
        }
    }

    private static KeyEvent? ExtractKeyEvent(Intent? intent)
    {
        if (intent == null)
            return null;
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            return intent.GetParcelableExtra(Intent.ExtraKeyEvent, Java.Lang.Class.FromType(typeof(KeyEvent))) as KeyEvent;
#pragma warning disable CA1422
        return intent.GetParcelableExtra(Intent.ExtraKeyEvent) as KeyEvent;
#pragma warning restore CA1422
    }

    public void SetAudioEventHandler(Action<SystemAudioEvent>? handler) => _audioEventHandler = handler;

    public void SetPauseReason(PlaybackPauseReason reason)
    {
        _lastPauseReason = reason;
        // A user pause or disconnect during a transient interruption or track switch
        // won't cause another IsPlayingAudio change, but must still abandon focus.
        if (!Playing && reason != PlaybackPauseReason.None)
        {
            if (reason == PlaybackPauseReason.AudioFocusTransient)
            {
                if (_inTrackTransition)
                    EndTrackTransition(releaseFocus: false, detachForeground: true);
            }
            else if (reason == PlaybackPauseReason.SystemStop || Song == null)
            {
                StopSession();
            }
            else
            {
                DetachPreparedOrForeground(keepFocusForTransient: false);
            }
        }
    }

    private void ArmTrackTransitionHandoff()
    {
        _changingTrack = true;
        Dispatcher.UIThread.Post(() => _changingTrack = false);
    }

    private void BeginTrackTransition(bool startForegroundIfNeeded = false)
    {
        _inTrackTransition = true;
        _trackTransitionTimer?.Dispose();
        _trackTransitionTimer = DispatcherTimer.RunOnce(OnTrackTransitionGraceExpired, TrackTransitionGraceDuration);
        if (startForegroundIfNeeded && _session != null)
        {
            _session.Active = true;
            _hasNotification = true;
            PublishState();
            if (!AndroidMediaPlaybackService.IsForegroundActive)
                AndroidMediaPlaybackService.Start(this);
            else
                AndroidMediaPlaybackService.Refresh(this);
        }
    }

    private void CancelTrackTransition()
    {
        _changingTrack = false;
        _inTrackTransition = false;
        _trackTransitionTimer?.Dispose();
        _trackTransitionTimer = null;
    }

    private void EndTrackTransition(bool releaseFocus, bool detachForeground)
    {
        CancelTrackTransition();
        if (releaseFocus)
            _focus?.Release(keepForTransientFocus: false);
        if (_session != null)
            PublishState();
        if (detachForeground && AndroidMediaPlaybackService.IsForegroundActive)
            AndroidMediaPlaybackService.Pause(this, keepForeground: false);
    }

    private void OnTrackTransitionGraceExpired()
    {
        if (!_inTrackTransition || Playing)
            return;
        EndTrackTransition(releaseFocus: true, detachForeground: true);
    }

    private void DetachPreparedOrForeground(bool keepFocusForTransient)
    {
        CancelTrackTransition();
        _preparation?.Focus.TrySetResult(false);
        _preparation = null;
        _focus?.Release(keepForTransientFocus: keepFocusForTransient);
        if (AndroidMediaPlaybackService.IsForegroundActive)
            AndroidMediaPlaybackService.Pause(this, keepForeground: false);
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

        if (audioEvent != SystemAudioEvent.AudioFocusGained && (IsPreparingPlayback || IsInTrackTransition) && !Playing)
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
            _hasNotification = true;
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
        _duration = Milliseconds(song?.DurationSeconds ?? 0);
        var stateChanged = couldFavorite != CanFavorite || wasLiked != IsLiked;
        if (song != null)
        {
            song.PropertyChanged += OnSongChanged;
            // Activate the MediaSession as soon as a song is loaded/restored so steering-wheel
            // Play/Next works before the first tap, without popping an unsolicited notification.
            if (!_session.Active && _lastPauseReason != PlaybackPauseReason.SystemStop)
            {
                _session.Active = true;
                stateChanged = true;
            }
            // Keep foreground priority and audio focus while PlaySongAsync resets the old deck.
            if (Playing || _inTrackTransition)
                ArmTrackTransitionHandoff();
        }
        if (stateChanged)
            PublishState();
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
        AndroidMusicWidgetUpdater.RefreshFromSession(this);
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(PlayerViewModel.CurrentPlayMode) or nameof(PlayerViewModel.CurrentLyricLine)))
            return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnPlayerPropertyChanged(sender, e));
            return;
        }
        if (_session == null)
            return;

        var isLyricOnly = e.PropertyName == nameof(PlayerViewModel.CurrentLyricLine);
        AndroidMusicWidgetUpdater.RefreshFromSession(this, persistState: !isLyricOnly, isTimelineOnly: isLyricOnly);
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
        AndroidMusicWidgetUpdater.RefreshFromSession(this);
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
        _pendingWidgetArtworkFallbackTimer?.Dispose();
        _pendingWidgetArtworkFallbackTimer = null;
        _artworkLoad?.Cancel();
        _artworkLoad?.Dispose();
        _artworkLoad = null;
    }

    private async Task ReloadArtworkAsync()
    {
        CancelArtworkLoad();
        var source = Song?.Cover;
        var hasCoverSource = !string.IsNullOrWhiteSpace(source);
        ReplaceArtwork(null, deferWidgetClear: hasCoverSource);
        if (!hasCoverSource)
            return;

        var pendingSong = Song;
        _artworkLoad = new CancellationTokenSource();
        var token = _artworkLoad.Token;
        // Avoid flashing the idle disc on every track switch when cached artwork resolves within milliseconds.
        _pendingWidgetArtworkFallbackTimer = DispatcherTimer.RunOnce(() =>
        {
            if (!token.IsCancellationRequested && _session != null && ReferenceEquals(Song, pendingSong) && _artwork == null)
                AndroidMusicWidgetUpdater.RefreshFromSession(this);
        }, TimeSpan.FromMilliseconds(250));

        try
        {
            var bitmap = await AndroidArtwork.LoadAsync(source!, token);
            if (token.IsCancellationRequested || _session == null || Song?.Cover != source)
            {
                bitmap?.Dispose();
                return;
            }
            if (bitmap != null)
            {
                ReplaceArtwork(bitmap);
            }
            else
            {
                _pendingWidgetArtworkFallbackTimer?.Dispose();
                _pendingWidgetArtworkFallbackTimer = null;
                AndroidMusicWidgetUpdater.RefreshFromSession(this);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "Cannot load media artwork");
            if (!token.IsCancellationRequested && _session != null && ReferenceEquals(Song, pendingSong))
                AndroidMusicWidgetUpdater.RefreshFromSession(this);
        }
    }

    private void ReplaceArtwork(Bitmap? bitmap, bool deferWidgetClear = false)
    {
        if (bitmap != null)
        {
            _pendingWidgetArtworkFallbackTimer?.Dispose();
            _pendingWidgetArtworkFallbackTimer = null;
        }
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
        if (!deferWidgetClear)
            AndroidMusicWidgetUpdater.RefreshFromSession(this);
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
            CancelTrackTransition();
            _lastPauseReason = PlaybackPauseReason.None;
            _session.Active = true;
            _hasNotification = true;
            AndroidFloatingLyricService.Instance.OnSessionActive();
            PublishState();
            AndroidMediaPlaybackService.Start(this);
            AndroidMusicWidgetUpdater.RefreshFromSession(this);
        }
        else
        {
            if (IsPreparingPlayback)
            {
                DetachPreparedOrForeground(keepFocusForTransient: _lastPauseReason == PlaybackPauseReason.AudioFocusTransient);
                AndroidMusicWidgetUpdater.RefreshFromSession(this);
                return;
            }
            var keepForTrackSwitch = AndroidMediaButtonLogic.ShouldKeepAudioFocusOnPause(
                isTransientAudioFocusLoss: false,
                isTrackTransitionHandoff: _changingTrack || _inTrackTransition,
                isExplicitPauseOrStop: _lastPauseReason != PlaybackPauseReason.None);
            if (keepForTrackSwitch)
            {
                // Preserve audio focus & foreground service across track switches so car head units
                // do not reclaim steering-wheel routing or switch back to radio/Bluetooth audio.
                BeginTrackTransition();
                PublishState();
                AndroidMediaPlaybackService.Pause(this, keepForeground: true);
                AndroidMusicWidgetUpdater.RefreshFromSession(this);
                return;
            }
            CancelTrackTransition();
            _focus?.Release(keepForTransientFocus: _lastPauseReason == PlaybackPauseReason.AudioFocusTransient);
            PublishState();
            AndroidMediaPlaybackService.Pause(this, keepForeground: false);
            AndroidMusicWidgetUpdater.RefreshFromSession(this);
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
        CancelTrackTransition();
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
        AndroidMusicWidgetUpdater.RefreshFromSession(this, persistState: false, isTimelineOnly: true);
    }

    private static long Milliseconds(double seconds) => double.IsFinite(seconds) && seconds > 0 ? (long)(seconds * 1000) : 0;

    private void PublishState()
    {
        if (_session == null)
            return;
        _publishedAt = Environment.TickCount64;
        _publishedPosition = _position;
        _speed = Playing ? _player!.PlaybackSpeed : 0;
        var state = Playing
            ? PlaybackStateCode.Playing
            : _inTrackTransition || IsPreparingPlayback
                ? PlaybackStateCode.Buffering
                : Active
                    ? PlaybackStateCode.Paused
                    : PlaybackStateCode.Stopped;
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

    internal enum Command { Play, Pause, PlayPause, Previous, Next, Stop, Seek, FastForward, Rewind, ToggleFavorite, ToggleFloatingLyric, CyclePlayMode }

    internal void ExecuteFromWidget(Command command)
    {
        // Explicit user taps on the home-screen widget are user-initiated playback controls
        // and should bypass the passive route-disconnect guard applied to implicit system play requests.
        if (command == Command.PlayPause && _player is IPlaybackCommands commands && !IsPreparingPlayback && !_inTrackTransition)
        {
            commands.TogglePlayPause();
            return;
        }
        Execute(command);
    }

    /// <summary>
    /// Executes a playback trigger dispatched from a cold-started widget FGS and returns whether
    /// playback is actively playing, preparing, or transitioning so the service never stalls on a
    /// permanently stuck warmup notification when playback cannot start.
    /// </summary>
    internal async Task<bool> ExecuteWidgetColdStartAsync(Command command)
    {
        if (_player is not IPlaybackCommands commands)
            return false;

        try
        {
            if (command == Command.PlayPause && (_player.IsPlayingAudio || IsPreparingPlayback))
            {
                Execute(Command.Pause);
                return Playing || IsPreparingPlayback;
            }

            switch (command)
            {
                case Command.PlayPause:
                case Command.Play:
                {
                    if (_player.IsPlayingAudio)
                        return true;

                    var song = Song ?? _player.CurrentPlayingSong;
                    if (song == null)
                        return false;

                    BeginTrackTransition();
                    try
                    {
                        await _player.ResumeOrStartPlaybackAsync(PlaybackTriggerSource.User);
                    }
                    finally
                    {
                        if (!Playing && !IsPreparingPlayback && _inTrackTransition)
                            CancelTrackTransition();
                    }
                    return Playing || IsPreparingPlayback;
                }
                case Command.Next:
                case Command.Previous:
                {
                    _pendingExternalTrackCommands++;
                    BeginTrackTransition();
                    try
                    {
                        if (command == Command.Next)
                            await commands.PlayNextAsync();
                        else
                            await commands.PlayPreviousAsync();
                    }
                    finally
                    {
                        if (--_pendingExternalTrackCommands == 0 && !Playing && !IsPreparingPlayback && _inTrackTransition)
                            CancelTrackTransition();
                    }
                    return Playing || IsPreparingPlayback;
                }
                default:
                    ExecuteFromWidget(command);
                    return Playing || IsPreparingPlayback || _inTrackTransition;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Widget cold-start command {Command} failed", command);
            if (!Playing && !IsPreparingPlayback && _inTrackTransition)
                CancelTrackTransition();
            return false;
        }
    }

    internal async void Execute(Command command, long position = 0)
    {
        if (_player is not IPlaybackCommands commands)
            return;
        try
        {
            if (command == Command.PlayPause)
                command = _player.IsPlayingAudio || IsPreparingPlayback ? Command.Pause : Command.Play;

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
                case Command.Pause when IsInTrackTransition && !_player.IsPlayingAudio:
                    EndTrackTransition(releaseFocus: true, detachForeground: true);
                    break;
                case Command.Pause when _player.IsPlayingAudio:
                    commands.TogglePlayPause();
                    break;
                case Command.Next:
                case Command.Previous:
                {
                    var startedTransition = !Playing && Song != null;
                    if (startedTransition)
                    {
                        _pendingExternalTrackCommands++;
                        // Promote synchronously inside the media-button callback so Android 12+
                        // background FGS exemptions apply while the next track URL is resolving.
                        BeginTrackTransition(startForegroundIfNeeded: true);
                    }
                    try
                    {
                        if (command == Command.Next)
                            await commands.PlayNextAsync();
                        else
                            await commands.PlayPreviousAsync();
                    }
                    finally
                    {
                        if (startedTransition && --_pendingExternalTrackCommands == 0 &&
                            !Playing && !IsPreparingPlayback && _inTrackTransition)
                        {
                            EndTrackTransition(releaseFocus: true, detachForeground: true);
                        }
                    }
                    break;
                }
                case Command.ToggleFavorite when CanFavorite && _player.ToggleLikeCommand.CanExecute(null):
                    await _player.ToggleLikeCommand.ExecuteAsync(null);
                    break;
                case Command.ToggleFloatingLyric:
                    AndroidFloatingLyricService.Instance.ToggleFromSystemMedia();
                    break;
                case Command.CyclePlayMode:
                    _player.CyclePlayModeCommand.Execute(null);
                    break;
                case Command.Seek:
                    _player.SeekToLyricLineCommand.Execute(TimeSpan.FromMilliseconds(Math.Clamp(position, 0, _duration)));
                    break;
                case Command.FastForward when _duration > 0:
                    _player.SeekToLyricLineCommand.Execute(TimeSpan.FromMilliseconds(Math.Clamp(_position + SeekStepMs, 0, _duration)));
                    break;
                case Command.Rewind when _duration > 0:
                    _player.SeekToLyricLineCommand.Execute(TimeSpan.FromMilliseconds(Math.Clamp(_position - SeekStepMs, 0, _duration)));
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
        CancelTrackTransition();
        _pendingExternalTrackCommands = 0;
        _hasNotification = false;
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
        AndroidMusicWidgetUpdater.RefreshFromSession(this);
    }

    public void Shutdown()
    {
        _audioEventHandler = null;
        if (_session == null)
            return;
        AndroidPlatformServices.Instance.AttachMediaSession(null);
        AndroidFloatingLyricService.Instance.StateChanged -= OnFloatingLyricStateChanged;
        AndroidFloatingLyricService.Instance.DetachSession();
        if (_player != null)
            _player.PropertyChanged -= OnPlayerPropertyChanged;
        if (_dynamicMediaButtonReceiver != null)
        {
            try { Application.Context.UnregisterReceiver(_dynamicMediaButtonReceiver); }
            catch (Java.Lang.IllegalArgumentException) { }
            _dynamicMediaButtonReceiver.Dispose();
            _dynamicMediaButtonReceiver = null;
        }
        StopSession();
        lock (_mediaButtons)
            _mediaButtons.Reset();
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

    private sealed class DynamicMediaButtonReceiver(AndroidSystemMediaSessionService owner) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action != Intent.ActionMediaButton || IsInitialStickyBroadcast)
                return;
            var isExplicit = intent.Component != null || !string.IsNullOrEmpty(intent.Package);
            if (owner.HandleMediaButtonIntent(intent, isExplicitTarget: isExplicit) && IsOrderedBroadcast)
                InvokeAbortBroadcast();
        }
    }

    private sealed class TransportCallback(AndroidSystemMediaSessionService owner) : MediaSession.Callback
    {
        public override bool OnMediaButtonEvent(Intent mediaButtonIntent) =>
            owner.HandleMediaButtonIntent(mediaButtonIntent, isExplicitTarget: true) ||
            base.OnMediaButtonEvent(mediaButtonIntent);

        public override void OnPlay() => owner.Execute(Command.Play);
        public override void OnPause() => owner.Pause();
        public override void OnSkipToNext() => owner.Execute(Command.Next);
        public override void OnSkipToPrevious() => owner.Execute(Command.Previous);
        public override void OnFastForward() => owner.Execute(Command.FastForward);
        public override void OnRewind() => owner.Execute(Command.Rewind);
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
