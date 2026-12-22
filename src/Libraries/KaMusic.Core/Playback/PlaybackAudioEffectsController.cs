using KaMusic.Core.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;

namespace KaMusic.Core.Playback;

/// <summary>
///     纯无 UI 音频处理与音量平衡控制器（零 SettingsManager / 零 SongItem 依赖）。
/// </summary>
public sealed class PlaybackAudioEffectsController(
    IPlaybackCoordinator playbackCoordinator,
    ILogger<PlaybackAudioEffectsController>? logger = null)
{
    private readonly DualTrackAudioPlayer _player = playbackCoordinator.Player;
    private readonly ILogger<PlaybackAudioEffectsController> _logger = logger ?? NullLogger<PlaybackAudioEffectsController>.Instance;
    private bool _isVolumeNormalizationEnabled;

    public bool IsVolumeNormalizationEnabled => _isVolumeNormalizationEnabled;

    public void Initialize(bool volumeNormalizationEnabled)
    {
        _isVolumeNormalizationEnabled = volumeNormalizationEnabled;
        _player.SetVolumeNormalizationEnabled(volumeNormalizationEnabled);
    }

    public void ApplyCustomEq(float[] gains) => _player.SetEQ(gains);

    public void ApplyEqAndSurround(float[] gains, bool surround)
    {
        _player.ApplyProcessingProfile(
            _player.ProcessingProfile
                .WithEq(gains)
                .WithSurround(surround));
    }

    public async Task EnableVolumeNormalizationAsync(Track? currentTrack)
    {
        _isVolumeNormalizationEnabled = true;
        _player.SetVolumeNormalizationEnabled(true);
        await RefreshCurrentTrackNormalizationAsync(currentTrack);
    }

    public void DisableVolumeNormalization()
    {
        _isVolumeNormalizationEnabled = false;
        _player.SetVolumeNormalizationEnabled(false);
        _player.SetActiveNormalizationGain(1.0f);
    }

    public bool TryGetCachedNormalizationGain(string source, bool isLocal, out float gain)
    {
        gain = 1.0f;
        if (!_isVolumeNormalizationEnabled || string.IsNullOrWhiteSpace(source))
            return true;

        return TrackVolumeNormalizer.TryGetCachedGain(source, isLocal, out gain);
    }

    public async Task RefreshCurrentTrackNormalizationAsync(Track? currentTrack)
    {
        var source = _player.ActiveSource;
        if (!_isVolumeNormalizationEnabled || _player.IsActiveLiveStream || currentTrack == null || string.IsNullOrWhiteSpace(source))
            return;

        try
        {
            var isLocal = !string.IsNullOrWhiteSpace(currentTrack.LocalFilePath) &&
                          LocalMediaAccess.Exists(currentTrack.LocalFilePath);
            var gain = await ResolveNormalizationGainAsync(
                source,
                isLocal,
                currentTrack.DurationSeconds,
                CancellationToken.None);
            if (_isVolumeNormalizationEnabled && string.Equals(source, _player.ActiveSource, StringComparison.Ordinal))
                _player.SetActiveNormalizationGain(gain);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "刷新当前歌曲音量平衡失败");
        }
    }

    public async Task<float> ResolveNormalizationGainAsync(
        string source,
        bool isLocal,
        double durationSeconds,
        CancellationToken cancellationToken)
    {
        if (!_isVolumeNormalizationEnabled || string.IsNullOrWhiteSpace(source) || (!isLocal && RemoteAudioCache.IsKnownLiveStream(source)))
            return 1.0f;

        try
        {
            return await TrackVolumeNormalizer.EstimateGainAsync(source, isLocal, durationSeconds, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "估算歌曲音量补偿失败");
            return 1.0f;
        }
    }
}
