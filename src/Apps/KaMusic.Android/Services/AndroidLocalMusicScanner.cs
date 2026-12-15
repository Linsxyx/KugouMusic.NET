using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using Avalonia.Threading;
using KugouAvaloniaPlayer.Services;
using Uri = Android.Net.Uri;

namespace KaMusic.Android.Services;

internal sealed class AndroidLocalMusicScanner : ILocalMusicScanner
{
    private static readonly Uri Audio = MediaStore.Audio.Media.ExternalContentUri!;
    internal static readonly string MediaRoot = Audio.ToString()!;
    private static ContentResolver Resolver => Application.Context.ContentResolver!;
    private readonly FileSystemMusicScanner _files = new();

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".ape", ".mp3", ".flac", ".wav", ".ogg", ".m4a", ".aac", ".webm", ".dsf", ".dff" };

    public bool FolderExists(string folderPath)
    {
        if (folderPath == MediaRoot)
        {
            var permission = AndroidPlatformServices.AudioPermission;
            if (Application.Context.CheckSelfPermission(permission) == Permission.Granted)
                return true;
            // Refresh is synchronous here. Skip this source until access is
            // restored so an empty scan cannot erase an imported playlist.
            Dispatcher.UIThread.Post(() => _ = AndroidPlatformServices.Instance.RequestPermissionAsync(permission));
            return false;
        }
        if (IsContent(folderPath))
            return Resolver.PersistedUriPermissions?.Any(p => p.IsReadPermission && p.Uri?.ToString() == folderPath) == true;
        return _files.FolderExists(folderPath);
    }

    public string NormalizeFolderPath(string folderPath) =>
        IsContent(folderPath) ? folderPath : _files.NormalizeFolderPath(folderPath);

    public IEnumerable<string> EnumerateFiles(string folderPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsContent(folderPath))
            return _files.EnumerateFiles(folderPath, cancellationToken);
        if (!FolderExists(folderPath))
            throw new UnauthorizedAccessException("Music source permission has expired.");
        return folderPath == MediaRoot ? ScanMediaStore(cancellationToken) : ScanTree(folderPath, cancellationToken);
    }

    private static bool IsContent(string path) => path.StartsWith("content://", StringComparison.Ordinal);

    private static IEnumerable<string> ScanMediaStore(CancellationToken token)
    {
        using var cursor = Resolver.Query(Audio, ["_id", "_data", "_display_name", "date_modified"],
            "is_music != 0", null, null) ?? throw new IOException("MediaStore is unavailable.");
        while (cursor.MoveToNext())
        {
            token.ThrowIfCancellationRequested();
            var name = cursor.GetString(2);
            if (name == null || !Extensions.Contains(Path.GetExtension(name)))
                continue;
            // Scoped storage can expose a DATA value that the process cannot read.
            var path = cursor.GetString(1);
            using var file = path == null ? null : new Java.IO.File(path);
            if (path != null && file?.IsFile == true && file.CanRead())
                yield return path;
            else
            {
                using var uri = ContentUris.WithAppendedId(Audio, cursor.GetLong(0))!;
                yield return AndroidFolderPickerService.Import(uri, name, cursor.GetLong(3) * 1000, token);
            }
        }
    }

    private static IEnumerable<string> ScanTree(string path, CancellationToken token)
    {
        using var tree = Uri.Parse(path)!;
        var folders = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        folders.Push(DocumentsContract.GetTreeDocumentId(tree)!);
        while (folders.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(folder))
                continue;
            using var children = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, folder)!;
            using var cursor = Resolver.Query(children, ["document_id", "_display_name", "mime_type", "last_modified"],
                null, null, null) ?? throw new IOException("Cannot read selected folder.");
            while (cursor.MoveToNext())
            {
                token.ThrowIfCancellationRequested();
                if (cursor.GetString(0) is not { } id)
                    continue;
                if (cursor.GetString(2) == DocumentsContract.Document.MimeTypeDir)
                    folders.Push(id);
                else if (cursor.GetString(1) is { } name && Extensions.Contains(Path.GetExtension(name)))
                {
                    using var uri = DocumentsContract.BuildDocumentUriUsingTree(tree, id)!;
                    yield return AndroidFolderPickerService.Import(uri, name, cursor.GetLong(3), token);
                }
            }
        }
    }
}
