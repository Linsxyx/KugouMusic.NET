using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using KaMusic.Android.Services;
using Serilog;
using Command = KaMusic.Android.Services.AndroidSystemMediaSessionService.Command;
using Environment = System.Environment;
using Log = Serilog.Log;

namespace KaMusic.Android.Widgets;

internal static class AndroidMusicWidgetUpdater
{
    private const long ProgressThrottleMs = 1200;
    private const long ColdStartCommandTimeoutMs = 15_000;
    private const PendingIntentFlags IntentFlags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;

    private static readonly object SyncLock = new();
    private static volatile bool _screenInteractive = true;
    private static long _lastTimelinePushAt;
    private static string _lastPushedLyric = string.Empty;
    private static Command? _pendingColdStartCommand;
    private static long _pendingColdStartQueuedAt;

    internal static bool HasActiveWidgets(Context context)
    {
        try
        {
            var manager = AppWidgetManager.GetInstance(context);
            if (manager == null)
                return false;
            using var provider = new ComponentName(context, Java.Lang.Class.FromType(typeof(AndroidMusicWidgetProvider)));
            var ids = manager.GetAppWidgetIds(provider);
            return ids is { Length: > 0 };
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot query active music widget ids");
            return false;
        }
    }

    internal static void QueueColdStartCommand(Command command)
    {
        lock (SyncLock)
        {
            _pendingColdStartCommand = command;
            _pendingColdStartQueuedAt = Environment.TickCount64;
        }
    }

    internal static void TryConsumeColdStartCommand(AndroidSystemMediaSessionService session)
    {
        if (session.Song == null)
            return;

        Command? command;
        lock (SyncLock)
        {
            command = _pendingColdStartCommand;
            if (command == null)
                return;
            var expired = Environment.TickCount64 - _pendingColdStartQueuedAt > ColdStartCommandTimeoutMs;
            _pendingColdStartCommand = null;
            if (expired)
                return;
        }

        session.Execute(command.Value);
    }

    internal static void SetScreenInteractive(bool interactive)
    {
        _screenInteractive = interactive;
        if (interactive && AndroidSystemMediaSessionService.Current is { } session)
            RefreshFromSession(session, persistState: false, isTimelineOnly: false);
    }

    internal static void RefreshFromSession(
        AndroidSystemMediaSessionService session,
        bool persistState = true,
        bool isTimelineOnly = false)
    {
        var context = Application.Context;
        if (session.Song != null)
            TryConsumeColdStartCommand(session);

        if (!HasActiveWidgets(context))
            return;

        var currentLyric = session.CurrentLyricText;
        if (isTimelineOnly)
        {
            if (!_screenInteractive || !session.Playing)
                return;

            var now = Environment.TickCount64;
            var lyricChanged = !string.Equals(_lastPushedLyric, currentLyric, StringComparison.Ordinal);
            if (!lyricChanged && now - _lastTimelinePushAt < ProgressThrottleMs)
                return;
            _lastTimelinePushAt = now;
        }
        else
        {
            _lastTimelinePushAt = Environment.TickCount64;
        }

        _lastPushedLyric = currentLyric;
        var snapshot = BuildSnapshot(session);
        var artwork = session.Artwork;

        if (persistState)
        {
            WidgetStateStore.Save(context, snapshot);
            if (snapshot.HasSong && artwork != null)
                WidgetStateStore.SaveCoverAsync(context, snapshot.CoverKey, artwork);
            else if (!snapshot.HasSong)
                WidgetStateStore.ClearCover(context);
        }

        PushToWidgets(context, snapshot, artwork, widgetIds: null);
    }

    internal static void RefreshAllFromStoreOrSession(Context context, int[]? widgetIds = null)
    {
        if (AndroidSystemMediaSessionService.Current is { } session)
        {
            var snapshot = BuildSnapshot(session);
            PushToWidgets(context, snapshot, session.Artwork, widgetIds);
            return;
        }

        var stored = WidgetStateStore.Load(context);
        using var cachedCover = stored.HasSong ? WidgetStateStore.LoadCachedCover(context) : null;
        PushToWidgets(context, stored, cachedCover, widgetIds);
    }

    private static WidgetSnapshot BuildSnapshot(AndroidSystemMediaSessionService session)
    {
        var song = session.Song;
        if (song == null)
        {
            return WidgetSnapshot.Empty with
            {
                PlayMode = session.PlayModeIndex,
                IsFloatingLyricEnabled = session.IsFloatingLyricEnabled
            };
        }

        var coverKey = !string.IsNullOrWhiteSpace(song.Cover)
            ? song.Cover
            : $"{song.Hash}|{song.DisplayTitle}|{song.Singer}";

        return new WidgetSnapshot(
            Title: song.DisplayTitle ?? string.Empty,
            Artist: song.Singer ?? string.Empty,
            Album: song.AlbumName ?? string.Empty,
            LyricLine: session.CurrentLyricText,
            HasSong: true,
            IsPlaying: session.Playing,
            IsLiked: session.IsLiked,
            CanFavorite: session.CanFavorite,
            PlayMode: session.PlayModeIndex,
            IsFloatingLyricEnabled: session.IsFloatingLyricEnabled,
            PositionMs: session.PositionMs,
            DurationMs: session.DurationMs,
            CoverKey: coverKey);
    }

    private static void PushToWidgets(Context context, WidgetSnapshot snapshot, Bitmap? artwork, int[]? widgetIds)
    {
        try
        {
            var manager = AppWidgetManager.GetInstance(context);
            if (manager == null)
                return;

            using var provider = new ComponentName(context, Java.Lang.Class.FromType(typeof(AndroidMusicWidgetProvider)));
            var ids = widgetIds is { Length: > 0 } ? widgetIds : manager.GetAppWidgetIds(provider);
            if (ids is not { Length: > 0 })
                return;

            var assets = WidgetArtworkRenderer.GetOrRender(context, snapshot.CoverKey, artwork);

            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                var responsive = BuildResponsiveRemoteViews(context, snapshot, assets);
                foreach (var id in ids)
                    manager.UpdateAppWidget(id, responsive);
                return;
            }

            foreach (var id in ids)
            {
                var options = manager.GetAppWidgetOptions(id);
                var views = BuildLegacyRemoteViews(context, snapshot, assets, options);
                manager.UpdateAppWidget(id, views);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to update Android music widget");
        }
    }

    private static RemoteViews BuildResponsiveRemoteViews(
        Context context,
        WidgetSnapshot snapshot,
        WidgetRenderedAssets assets)
    {
        var compact = BuildCompactViews(context, snapshot, assets);
        var bar = BuildBarViews(context, snapshot, assets);
        var square = BuildSquareViews(context, snapshot, assets);
        var tallNarrow = BuildTallNarrowViews(context, snapshot, assets);
        var medium = BuildMediumViews(context, snapshot, assets);
        var card = BuildCardViews(context, snapshot, assets);
        var large = BuildLargeViews(context, snapshot, assets);

        var mapping = new Dictionary<SizeF, RemoteViews>
        {
            [new SizeF(110f, 40f)] = compact,
            [new SizeF(210f, 40f)] = bar,
            [new SizeF(110f, 110f)] = square,
            [new SizeF(110f, 230f)] = tallNarrow,
            [new SizeF(210f, 110f)] = medium,
            [new SizeF(290f, 110f)] = card,
            [new SizeF(210f, 230f)] = large
        };

#pragma warning disable CA1416
        return new RemoteViews(mapping);
#pragma warning restore CA1416
    }

    private static RemoteViews BuildLegacyRemoteViews(
        Context context,
        WidgetSnapshot snapshot,
        WidgetRenderedAssets assets,
        Bundle? options)
    {
        var minWidth = options?.GetInt(AppWidgetManager.OptionAppwidgetMinWidth, 290) ?? 290;
        var minHeight = options?.GetInt(AppWidgetManager.OptionAppwidgetMinHeight, 110) ?? 110;

        if (minHeight >= 230)
            return minWidth >= 210
                ? BuildLargeViews(context, snapshot, assets)
                : BuildTallNarrowViews(context, snapshot, assets);

        if (minHeight >= 110)
        {
            if (minWidth >= 290)
                return BuildCardViews(context, snapshot, assets);
            if (minWidth >= 210)
                return BuildMediumViews(context, snapshot, assets);
            return BuildSquareViews(context, snapshot, assets);
        }

        return minWidth >= 210
            ? BuildBarViews(context, snapshot, assets)
            : BuildCompactViews(context, snapshot, assets);
    }

    private static RemoteViews BuildMediumViews(Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_medium);
        ApplyBackdropAndOutline(views, assets.GlassBackdrop, assets.HasArtwork, isBarLayout: false);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.DisplayTitleLine);
        views.SetTextViewText(Resource.Id.widget_subtitle, snapshot.DisplaySubtitle);
        views.SetTextViewText(Resource.Id.widget_time_current, WidgetSnapshot.FormatTime(snapshot.PositionMs));
        views.SetTextViewText(Resource.Id.widget_time_total, WidgetSnapshot.FormatTime(snapshot.DurationMs));
        views.SetProgressBar(Resource.Id.widget_progress, 1000, snapshot.ProgressPermille, false);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: true, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildTallNarrowViews(Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_tall_narrow);
        ApplyBackdropAndOutline(views, assets.SquareBackdrop, assets.HasArtwork, isBarLayout: false);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.DisplayCompactTitle);
        views.SetTextViewText(Resource.Id.widget_subtitle, snapshot.DisplaySubtitle);
        views.SetProgressBar(Resource.Id.widget_progress, 1000, snapshot.ProgressPermille, false);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: false, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildLargeViews(Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_large);
        ApplyBackdropAndOutline(views, assets.GlassBackdrop, assets.HasArtwork, isBarLayout: false);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.DisplayTitleLine);
        views.SetTextViewText(Resource.Id.widget_subtitle, snapshot.DisplaySubtitle);
        views.SetTextViewText(Resource.Id.widget_time_current, WidgetSnapshot.FormatTime(snapshot.PositionMs));
        views.SetTextViewText(Resource.Id.widget_time_total, WidgetSnapshot.FormatTime(snapshot.DurationMs));
        views.SetProgressBar(Resource.Id.widget_progress, 1000, snapshot.ProgressPermille, false);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: true, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildCardViews(Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_card);
        ApplyBackdropAndOutline(views, assets.GlassBackdrop, assets.HasArtwork, isBarLayout: false);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.DisplayTitleLine);
        views.SetTextViewText(Resource.Id.widget_subtitle, snapshot.DisplaySubtitle);
        views.SetTextViewText(Resource.Id.widget_time_current, WidgetSnapshot.FormatTime(snapshot.PositionMs));
        views.SetTextViewText(Resource.Id.widget_time_total, WidgetSnapshot.FormatTime(snapshot.DurationMs));
        views.SetProgressBar(Resource.Id.widget_progress, 1000, snapshot.ProgressPermille, false);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: true, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildBarViews(Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_bar);
        ApplyBackdropAndOutline(views, assets.GlassBackdrop, assets.HasArtwork, isBarLayout: true);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.DisplayTitleLine);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: true, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildSquareViews(Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_square);
        ApplyBackdropAndOutline(views, assets.SquareBackdrop, assets.HasArtwork, isBarLayout: false);
        views.SetImageViewBitmap(Resource.Id.widget_cover, assets.VinylSleeve);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.DisplayTitleLine);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: false, includeFavorite: true, includePrev: false);
        return views;
    }

    private static RemoteViews BuildCompactViews(Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_compact);
        ApplyBackdropAndOutline(views, assets.GlassBackdrop, assets.HasArtwork, isBarLayout: true);
        ApplyDiscCover(views, assets);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: false, includeFavorite: false, includePrev: true);
        return views;
    }

    private static void ApplyBackdropAndOutline(RemoteViews views, Bitmap? backdrop, bool hasArtwork, bool isBarLayout)
    {
        var radiusDimen = isBarLayout
            ? Resource.Dimension.widget_bar_corner_radius
            : Resource.Dimension.widget_corner_radius;

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
#pragma warning disable CA1416
            views.SetViewOutlinePreferredRadiusDimen(global::Android.Resource.Id.Background, radiusDimen);
#pragma warning restore CA1416
        }

        if (hasArtwork && backdrop != null)
        {
            views.SetViewVisibility(Resource.Id.widget_ambient_bg, ViewStates.Visible);
            views.SetImageViewBitmap(Resource.Id.widget_ambient_bg, backdrop);
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
#pragma warning disable CA1416
                views.SetViewOutlinePreferredRadiusDimen(Resource.Id.widget_ambient_bg, radiusDimen);
#pragma warning restore CA1416
            }
        }
        else
        {
            views.SetViewVisibility(Resource.Id.widget_ambient_bg, ViewStates.Gone);
            views.SetImageViewResource(Resource.Id.widget_ambient_bg, 0);
        }
    }

    private static void ApplyDiscCover(RemoteViews views, WidgetRenderedAssets assets)
    {
        if (assets.HasArtwork && assets.CircularDisc != null)
            views.SetImageViewBitmap(Resource.Id.widget_cover, assets.CircularDisc);
        else
            views.SetImageViewResource(Resource.Id.widget_cover, Resource.Drawable.widget_idle_disc);
    }

    private static void ApplyCommonIconsAndActions(
        Context context,
        RemoteViews views,
        WidgetSnapshot snapshot,
        bool includeExtendedControls,
        bool includeFavorite,
        bool includePrev)
    {
        var openApp = AndroidMediaPlaybackService.OpenPlayer();
        views.SetOnClickPendingIntent(global::Android.Resource.Id.Background, openApp);
        views.SetOnClickPendingIntent(Resource.Id.widget_cover, openApp);

        views.SetImageViewResource(
            Resource.Id.widget_btn_play_pause,
            snapshot.IsPlaying ? Resource.Drawable.ic_widget_pause : Resource.Drawable.ic_widget_play);
        views.SetOnClickPendingIntent(
            Resource.Id.widget_btn_play_pause,
            CreateActionIntent(context, AndroidMusicWidgetProvider.ActionPlayPause, 3101));

        views.SetOnClickPendingIntent(
            Resource.Id.widget_btn_next,
            CreateActionIntent(context, AndroidMusicWidgetProvider.ActionNext, 3102));

        if (includePrev)
        {
            views.SetOnClickPendingIntent(
                Resource.Id.widget_btn_prev,
                CreateActionIntent(context, AndroidMusicWidgetProvider.ActionPrevious, 3104));
        }

        if (includeFavorite)
        {
            views.SetImageViewResource(
                Resource.Id.widget_btn_favorite,
                snapshot.IsLiked
                    ? Resource.Drawable.ic_widget_favorite_liked
                    : Resource.Drawable.ic_widget_favorite_outline);
            views.SetOnClickPendingIntent(
                Resource.Id.widget_btn_favorite,
                CreateActionIntent(context, AndroidMusicWidgetProvider.ActionToggleFavorite, 3103));
        }

        if (includeExtendedControls)
        {
            var modeDrawable = snapshot.PlayMode switch
            {
                1 => Resource.Drawable.ic_widget_mode_shuffle,
                2 => Resource.Drawable.ic_widget_mode_repeat_one,
                _ => Resource.Drawable.ic_widget_mode_normal
            };
            views.SetImageViewResource(Resource.Id.widget_btn_mode, modeDrawable);
            views.SetOnClickPendingIntent(
                Resource.Id.widget_btn_mode,
                CreateActionIntent(context, AndroidMusicWidgetProvider.ActionCyclePlayMode, 3105));

            views.SetImageViewResource(
                Resource.Id.widget_btn_lyric,
                snapshot.IsFloatingLyricEnabled
                    ? Resource.Drawable.ic_widget_lyric_on
                    : Resource.Drawable.ic_widget_lyric_off);
            views.SetOnClickPendingIntent(
                Resource.Id.widget_btn_lyric,
                CreateActionIntent(context, AndroidMusicWidgetProvider.ActionToggleLyric, 3106));
        }
    }

    private static PendingIntent CreateActionIntent(Context context, string action, int requestCode)
    {
        using var intent = new Intent(context, typeof(AndroidMusicWidgetProvider));
        intent.SetAction(action);
        return PendingIntent.GetBroadcast(context, requestCode, intent, IntentFlags)!;
    }
}
