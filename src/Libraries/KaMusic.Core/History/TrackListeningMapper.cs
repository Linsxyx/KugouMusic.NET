using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KuGou.Net.Abstractions.Models;
using KugouPlayer.ListeningHistory;

namespace KaMusic.Core.History;

/// <summary>
///     纯领域模型 <see cref="Track" /> 与 <see cref="ListeningTrack" /> / <see cref="ListeningSong" /> 的双向映射。
/// </summary>
public static class TrackListeningMapper
{
    public static ListeningTrack? ToListeningTrack(Track track) => ListeningTrack.From(ToInput(track));

    public static ListeningTrackInput ToInput(Track track)
    {
        ArgumentNullException.ThrowIfNull(track);

        var singers = new List<(long Id, string Name, string? Avatar)>(track.Singers.Count);
        foreach (var singer in track.Singers)
            singers.Add((singer.Id, singer.Name, string.IsNullOrWhiteSpace(singer.SingerPic) ? null : singer.SingerPic));

        return new ListeningTrackInput
        {
            Source = ResolveSource(track),
            Name = track.Name,
            SingerText = track.Singer,
            Singers = singers,
            AlbumId = track.AlbumId,
            AlbumName = track.AlbumName,
            Cover = IsPlaceholderCover(track.CoverUrl) ? null : track.CoverUrl,
            DurationSeconds = track.DurationSeconds,
            Hash = track.Hash,
            MixSongId = track.AlbumAudioId,
            AudioId = track.AudioId,
            FileId = track.FileId,
            LocalPath = track.LocalFilePath,
            RemoteUrl = track.RemoteUrl,
            LocalSourceType = track.LocalSourceType,
            LocalTrackId = track.LocalTrackId
        };
    }

    public static Track ToTrack(ListeningSong song)
    {
        ArgumentNullException.ThrowIfNull(song);

        var singers = new List<SingerLite>(song.Artists.Count);
        foreach (var artist in song.Artists)
            singers.Add(new SingerLite { Id = artist.SingerId, Name = artist.Name, SingerPic = artist.Avatar ?? "" });

        return new Track
        {
            Name = string.IsNullOrWhiteSpace(song.Name) ? "未知" : song.Name,
            Singer = string.IsNullOrWhiteSpace(song.SingerText) ? "未知" : song.SingerText,
            Singers = singers,
            Hash = song.Hash,
            AlbumId = song.AlbumId,
            AlbumAudioId = song.MixSongId,
            AlbumName = song.AlbumName,
            AudioId = song.AudioId,
            FileId = song.FileId,
            CoverUrl = string.IsNullOrWhiteSpace(song.Cover) ? null : song.Cover,
            DurationSeconds = song.DurationMs / 1000.0,
            LocalFilePath = song.LocalPath,
            RemoteUrl = song.RemoteUrl,
            LocalSourceType = song.LocalSourceType,
            LocalTrackId = song.LocalTrackId,
            PlaybackSource = song.Source == ListeningSource.Cloud ? TrackPlaybackSource.UserCloud : TrackPlaybackSource.Default
        };
    }

    public static ListeningSource ResolveSource(Track track)
    {
        if (string.Equals(track.LocalSourceType, LocalMusicLibraryService.SourceTypeJellyfin, StringComparison.Ordinal))
            return ListeningSource.Jellyfin;
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath))
            return ListeningSource.Local;
        return track.PlaybackSource == TrackPlaybackSource.UserCloud ? ListeningSource.Cloud : ListeningSource.Online;
    }

    private static bool IsPlaceholderCover(string? cover) =>
        string.IsNullOrWhiteSpace(cover) || cover.StartsWith("avares://", StringComparison.OrdinalIgnoreCase);
}
