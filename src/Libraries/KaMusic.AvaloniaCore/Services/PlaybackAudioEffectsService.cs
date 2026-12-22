using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     Avalonia 音频效果适配壳：核心 EQ / 空间音频 / 音量平衡控制委托至 <see cref="PlaybackAudioEffectsController" />。
/// </summary>
public sealed class PlaybackAudioEffectsService(
    IPlaybackCoordinator playbackCoordinator,
    ILogger<PlaybackAudioEffectsService> logger)
{
    private readonly PlaybackAudioEffectsController _controller = new(playbackCoordinator);

    internal PlaybackAudioEffectsController Controller => _controller;

    public bool IsVolumeNormalizationEnabled => _controller.IsVolumeNormalizationEnabled;

    public void Initialize(bool volumeNormalizationEnabled)
    {
        _ = logger;
        _controller.Initialize(volumeNormalizationEnabled);
    }

    public void ApplyCustomEQ(float[] gains) => _controller.ApplyCustomEq(gains);

    public void UpdateAudioEffects(string preset, bool surround)
    {
        var gains = preset == "自定义"
            ? SettingsManager.Settings.CustomEqGains
            : EqualizerPresets.GetGains(preset);

        _controller.ApplyEqAndSurround(gains, surround);
    }

    public Task SetVolumeNormalizationEnabledAsync(SongItem? currentSong) =>
        _controller.EnableVolumeNormalizationAsync(currentSong?.ToTrack());

    public void DisableVolumeNormalization() => _controller.DisableVolumeNormalization();

    public bool TryGetCachedNormalizationGain(string source, bool isLocal, out float gain) =>
        _controller.TryGetCachedNormalizationGain(source, isLocal, out gain);

    public Task RefreshCurrentTrackNormalizationAsync(SongItem? currentSong) =>
        _controller.RefreshCurrentTrackNormalizationAsync(currentSong?.ToTrack());

    public Task<float> ResolveNormalizationGainAsync(
        string source,
        bool isLocal,
        double durationSeconds,
        CancellationToken cancellationToken) =>
        _controller.ResolveNormalizationGainAsync(source, isLocal, durationSeconds, cancellationToken);
}
