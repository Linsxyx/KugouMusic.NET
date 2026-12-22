namespace KaMusic.Core.Contracts;

/// <summary>
///     音频内嵌封面伪 URI 工具（零 UI 依赖，跨桌面/移动端/CLI 统一使用）。
/// </summary>
public static class EmbeddedCoverUri
{
    public const string Scheme = "kg-embedded-cover";

    public static string Build(string filePath, long? lastWriteTicks = null)
    {
        var normalizedPath = LocalMediaAccess.IsContentUri(filePath) ? filePath : Path.GetFullPath(filePath);
        var ticks = lastWriteTicks ?? (LocalMediaAccess.Exists(normalizedPath)
            ? LocalMediaAccess.GetInfo(normalizedPath).LastWriteTimeUtc.Ticks
            : 0);
        var encodedPath = Uri.EscapeDataString(normalizedPath);
        return $"{Scheme}://track?path={encodedPath}&ticks={ticks}";
    }

    public static bool TryGetFilePath(string? source, out string? filePath)
    {
        filePath = null;
        if (string.IsNullOrWhiteSpace(source) ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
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
