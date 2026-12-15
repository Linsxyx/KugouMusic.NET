using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace KugouAvaloniaPlayer.Services;

/// <summary>Enumerate readable local file paths from a platform-specific music source.</summary>
public interface ILocalMusicScanner
{
    bool FolderExists(string folderPath);
    string NormalizeFolderPath(string folderPath);
    IEnumerable<string> EnumerateFiles(string folderPath, CancellationToken cancellationToken);
}

public sealed class FileSystemMusicScanner : ILocalMusicScanner
{
    private static readonly EnumerationOptions SafeFolderEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public bool FolderExists(string folderPath) => Directory.Exists(folderPath);
    public string NormalizeFolderPath(string folderPath) => Path.GetFullPath(folderPath);

    public IEnumerable<string> EnumerateFiles(string folderPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var path in Directory.EnumerateFiles(folderPath, "*.*", SafeFolderEnumerationOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return path;
        }
    }
}
