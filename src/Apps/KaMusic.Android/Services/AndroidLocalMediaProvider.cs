using Android.App;
using Android.Content;
using Android.OS.Storage;
using Android.Provider;
using KugouAvaloniaPlayer.Services;
using Microsoft.Win32.SafeHandles;
using Uri = Android.Net.Uri;
using KaMusic.Core.Contracts;
using KaMusic.Core.Playback;

namespace KaMusic.Android.Services;

internal sealed class AndroidLocalMediaProvider : ILocalMediaProvider
{
    private static ContentResolver Resolver => Application.Context.ContentResolver!;

    // Resolve mounts once per scan. The primary mount is per user (e.g. /storage/emulated/10).
    internal static Dictionary<string, string> GetVolumeRoots()
    {
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (Application.Context.GetSystemService(Context.StorageService) is StorageManager manager)
            {
                foreach (var volume in manager.StorageVolumes)
                {
                    var key = volume.IsPrimary ? "primary" : volume.Uuid;
                    if (key != null && volume.Directory?.AbsolutePath is { } directory)
                        roots[key] = directory;
                }
            }
        }
        else if (global::Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath is { } primary)
            roots["primary"] = primary;
        return roots;
    }

    internal static string ResolveDocument(Uri uri, IReadOnlyDictionary<string, string> roots)
    {
        var source = uri.ToString()!;
        if (uri.Authority != "com.android.externalstorage.documents")
            return source;
        var parts = DocumentsContract.GetDocumentId(uri)?.Split(':', 2);
        if (parts is not [var volume, var relative] || relative.StartsWith('/') || relative.Split('/').Contains(".."))
            return source;

        if (!roots.TryGetValue(volume, out var root))
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30) || volume.Length == 0 ||
                !volume.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                return source;
            root = Path.Combine("/storage", volume);
        }

        var path = Path.Combine(root, relative);
        using var file = new Java.IO.File(path);
        return File.Exists(path) && file.IsFile && file.CanRead() ? path : source;
    }

    public bool Exists(string uri)
    {
        try
        {
            using var document = Uri.Parse(uri)!;
            using var input = OpenProviderStream(document);
            return input.CanRead;
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public LocalMediaInfo GetInfo(string uri)
    {
        using var document = Uri.Parse(uri)!;
        // Request the provider's supported columns. MediaStore rejects SAF-only columns and vice versa.
        using var cursor = Resolver.Query(document, null, null, null, null);
        var hasRow = cursor?.MoveToFirst() == true;
        string? Column(string name)
        {
            var index = hasRow ? cursor!.GetColumnIndex(name) : -1;
            return index < 0 || cursor!.IsNull(index) ? null : cursor.GetString(index);
        }

        var name = Column("_display_name") ?? document.LastPathSegment ?? "音频";
        var size = long.TryParse(Column("_size"), out var parsedSize) ? parsedSize : 0L;
        if (!long.TryParse(Column("last_modified"), out var modified) &&
            long.TryParse(Column("date_modified"), out var seconds))
            modified = seconds * 1000;
        var timestamp = modified is > 0 and <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(modified).UtcDateTime : DateTime.UnixEpoch;
        return new LocalMediaInfo(name, size, timestamp, Column("mime_type") ?? Resolver.GetType(document));
    }

    public Stream OpenRead(string uri)
    {
        using var document = Uri.Parse(uri)!;
        var stream = TryOpenDescriptor(document);
        if (stream?.CanSeek == true)
            return stream;

        using (stream)
            return ContentStreamCache.Open(uri, GetInfo(uri), () => stream ?? OpenProviderStream(document));
    }

    private static Stream OpenProviderStream(Uri document)
    {
        try
        {
            if (Resolver.OpenInputStream(document) is { } stream)
                return stream;
        }
        catch (Exception ex) when (ex is FileNotFoundException or Java.IO.FileNotFoundException)
        {
            // A virtual document may only be available as a typed audio representation.
        }

        var type = Resolver.GetStreamTypes(document, "audio/*")?.FirstOrDefault();
        if (type != null)
        {
            using var asset = Resolver.OpenTypedAssetFileDescriptor(document, type, null);
            if (asset?.CreateInputStream() is { } typed)
                return typed;
        }
        throw new IOException("无法读取音频文档。");
    }

    private static FileStream? TryOpenDescriptor(Uri document)
    {
        try
        {
            using var descriptor = Resolver.OpenFileDescriptor(document, "r");
            if (descriptor == null)
                return null;
            var handle = new SafeFileHandle(descriptor.DetachFd(), ownsHandle: true);
            try
            {
                return new FileStream(handle, FileAccess.Read);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or IOException or NotSupportedException)
        {
            // Providers exposing a subsection of a file may only support an asset stream.
            return null;
        }
    }
}
