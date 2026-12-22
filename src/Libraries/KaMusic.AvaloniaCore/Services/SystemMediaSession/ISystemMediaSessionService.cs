using System;
using System.Threading;
using System.Threading.Tasks;
using KugouAvaloniaPlayer.ViewModels;
using KaMusic.Core.Playback;

namespace KugouAvaloniaPlayer.Services.SystemMediaSession;

public enum SystemAudioEvent
{
    RouteDisconnected,
    AudioFocusLost,
    AudioFocusLostTransient,
    AudioFocusGained,
    SystemMediaPlayRequested
}

public interface ISystemMediaSessionService : IDisposable
{
    bool IsSupported { get; }
    void Initialize(object? platformHost, PlayerViewModel playerViewModel);
    Task<bool> PrepareForPlaybackAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    bool TryPrepareForPlaybackSync() => true;
    void SetAudioEventHandler(Action<SystemAudioEvent>? handler) { }
    void SetPauseReason(PlaybackPauseReason reason) { }
    Task UpdateSongAsync(SongItem? song);
    void UpdateFavoriteState(bool isLiked) { }
    void UpdatePlaybackState(bool isPlaying);
    void UpdateTimeline(double positionSeconds, double durationSeconds);
    void Shutdown();
}
