namespace KaMusic.Android.Widgets;

internal sealed record WidgetSnapshot(
    string Title,
    string Artist,
    string Album,
    string LyricLine,
    bool HasSong,
    bool IsPlaying,
    bool IsLiked,
    bool CanFavorite,
    int PlayMode,
    bool IsFloatingLyricEnabled,
    long PositionMs,
    long DurationMs,
    string CoverKey)
{
    internal const string DefaultEmptyTitle = "KaMusic";
    internal const string DefaultEmptySubtitle = "点击播放开始听歌";

    internal static WidgetSnapshot Empty { get; } = new(
        Title: string.Empty,
        Artist: string.Empty,
        Album: string.Empty,
        LyricLine: string.Empty,
        HasSong: false,
        IsPlaying: false,
        IsLiked: false,
        CanFavorite: false,
        PlayMode: 0,
        IsFloatingLyricEnabled: false,
        PositionMs: 0,
        DurationMs: 0,
        CoverKey: string.Empty);

    internal string GetDisplayTitleLine(string emptyTitle = DefaultEmptyTitle)
    {
        if (!HasSong || string.IsNullOrWhiteSpace(Title))
            return emptyTitle;
        return string.IsNullOrWhiteSpace(Artist)
            ? Title
            : $"{Title} - {Artist}";
    }

    internal string GetDisplayCompactTitle(string emptyTitle = DefaultEmptyTitle) =>
        !HasSong || string.IsNullOrWhiteSpace(Title) ? emptyTitle : Title;

    internal string GetDisplaySubtitle(
        string emptySubtitle = DefaultEmptySubtitle,
        string emptyTitle = DefaultEmptyTitle)
    {
        if (!HasSong)
            return emptySubtitle;
        if (!string.IsNullOrWhiteSpace(LyricLine))
            return LyricLine;
        if (!string.IsNullOrWhiteSpace(Artist) && !string.IsNullOrWhiteSpace(Album))
            return $"{Artist} · {Album}";
        if (!string.IsNullOrWhiteSpace(Artist))
            return Artist;
        if (!string.IsNullOrWhiteSpace(Album))
            return Album;
        return emptyTitle;
    }

    internal int ProgressPermille
    {
        get
        {
            if (DurationMs <= 0 || PositionMs <= 0)
                return 0;
            return (int)Math.Clamp(PositionMs * 1000L / DurationMs, 0L, 1000L);
        }
    }

    internal long PositionSeconds => PositionMs > 0 ? PositionMs / 1000L : 0L;

    internal static string FormatTime(long ms)
    {
        if (ms <= 0)
            return "00:00";
        var totalSeconds = ms / 1000L;
        var hours = totalSeconds / 3600L;
        var minutes = (totalSeconds % 3600L) / 60L;
        var seconds = totalSeconds % 60L;
        return hours > 0
            ? $"{hours}:{minutes:D2}:{seconds:D2}"
            : $"{minutes:D2}:{seconds:D2}";
    }
}
