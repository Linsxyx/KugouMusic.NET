namespace KaMusic.Core.Lyrics;

/// <summary>
///     无状态歌词时间轴索引计算器（跨桌面 / 移动 / CLI 共用）。
/// </summary>
public static class LyricClock
{
    public static double ApplyOffset(double playbackMs, int offsetMs) =>
        Math.Max(0, playbackMs + offsetMs);

    public static double ToPlaybackPositionMs(double lyricLineStartMs, int offsetMs) =>
        Math.Max(0, lyricLineStartMs - offsetMs);

    public static int FindActiveLineIndex(IReadOnlyList<ParsedLyricLine> lines, double currentMs)
    {
        if (lines.Count == 0)
            return -1;

        if (currentMs < lines[0].StartTime)
            return 0;

        if (currentMs >= lines[^1].StartTime)
            return lines.Count - 1;

        var left = 0;
        var right = lines.Count - 1;
        var resultIndex = 0;
        while (left <= right)
        {
            var mid = left + (right - left) / 2;
            if (lines[mid].StartTime <= currentMs)
            {
                resultIndex = mid;
                left = mid + 1;
            }
            else
            {
                right = mid - 1;
            }
        }

        return resultIndex;
    }

    public static int FindActiveLineIndex<T>(IReadOnlyList<T> lines, double currentMs, Func<T, double> startTimeSelector)
    {
        if (lines.Count == 0)
            return -1;

        if (currentMs < startTimeSelector(lines[0]))
            return 0;

        if (currentMs >= startTimeSelector(lines[^1]))
            return lines.Count - 1;

        var left = 0;
        var right = lines.Count - 1;
        var resultIndex = 0;
        while (left <= right)
        {
            var mid = left + (right - left) / 2;
            if (startTimeSelector(lines[mid]) <= currentMs)
            {
                resultIndex = mid;
                left = mid + 1;
            }
            else
            {
                right = mid - 1;
            }
        }

        return resultIndex;
    }
}
