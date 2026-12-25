using System;
using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     将适配层类别的 <see cref="ILogger" /> 转发至核心领域服务所需的泛型 <see cref="ILogger{TCategoryName}" />，
///     避免构造兼容重载丢弃注入的日志实例。
/// </summary>
internal sealed class LoggerForwarder<TCategory>(ILogger? inner) : ILogger<TCategory>
{
    private readonly ILogger _inner = inner ?? NullLogger.Instance;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        _inner.Log(logLevel, eventId, state, exception, formatter);
}

/// <summary>
///     Avalonia 音频效果适配壳：核心 EQ / 空间音频 / 音量平衡控制委托至 <see cref="PlaybackAudioEffectsController" />。
/// </summary>
public sealed class PlaybackAudioEffectsService(
    IPlaybackCoordinator playbackCoordinator,
    ILogger<PlaybackAudioEffectsService> logger)
{
    private readonly PlaybackAudioEffectsController _controller = new(
        playbackCoordinator,
        new LoggerForwarder<PlaybackAudioEffectsController>(logger));

    internal PlaybackAudioEffectsController Controller => _controller;

    public bool IsVolumeNormalizationEnabled => _controller.IsVolumeNormalizationEnabled;

    public void Initialize(bool volumeNormalizationEnabled) =>
        _controller.Initialize(volumeNormalizationEnabled);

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
