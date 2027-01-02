using System.Collections.Concurrent;

namespace KaMusic.Core.Library;

public enum TrackSortField
{
    Default,
    Title,
    Artist,
    Album,
    Duration
}

/// <summary>
///     跨三端共享的纯内存曲目筛选与排序引擎：支持多词空格 AND 筛选、大小写无关子串、中文全拼与拼音首字母匹配（如 "zjl" → "周杰伦"），
///     以及按默认 / 歌名 / 歌手 / 专辑 / 时长的稳定排序。
/// </summary>
public static class TrackListQuery
{
    private const int MaxCacheEntries = 8192;
    private static readonly ConcurrentDictionary<string, PinyinSortHelper.SortInfo> SortCache = new(StringComparer.Ordinal);

    public static bool Matches(string? query, string? title, string? artist = null, string? album = null)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var tokens = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return true;

        var requireDigitBoundary = tokens.Length > 1;
        foreach (var token in tokens)
        {
            if (!MatchesSingleToken(token, title, requireDigitBoundary) &&
                !MatchesSingleToken(token, artist, requireDigitBoundary) &&
                !MatchesSingleToken(token, album, requireDigitBoundary))
            {
                return false;
            }
        }

        return true;
    }

    public static IReadOnlyList<T> FilterAndSort<T>(
        IReadOnlyList<T> source,
        string? query,
        TrackSortField sortField,
        bool descending,
        Func<T, string?> titleSelector,
        Func<T, string?> artistSelector,
        Func<T, string?> albumSelector,
        Func<T, double> durationSelector)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Count == 0)
            return [];

        var hasQuery = !string.IsNullOrWhiteSpace(query);
        var list = hasQuery
            ? new List<T>(source.Count)
            : sortField == TrackSortField.Default && !descending
                ? null
                : new List<T>(source);

        if (hasQuery)
        {
            foreach (var item in source)
            {
                if (Matches(query, titleSelector(item), artistSelector(item), albumSelector(item)))
                    list!.Add(item);
            }
        }

        if (list == null)
            return source;

        if (list.Count <= 1)
            return list;

        if (sortField == TrackSortField.Default)
        {
            if (descending)
                list.Reverse();
            return list;
        }

        IEnumerable<T> ordered = sortField switch
        {
            TrackSortField.Title => descending
                ? list.OrderByDescending(item => GetSortInfo(titleSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(item => GetSortInfo(titleSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase),
            TrackSortField.Artist => descending
                ? list.OrderByDescending(item => GetSortInfo(artistSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase)
                    .ThenByDescending(item => GetSortInfo(titleSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(item => GetSortInfo(artistSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => GetSortInfo(titleSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase),
            TrackSortField.Album => descending
                ? list.OrderByDescending(item => GetSortInfo(albumSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase)
                    .ThenByDescending(item => GetSortInfo(titleSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(item => GetSortInfo(albumSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => GetSortInfo(titleSelector(item)).SortKey, StringComparer.OrdinalIgnoreCase),
            TrackSortField.Duration => descending
                ? list.OrderByDescending(durationSelector)
                : list.OrderBy(durationSelector),
            _ => list
        };

        return ordered.ToList();
    }

    public static string FormatSortLabel(TrackSortField field, bool descending)
    {
        var name = field switch
        {
            TrackSortField.Title => "歌名",
            TrackSortField.Artist => "歌手",
            TrackSortField.Album => "专辑",
            TrackSortField.Duration => "时长",
            _ => "默认"
        };
        if (field == TrackSortField.Default && !descending)
            return name;
        return descending ? $"{name} ↓" : $"{name} ↑";
    }

    private static bool MatchesSingleToken(string token, string? field, bool requireDigitBoundary)
    {
        if (string.IsNullOrWhiteSpace(field))
            return false;

        if (requireDigitBoundary && IsAllAsciiDigits(token))
            return ContainsStandaloneDigits(field, token);

        if (field.Contains(token, StringComparison.OrdinalIgnoreCase))
            return true;

        var info = GetSortInfo(field);
        if (string.IsNullOrEmpty(info.PinyinSearch))
            return false;

        // 拼音搜索支持全拼或首字母连续匹配（忽略空格）。
        return info.PinyinSearch.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllAsciiDigits(string token)
    {
        if (token.Length == 0)
            return false;

        for (var i = 0; i < token.Length; i++)
        {
            if (!char.IsAsciiDigit(token[i]))
                return false;
        }

        return true;
    }

    private static bool ContainsStandaloneDigits(string field, string digits)
    {
        var start = 0;
        while (start <= field.Length - digits.Length)
        {
            var idx = field.IndexOf(digits, start, StringComparison.Ordinal);
            if (idx < 0)
                return false;

            var leftOk = idx == 0 || !char.IsAsciiDigit(field[idx - 1]);
            var rightIndex = idx + digits.Length;
            var rightOk = rightIndex >= field.Length || !char.IsAsciiDigit(field[rightIndex]);
            if (leftOk && rightOk)
                return true;

            start = idx + 1;
        }

        return false;
    }

    private static PinyinSortHelper.SortInfo GetSortInfo(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new PinyinSortHelper.SortInfo(string.Empty, "#", string.Empty);

        var key = text.Trim();
        if (SortCache.TryGetValue(key, out var cached))
            return cached;

        if (SortCache.Count >= MaxCacheEntries)
            SortCache.Clear();

        var built = PinyinSortHelper.Build(key);
        SortCache[key] = built;
        return built;
    }
}
