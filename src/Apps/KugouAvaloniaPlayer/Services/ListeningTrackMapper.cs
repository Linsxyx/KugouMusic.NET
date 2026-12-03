using System;
using System.Collections.Generic;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;

// 桌面端 SongItem 与共享听歌记录模型之间的双向映射。

namespace KugouAvaloniaPlayer.Services;

public static class ListeningTrackMapper
{
    private const string DefaultCover = "avares://KugouAvaloniaPlayer/Assets/default_song.webp";

    /// <summary>把正在播放的 SongItem 转成可入库的快照；无法识别的歌曲返回 null。</summary>
    public static ListeningTrack? ToTrack(SongItem song)
    {
        var singers = new List<(long Id, string Name, string? Avatar)>(song.Singers?.Count ?? 0);
        if (song.Singers != null)
        {
            foreach (var singer in song.Singers)
                singers.Add((singer.Id, singer.Name, string.IsNullOrWhiteSpace(singer.SingerPic) ? null : singer.SingerPic));
        }

        return ListeningTrack.From(new ListeningTrackInput
        {
            Source = ResolveSource(song),
            Name = song.Name,
            SingerText = song.Singer,
            Singers = singers,
            AlbumId = song.AlbumId,
            AlbumName = song.AlbumName,
            Cover = IsPlaceholderCover(song.Cover) ? null : song.Cover,
            DurationSeconds = song.DurationSeconds,
            Hash = song.Hash,
            MixSongId = song.AlbumAudioId,
            AudioId = song.AudioId,
            FileId = song.FileId,
            LocalPath = song.LocalFilePath,
            RemoteUrl = song.RemoteUrl,
            LocalSourceType = song.LocalSourceType,
            LocalTrackId = song.LocalTrackId
        });
    }

    /// <summary>把库中的歌曲快照还原成可播放的 SongItem。</summary>
    public static SongItem ToSongItem(ListeningSong song)
    {
        var singers = new List<SingerLite>(song.Artists.Count);
        foreach (var artist in song.Artists)
            singers.Add(new SingerLite { Id = artist.SingerId, Name = artist.Name, SingerPic = artist.Avatar ?? "" });

        return new SongItem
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
            Cover = string.IsNullOrWhiteSpace(song.Cover) ? DefaultCover : song.Cover,
            DurationSeconds = song.DurationMs / 1000.0,
            LocalFilePath = song.LocalPath,
            RemoteUrl = song.RemoteUrl,
            LocalSourceType = song.LocalSourceType,
            LocalTrackId = song.LocalTrackId,
            PlaybackSource = song.Source == ListeningSource.Cloud ? SongPlaybackSource.UserCloud : SongPlaybackSource.Default
        };
    }

    internal static ListeningSource ResolveSource(SongItem song)
    {
        if (string.Equals(song.LocalSourceType, LocalMusicLibraryService.SourceTypeJellyfin, StringComparison.Ordinal))
            return ListeningSource.Jellyfin;
        if (!string.IsNullOrWhiteSpace(song.LocalFilePath))
            return ListeningSource.Local;
        return song.PlaybackSource == SongPlaybackSource.UserCloud ? ListeningSource.Cloud : ListeningSource.Online;
    }

    private static bool IsPlaceholderCover(string? cover) =>
        string.IsNullOrWhiteSpace(cover) || cover.StartsWith("avares://", StringComparison.OrdinalIgnoreCase);
}
