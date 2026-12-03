using System.Globalization;
using KaMusic.Cli.Models;
using KugouPlayer.ListeningHistory;

// 终端版 TerminalSongItem 到共享听歌记录模型（ListeningTrackInput / ListeningTrack）的映射，来源判定与桌面端 ListeningTrackMapper 保持一致。

namespace KaMusic.Cli.Services;

internal static class TerminalListeningTrackMapper
{
    /// <summary>把正在播放的歌曲转成可入库的快照；无法识别的歌曲返回 null。</summary>
    public static ListeningTrack? ToTrack(TerminalSongItem song) => ListeningTrack.From(ToInput(song));

    /// <summary>
    ///     填写共享库的原始输入：来源、mixsongid、结构化歌手、去掉占位封面和终端版合成的本地 Hash。
    /// </summary>
    internal static ListeningTrackInput ToInput(TerminalSongItem song)
    {
        var source = ResolveSource(song);
        var singers = new List<(long Id, string Name, string? Avatar)>(song.Singers?.Count ?? 0);
        if (song.Singers != null)
        {
            foreach (var singer in song.Singers)
            {
                singers.Add((singer.Id, singer.Name ?? "",
                    string.IsNullOrWhiteSpace(singer.SingerPic) ? null : singer.SingerPic));
            }
        }

        return new ListeningTrackInput
        {
            Source = source,
            Name = song.Name ?? "",
            SingerText = song.Singer ?? "",
            Singers = singers,
            AlbumId = song.AlbumId ?? "",
            AlbumName = song.AlbumName ?? "",
            Cover = NormalizeCover(song.Cover),
            DurationSeconds = song.DurationSeconds,
            Hash = IsSyntheticLocalHash(song) ? "" : song.Hash ?? "",
            MixSongId = ParseMixSongId(song.MixSongId),
            AudioId = song.AudioId,
            FileId = song.FileId,
            LocalPath = source switch
            {
                ListeningSource.Jellyfin => song.LocalLibraryPath,
                ListeningSource.Local => song.LocalFilePath,
                _ => null
            },
            RemoteUrl = song.RemoteUrl,
            LocalSourceType = song.LocalSourceType,
            LocalTrackId = song.LocalTrackId
        };
    }

    /// <summary>
    ///     Jellyfin 库条目 → Jellyfin；有本地文件路径 → Local；其余为 Online。
    ///     终端版目前没有云盘入口（没有任何歌曲会标记为云盘），因此不会产生 Cloud。
    /// </summary>
    internal static ListeningSource ResolveSource(TerminalSongItem song)
    {
        if (string.Equals(song.LocalSourceType, TerminalLocalMusicService.SourceTypeJellyfin, StringComparison.Ordinal))
            return ListeningSource.Jellyfin;
        if (!string.IsNullOrWhiteSpace(song.LocalFilePath))
            return ListeningSource.Local;
        return ListeningSource.Online;
    }

    internal static long ParseMixSongId(string? mixSongId) =>
        long.TryParse(mixSongId?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : 0;

    // 本地库条目的 Hash 是终端版合成的 "local-{id}"，不是酷狗 Hash，入库会污染兜底键，丢弃。
    private static bool IsSyntheticLocalHash(TerminalSongItem song) =>
        song.LocalTrackId > 0 &&
        string.Equals(song.Hash, "local-" + song.LocalTrackId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private static string? NormalizeCover(string? cover)
    {
        if (string.IsNullOrWhiteSpace(cover) || cover.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
            return null;

        // 酷狗封面模板里的 {size} 在终端版渲染时才替换，入库时替换成可直接访问的地址。
        return cover.Replace("{size}", "400", StringComparison.Ordinal);
    }
}
