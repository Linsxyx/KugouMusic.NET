using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using SimpleAudio;
using KaMusic.Core.Contracts;

namespace KugouAvaloniaPlayer.Services;

public sealed class PlaybackAudioEffectsService(
    IPlaybackCoordinator playbackCoordinator,
    ILogger<PlaybackAudioEffectsService> logger)
{
    private readonly DualTrackAudioPlayer _player = playbackCoordinator.Player;
    private bool _isVolumeNormalizationEnabled;

    public void Initialize(bool volumeNormalizationEnabled)
    {
        _isVolumeNormalizationEnabled = volumeNormalizationEnabled;
        _player.SetVolumeNormalizationEnabled(volumeNormalizationEnabled);
    }

    public void ApplyCustomEQ(float[] gains)
    {
        _player.SetEQ(gains);
    }

    public void UpdateAudioEffects(string preset, bool surround)
    {
        var gains = preset == "自定义"
            ? SettingsManager.Settings.CustomEqGains
            : KugouAvaloniaPlayer.Models.EqualizerPresets.GetGains(preset);

        _player.ApplyProcessingProfile(
            _player.ProcessingProfile
                .WithEq(gains)
                .WithSurround(surround));
    }

    public async Task SetVolumeNormalizationEnabledAsync(SongItem? currentSong)
    {
        _isVolumeNormalizationEnabled = true;
        _player.SetVolumeNormalizationEnabled(true);
        await RefreshCurrentTrackNormalizationAsync(currentSong);
    }

    public void DisableVolumeNormalization()
    {
        _isVolumeNormalizationEnabled = false;
        _player.SetVolumeNormalizationEnabled(false);
        _player.SetActiveNormalizationGain(1.0f);
    }

    public bool IsVolumeNormalizationEnabled => _isVolumeNormalizationEnabled;

    public bool TryGetCachedNormalizationGain(string source, bool isLocal, out float gain)
    {
        gain = 1.0f;
        if (!_isVolumeNormalizationEnabled || string.IsNullOrWhiteSpace(source))
            return true;

        return TrackVolumeNormalizer.TryGetCachedGain(source, isLocal, out gain);
    }

    public async Task RefreshCurrentTrackNormalizationAsync(SongItem? currentSong)
    {
        var source = _player.ActiveSource;
        if (!_isVolumeNormalizationEnabled || _player.IsActiveLiveStream || currentSong == null || string.IsNullOrWhiteSpace(source))
            return;

        try
        {
            var gain = await ResolveNormalizationGainAsync(
                source,
                !string.IsNullOrWhiteSpace(currentSong.LocalFilePath) && LocalMediaAccess.Exists(currentSong.LocalFilePath),
                currentSong.DurationSeconds,
                CancellationToken.None);
            if (_isVolumeNormalizationEnabled && string.Equals(source, _player.ActiveSource, StringComparison.Ordinal))
                _player.SetActiveNormalizationGain(gain);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "刷新当前歌曲音量平衡失败");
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
            logger.LogDebug(ex, "估算歌曲音量补偿失败");
            return 1.0f;
        }
    }

}
