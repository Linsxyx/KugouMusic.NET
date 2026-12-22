using System;
using System.IO;
using KaMusic.Core.Contracts;

namespace KugouAvaloniaPlayer.Converters;

public static class LocalImageSourceHelper
{
    private const string EmbeddedCoverScheme = EmbeddedCoverUri.Scheme;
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

    public static string BuildEmbeddedCoverSource(string filePath, long? lastWriteTicks = null) =>
        EmbeddedCoverUri.Build(filePath, lastWriteTicks);

    public static bool TryGetEmbeddedCoverFilePath(string? source, out string? filePath) =>
        EmbeddedCoverUri.TryGetFilePath(source, out filePath);
}
