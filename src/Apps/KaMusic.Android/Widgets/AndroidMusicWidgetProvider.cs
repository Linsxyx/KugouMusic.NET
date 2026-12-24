using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.OS;
using Avalonia.Threading;
using KaMusic.Android.Services;
using KaMusic.Mobile;
using Serilog;
using Command = KaMusic.Android.Services.AndroidSystemMediaSessionService.Command;

namespace KaMusic.Android.Widgets;

[BroadcastReceiver(
    Name = "com.kamusic.android.AndroidMusicWidgetProvider",
    Label = "@string/widget_music_label",
    Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData(AppWidgetManager.MetaDataAppwidgetProvider, Resource = "@xml/music_widget_info")]
public sealed class AndroidMusicWidgetProvider : AppWidgetProvider
{
    internal const string ActionPlayPause = "com.kamusic.android.widget.ACTION_PLAY_PAUSE";
    internal const string ActionPrevious = "com.kamusic.android.widget.ACTION_PREVIOUS";
    internal const string ActionNext = "com.kamusic.android.widget.ACTION_NEXT";
    internal const string ActionToggleFavorite = "com.kamusic.android.widget.ACTION_TOGGLE_FAVORITE";
    internal const string ActionCyclePlayMode = "com.kamusic.android.widget.ACTION_CYCLE_PLAY_MODE";
    internal const string ActionToggleLyric = "com.kamusic.android.widget.ACTION_TOGGLE_LYRIC";
    internal const string ExtraWidgetCommand = "com.kamusic.android.extra.WIDGET_COMMAND";

    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        base.OnUpdate(context, appWidgetManager, appWidgetIds);
        if (context != null)
            AndroidMusicWidgetUpdater.RefreshAllFromStoreOrSession(context, appWidgetIds);
    }

    public override void OnAppWidgetOptionsChanged(
        Context? context,
        AppWidgetManager? appWidgetManager,
        int appWidgetId,
        Bundle? newOptions)
    {
        base.OnAppWidgetOptionsChanged(context, appWidgetManager, appWidgetId, newOptions);
        if (context != null)
            AndroidMusicWidgetUpdater.RefreshAllFromStoreOrSession(context, [appWidgetId]);
    }

    public override void OnEnabled(Context? context)
    {
        base.OnEnabled(context);
        AndroidMusicWidgetUpdater.SetHasActiveWidgets(true);
        if (context != null)
            AndroidMusicWidgetUpdater.RefreshAllFromStoreOrSession(context);
    }

    public override void OnDeleted(Context? context, int[]? appWidgetIds)
    {
        base.OnDeleted(context, appWidgetIds);
        if (context != null)
            AndroidMusicWidgetUpdater.SyncActiveWidgetsFromSystem(context);
    }

    public override void OnDisabled(Context? context)
    {
        base.OnDisabled(context);
        AndroidMusicWidgetUpdater.SetHasActiveWidgets(false);
    }
}

/// <summary>
/// Non-exported receiver for widget button PendingIntents so external apps cannot
/// forge widget playback broadcasts or trigger foreground services.
/// </summary>
[BroadcastReceiver(
    Name = "com.kamusic.android.AndroidMusicWidgetActionReceiver",
    Exported = false)]
public sealed class AndroidMusicWidgetActionReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null || intent?.Action is not { } action)
            return;

        if (!TryMapAction(action, out var widgetAction, out var command))
            return;

        var session = AndroidSystemMediaSessionService.Current;
        var shouldStartFgs = AndroidMusicWidgetLogic.ShouldUseForegroundServiceForAction(
            hasSession: session != null,
            hasSong: session?.Song != null,
            isPlaying: session?.Playing == true,
            isForegroundServiceActive: AndroidMediaPlaybackService.IsForegroundActive,
            isForegroundHostActive: AndroidPlatformServices.Instance.CurrentActivity != null,
            action: widgetAction);

        if (!shouldStartFgs)
        {
            if (session != null)
            {
                session.ExecuteFromWidget(command);
                return;
            }

            HandleColdNonPlaybackAction(context, widgetAction);
            return;
        }

        // Cold start, background resume, or empty queue playback trigger: promote FGS synchronously
        // inside the AppWidget click exemption so Android 12+/15+ permits background playback.
        try
        {
            AndroidMediaPlaybackService.StartForWidgetCommand(context, command);
            return;
        }
        catch (Exception ex) when (ex is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
        {
            Log.Warning(ex, "Widget FGS start denied for {Command}", command);
        }

        if (session != null)
            session.ExecuteFromWidget(command);
    }

    private void HandleColdNonPlaybackAction(Context context, WidgetActionKind action)
    {
        var appContext = context.ApplicationContext ?? context;
        if (action == WidgetActionKind.ToggleFloatingLyric)
        {
            AndroidFloatingLyricService.Instance.ToggleFromSystemMedia();
            var updated = WidgetStateStore.UpdateFloatingLyric(appContext, AndroidFloatingLyricService.Instance.IsEnabled);
            AndroidMusicWidgetUpdater.RefreshFromStoredSnapshot(appContext, updated);
            return;
        }

        if (Avalonia.Application.Current is not MobileApp mobileApp)
            return;

        var pending = GoAsync();
        if (pending == null)
            return;

        _ = ExecuteColdNonPlaybackAsync(appContext, mobileApp, action, pending);
    }

    private static async Task ExecuteColdNonPlaybackAsync(
        Context context,
        MobileApp mobileApp,
        WidgetActionKind action,
        PendingResult pending)
    {
        try
        {
            switch (action)
            {
                case WidgetActionKind.CyclePlayMode:
                {
                    var playMode = await Dispatcher.UIThread.InvokeAsync(mobileApp.CyclePlayModeHeadlessAsync);
                    if (AndroidSystemMediaSessionService.Current is { } activeSession)
                    {
                        AndroidMusicWidgetUpdater.RefreshFromSession(activeSession);
                    }
                    else
                    {
                        var updated = WidgetStateStore.UpdatePlayMode(context, playMode);
                        AndroidMusicWidgetUpdater.RefreshFromStoredSnapshot(context, updated);
                    }
                    break;
                }
                case WidgetActionKind.ToggleFavorite:
                {
                    var liked = await Dispatcher.UIThread.InvokeAsync(mobileApp.ToggleFavoriteHeadlessAsync);
                    if (AndroidSystemMediaSessionService.Current is { } activeSession)
                    {
                        AndroidMusicWidgetUpdater.RefreshFromSession(activeSession);
                    }
                    else if (liked.HasValue)
                    {
                        var updated = WidgetStateStore.UpdateFavorite(context, liked.Value);
                        AndroidMusicWidgetUpdater.RefreshFromStoredSnapshot(context, updated);
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Cold non-playback widget action {Action} failed", action);
        }
        finally
        {
            pending.Finish();
        }
    }

    private static bool TryMapAction(string action, out WidgetActionKind widgetAction, out Command command)
    {
        switch (action)
        {
            case AndroidMusicWidgetProvider.ActionPlayPause:
                widgetAction = WidgetActionKind.PlayPause;
                command = Command.PlayPause;
                return true;
            case AndroidMusicWidgetProvider.ActionPrevious:
                widgetAction = WidgetActionKind.Previous;
                command = Command.Previous;
                return true;
            case AndroidMusicWidgetProvider.ActionNext:
                widgetAction = WidgetActionKind.Next;
                command = Command.Next;
                return true;
            case AndroidMusicWidgetProvider.ActionToggleFavorite:
                widgetAction = WidgetActionKind.ToggleFavorite;
                command = Command.ToggleFavorite;
                return true;
            case AndroidMusicWidgetProvider.ActionCyclePlayMode:
                widgetAction = WidgetActionKind.CyclePlayMode;
                command = Command.CyclePlayMode;
                return true;
            case AndroidMusicWidgetProvider.ActionToggleLyric:
                widgetAction = WidgetActionKind.ToggleFloatingLyric;
                command = Command.ToggleFloatingLyric;
                return true;
            default:
                widgetAction = WidgetActionKind.None;
                command = default;
                return false;
        }
    }
}
