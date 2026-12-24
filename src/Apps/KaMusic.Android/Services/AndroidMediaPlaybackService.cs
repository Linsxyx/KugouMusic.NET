using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.Media.Browse;
using Android.OS;
using Android.Runtime;
using Android.Service.Media;
using Avalonia.Threading;
using KaMusic.Android.Widgets;
using KaMusic.Mobile;
using Serilog;
using Command = KaMusic.Android.Services.AndroidSystemMediaSessionService.Command;
using Drawable = Android.Resource.Drawable;

namespace KaMusic.Android.Services;

[Service(Name = "com.kamusic.android.AndroidMediaPlaybackService", Exported = true,
    ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
[IntentFilter([MediaBrowserService.ServiceInterface])]
public sealed class AndroidMediaPlaybackService : MediaBrowserService
{
    private const string BrowseRootId = "__kamusic_root__";
    private const string ChannelId = "kamusic_playback";
    private const string ActionWidgetColdStart = "com.kamusic.android.action.WIDGET_COLD_START";
    private const int NotificationId = 1001;
    private const PendingIntentFlags IntentFlags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
    private static Context App => global::Android.App.Application.Context;
    private static NotificationManager Notifications => (NotificationManager)App.GetSystemService(NotificationService)!;
    private static AndroidMediaPlaybackService? _instance;
    private static AndroidMediaPlaybackService? _foreground;
    internal static bool IsForegroundActive => _foreground != null;
    private PowerManager.WakeLock? _wakeLock;
    private int _coldStartGeneration;

    public override void OnCreate()
    {
        base.OnCreate();
        _instance = this;
        AttachSessionToken(AndroidSystemMediaSessionService.Current);
    }

    internal static void AttachSessionToken(AndroidSystemMediaSessionService? session)
    {
        if (_instance is { SessionToken: null } service && session?.Token is { } token)
            service.SessionToken = token;
    }

    public override BrowserRoot? OnGetRoot(string clientPackageName, int clientUid, Bundle? rootHints)
    {
        AttachSessionToken(AndroidSystemMediaSessionService.Current);
        return SessionToken != null ? new BrowserRoot(BrowseRootId, null) : null;
    }

    public override void OnLoadChildren(string parentId, Result result)
    {
        result.SendResult(new JavaList<MediaBrowser.MediaItem>());
    }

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
            AttachSessionToken(session);
            _foreground.AcquireWakeLock();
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

    internal static void StartForWidgetCommand(Context context, Command command)
    {
        CreateNotificationChannel();
        using var intent = new Intent(context, typeof(AndroidMediaPlaybackService));
        intent.SetAction(ActionWidgetColdStart);
        intent.PutExtra(AndroidMusicWidgetProvider.ExtraWidgetCommand, command.ToString());
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            context.StartForegroundService(intent);
        else
            context.StartService(intent);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionWidgetColdStart &&
            Enum.TryParse<Command>(intent.GetStringExtra(AndroidMusicWidgetProvider.ExtraWidgetCommand), out var coldCommand))
        {
            CreateNotificationChannel();
            try
            {
                var activeSession = AndroidSystemMediaSessionService.Current;
                using var notif = activeSession is { Song: not null }
                    ? BuildNotification(activeSession)
                    : BuildWarmupNotification();
                PromoteForeground(notif);
            }
            catch (Exception ex) when (ex is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
            {
                Log.Warning(ex, "Android denied foreground promotion for widget command");
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }
            _foreground = this;
            AcquireWakeLock();
            var generation = ++_coldStartGeneration;
            _ = HandleWidgetCommandAsync(coldCommand, generation);
            return StartCommandResult.NotSticky;
        }

        var session = AndroidSystemMediaSessionService.Current;
        if (session == null)
        {
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }

        AttachSessionToken(session);
        if (intent?.Action == Intent.ActionMediaButton)
            session.HandleMediaButtonIntent(intent, isExplicitTarget: true);

        try
        {
            using var notification = BuildNotification(session);
            PromoteForeground(notification);
        }
        catch (Exception ex) when (ex is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
        {
            Log.Warning(ex, "Android denied foreground promotion");
            session.OnForegroundFailed();
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }
        _foreground = this;
        if (session.Playing || session.IsPreparingPlayback || session.IsInTrackTransition)
        {
            AcquireWakeLock();
            session.OnForeground();
        }
        else if (session.Active)
            Pause(session, keepForeground: false);
        else
            Stop();
        return StartCommandResult.NotSticky;
    }

    internal static void Refresh(AndroidSystemMediaSessionService session)
    {
        if (session.HasNotification && session.Active && session.Song != null)
        {
            using var notification = BuildNotification(session);
            Notifications.Notify(NotificationId, notification);
        }
    }

    internal static void Pause(AndroidSystemMediaSessionService session, bool keepForeground)
    {
        if (_foreground is not { } service)
            return;
        Refresh(session);
        if (!keepForeground)
            service.Finish(StopForegroundFlags.Detach);
    }

    internal static void Stop()
    {
        _foreground?.Finish(StopForegroundFlags.Remove);
        Notifications.Cancel(NotificationId);
    }

    private void PromoteForeground(Notification notification)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(NotificationId, notification, ForegroundService.TypeMediaPlayback);
        else
            StartForeground(NotificationId, notification);
    }

    private void Finish(StopForegroundFlags flags)
    {
        _foreground = null;
        StopForeground(flags);
        ReleaseWakeLock();
        StopSelf();
    }

    private void AcquireWakeLock()
    {
        var power = (PowerManager)GetSystemService(PowerService)!;
        _wakeLock ??= power.NewWakeLock(WakeLockFlags.Partial, "KaMusic:Playback");
        if (_wakeLock?.IsHeld == false)
            _wakeLock.Acquire();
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
        ReleaseWakeLock();
        if (ReferenceEquals(_instance, this))
            _instance = null;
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

    private async Task HandleWidgetCommandAsync(Command command, int generation)
    {
        try
        {
            if (Avalonia.Application.Current is not MobileApp mobileApp)
            {
                FinishIfCurrentColdStart(generation);
                return;
            }

            var hasSong = await Dispatcher.UIThread.InvokeAsync(() => mobileApp.EnsureHeadlessPlaybackReadyAsync());
            if (!IsCurrentColdStart(generation))
                return;

            var session = AndroidSystemMediaSessionService.Current;
            if (session == null)
            {
                FinishIfCurrentColdStart(generation);
                return;
            }

            AttachSessionToken(session);
            if (hasSong)
            {
                // Replace the generic warmup notification with the restored track immediately.
                using var restoredNotif = BuildNotification(session);
                Notifications.Notify(NotificationId, restoredNotif);
            }

            var isPlaybackTrigger = command is Command.PlayPause or Command.Play or Command.Next or Command.Previous;
            if (!hasSong && isPlaybackTrigger)
            {
                // Empty queue: silently start Daily Recommendations / recent local history in background.
                var startedFallback = await Dispatcher.UIThread.InvokeAsync(() => mobileApp.TryStartWidgetFallbackPlaybackAsync());
                if (!IsCurrentColdStart(generation))
                    return;

                if (!startedFallback && !session.Playing && !session.IsPreparingPlayback && !session.IsInTrackTransition)
                    FinishIfCurrentColdStart(generation);

                AndroidMusicWidgetUpdater.RefreshFromSession(session);
                return;
            }

            var started = await Dispatcher.UIThread.InvokeAsync(() => session.ExecuteWidgetColdStartAsync(command));
            if (!IsCurrentColdStart(generation))
                return;

            AndroidMusicWidgetUpdater.RefreshFromSession(session);
            if (!started && !session.Playing && !session.IsPreparingPlayback && !session.IsInTrackTransition)
                FinishIfCurrentColdStart(generation);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Headless widget playback failed for {Command}", command);
            FinishIfCurrentColdStart(generation);
        }
    }

    private bool IsCurrentColdStart(int generation) =>
        generation == _coldStartGeneration && ReferenceEquals(_foreground, this);

    private void FinishIfCurrentColdStart(int generation)
    {
        if (IsCurrentColdStart(generation))
            Finish(StopForegroundFlags.Remove);
    }

    private static Notification BuildWarmupNotification()
    {
        using var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(App, ChannelId)
            : new Notification.Builder(App);
        builder.SetSmallIcon(Resource.Drawable.ic_notification_music);
        builder.SetContentTitle("KaMusic");
        builder.SetContentText("正在恢复播放…");
        builder.SetContentIntent(OpenPlayer());
        builder.SetShowWhen(false);
        builder.SetOnlyAlertOnce(true);
        builder.SetVisibility(NotificationVisibility.Public);
        return builder.Build()!;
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
        builder.SetOngoing(session.Playing || session.IsPreparingPlayback || session.IsInTrackTransition);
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
