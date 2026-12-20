using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.OS;
using Avalonia.Threading;
using Serilog;
using Command = KaMusic.Android.Services.AndroidSystemMediaSessionService.Command;
using Drawable = Android.Resource.Drawable;

namespace KaMusic.Android.Services;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
public sealed class AndroidMediaPlaybackService : Service
{
    private const string ChannelId = "kamusic_playback";
    private const int NotificationId = 1001;
    private const PendingIntentFlags IntentFlags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
    private static Context App => global::Android.App.Application.Context;
    private static NotificationManager Notifications => (NotificationManager)App.GetSystemService(NotificationService)!;
    private static AndroidMediaPlaybackService? _foreground;
    internal static bool IsForegroundActive => _foreground != null;
    private PowerManager.WakeLock? _wakeLock;
    private IDisposable? _transition;

    public override IBinder? OnBind(Intent? intent) => null;

    // Artwork can finish before the first OnStartCommand or after StopForeground(Detach).
    internal static void CreateNotificationChannel()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            using var channel = new NotificationChannel(ChannelId, "音乐播放", NotificationImportance.Low);
            channel.SetSound(null, null);
            channel.EnableVibration(false);
            Notifications.CreateNotificationChannel(channel);
        }
    }

    internal static void Start(AndroidSystemMediaSessionService session)
    {
        if (_foreground != null)
        {
            _foreground.CancelTransition();
            Refresh(session);
            session.OnForeground();
            return;
        }
        try
        {
            using var intent = new Intent(App, typeof(AndroidMediaPlaybackService));
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                App.StartForegroundService(intent);
            else
                App.StartService(intent);
        }
        catch (Exception ex) when (ex is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
        {
            Log.Warning(ex, "Android denied foreground playback");
            session.OnForegroundFailed();
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var session = AndroidSystemMediaSessionService.Current;
        if (session == null)
        {
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }

        try
        {
            using var notification = BuildNotification(session);
            StartForeground(NotificationId, notification);
        }
        catch (Exception ex) when (ex is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
        {
            Log.Warning(ex, "Android denied foreground promotion");
            session.OnForegroundFailed();
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }
        _foreground = this;
        if (session.Playing || session.IsPreparingPlayback)
        {
            CancelTransition();
            var power = (PowerManager)GetSystemService(PowerService)!;
            _wakeLock ??= power.NewWakeLock(WakeLockFlags.Partial, "KaMusic:Playback");
            if (_wakeLock?.IsHeld == false)
                _wakeLock.Acquire();
            session.OnForeground();
        }
        else if (session.Active)
            Pause(session, false);
        else
            Stop();
        return StartCommandResult.NotSticky;
    }

    internal static void Refresh(AndroidSystemMediaSessionService session)
    {
        if (session.Active && session.Song != null)
        {
            using var notification = BuildNotification(session);
            Notifications.Notify(NotificationId, notification);
        }
    }

    internal static void Pause(AndroidSystemMediaSessionService session, bool changingTrack)
    {
        if (_foreground is not { } service)
            return;
        service.CancelTransition();
        Refresh(session);
        if (changingTrack)
            service._transition = DispatcherTimer.RunOnce(
                () => service.Finish(StopForegroundFlags.Detach), TimeSpan.FromSeconds(15));
        else
            service.Finish(StopForegroundFlags.Detach);
    }

    private void CancelTransition()
    {
        _transition?.Dispose();
        _transition = null;
    }

    internal static void Stop()
    {
        _foreground?.Finish(StopForegroundFlags.Remove);
        Notifications.Cancel(NotificationId);
    }

    private void Finish(StopForegroundFlags flags)
    {
        _foreground = null;
        CancelTransition();
        StopForeground(flags);
        ReleaseWakeLock();
        StopSelf();
    }

    private void ReleaseWakeLock()
    {
        if (_wakeLock?.IsHeld == true)
            _wakeLock.Release();
        _wakeLock?.Dispose();
        _wakeLock = null;
    }

    public override void OnDestroy()
    {
        CancelTransition();
        ReleaseWakeLock();
        if (ReferenceEquals(_foreground, this))
        {
            _foreground = null;
            AndroidSystemMediaSessionService.Current?.OnForegroundFailed();
        }
        base.OnDestroy();
    }

    internal static PendingIntent OpenPlayer()
    {
        using var launch = new Intent(App, typeof(MainActivity));
        launch.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        return PendingIntent.GetActivity(App, 0, launch, IntentFlags)!;
    }

    private static Notification BuildNotification(AndroidSystemMediaSessionService session)
    {
        using var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(App, ChannelId)
            : new Notification.Builder(App);
        builder.SetSmallIcon(Resource.Drawable.ic_notification_music);
        builder.SetContentTitle(session.Song?.DisplayTitle ?? "KaMusic");
        builder.SetContentText(session.Song?.Singer);
        builder.SetContentIntent(OpenPlayer());
        builder.SetShowWhen(false);
        builder.SetOnlyAlertOnce(true);
        builder.SetOngoing(session.Playing);
        builder.SetVisibility(NotificationVisibility.Public);
        if (session.Artwork is { } artwork)
        {
            builder.SetLargeIcon(artwork);
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                builder.SetColorized(true);
        }
        var compactBase = 0;
        if (session.CanFavorite)
        {
            builder.AddAction(ActionFor(Command.ToggleFavorite, session.FavoriteIcon, session.FavoriteTitle));
            compactBase = 1;
        }
        builder.AddAction(ActionFor(Command.Previous, Drawable.IcMediaPrevious, "上一首"));
        builder.AddAction(session.Playing
            ? ActionFor(Command.Pause, Drawable.IcMediaPause, "暂停")
            : ActionFor(Command.Play, Drawable.IcMediaPlay, "播放"));
        builder.AddAction(ActionFor(Command.Next, Drawable.IcMediaNext, "下一首"));
        builder.AddAction(ActionFor(Command.ToggleFloatingLyric, session.FloatingLyricIcon, session.FloatingLyricTitle));
        using var style = new Notification.MediaStyle();
        style.SetMediaSession(session.Token);
        style.SetShowActionsInCompactView(compactBase, compactBase + 1, compactBase + 2);
        builder.SetStyle(style);
        return builder.Build()!;
    }

    private static Notification.Action ActionFor(Command command, int drawable, string title)
    {
        using var intent = new Intent(App, typeof(PlaybackActionReceiver));
        intent.SetAction(command.ToString());
        using var action = PendingIntent.GetBroadcast(App, (int)command, intent, IntentFlags);
        using var icon = command is Command.ToggleFavorite or Command.ToggleFloatingLyric
            ? Icon.CreateWithResource(App, drawable)
            : Icon.CreateWithResource("android", drawable);
        using var builder = new Notification.Action.Builder(icon, title, action);
        return builder.Build()!;
    }
}

[BroadcastReceiver(Exported = false)]
public sealed class PlaybackActionReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (Enum.TryParse<Command>(intent?.Action, out var command))
            AndroidSystemMediaSessionService.Current?.Execute(command);
    }
}
