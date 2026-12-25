using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core.Library;
using KaMusic.Core.Playback;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services;

public interface IPlaybackSourceResolver
{
    Task<PlaybackSourceResult> ResolveAsync(SongItem song, string quality, CancellationToken cancellationToken);
}

/// <summary>
///     Avalonia 音源解析适配壳：委托至 <see cref="ITrackSourceResolver" />，并按需回写 <see cref="SongItem.AlbumAudioId" />。
/// </summary>
public sealed class PlaybackSourceResolver(ITrackSourceResolver coreResolver) : IPlaybackSourceResolver
{
    internal PlaybackSourceResolver(
        SongClient songClient,
        UserClient userClient,
        KgSessionManager sessionManager,
        IJellyfinClient jellyfinClient,
        ILogger<PlaybackSourceResolver> logger)
        : this(new TrackSourceResolver(
            songClient,
            userClient,
            sessionManager,
            jellyfinClient,
            new LoggerForwarder<TrackSourceResolver>(logger)))
    {
    }

    public async Task<PlaybackSourceResult> ResolveAsync(
        SongItem song,
        string quality,
        CancellationToken cancellationToken)
    {
        var result = await coreResolver.ResolveAsync(song.ToTrack(), quality, cancellationToken);
        if (result.ResolvedAlbumAudioId > 0 && song.AlbumAudioId <= 0)
            song.AlbumAudioId = result.ResolvedAlbumAudioId;
        return result;
    }
}
