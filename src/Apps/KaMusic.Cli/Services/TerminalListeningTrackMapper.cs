using KaMusic.Cli.Models;
using KaMusic.Core.History;
using KugouPlayer.ListeningHistory;

namespace KaMusic.Cli.Services;

/// <summary>
///     终端版 <see cref="TerminalSongItem" /> 到听歌记录模型的薄适配，核心字段规则委托至 <see cref="TrackListeningMapper" />。
/// </summary>
internal static class TerminalListeningTrackMapper
{
    public static ListeningTrack? ToTrack(TerminalSongItem song) =>
        TrackListeningMapper.ToListeningTrack(TerminalSongTrackMapper.ToTrack(song));

    internal static ListeningTrackInput ToInput(TerminalSongItem song) =>
        TrackListeningMapper.ToInput(TerminalSongTrackMapper.ToTrack(song));

    internal static ListeningSource ResolveSource(TerminalSongItem song) =>
        TrackListeningMapper.ResolveSource(TerminalSongTrackMapper.ToTrack(song));

    internal static long ParseMixSongId(string? mixSongId) =>
        TerminalSongTrackMapper.ParseMixSongId(mixSongId);
}
