using KaMusic.Core.History;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     桌面/移动端 SongItem 与共享听歌记录模型之间的双向映射（委托至 <see cref="TrackListeningMapper" />）。
/// </summary>
public static class ListeningTrackMapper
{
    public static ListeningTrack? ToTrack(SongItem song) =>
        TrackListeningMapper.ToListeningTrack(song.ToTrack());

    public static SongItem ToSongItem(ListeningSong song) =>
        SongItem.FromTrack(TrackListeningMapper.ToTrack(song));

    internal static ListeningSource ResolveSource(SongItem song) =>
        TrackListeningMapper.ResolveSource(song.ToTrack());
}
