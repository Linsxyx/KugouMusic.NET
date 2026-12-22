using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using Avalonia.Threading;
using KugouAvaloniaPlayer.Services;
using Uri = Android.Net.Uri;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;

namespace KaMusic.Android.Services;

internal sealed class AndroidLocalMusicScanner : ILocalMusicScanner
{
    private static readonly Uri Audio = MediaStore.Audio.Media.ExternalContentUri!;
    internal static readonly string MediaRoot = Audio.ToString()!;
    private static ContentResolver Resolver => Application.Context.ContentResolver!;
    private readonly FileSystemMusicScanner _files = new();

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
        if (LocalMediaAccess.IsContentUri(folderPath))
            return Resolver.PersistedUriPermissions?.Any(p => p.IsReadPermission && p.Uri?.ToString() == folderPath) == true;
        return _files.FolderExists(folderPath);
    }

    public string NormalizeFolderPath(string folderPath) =>
        LocalMediaAccess.IsContentUri(folderPath) ? folderPath : _files.NormalizeFolderPath(folderPath);

    public IEnumerable<string> EnumerateFiles(string folderPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!LocalMediaAccess.IsContentUri(folderPath))
            return _files.EnumerateFiles(folderPath, cancellationToken);
        if (!FolderExists(folderPath))
            throw new UnauthorizedAccessException("Music source permission has expired.");
        return folderPath == MediaRoot ? ScanMediaStore(cancellationToken) : ScanTree(folderPath, cancellationToken);
    }

    private static IEnumerable<string> ScanMediaStore(CancellationToken token)
    {
        using var cursor = Resolver.Query(Audio, ["_id", "_data", "_display_name", "mime_type"],
            "is_music != 0", null, null) ?? throw new IOException("MediaStore is unavailable.");
        var dataIndex = cursor.GetColumnIndex("_data");
        var idIndex = cursor.GetColumnIndexOrThrow("_id");
        var nameIndex = cursor.GetColumnIndexOrThrow("_display_name");
        var mimeIndex = cursor.GetColumnIndexOrThrow("mime_type");
        while (cursor.MoveToNext())
        {
            token.ThrowIfCancellationRequested();
            if (!LocalMusicLibraryService.IsSupportedAudioFile(cursor.GetString(nameIndex), cursor.GetString(mimeIndex)))
                continue;
            // Scoped storage can expose a DATA value that the process cannot read.
            var path = dataIndex < 0 || cursor.IsNull(dataIndex) ? null : cursor.GetString(dataIndex);
            using var file = path == null ? null : new Java.IO.File(path);
            if (path != null && file?.IsFile == true && file.CanRead())
                yield return path;
            else
            {
                using var uri = ContentUris.WithAppendedId(Audio, cursor.GetLong(idIndex))!;
                yield return uri.ToString()!;
            }
        }
    }

    private static IEnumerable<string> ScanTree(string path, CancellationToken token)
    {
        using var tree = Uri.Parse(path)!;
        var roots = AndroidLocalMediaProvider.GetVolumeRoots();
        var folders = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        folders.Push(DocumentsContract.GetTreeDocumentId(tree)!);
        while (folders.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(folder))
                continue;
            using var children = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, folder)!;
            using var cursor = Resolver.Query(children, ["document_id", "_display_name", "mime_type"],
                null, null, null) ?? throw new IOException("Cannot read selected folder.");
            while (cursor.MoveToNext())
            {
                token.ThrowIfCancellationRequested();
                if (cursor.GetString(0) is not { } id)
                    continue;
                if (cursor.GetString(2) == DocumentsContract.Document.MimeTypeDir)
                    folders.Push(id);
                else if (LocalMusicLibraryService.IsSupportedAudioFile(cursor.GetString(1), cursor.GetString(2)))
                {
                    using var uri = DocumentsContract.BuildDocumentUriUsingTree(tree, id)!;
                    yield return AndroidLocalMediaProvider.ResolveDocument(uri, roots);
                }
            }
        }
    }
}
