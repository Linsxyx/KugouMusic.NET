using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Library;

namespace KaMusic.iOS.Services;

// Picker imports are ordinary sandbox files. Refreshing a playlist needs no provider grant.
internal sealed class IosLocalMusicScanner : ILocalMusicScanner
{
    private readonly FileSystemMusicScanner _files = new();

    public bool FolderExists(string folderPath) => _files.FolderExists(folderPath);
    public string NormalizeFolderPath(string folderPath) => _files.NormalizeFolderPath(folderPath);

    public IEnumerable<string> EnumerateFiles(string folderPath, CancellationToken cancellationToken) =>
        _files.EnumerateFiles(folderPath, cancellationToken)
            .Where(path => LocalMusicLibraryService.IsSupportedAudioFile(path, null));
}
