using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.OS;
using KaMusic.Android.Services;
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
        if (context != null)
            AndroidMusicWidgetUpdater.RefreshAllFromStoreOrSession(context);
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        base.OnReceive(context, intent);
        if (context == null || intent?.Action is not { } action)
            return;

        if (!TryMapAction(action, out var command))
            return;

        var session = AndroidSystemMediaSessionService.Current;
        var isPlaybackTrigger = command is Command.PlayPause or Command.Play or Command.Next or Command.Previous;

        // Already running in foreground or pausing/toggling while active: execute directly in-process.
        if (session != null && (!isPlaybackTrigger || (session.Song != null && (session.Playing || AndroidMediaPlaybackService.IsForegroundActive))))
        {
            session.ExecuteFromWidget(command);
            return;
        }

        // Cold start, background resume, or empty queue: promote FGS synchronously inside the
        // AppWidget click exemption so Android 12+/15+ permits background playback without opening MainActivity.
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

    private static bool TryMapAction(string action, out Command command)
    {
        switch (action)
        {
            case ActionPlayPause:
                command = Command.PlayPause;
                return true;
            case ActionPrevious:
                command = Command.Previous;
                return true;
            case ActionNext:
                command = Command.Next;
                return true;
            case ActionToggleFavorite:
                command = Command.ToggleFavorite;
                return true;
            case ActionCyclePlayMode:
                command = Command.CyclePlayMode;
                return true;
            case ActionToggleLyric:
                command = Command.ToggleFloatingLyric;
                return true;
            default:
                command = default;
                return false;
        }
    }
}
