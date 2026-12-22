using System;
using System.IO;
using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Contracts;

namespace KugouAvaloniaPlayer.Converters;

public static class LocalImageSourceHelper
{
    private const string EmbeddedCoverScheme = "kg-embedded-cover";
    internal const string PlaybackVariant = "&view=player";

    // Keep the player decode separate from library thumbnails in both the memory
    // cache and pending-load table. Remote, file and resource URLs pass through.
    public static string? ForPlayback(string? source) =>
        source != null && source.StartsWith(EmbeddedCoverScheme + "://track?", StringComparison.OrdinalIgnoreCase)
            && !source.EndsWith(PlaybackVariant, StringComparison.Ordinal)
            ? source + PlaybackVariant : source;

    public static string? GetLocalFilePath(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return null;

        if (TryGetEmbeddedCoverFilePath(source, out _))
            return null;

        if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            return uri.IsFile && File.Exists(uri.LocalPath)
                ? uri.LocalPath
                : null;
        }

        return File.Exists(source) ? source : null;
    }

    public static string BuildEmbeddedCoverSource(string filePath, long? lastWriteTicks = null)
    {
        var normalizedPath = LocalMediaAccess.IsContentUri(filePath) ? filePath : Path.GetFullPath(filePath);
        var ticks = lastWriteTicks ?? (LocalMediaAccess.Exists(normalizedPath)
            ? LocalMediaAccess.GetInfo(normalizedPath).LastWriteTimeUtc.Ticks
            : 0);
        var encodedPath = Uri.EscapeDataString(normalizedPath);
        return $"{EmbeddedCoverScheme}://track?path={encodedPath}&ticks={ticks}";
    }

    public static bool TryGetEmbeddedCoverFilePath(string? source, out string? filePath)
    {
        filePath = null;
        if (string.IsNullOrWhiteSpace(source) ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, EmbeddedCoverScheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var query = uri.Query;
        if (string.IsNullOrWhiteSpace(query))
            return false;

        foreach (var segment in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = segment.Split('=', 2);
            if (pair.Length != 2 || !string.Equals(pair[0], "path", StringComparison.OrdinalIgnoreCase))
                continue;

            var decodedPath = Uri.UnescapeDataString(pair[1]);
            if (!LocalMediaAccess.Exists(decodedPath))
                return false;

            filePath = decodedPath;
            return true;
        }

        return false;
    }
}
