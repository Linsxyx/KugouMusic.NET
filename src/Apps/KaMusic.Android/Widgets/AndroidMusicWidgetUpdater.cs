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
using Environment = System.Environment;
using Log = Serilog.Log;

namespace KaMusic.Android.Widgets;

internal static class AndroidMusicWidgetUpdater
{
    private const PendingIntentFlags IntentFlags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
    private const int SourceArtworkCopyMaxPx = 256;

    private static readonly object QueueLock = new();
    private static readonly object ThrottleLock = new();

    // -1 = unknown (lazy query once), 0 = no active widgets, 1 = at least one active widget.
    private static volatile int _activeWidgetState = -1;
    private static volatile bool _screenInteractive = true;
    private static volatile bool _isAppInBackground;

    private static long _lastTimelinePushAt;
    private static string _lastPushedLyric = string.Empty;
    private static int _lastPushedPermille = -1;
    private static long _lastPushedSecond = -1;

    private static PendingPushRequest? _pendingRequest;
    private static bool _clearCacheRequested;
    private static bool _workerRunning;

    internal static bool HasActiveWidgets(Context context)
    {
        var state = _activeWidgetState;
        if (state >= 0)
            return state == 1;

        var active = QueryActiveWidgetIds(context) is { Length: > 0 };
        _activeWidgetState = active ? 1 : 0;
        return active;
    }

    internal static void SetHasActiveWidgets(bool hasWidgets)
    {
        var next = hasWidgets ? 1 : 0;
        var previous = Interlocked.Exchange(ref _activeWidgetState, next);
        if (!hasWidgets)
            ClearRenderCache();
        if (previous != next)
            AndroidPlatformServices.Instance.NotifyHomeScreenWidgetStateChanged();
    }

    internal static void SyncActiveWidgetsFromSystem(Context context)
    {
        var hasWidgets = QueryActiveWidgetIds(context) is { Length: > 0 };
        SetHasActiveWidgets(hasWidgets);
    }

    internal static void SetScreenInteractive(bool interactive)
    {
        _screenInteractive = interactive;
        if (interactive && _isAppInBackground && AndroidSystemMediaSessionService.Current is { } session)
            RefreshFromSession(session, persistState: false, isTimelineOnly: false);
    }

    internal static void SetAppInBackground(bool isInBackground)
    {
        var previous = _isAppInBackground;
        _isAppInBackground = isInBackground;
        if (isInBackground && !previous && AndroidSystemMediaSessionService.Current is { } session)
            RefreshFromSession(session, persistState: false, isTimelineOnly: false);
    }

    internal static void ClearRenderCache()
    {
        lock (QueueLock)
        {
            _clearCacheRequested = true;
            StartWorkerLocked();
        }
    }

    internal static void RefreshFromSession(
        AndroidSystemMediaSessionService session,
        bool persistState = true,
        bool isTimelineOnly = false)
    {
        var context = Application.Context;
        if (!HasActiveWidgets(context))
            return;

        var currentLyric = session.CurrentLyricText;
        var currentSecond = session.PositionMs > 0 ? session.PositionMs / 1000L : 0L;
        var currentPermille = session.DurationMs > 0 && session.PositionMs > 0
            ? (int)Math.Clamp(session.PositionMs * 1000L / session.DurationMs, 0L, 1000L)
            : 0;

        if (isTimelineOnly)
        {
            var now = Environment.TickCount64;
            lock (ThrottleLock)
            {
                if (!AndroidMusicWidgetLogic.ShouldPushTimelineUpdate(
                        hasActiveWidgets: true,
                        isAppInBackground: _isAppInBackground,
                        isScreenInteractive: _screenInteractive,
                        isPlaying: session.Playing,
                        currentLyric: currentLyric,
                        lastPushedLyric: _lastPushedLyric,
                        currentPermille: currentPermille,
                        lastPushedPermille: _lastPushedPermille,
                        currentSecond: currentSecond,
                        lastPushedSecond: _lastPushedSecond,
                        nowTickMs: now,
                        lastPushTickMs: _lastTimelinePushAt))
                {
                    return;
                }

                _lastTimelinePushAt = now;
                _lastPushedLyric = currentLyric;
                _lastPushedPermille = currentPermille;
                _lastPushedSecond = currentSecond;
            }
        }
        else
        {
            lock (ThrottleLock)
            {
                _lastTimelinePushAt = Environment.TickCount64;
                _lastPushedLyric = currentLyric;
                _lastPushedPermille = currentPermille;
                _lastPushedSecond = currentSecond;
            }
        }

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

        EnqueuePush(context, snapshot, artwork, loadStoredCover: false, widgetIds: null);
    }

    internal static void RefreshAllFromStoreOrSession(Context context, int[]? widgetIds = null)
    {
        if (widgetIds is { Length: > 0 })
            SetHasActiveWidgets(true);
        else
            SyncActiveWidgetsFromSystem(context);

        if (!HasActiveWidgets(context))
            return;

        if (AndroidSystemMediaSessionService.Current is { } session)
        {
            var snapshot = BuildSnapshot(session);
            EnqueuePush(context, snapshot, session.Artwork, loadStoredCover: false, widgetIds);
            return;
        }

        var stored = WidgetStateStore.Load(context);
        EnqueuePush(context, stored, liveArtwork: null, loadStoredCover: stored.HasSong, widgetIds);
    }

    internal static void RefreshFromStoredSnapshot(Context context, WidgetSnapshot snapshot)
    {
        if (!HasActiveWidgets(context))
            return;

        EnqueuePush(context, snapshot, liveArtwork: null, loadStoredCover: snapshot.HasSong, widgetIds: null);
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

    private static void EnqueuePush(
        Context context,
        WidgetSnapshot snapshot,
        Bitmap? liveArtwork,
        bool loadStoredCover,
        int[]? widgetIds)
    {
        Bitmap? ownedCopy = null;
        var reuseCached = false;
        if (liveArtwork is { IsRecycled: false, Width: > 0, Height: > 0 })
        {
            if (WidgetArtworkRenderer.IsCached(snapshot.CoverKey, hasArtwork: true))
                reuseCached = true;
            else
                ownedCopy = WidgetStateStore.CreateOwnedScaledCopy(liveArtwork, SourceArtworkCopyMaxPx);
        }

        var appContext = context.ApplicationContext ?? context;
        PendingPushRequest? replaced = null;

        lock (QueueLock)
        {
            if (_pendingRequest != null)
            {
                replaced = _pendingRequest;
                widgetIds = MergeWidgetIds(replaced.WidgetIds, widgetIds);
                // If an earlier queued request already copied artwork for the same cover key and
                // this newer request did not copy again, preserve that pending copy.
                if (ownedCopy == null && !reuseCached && !loadStoredCover &&
                    replaced.OwnedArtwork != null &&
                    string.Equals(replaced.Snapshot.CoverKey, snapshot.CoverKey, StringComparison.Ordinal))
                {
                    ownedCopy = replaced.OwnedArtwork;
                    replaced = replaced with { OwnedArtwork = null };
                }
            }

            _pendingRequest = new PendingPushRequest(appContext, snapshot, ownedCopy, reuseCached, loadStoredCover, widgetIds);
            StartWorkerLocked();
        }

        replaced?.OwnedArtwork?.Dispose();
    }

    private static int[]? MergeWidgetIds(int[]? first, int[]? second)
    {
        if (first == null || second == null)
            return null;
        if (first.Length == 0)
            return second;
        if (second.Length == 0)
            return first;
        return first.Union(second).ToArray();
    }

    private static void StartWorkerLocked()
    {
        if (_workerRunning)
            return;

        _workerRunning = true;
        _ = Task.Run(DrainQueueLoop);
    }

    private static void DrainQueueLoop()
    {
        while (true)
        {
            PendingPushRequest? request;
            bool shouldClearCache;

            lock (QueueLock)
            {
                shouldClearCache = _clearCacheRequested;
                _clearCacheRequested = false;
                request = _pendingRequest;
                _pendingRequest = null;

                if (!shouldClearCache && request == null)
                {
                    _workerRunning = false;
                    return;
                }
            }

            if (shouldClearCache)
                WidgetArtworkRenderer.ClearCache();

            if (request != null)
            {
                try
                {
                    ExecutePushOnWorker(request);
                }
                finally
                {
                    request.OwnedArtwork?.Dispose();
                }
            }
        }
    }

    private static void ExecutePushOnWorker(PendingPushRequest request)
    {
        Bitmap? storedCover = null;
        try
        {
            var context = request.Context;
            var manager = AppWidgetManager.GetInstance(context);
            if (manager == null)
                return;

            var ids = request.WidgetIds is { Length: > 0 }
                ? request.WidgetIds
                : QueryActiveWidgetIds(context, manager);
            if (ids is not { Length: > 0 })
            {
                SetHasActiveWidgets(false);
                return;
            }

            Bitmap? artworkForRender = request.OwnedArtwork;
            if (artworkForRender == null && request.LoadStoredCover)
            {
                storedCover = WidgetStateStore.LoadCachedCover(context);
                artworkForRender = storedCover;
            }

            WidgetRenderedAssets assets;
            if (request.ReuseCachedArtwork && artworkForRender == null)
            {
                if (WidgetArtworkRenderer.TryGetCached(request.Snapshot.CoverKey, hasArtwork: true, out var cached) &&
                    cached != null)
                {
                    assets = cached;
                }
                else
                {
                    if (request.Snapshot.HasSong)
                        storedCover = WidgetStateStore.LoadCachedCover(context);
                    assets = WidgetArtworkRenderer.GetOrRender(context, request.Snapshot.CoverKey, storedCover);
                }
            }
            else
            {
                assets = WidgetArtworkRenderer.GetOrRender(context, request.Snapshot.CoverKey, artworkForRender);
            }

            var strings = WidgetDisplayStrings.FromContext(context);
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                var responsive = BuildResponsiveRemoteViews(context, request.Snapshot, assets, strings);
                manager.UpdateAppWidget(ids, responsive);
                return;
            }

            foreach (var id in ids)
            {
                var options = manager.GetAppWidgetOptions(id);
                var views = BuildLegacyRemoteViews(context, request.Snapshot, assets, options, strings);
                manager.UpdateAppWidget(id, views);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to update Android music widget");
        }
        finally
        {
            storedCover?.Dispose();
        }
    }

    private static int[]? QueryActiveWidgetIds(Context context, AppWidgetManager? manager = null)
    {
        try
        {
            manager ??= AppWidgetManager.GetInstance(context);
            if (manager == null)
                return null;
            using var provider = new ComponentName(context, Java.Lang.Class.FromType(typeof(AndroidMusicWidgetProvider)));
            return manager.GetAppWidgetIds(provider);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot query active music widget ids");
            return null;
        }
    }

    private static RemoteViews BuildResponsiveRemoteViews(
        Context context,
        WidgetSnapshot snapshot,
        WidgetRenderedAssets assets,
        WidgetDisplayStrings strings)
    {
        var mapping = new Dictionary<SizeF, RemoteViews>
        {
            [new SizeF(110f, 40f)] = BuildViewsForKind(context, WidgetLayoutKind.Compact, snapshot, assets, strings),
            [new SizeF(210f, 40f)] = BuildViewsForKind(context, WidgetLayoutKind.Bar, snapshot, assets, strings),
            [new SizeF(110f, 110f)] = BuildViewsForKind(context, WidgetLayoutKind.Square, snapshot, assets, strings),
            [new SizeF(110f, 230f)] = BuildViewsForKind(context, WidgetLayoutKind.TallNarrow, snapshot, assets, strings),
            [new SizeF(210f, 110f)] = BuildViewsForKind(context, WidgetLayoutKind.Medium, snapshot, assets, strings),
            [new SizeF(290f, 110f)] = BuildViewsForKind(context, WidgetLayoutKind.Card, snapshot, assets, strings),
            [new SizeF(210f, 230f)] = BuildViewsForKind(context, WidgetLayoutKind.Large, snapshot, assets, strings)
        };

#pragma warning disable CA1416
        return new RemoteViews(mapping);
#pragma warning restore CA1416
    }

    private static RemoteViews BuildLegacyRemoteViews(
        Context context,
        WidgetSnapshot snapshot,
        WidgetRenderedAssets assets,
        Bundle? options,
        WidgetDisplayStrings strings)
    {
        var minWidth = options?.GetInt(AppWidgetManager.OptionAppwidgetMinWidth, 290) ?? 290;
        var minHeight = options?.GetInt(AppWidgetManager.OptionAppwidgetMinHeight, 110) ?? 110;
        var kind = AndroidMusicWidgetLogic.ResolveLegacyLayout(minWidth, minHeight);
        return BuildViewsForKind(context, kind, snapshot, assets, strings);
    }

    private static RemoteViews BuildViewsForKind(
        Context context,
        WidgetLayoutKind kind,
        WidgetSnapshot snapshot,
        WidgetRenderedAssets assets,
        WidgetDisplayStrings strings) => kind switch
    {
        WidgetLayoutKind.Compact => BuildCompactViews(context, snapshot, assets),
        WidgetLayoutKind.Bar => BuildBarViews(context, snapshot, assets, strings),
        WidgetLayoutKind.Square => BuildSquareViews(context, snapshot, assets, strings),
        WidgetLayoutKind.TallNarrow => BuildTallNarrowViews(context, snapshot, assets, strings),
        WidgetLayoutKind.Medium => BuildMediumViews(context, snapshot, assets, strings),
        WidgetLayoutKind.Card => BuildCardViews(context, snapshot, assets, strings),
        WidgetLayoutKind.Large => BuildLargeViews(context, snapshot, assets, strings),
        _ => BuildCardViews(context, snapshot, assets, strings)
    };

    private static RemoteViews BuildMediumViews(
        Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets, WidgetDisplayStrings strings)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_medium);
        ApplyBackdropAndOutline(views, assets.GlassBackdrop, assets.HasArtwork, isBarLayout: false);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.GetDisplayTitleLine(strings.EmptyTitle));
        views.SetTextViewText(Resource.Id.widget_subtitle, snapshot.GetDisplaySubtitle(strings.EmptySubtitle, strings.EmptyTitle));
        views.SetTextViewText(Resource.Id.widget_time_current, WidgetSnapshot.FormatTime(snapshot.PositionMs));
        views.SetTextViewText(Resource.Id.widget_time_total, WidgetSnapshot.FormatTime(snapshot.DurationMs));
        views.SetProgressBar(Resource.Id.widget_progress, 1000, snapshot.ProgressPermille, false);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: true, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildTallNarrowViews(
        Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets, WidgetDisplayStrings strings)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_tall_narrow);
        ApplyBackdropAndOutline(views, assets.SquareBackdrop, assets.HasArtwork, isBarLayout: false);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.GetDisplayCompactTitle(strings.EmptyTitle));
        views.SetTextViewText(Resource.Id.widget_subtitle, snapshot.GetDisplaySubtitle(strings.EmptySubtitle, strings.EmptyTitle));
        views.SetProgressBar(Resource.Id.widget_progress, 1000, snapshot.ProgressPermille, false);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: false, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildLargeViews(
        Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets, WidgetDisplayStrings strings)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_large);
        ApplyBackdropAndOutline(views, assets.GlassBackdrop, assets.HasArtwork, isBarLayout: false);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.GetDisplayTitleLine(strings.EmptyTitle));
        views.SetTextViewText(Resource.Id.widget_subtitle, snapshot.GetDisplaySubtitle(strings.EmptySubtitle, strings.EmptyTitle));
        views.SetTextViewText(Resource.Id.widget_time_current, WidgetSnapshot.FormatTime(snapshot.PositionMs));
        views.SetTextViewText(Resource.Id.widget_time_total, WidgetSnapshot.FormatTime(snapshot.DurationMs));
        views.SetProgressBar(Resource.Id.widget_progress, 1000, snapshot.ProgressPermille, false);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: true, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildCardViews(
        Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets, WidgetDisplayStrings strings)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_card);
        ApplyBackdropAndOutline(views, assets.GlassBackdrop, assets.HasArtwork, isBarLayout: false);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.GetDisplayTitleLine(strings.EmptyTitle));
        views.SetTextViewText(Resource.Id.widget_subtitle, snapshot.GetDisplaySubtitle(strings.EmptySubtitle, strings.EmptyTitle));
        views.SetTextViewText(Resource.Id.widget_time_current, WidgetSnapshot.FormatTime(snapshot.PositionMs));
        views.SetTextViewText(Resource.Id.widget_time_total, WidgetSnapshot.FormatTime(snapshot.DurationMs));
        views.SetProgressBar(Resource.Id.widget_progress, 1000, snapshot.ProgressPermille, false);

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: true, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildBarViews(
        Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets, WidgetDisplayStrings strings)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_bar);
        ApplyBackdropAndOutline(views, assets.GlassBackdrop, assets.HasArtwork, isBarLayout: true);
        ApplyDiscCover(views, assets);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.GetDisplayTitleLine(strings.EmptyTitle));

        ApplyCommonIconsAndActions(context, views, snapshot, includeExtendedControls: true, includeFavorite: true, includePrev: true);
        return views;
    }

    private static RemoteViews BuildSquareViews(
        Context context, WidgetSnapshot snapshot, WidgetRenderedAssets assets, WidgetDisplayStrings strings)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_music_square);
        ApplyBackdropAndOutline(views, assets.SquareBackdrop, assets.HasArtwork, isBarLayout: false);
        views.SetImageViewBitmap(Resource.Id.widget_cover, assets.VinylSleeve);
        views.SetTextViewText(Resource.Id.widget_title, snapshot.GetDisplayTitleLine(strings.EmptyTitle));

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
            var canFavorite = snapshot.HasSong && snapshot.CanFavorite;
            views.SetImageViewResource(
                Resource.Id.widget_btn_favorite,
                canFavorite && snapshot.IsLiked
                    ? Resource.Drawable.ic_widget_favorite_liked
                    : Resource.Drawable.ic_widget_favorite_outline);
            views.SetInt(Resource.Id.widget_btn_favorite, "setImageAlpha", canFavorite ? 255 : 96);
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
        using var intent = new Intent(context, typeof(AndroidMusicWidgetActionReceiver));
        intent.SetAction(action);
        return PendingIntent.GetBroadcast(context, requestCode, intent, IntentFlags)!;
    }

    private sealed record PendingPushRequest(
        Context Context,
        WidgetSnapshot Snapshot,
        Bitmap? OwnedArtwork,
        bool ReuseCachedArtwork,
        bool LoadStoredCover,
        int[]? WidgetIds);

    private readonly record struct WidgetDisplayStrings(string EmptyTitle, string EmptySubtitle)
    {
        internal static WidgetDisplayStrings FromContext(Context context)
        {
            var title = context.GetString(Resource.String.widget_empty_title);
            var subtitle = context.GetString(Resource.String.widget_empty_subtitle);
            return new WidgetDisplayStrings(
                string.IsNullOrWhiteSpace(title) ? WidgetSnapshot.DefaultEmptyTitle : title,
                string.IsNullOrWhiteSpace(subtitle) ? WidgetSnapshot.DefaultEmptySubtitle : subtitle);
        }
    }
}
