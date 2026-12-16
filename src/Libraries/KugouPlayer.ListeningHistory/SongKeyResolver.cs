using System.Text;
using System.Text.RegularExpressions;

// 歌曲 / 歌手 / 专辑的唯一键规则：保证「同一首歌换音质」「同一位歌手出现在不同歌单」能被聚合到一起。

namespace KugouPlayer.ListeningHistory;

public static partial class SongKeyResolver
{
    /// <summary>两端用作占位的歌手名，不参与歌手统计。</summary>
    private static readonly HashSet<string> PlaceholderArtistNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "未知", "未知歌手", "未知艺术家", "未知艺人", "unknown", "unknown artist", "various artists"
    };

    public static bool IsPlaceholderArtist(string? name) =>
        string.IsNullOrWhiteSpace(name) || PlaceholderArtistNames.Contains(name.Trim());

    /// <summary>
    ///     计算歌曲唯一键。
    ///     在线 / 云盘：<c>kg:{mixsongid}</c>，缺失时 <c>kg:hash:{hash}</c>；
    ///     本地：<c>local:{规范化路径}</c>；Jellyfin：<c>jf:{伪路径}</c>；
    ///     全部缺失时按「歌名|歌手」兜底，连歌名都没有则返回 null。
    /// </summary>
    public static string? ResolveSongKey(
        ListeningSource source,
        long mixSongId,
        string? hash,
        string? localPath,
        string? name,
        string? singerText)
    {
        switch (source)
        {
            case ListeningSource.Local when !string.IsNullOrWhiteSpace(localPath):
                return "local:" + NormalizeLocalPath(localPath);
            case ListeningSource.Jellyfin when !string.IsNullOrWhiteSpace(localPath):
                return "jf:" + localPath.Trim();
        }

        if (mixSongId > 0)
            return "kg:" + mixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(hash))
            return "kg:hash:" + hash.Trim().ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(localPath))
            return "local:" + NormalizeLocalPath(localPath);

        if (string.IsNullOrWhiteSpace(name))
            return null;

        return "song:" + NormalizeName(name) + "|" + NormalizeName(singerText ?? "");
    }

    /// <summary>构建歌手列表：优先结构化歌手（按 ID 去重），否则按分隔符拆分歌手文本。</summary>
    public static IReadOnlyList<ListeningArtist> BuildArtists(
        IReadOnlyList<(long Id, string Name, string? Avatar)>? singers,
        string? singerText)
    {
        var result = new List<ListeningArtist>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (singers is { Count: > 0 })
        {
            foreach (var (id, rawName, avatar) in singers)
            {
                var name = rawName?.Trim() ?? "";
                if (IsPlaceholderArtist(name))
                    continue;

                var key = ResolveArtistKey(id, name);
                if (seen.Add(key))
                    result.Add(new ListeningArtist(key, name, id > 0 ? id : 0,
                        string.IsNullOrWhiteSpace(avatar) ? null : avatar));
            }

            if (result.Count > 0)
                return result;
        }

        foreach (var name in SplitArtistNames(singerText))
        {
            if (IsPlaceholderArtist(name))
                continue;

            var key = ResolveArtistKey(0, name);
            if (seen.Add(key))
                result.Add(new ListeningArtist(key, name));
        }

        return result;
    }

    public static string ResolveArtistKey(long singerId, string name)
    {
        return singerId > 0
            ? "kg:singer:" + singerId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "name:" + NormalizeName(name);
    }

    /// <summary>专辑键：有专辑 ID 时 <c>kg:album:{id}</c>，否则 <c>name:{专辑名}|{首位歌手}</c>；没有专辑名返回 null。</summary>
    public static string? ResolveAlbumKey(string? albumId, string? albumName, IReadOnlyList<ListeningArtist> artists)
    {
        var id = albumId?.Trim();
        if (!string.IsNullOrEmpty(id) && id != "0")
            return "kg:album:" + id;

        if (string.IsNullOrWhiteSpace(albumName))
            return null;

        var firstArtist = artists.Count > 0 ? NormalizeName(artists[0].Name) : "";
        return "name:" + NormalizeName(albumName) + "|" + firstArtist;
    }

    /// <summary>按常见分隔符（、 / , ， ; & feat. ft.）拆分歌手文本。</summary>
    public static IReadOnlyList<string> SplitArtistNames(string? singerText)
    {
        if (string.IsNullOrWhiteSpace(singerText))
            return [];

        return ArtistSeparatorRegex()
            .Split(singerText)
            .Select(static part => part.Trim())
            .Where(static part => part.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static string NormalizeName(string value)
    {
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = true;
                continue;
            }

            if (pendingSpace && builder.Length > 0)
                builder.Append(' ');
            pendingSpace = false;
            builder.Append(char.ToLowerInvariant(ch));
        }

        return builder.ToString();
    }

    internal static string NormalizeLocalPath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.StartsWith("content://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("jellyfin://", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch (Exception)
        {
            full = trimmed;
        }

        // Windows / macOS 默认文件系统大小写不敏感，统一小写避免同一文件被拆成两首。
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? full.Replace('\\', '/').ToLowerInvariant()
            : full;
    }

    [GeneratedRegex(@"\s*(?:、|/|,|，|;|；|&|＆|\s+feat\.?\s+|\s+ft\.?\s+)\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtistSeparatorRegex();
}
