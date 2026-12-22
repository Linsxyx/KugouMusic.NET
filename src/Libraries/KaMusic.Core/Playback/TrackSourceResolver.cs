using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KuGou.Net.Abstractions;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZLinq;

namespace KaMusic.Core.Playback;

public interface ITrackSourceResolver
{
    Task<PlaybackSourceResult> ResolveAsync(Track track, string quality, CancellationToken cancellationToken);
}

/// <summary>
///     纯无 UI 播放音源解析器：统一处理 Jellyfin、本地文件、酷狗云盘与在线曲库（含音质降级与 AlbumAudioId 解析）。
/// </summary>
public sealed class TrackSourceResolver(
    SongClient songClient,
    UserClient userClient,
    KgSessionManager sessionManager,
    IJellyfinClient jellyfinClient,
    ILogger<TrackSourceResolver>? logger = null)
    : ITrackSourceResolver
{
    private readonly ILogger<TrackSourceResolver> _logger = logger ?? NullLogger<TrackSourceResolver>.Instance;

    public async Task<PlaybackSourceResult> ResolveAsync(
        Track track,
        string quality,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(track);

        var localFilePath = track.LocalFilePath;
        if (string.Equals(track.LocalSourceType, LocalMusicLibraryService.SourceTypeJellyfin, StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(localFilePath) &&
             localFilePath.StartsWith("jellyfin://", StringComparison.OrdinalIgnoreCase)))
        {
            var streamUrl = ResolveJellyfinStreamUrl(track.RemoteUrl, localFilePath);
            return string.IsNullOrWhiteSpace(streamUrl)
                ? PlaybackSourceResult.Failed(
                    PlaybackSourceFailureReason.Unavailable,
                    PlaybackSourceOrigin.Jellyfin)
                : PlaybackSourceResult.Remote(streamUrl, PlaybackSourceOrigin.Jellyfin);
        }

        if (!string.IsNullOrWhiteSpace(localFilePath) && LocalMediaAccess.Exists(localFilePath))
            return PlaybackSourceResult.Local(localFilePath);

        var sourceOrigin = track.PlaybackSource == TrackPlaybackSource.UserCloud
            ? PlaybackSourceOrigin.KugouUserCloud
            : PlaybackSourceOrigin.KugouCatalog;

        if (string.IsNullOrEmpty(sessionManager.Session.Token) || sessionManager.Session.UserId == "0")
            return PlaybackSourceResult.Failed(PlaybackSourceFailureReason.LoginRequired, sourceOrigin);

        if (track.PlaybackSource == TrackPlaybackSource.UserCloud)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cloudData = await userClient.GetCloudUrlAsync(
                track.Hash,
                track.AlbumAudioId > 0 ? track.AlbumAudioId.ToString() : null,
                track.AudioId > 0 ? track.AudioId.ToString() : null,
                track.Name);
            cancellationToken.ThrowIfCancellationRequested();

            if (cloudData == null || cloudData.Status != 1 || string.IsNullOrWhiteSpace(cloudData.Url))
                return PlaybackSourceResult.Failed(
                    PlaybackSourceFailureReason.Unavailable,
                    PlaybackSourceOrigin.KugouUserCloud);

            return PlaybackSourceResult.Remote(cloudData.Url, PlaybackSourceOrigin.KugouUserCloud);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var (effectiveQuality, resolvedAlbumAudioId) = await ResolvePlaybackQualityAsync(track, quality, cancellationToken);
        var playData = await songClient.GetPlayInfoAsync(track.Hash, effectiveQuality, track.AlbumId);
        cancellationToken.ThrowIfCancellationRequested();

        if (playData == null || playData.Status != 1)
            return PlaybackSourceResult.Failed(
                PlaybackSourceFailureReason.Unavailable,
                PlaybackSourceOrigin.KugouCatalog,
                resolvedAlbumAudioId);

        var url = playData.Urls?.AsValueEnumerable().FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        return string.IsNullOrWhiteSpace(url)
            ? PlaybackSourceResult.Failed(
                PlaybackSourceFailureReason.EmptyUrl,
                PlaybackSourceOrigin.KugouCatalog,
                resolvedAlbumAudioId)
            : PlaybackSourceResult.Remote(url, PlaybackSourceOrigin.KugouCatalog, resolvedAlbumAudioId);
    }

    private async Task<(string EffectiveQuality, long ResolvedAlbumAudioId)> ResolvePlaybackQualityAsync(
        Track track,
        string requestedQuality,
        CancellationToken cancellationToken)
    {
        var requestedRank = AudioQuality.GetRank(requestedQuality);
        if (requestedRank < 0 || string.IsNullOrWhiteSpace(track.Hash))
            return (requestedQuality, 0);

        var privileges = await songClient.GetPrivilegeLiteAsync(track.Hash, track.AlbumId);
        cancellationToken.ThrowIfCancellationRequested();
        if (privileges == null || privileges.Count == 0)
            return (requestedQuality, 0);

        var resolvedAlbumAudioId = track.AlbumAudioId <= 0 ? ResolveAlbumAudioId(privileges) : 0;

        var highestSupportedQualityRank = EnumerateSupportedQualities(privileges)
            .AsValueEnumerable().Select(AudioQuality.GetRank)
            .Where(rank => rank >= 0)
            .DefaultIfEmpty(-1)
            .Max();

        if (highestSupportedQualityRank < 0 || highestSupportedQualityRank >= requestedRank)
            return (requestedQuality, resolvedAlbumAudioId);

        var effectiveQuality = AudioQuality.Ordered[highestSupportedQualityRank];
        _logger.LogInformation(
            "Playback quality downgraded for song {SongName} ({Hash}) from {RequestedQuality} to {EffectiveQuality}",
            track.Name,
            track.Hash,
            requestedQuality,
            effectiveQuality);

        return (effectiveQuality, resolvedAlbumAudioId);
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

    private static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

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
    PlaybackSourceOrigin Origin,
    long ResolvedAlbumAudioId = 0)
{
    public static PlaybackSourceResult Local(string source) =>
        new(
            true,
            source,
            true,
            PlaybackSourceFailureReason.None,
            PlaybackSourceOrigin.LocalFile);

    public static PlaybackSourceResult Remote(
        string source,
        PlaybackSourceOrigin origin,
        long resolvedAlbumAudioId = 0) =>
        new(true, source, false, PlaybackSourceFailureReason.None, origin, resolvedAlbumAudioId);

    public static PlaybackSourceResult Failed(
        PlaybackSourceFailureReason reason,
        PlaybackSourceOrigin origin,
        long resolvedAlbumAudioId = 0) =>
        new(false, null, false, reason, origin, resolvedAlbumAudioId);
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
