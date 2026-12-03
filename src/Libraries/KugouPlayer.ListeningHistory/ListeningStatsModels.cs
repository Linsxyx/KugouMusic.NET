// 听歌统计查询的结果模型：仪表盘（指标、热力图、时段、排行）与按天分组的时间线分页。

namespace KugouPlayer.ListeningHistory;

/// <summary>库中保存的歌曲快照，宿主据此还原成各自的歌曲对象用于回放。</summary>
public sealed record ListeningSong
{
    public required string SongKey { get; init; }
    public ListeningSource Source { get; init; }
    public string Name { get; init; } = "";
    public string SingerText { get; init; } = "";
    public IReadOnlyList<ListeningArtist> Artists { get; init; } = [];
    public string AlbumId { get; init; } = "";
    public string AlbumName { get; init; } = "";
    public string? Cover { get; init; }
    public long DurationMs { get; init; }
    public string Hash { get; init; } = "";
    public long MixSongId { get; init; }
    public long AudioId { get; init; }
    public long FileId { get; init; }
    public string? LocalPath { get; init; }
    public string? RemoteUrl { get; init; }
    public string? LocalSourceType { get; init; }
    public long LocalTrackId { get; init; }
}

public readonly record struct ListeningSummary(long ListenedMs, int Plays, int DistinctSongs, int DistinctArtists);

public readonly record struct DailyListening(DateOnly Day, int Plays, long ListenedMs);

public readonly record struct HourlyListening(int Hour, int Plays, long ListenedMs);

public sealed record ArtistRank(
    string ArtistKey,
    string Name,
    long SingerId,
    string? Avatar,
    string? FallbackCover,
    int Plays,
    long ListenedMs,
    int Songs);

public sealed record SongRank(ListeningSong Song, int Plays, long ListenedMs, DateTimeOffset LastPlayedAt);

public sealed record AlbumRank(
    string AlbumKey,
    string AlbumId,
    string Name,
    string ArtistText,
    string? Cover,
    int Plays,
    long ListenedMs,
    int Songs);

/// <summary>时间线中的一行：某一天里的一首歌（当天多次播放已合并）。</summary>
public sealed record TimelineEntry(DateOnly Day, ListeningSong Song, int Plays, long ListenedMs, DateTimeOffset LastPlayedAt);

/// <summary>时间线 keyset 分页游标。</summary>
public readonly record struct TimelineCursor(DateOnly Day, long LastStartedAt, string SongKey);

public sealed record TimelinePage(IReadOnlyList<TimelineEntry> Items, TimelineCursor? Next);

/// <summary>仪表盘一次性查询结果。</summary>
public sealed record ListeningDashboard(
    ListeningSummary Summary,
    ListeningSummary? PreviousSummary,
    IReadOnlyList<DailyListening> Daily,
    IReadOnlyList<HourlyListening> Hourly,
    IReadOnlyList<ArtistRank> TopArtists,
    IReadOnlyList<SongRank> TopSongs,
    IReadOnlyList<AlbumRank> TopAlbums);
