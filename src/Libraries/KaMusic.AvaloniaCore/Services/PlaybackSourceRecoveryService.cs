using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Services;

public interface IPlaybackSourceRecoveryService
{
    Task<PlaybackSourceResult> ResolveWithRecoveryAsync(
        SongItem song,
        string quality,
        CancellationToken cancellationToken);
}

/// <summary>
///     Avalonia 音源恢复适配壳：委托至零 UI 核心 <see cref="ITrackSourceRecoveryService" />，并按需回写 <see cref="SongItem.AlbumAudioId" />。
/// </summary>
public sealed class PlaybackSourceRecoveryService(ITrackSourceRecoveryService coreRecovery)
    : IPlaybackSourceRecoveryService
{
    public async Task<PlaybackSourceResult> ResolveWithRecoveryAsync(
        SongItem song,
        string quality,
        CancellationToken cancellationToken)
    {
        var result = await coreRecovery.ResolveWithRecoveryAsync(song.ToTrack(), quality, cancellationToken);
        if (result.ResolvedAlbumAudioId > 0 && song.AlbumAudioId <= 0)
            song.AlbumAudioId = result.ResolvedAlbumAudioId;
        return result;
    }
}
