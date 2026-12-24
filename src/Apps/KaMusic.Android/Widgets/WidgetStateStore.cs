using Android.Content;
using Android.Graphics;
using Serilog;
using Path = System.IO.Path;

namespace KaMusic.Android.Widgets;

internal static class WidgetStateStore
{
    private const string PrefsName = "kamusic_music_widget";
    private const string KeyTitle = "title";
    private const string KeyArtist = "artist";
    private const string KeyAlbum = "album";
    private const string KeyLyric = "lyric";
    private const string KeyHasSong = "has_song";
    private const string KeyIsLiked = "is_liked";
    private const string KeyCanFavorite = "can_favorite";
    private const string KeyPlayMode = "play_mode";
    private const string KeyFloatingLyric = "floating_lyric";
    private const string KeyPositionMs = "position_ms";
    private const string KeyDurationMs = "duration_ms";
    private const string KeyCoverKey = "cover_key";
    private const string CoverFileName = "widget_cover_cache.png";
    private const int CachedCoverSize = 256;

    private static readonly object CoverFileLock = new();
    private static string? _lastSavedCoverKey;
    private static long _coverWriteVersion;

    internal static WidgetSnapshot Load(Context context)
    {
        try
        {
            var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
            if (prefs == null)
                return WidgetSnapshot.Empty;

            var playMode = prefs.GetInt(KeyPlayMode, 0);
            var floatingLyric = prefs.GetBoolean(KeyFloatingLyric, false);
            var hasSong = prefs.GetBoolean(KeyHasSong, false);
            if (!hasSong)
            {
                return WidgetSnapshot.Empty with
                {
                    PlayMode = playMode,
                    IsFloatingLyricEnabled = floatingLyric
                };
            }

            return new WidgetSnapshot(
                Title: prefs.GetString(KeyTitle, string.Empty) ?? string.Empty,
                Artist: prefs.GetString(KeyArtist, string.Empty) ?? string.Empty,
                Album: prefs.GetString(KeyAlbum, string.Empty) ?? string.Empty,
                LyricLine: prefs.GetString(KeyLyric, string.Empty) ?? string.Empty,
                HasSong: true,
                IsPlaying: false,
                IsLiked: prefs.GetBoolean(KeyIsLiked, false),
                CanFavorite: prefs.GetBoolean(KeyCanFavorite, false),
                PlayMode: playMode,
                IsFloatingLyricEnabled: floatingLyric,
                PositionMs: prefs.GetLong(KeyPositionMs, 0),
                DurationMs: prefs.GetLong(KeyDurationMs, 0),
                CoverKey: prefs.GetString(KeyCoverKey, string.Empty) ?? string.Empty);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to load widget state");
            return WidgetSnapshot.Empty;
        }
    }

    internal static void Save(Context context, WidgetSnapshot snapshot)
    {
        try
        {
            using var editor = context.GetSharedPreferences(PrefsName, FileCreationMode.Private)?.Edit();
            if (editor == null)
                return;

            editor.PutString(KeyTitle, snapshot.Title);
            editor.PutString(KeyArtist, snapshot.Artist);
            editor.PutString(KeyAlbum, snapshot.Album);
            editor.PutString(KeyLyric, snapshot.LyricLine);
            editor.PutBoolean(KeyHasSong, snapshot.HasSong);
            editor.PutBoolean(KeyIsLiked, snapshot.IsLiked);
            editor.PutBoolean(KeyCanFavorite, snapshot.CanFavorite);
            editor.PutInt(KeyPlayMode, snapshot.PlayMode);
            editor.PutBoolean(KeyFloatingLyric, snapshot.IsFloatingLyricEnabled);
            editor.PutLong(KeyPositionMs, snapshot.PositionMs);
            editor.PutLong(KeyDurationMs, snapshot.DurationMs);
            editor.PutString(KeyCoverKey, snapshot.CoverKey);
            editor.Apply();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to persist widget state");
        }
    }

    internal static WidgetSnapshot UpdatePlayMode(Context context, int playMode)
    {
        var updated = Load(context) with { PlayMode = playMode };
        Save(context, updated);
        return updated;
    }

    internal static WidgetSnapshot UpdateFloatingLyric(Context context, bool enabled)
    {
        var updated = Load(context) with { IsFloatingLyricEnabled = enabled };
        Save(context, updated);
        return updated;
    }

    internal static WidgetSnapshot UpdateFavorite(Context context, bool isLiked)
    {
        var updated = Load(context) with { IsLiked = isLiked };
        Save(context, updated);
        return updated;
    }

    internal static void SaveCoverAsync(Context context, string coverKey, Bitmap? artwork)
    {
        if (string.IsNullOrWhiteSpace(coverKey) || artwork == null || artwork.IsRecycled)
            return;

        lock (CoverFileLock)
        {
            if (string.Equals(_lastSavedCoverKey, coverKey, StringComparison.Ordinal))
                return;
        }

        Bitmap? ownedCopy = CreateOwnedScaledCopy(artwork, CachedCoverSize);
        if (ownedCopy == null)
            return;

        var version = Interlocked.Increment(ref _coverWriteVersion);
        var path = GetCoverPath(context);
        _ = Task.Run(() =>
        {
            using (ownedCopy)
            {
                if (Volatile.Read(ref _coverWriteVersion) != version)
                    return;

                var tempPath = path + ".tmp";
                try
                {
                    lock (CoverFileLock)
                    {
                        if (Volatile.Read(ref _coverWriteVersion) != version)
                            return;

                        using (var stream = File.Create(tempPath))
                        {
                            ownedCopy.Compress(Bitmap.CompressFormat.Png!, 90, stream);
                        }
                        File.Move(tempPath, path, overwrite: true);
                        _lastSavedCoverKey = coverKey;
                    }
                }
                catch (Exception ex)
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch
                    {
                        // Best-effort cleanup of partial temporary cover file.
                    }
                    Log.Debug(ex, "Failed to write widget cover cache");
                }
            }
        });
    }

    /// <summary>
    /// Creates an independent scaled Bitmap copy safe to pass across threads and dispose.
    /// Guards against Android's Bitmap.CreateScaledBitmap returning the source instance
    /// when target dimensions match source dimensions.
    /// </summary>
    internal static Bitmap? CreateOwnedScaledCopy(Bitmap? source, int maxDimension)
    {
        if (source == null || source.IsRecycled)
            return null;

        try
        {
            var width = source.Width;
            var height = source.Height;
            if (width <= 0 || height <= 0)
                return null;

            var scale = Math.Min(1f, (float)maxDimension / Math.Max(width, height));
            var targetW = Math.Max(1, (int)Math.Round(width * scale));
            var targetH = Math.Max(1, (int)Math.Round(height * scale));
            if (targetW == width && targetH == height)
                return source.Copy(Bitmap.Config.Argb8888!, isMutable: false);

            var scaled = Bitmap.CreateScaledBitmap(source, targetW, targetH, true);
            if (scaled == null)
                return null;

            if (ReferenceEquals(scaled, source))
                return source.Copy(Bitmap.Config.Argb8888!, isMutable: false);

            return scaled;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to copy widget cover bitmap");
            return null;
        }
    }

    internal static Bitmap? LoadCachedCover(Context context)
    {
        try
        {
            var path = GetCoverPath(context);
            lock (CoverFileLock)
            {
                if (!File.Exists(path))
                    return null;
                return BitmapFactory.DecodeFile(path);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to decode cached widget cover");
            return null;
        }
    }

    internal static void ClearCover(Context context)
    {
        Interlocked.Increment(ref _coverWriteVersion);
        try
        {
            var path = GetCoverPath(context);
            lock (CoverFileLock)
            {
                _lastSavedCoverKey = null;
                if (File.Exists(path))
                    File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to clear widget cover cache");
        }
    }

    private static string GetCoverPath(Context context) =>
        Path.Combine(context.FilesDir?.AbsolutePath ?? context.CacheDir!.AbsolutePath, CoverFileName);
}
