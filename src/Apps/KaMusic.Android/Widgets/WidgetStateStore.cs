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

    internal static WidgetSnapshot Load(Context context)
    {
        try
        {
            var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
            if (prefs == null)
                return WidgetSnapshot.Empty;

            var hasSong = prefs.GetBoolean(KeyHasSong, false);
            if (!hasSong)
                return WidgetSnapshot.Empty;

            return new WidgetSnapshot(
                Title: prefs.GetString(KeyTitle, string.Empty) ?? string.Empty,
                Artist: prefs.GetString(KeyArtist, string.Empty) ?? string.Empty,
                Album: prefs.GetString(KeyAlbum, string.Empty) ?? string.Empty,
                LyricLine: prefs.GetString(KeyLyric, string.Empty) ?? string.Empty,
                HasSong: true,
                IsPlaying: false,
                IsLiked: prefs.GetBoolean(KeyIsLiked, false),
                CanFavorite: prefs.GetBoolean(KeyCanFavorite, false),
                PlayMode: prefs.GetInt(KeyPlayMode, 0),
                IsFloatingLyricEnabled: prefs.GetBoolean(KeyFloatingLyric, false),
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

    internal static void SaveCoverAsync(Context context, string coverKey, Bitmap? artwork)
    {
        if (string.IsNullOrWhiteSpace(coverKey) || artwork == null || artwork.IsRecycled)
            return;
        if (string.Equals(_lastSavedCoverKey, coverKey, StringComparison.Ordinal))
            return;

        Bitmap? copy;
        try
        {
            var width = artwork.Width;
            var height = artwork.Height;
            if (width <= 0 || height <= 0)
                return;
            var scale = Math.Min(1f, (float)CachedCoverSize / Math.Max(width, height));
            var targetW = Math.Max(1, (int)Math.Round(width * scale));
            var targetH = Math.Max(1, (int)Math.Round(height * scale));
            copy = Bitmap.CreateScaledBitmap(artwork, targetW, targetH, true);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to scale widget cover cache");
            return;
        }

        if (copy == null)
            return;

        _lastSavedCoverKey = coverKey;
        var path = GetCoverPath(context);
        _ = Task.Run(() =>
        {
            using (copy)
            {
                try
                {
                    lock (CoverFileLock)
                    {
                        var tempPath = path + ".tmp";
                        using (var stream = File.Create(tempPath))
                        {
                            copy.Compress(Bitmap.CompressFormat.Png!, 90, stream);
                        }
                        File.Move(tempPath, path, overwrite: true);
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Failed to write widget cover cache");
                }
            }
        });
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
        _lastSavedCoverKey = null;
        try
        {
            var path = GetCoverPath(context);
            lock (CoverFileLock)
            {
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
