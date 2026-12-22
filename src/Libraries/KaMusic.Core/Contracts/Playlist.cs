namespace KaMusic.Core.Contracts;

public enum PlaylistOrigin
{
    Online = 0,
    Local = 1,
    Album = 2
}

/// <summary>
///     纯领域歌单模型（零 UI 框架 / 零展示文案依赖）。
/// </summary>
public sealed record Playlist
{
    public string Id { get; init; } = string.Empty;
    public long ListId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public int TrackCount { get; init; }
    public string? CoverUrl { get; init; }
    public string? LocalPath { get; init; }
    public PlaylistOrigin Origin { get; init; } = PlaylistOrigin.Online;
    public int UserPlaylistType { get; init; }
    public bool IsLikePlaylist { get; init; }
    public string LocalKind { get; init; } = string.Empty;
    public DateTime UpdatedAtUtc { get; init; }
}
