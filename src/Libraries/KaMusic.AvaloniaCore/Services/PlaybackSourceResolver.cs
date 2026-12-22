using System;
using System.Collections.Generic;
using System.IO;
using ZLinq;
using System.Threading;
using System.Threading.Tasks;
using KuGou.Net.Abstractions;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Services.Jellyfin;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using KaMusic.Core.Contracts;

namespace KugouAvaloniaPlayer.Services;

public interface IPlaybackSourceResolver
{
    Task<PlaybackSourceResult> ResolveAsync(SongItem song, string quality, CancellationToken cancellationToken);
}

public sealed class PlaybackSourceResolver(
    SongClient songClient,
    UserClient userClient,
    KgSessionManager sessionManager,
    IJellyfinClient jellyfinClient,
    ILogger<PlaybackSourceResolver> logger)
    : IPlaybackSourceResolver
{
    public async Task<PlaybackSourceResult> ResolveAsync(
        SongItem song,
        string quality,
        CancellationToken cancellationToken)
    {
        var localFilePath = song.LocalFilePath;
        if (string.Equals(song.LocalSourceType, LocalMusicLibraryService.SourceTypeJellyfin, StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(localFilePath) &&
             localFilePath.StartsWith("jellyfin://", StringComparison.OrdinalIgnoreCase)))
        {
            var streamUrl = ResolveJellyfinStreamUrl(song.RemoteUrl, localFilePath);
            return string.IsNullOrWhiteSpace(streamUrl)
                ? PlaybackSourceResult.Failed(
                    PlaybackSourceFailureReason.Unavailable,
                    PlaybackSourceOrigin.Jellyfin)
                : PlaybackSourceResult.Remote(streamUrl, PlaybackSourceOrigin.Jellyfin);
        }

        if (!string.IsNullOrWhiteSpace(localFilePath) && LocalMediaAccess.Exists(localFilePath))
            return PlaybackSourceResult.Local(localFilePath);

        var sourceOrigin = song.PlaybackSource == SongPlaybackSource.UserCloud
            ? PlaybackSourceOrigin.KugouUserCloud
            : PlaybackSourceOrigin.KugouCatalog;

        if (string.IsNullOrEmpty(sessionManager.Session.Token) || sessionManager.Session.UserId == "0")
            return PlaybackSourceResult.Failed(PlaybackSourceFailureReason.LoginRequired, sourceOrigin);

        if (song.PlaybackSource == SongPlaybackSource.UserCloud)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cloudData = await userClient.GetCloudUrlAsync(
                song.Hash,
                song.AlbumAudioId > 0 ? song.AlbumAudioId.ToString() : null,
                song.AudioId > 0 ? song.AudioId.ToString() : null,
                song.Name);
            cancellationToken.ThrowIfCancellationRequested();

            if (cloudData == null || cloudData.Status != 1 || string.IsNullOrWhiteSpace(cloudData.Url))
                return PlaybackSourceResult.Failed(
                    PlaybackSourceFailureReason.Unavailable,
                    PlaybackSourceOrigin.KugouUserCloud);

            return PlaybackSourceResult.Remote(cloudData.Url, PlaybackSourceOrigin.KugouUserCloud);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var effectiveQuality = await ResolvePlaybackQualityAsync(song, quality, cancellationToken);
        var playData = await songClient.GetPlayInfoAsync(song.Hash, effectiveQuality, song.AlbumId);
        cancellationToken.ThrowIfCancellationRequested();

        if (playData == null || playData.Status != 1)
            return PlaybackSourceResult.Failed(
                PlaybackSourceFailureReason.Unavailable,
                PlaybackSourceOrigin.KugouCatalog);

        var url = playData.Urls?.AsValueEnumerable().FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        return string.IsNullOrWhiteSpace(url)
            ? PlaybackSourceResult.Failed(
                PlaybackSourceFailureReason.EmptyUrl,
                PlaybackSourceOrigin.KugouCatalog)
            : PlaybackSourceResult.Remote(url, PlaybackSourceOrigin.KugouCatalog);
    }

    private async Task<string> ResolvePlaybackQualityAsync(
        SongItem song,
        string requestedQuality,
        CancellationToken cancellationToken)
    {
        var requestedRank = AudioQuality.GetRank(requestedQuality);
        if (requestedRank < 0 || string.IsNullOrWhiteSpace(song.Hash))
            return requestedQuality;

        var privileges = await songClient.GetPrivilegeLiteAsync(song.Hash, song.AlbumId);
        cancellationToken.ThrowIfCancellationRequested();
        if (privileges == null || privileges.Count == 0)
            return requestedQuality;

        if (song.AlbumAudioId <= 0)
        {
            var resolvedAlbumAudioId = ResolveAlbumAudioId(privileges);
            if (resolvedAlbumAudioId > 0)
                song.AlbumAudioId = resolvedAlbumAudioId;
        }

        var highestSupportedQualityRank = EnumerateSupportedQualities(privileges)
            .AsValueEnumerable().Select(AudioQuality.GetRank)
            .Where(rank => rank >= 0)
            .DefaultIfEmpty(-1)
            .Max();

        if (highestSupportedQualityRank < 0 || highestSupportedQualityRank >= requestedRank)
            return requestedQuality;

        var effectiveQuality = AudioQuality.Ordered[highestSupportedQualityRank];
        logger.LogInformation(
            "Playback quality downgraded for song {SongName} ({Hash}) from {RequestedQuality} to {EffectiveQuality}",
            song.Name,
            song.Hash,
            requestedQuality,
            effectiveQuality);

        return effectiveQuality;
    }

    private static long ResolveAlbumAudioId(IEnumerable<PrivilegeLiteData> privileges)
    {
        var stack = new Stack<PrivilegeLiteData>(privileges);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.AlbumAudioId > 0)
                return current.AlbumAudioId;

            if (current.RelateGoods.Count > 0)
            {
                foreach (var relateGood in current.RelateGoods)
                    stack.Push(relateGood);
            }
        }

        return 0;
    }

    private static IEnumerable<string> EnumerateSupportedQualities(IEnumerable<PrivilegeLiteData> privileges)
    {
        var stack = new Stack<PrivilegeLiteData>(privileges);
        var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.RelateGoods.Count > 0)
            {
                foreach (var relateGood in current.RelateGoods)
                    stack.Push(relateGood);
            }

            var normalizedQuality = AudioQuality.Normalize(current.Quality);
            if (!AudioQuality.IsKnown(normalizedQuality) || !yielded.Add(normalizedQuality))
                continue;

            yield return normalizedQuality;
        }
    }

    private static bool IsHttpUrl(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private string? ResolveJellyfinStreamUrl(string? cachedStreamUrl, string? source)
    {
        if (!string.IsNullOrWhiteSpace(cachedStreamUrl))
            return cachedStreamUrl;

        if (IsHttpUrl(source))
            return source;

        return string.IsNullOrWhiteSpace(source)
            ? null
            : jellyfinClient.BuildStreamUrlFromPseudoPath(source);
    }
}

public sealed record PlaybackSourceResult(
    bool Success,
    string? Source,
    bool IsLocal,
    PlaybackSourceFailureReason FailureReason,
    PlaybackSourceOrigin Origin)
{
    public static PlaybackSourceResult Local(string source) =>
        new(
            true,
            source,
            true,
            PlaybackSourceFailureReason.None,
            PlaybackSourceOrigin.LocalFile);

    public static PlaybackSourceResult Remote(string source, PlaybackSourceOrigin origin) =>
        new(true, source, false, PlaybackSourceFailureReason.None, origin);

    public static PlaybackSourceResult Failed(
        PlaybackSourceFailureReason reason,
        PlaybackSourceOrigin origin) =>
        new(false, null, false, reason, origin);
}

public enum PlaybackSourceFailureReason
{
    None,
    LoginRequired,
    Unavailable,
    EmptyUrl
}

public enum PlaybackSourceOrigin
{
    Unknown,
    LocalFile,
    Jellyfin,
    KugouUserCloud,
    KugouCatalog
}
