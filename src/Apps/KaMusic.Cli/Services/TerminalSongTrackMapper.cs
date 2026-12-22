using System.Globalization;
using KaMusic.Cli.Models;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;

namespace KaMusic.Cli.Services;

/// <summary>
///     CLI 歌曲/歌单视图模型与 <see cref="KaMusic.Core" /> 领域模型之间的映射工具。
/// </summary>
internal static class TerminalSongTrackMapper
{
    public static Track ToTrack(TerminalSongItem song)
    {
        ArgumentNullException.ThrowIfNull(song);

        var isJellyfin = string.Equals(
            song.LocalSourceType,
            LocalMusicLibraryService.SourceTypeJellyfin,
            StringComparison.Ordinal);

        return new Track
        {
            Name = song.Name ?? "",
            Singer = song.Singer ?? "",
            Singers = song.Singers,
            AlbumId = song.AlbumId ?? "",
            AlbumAudioId = ParseMixSongId(song.MixSongId),
            AlbumName = song.AlbumName ?? "",
            AudioId = song.AudioId,
            FileId = song.FileId,
            DurationSeconds = song.DurationSeconds,
            Hash = IsSyntheticLocalHash(song) ? "" : song.Hash ?? "",
            CoverUrl = NormalizeCover(song.Cover),
            LocalFilePath = isJellyfin ? song.LocalLibraryPath : song.LocalFilePath,
            LocalSourceType = song.LocalSourceType,
            LocalTrackId = song.LocalTrackId,
            RemoteUrl = song.RemoteUrl
        };
    }

    public static TerminalSongItem FromTrack(
        Track track,
        Func<string?, bool>? isLiked = null,
        string? defaultSource = null)
    {
        ArgumentNullException.ThrowIfNull(track);

        var isJellyfin = string.Equals(
            track.LocalSourceType,
            LocalMusicLibraryService.SourceTypeJellyfin,
            StringComparison.Ordinal);

        return new TerminalSongItem
        {
            Name = track.Name,
            Singer = track.Singer,
            AlbumName = track.AlbumName,
            Hash = track.Hash,
            AlbumId = track.AlbumId,
            MixSongId = track.AlbumAudioId > 0 ? track.AlbumAudioId.ToString(CultureInfo.InvariantCulture) : "",
            AudioId = track.AudioId,
            FileId = track.FileId,
            Singers = track.Singers.ToList(),
            Cover = track.CoverUrl,
            DurationSeconds = track.DurationSeconds,
            Source = defaultSource ?? "",
            LocalFilePath = isJellyfin ? null : track.LocalFilePath,
            LocalLibraryPath = track.LocalFilePath,
            RemoteUrl = track.RemoteUrl,
            LocalSourceType = track.LocalSourceType,
            LocalTrackId = track.LocalTrackId,
            IsFavorite = isLiked?.Invoke(track.Hash) ?? false
        };
    }

    public static TerminalSongItem FromLocalTrackItem(LocalTrackItem item, string sourceLabel)
    {
        ArgumentNullException.ThrowIfNull(item);

        var isLocalFile = string.Equals(
            item.SourceType,
            TerminalLocalMusicService.SourceTypeLocalFile,
            StringComparison.OrdinalIgnoreCase);

        return new TerminalSongItem
        {
            Name = string.IsNullOrWhiteSpace(item.Title) ? Path.GetFileNameWithoutExtension(item.LocalPath) : item.Title,
            Singer = string.IsNullOrWhiteSpace(item.Artist) ? "未知艺术家" : item.Artist,
            AlbumName = item.Album,
            Hash = $"local-{item.Id}",
            Cover = item.CoverPath,
            DurationSeconds = item.DurationSeconds,
            Source = string.IsNullOrWhiteSpace(item.Album) ? sourceLabel : $"{sourceLabel} · {item.Album}",
            LocalFilePath = isLocalFile ? item.LocalPath : null,
            RemoteUrl = item.RemoteUrl,
            LocalSourceType = item.SourceType,
            LocalTrackId = item.Id,
            LocalLibraryPath = item.LocalPath
        };
    }

    public static TerminalPlaylistItem FromLocalPlaylistSummary(LocalPlaylistSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        var kindLabel = summary.Kind switch
        {
            LocalMusicLibraryService.PlaylistKindImportedFolder => "本地文件夹",
            LocalMusicLibraryService.PlaylistKindJellyfinLibrary => "Jellyfin 专辑",
            _ => "自建本地歌单"
        };
        var subtitle = !string.IsNullOrWhiteSpace(summary.SourceRef) &&
                       summary.Kind == LocalMusicLibraryService.PlaylistKindImportedFolder
            ? $"{kindLabel} · {summary.TrackCount} 首 · {summary.SourceRef}"
            : $"{kindLabel} · {summary.TrackCount} 首";

        return new TerminalPlaylistItem
        {
            Id = $"local:{summary.Id}",
            ListId = summary.Id.ToString(CultureInfo.InvariantCulture),
            LocalPlaylistId = summary.Id,
            Name = summary.Name,
            Subtitle = subtitle,
            Cover = summary.CoverPath,
            Count = summary.TrackCount,
            Kind = TerminalPlaylistKind.Local,
            LocalKind = summary.Kind,
            SourceRef = summary.SourceRef
        };
    }

    internal static long ParseMixSongId(string? mixSongId) =>
        long.TryParse(mixSongId?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : 0;

    internal static bool IsSyntheticLocalHash(TerminalSongItem song) =>
        song.LocalTrackId > 0 &&
        string.Equals(song.Hash, "local-" + song.LocalTrackId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    internal static string? NormalizeCover(string? cover)
    {
        if (string.IsNullOrWhiteSpace(cover) || cover.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
            return null;

        return cover.Replace("{size}", "400", StringComparison.Ordinal);
    }
}
