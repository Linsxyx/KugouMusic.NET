// 听歌记录的核心数据模型：两端（桌面 / CLI）先把各自的歌曲对象映射成 ListeningTrack，再交给记录器与存储层。

namespace KugouPlayer.ListeningHistory;

/// <summary>歌曲来源。持久化时以小写字符串保存。</summary>
public enum ListeningSource
{
    Online,
    Cloud,
    Local,
    Jellyfin
}

/// <summary>歌曲上的一位歌手。</summary>
/// <param name="Key">聚合键：有歌手 ID 时为 <c>kg:singer:{id}</c>，否则为 <c>name:{规范化名字}</c>。</param>
/// <param name="Name">展示名。</param>
/// <param name="SingerId">酷狗歌手 ID，没有时为 0。</param>
/// <param name="Avatar">歌手头像，可空。</param>
public sealed record ListeningArtist(string Key, string Name, long SingerId = 0, string? Avatar = null);

/// <summary>
///     由宿主填写的原始歌曲信息，经 <see cref="ListeningTrack.From" /> 计算出唯一键后入库。
/// </summary>
public sealed class ListeningTrackInput
{
    public ListeningSource Source { get; init; }
    public string Name { get; init; } = "";
    public string SingerText { get; init; } = "";

    /// <summary>结构化歌手列表（ID + 名字 + 头像）；为空时按 <see cref="SingerText" /> 拆分。</summary>
    public IReadOnlyList<(long Id, string Name, string? Avatar)> Singers { get; init; } = [];

    public string AlbumId { get; init; } = "";
    public string AlbumName { get; init; } = "";
    public string? Cover { get; init; }
    public double DurationSeconds { get; init; }
    public string Hash { get; init; } = "";

    /// <summary>酷狗 mixsongid（桌面端的 AlbumAudioId / CLI 的 MixSongId）。</summary>
    public long MixSongId { get; init; }

    public long AudioId { get; init; }
    public long FileId { get; init; }
    public string? LocalPath { get; init; }
    public string? RemoteUrl { get; init; }
    public string? LocalSourceType { get; init; }
    public long LocalTrackId { get; init; }
}

/// <summary>可入库的歌曲快照，包含两端回放所需的全部字段。</summary>
public sealed record ListeningTrack
{
    public required string SongKey { get; init; }
    public required ListeningSource Source { get; init; }
    public required string Name { get; init; }
    public string SingerText { get; init; } = "";
    public IReadOnlyList<ListeningArtist> Artists { get; init; } = [];
    public string? AlbumKey { get; init; }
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

    /// <summary>根据宿主输入计算歌曲 / 歌手 / 专辑键，返回可入库快照；无法识别时返回 null。</summary>
    public static ListeningTrack? From(ListeningTrackInput input)
    {
        var songKey = SongKeyResolver.ResolveSongKey(
            input.Source, input.MixSongId, input.Hash, input.LocalPath, input.Name, input.SingerText);
        if (songKey is null)
            return null;

        var artists = SongKeyResolver.BuildArtists(input.Singers, input.SingerText);
        var name = string.IsNullOrWhiteSpace(input.Name) ? "未知歌曲" : input.Name.Trim();
        return new ListeningTrack
        {
            SongKey = songKey,
            Source = input.Source,
            Name = name,
            SingerText = input.SingerText.Trim(),
            Artists = artists,
            AlbumKey = SongKeyResolver.ResolveAlbumKey(input.AlbumId, input.AlbumName, artists),
            AlbumId = input.AlbumId.Trim(),
            AlbumName = input.AlbumName.Trim(),
            Cover = string.IsNullOrWhiteSpace(input.Cover) ? null : input.Cover,
            DurationMs = input.DurationSeconds > 0 ? (long)Math.Round(input.DurationSeconds * 1000) : 0,
            Hash = input.Hash.Trim(),
            MixSongId = input.MixSongId,
            AudioId = input.AudioId,
            FileId = input.FileId,
            LocalPath = string.IsNullOrWhiteSpace(input.LocalPath) ? null : input.LocalPath,
            RemoteUrl = string.IsNullOrWhiteSpace(input.RemoteUrl) ? null : input.RemoteUrl,
            LocalSourceType = string.IsNullOrWhiteSpace(input.LocalSourceType) ? null : input.LocalSourceType,
            LocalTrackId = input.LocalTrackId
        };
    }
}

internal static class ListeningSourceNames
{
    public static string ToStorage(ListeningSource source) => source switch
    {
        ListeningSource.Cloud => "cloud",
        ListeningSource.Local => "local",
        ListeningSource.Jellyfin => "jellyfin",
        _ => "online"
    };

    public static ListeningSource FromStorage(string? value) => value switch
    {
        "cloud" => ListeningSource.Cloud,
        "local" => ListeningSource.Local,
        "jellyfin" => ListeningSource.Jellyfin,
        _ => ListeningSource.Online
    };
}
