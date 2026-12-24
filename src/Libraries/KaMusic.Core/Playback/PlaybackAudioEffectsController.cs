using KaMusic.Core.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;

namespace KaMusic.Core.Playback;

/// <summary>
///     音频效果（EQ / 空间音频）与音量平衡控制器。
/// </summary>
public sealed class PlaybackAudioEffectsController(
    IPlaybackCoordinator playbackCoordinator,
    ILogger<PlaybackAudioEffectsController>? logger = null)
{
    private readonly DualTrackAudioPlayer _player = playbackCoordinator.Player;
    private readonly ILogger<PlaybackAudioEffectsController> _logger = logger ?? NullLogger<PlaybackAudioEffectsController>.Instance;
    private readonly Lock _refreshGate = new();
    private CancellationTokenSource? _refreshCancellation;
    private int _refreshVersion;
    private bool _isVolumeNormalizationEnabled;

    public bool IsVolumeNormalizationEnabled => _isVolumeNormalizationEnabled;

    public void Initialize(bool volumeNormalizationEnabled)
    {
        _isVolumeNormalizationEnabled = volumeNormalizationEnabled;
        Interlocked.Increment(ref _refreshVersion);
        CancelRefreshCancellation();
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

    public Task EnableVolumeNormalizationAsync(Track? currentTrack)
    {
        _isVolumeNormalizationEnabled = true;
        _player.SetVolumeNormalizationEnabled(true);
        return RefreshCurrentTrackNormalizationAsync(currentTrack);
    }

    public void DisableVolumeNormalization()
    {
        _isVolumeNormalizationEnabled = false;
        Interlocked.Increment(ref _refreshVersion);
        CancelRefreshCancellation();
        _player.SetVolumeNormalizationEnabled(false);
    }

    public bool TryGetCachedNormalizationGain(string source, bool isLocal, out float gain)
    {
        gain = 1.0f;
        if (!_isVolumeNormalizationEnabled || string.IsNullOrWhiteSpace(source))
            return true;

        return TrackVolumeNormalizer.TryGetCachedGain(source, isLocal, out gain);
    }

    public Task RefreshCurrentTrackNormalizationAsync(Track? currentTrack)
    {
        var source = _player.ActiveSource;
        if (!_isVolumeNormalizationEnabled || _player.IsActiveLiveStream || currentTrack == null || string.IsNullOrWhiteSpace(source))
            return Task.CompletedTask;

        var isLocal = !string.IsNullOrWhiteSpace(currentTrack.LocalFilePath) &&
                      LocalMediaAccess.Exists(currentTrack.LocalFilePath);
        if (TryGetCachedNormalizationGain(source, isLocal, out var cachedGain))
        {
            _player.SetActiveNormalizationGain(cachedGain);
            return Task.CompletedTask;
        }

        var refreshVersion = Interlocked.Increment(ref _refreshVersion);
        var cts = ReplaceRefreshCancellation();
        var token = cts.Token;
        return RefreshCurrentTrackNormalizationCoreAsync(
            refreshVersion,
            source,
            isLocal,
            currentTrack.DurationSeconds,
            cts,
            token);
    }

    private async Task RefreshCurrentTrackNormalizationCoreAsync(
        int refreshVersion,
        string source,
        bool isLocal,
        double durationSeconds,
        CancellationTokenSource cts,
        CancellationToken cancellationToken)
    {
        try
        {
            var gain = await ResolveNormalizationGainAsync(
                source,
                isLocal,
                durationSeconds,
                cancellationToken);
            if (refreshVersion == Volatile.Read(ref _refreshVersion) &&
                !cancellationToken.IsCancellationRequested &&
                _isVolumeNormalizationEnabled &&
                string.Equals(source, _player.ActiveSource, StringComparison.Ordinal))
                _player.SetActiveNormalizationGain(gain);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "刷新当前歌曲音量平衡失败");
        }
        finally
        {
            ReleaseRefreshCancellation(cts);
        }
    }

    private CancellationTokenSource ReplaceRefreshCancellation()
    {
        CancellationTokenSource? previous;
        var next = new CancellationTokenSource();
        lock (_refreshGate)
        {
            previous = _refreshCancellation;
            _refreshCancellation = next;
        }

        CancelSafely(previous);
        return next;
    }

    private void CancelRefreshCancellation()
    {
        CancellationTokenSource? previous;
        lock (_refreshGate)
        {
            previous = _refreshCancellation;
            _refreshCancellation = null;
        }

        CancelSafely(previous);
    }

    private void ReleaseRefreshCancellation(CancellationTokenSource cts)
    {
        lock (_refreshGate)
        {
            if (ReferenceEquals(_refreshCancellation, cts))
                _refreshCancellation = null;
        }

        cts.Dispose();
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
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
