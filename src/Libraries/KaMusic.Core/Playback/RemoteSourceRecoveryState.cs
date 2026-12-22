using KuGou.Net.Abstractions;

namespace KaMusic.Core.Playback;

/// <summary>
///     远程音源失效恢复状态机：追踪当前音轨来源、重试次数、防并发重入及临时降档音质策略。
/// </summary>
public sealed class RemoteSourceRecoveryState(int maxAttempts = RemoteSourceRecoveryState.DefaultMaxAttempts)
{
    public const int DefaultMaxAttempts = 2;

    private readonly int _maxAttempts = Math.Max(1, maxAttempts);
    private int _isRecovering;

    public bool IsActiveLocal { get; private set; }
    public string? ActiveSourceUrl { get; private set; }
    public string ActiveQuality { get; private set; } = string.Empty;
    public int Attempts { get; private set; }
    public double RecoveryBaselinePositionSeconds { get; private set; }
    public bool IsRecovering => Volatile.Read(ref _isRecovering) != 0;
    public bool HasReachedAttemptLimit => Attempts >= _maxAttempts;

    public void SetActiveTrack(bool isLocal, string? source, string quality, bool recovering = false)
    {
        IsActiveLocal = isLocal;
        ActiveSourceUrl = source;
        ActiveQuality = quality;
        if (!recovering)
            Attempts = 0;
    }

    public void ResetAttemptsIfProgressed(double positionSeconds)
    {
        if (Attempts > 0 && positionSeconds > RecoveryBaselinePositionSeconds + 2.0)
            Attempts = 0;
    }

    public bool TryBeginRecovery() => Interlocked.CompareExchange(ref _isRecovering, 1, 0) == 0;

    public void EndRecovery() => Interlocked.Exchange(ref _isRecovering, 0);

    public void RecordAttempt() => Attempts++;

    public void MarkRecoveryPosition(double positionSeconds) =>
        RecoveryBaselinePositionSeconds = positionSeconds;

    /// <summary>
    ///     按 <see cref="AudioQuality.Ordered" /> 升序生成恢复候选音质：优先原音质，失败则临时降一档，不改用户偏好。
    /// </summary>
    public string[] BuildQualityCandidates(string fallbackQuality)
    {
        var quality = string.IsNullOrWhiteSpace(ActiveQuality) ? fallbackQuality : ActiveQuality;
        var rank = AudioQuality.GetRank(quality);
        return rank > 0 ? [quality, AudioQuality.Ordered[rank - 1]] : [quality];
    }

    public static bool ShouldRejectCandidate(PlaybackSourceResult source, bool expired, string? originalUrl) =>
        !source.Success ||
        string.IsNullOrWhiteSpace(source.Source) ||
        (expired && string.Equals(originalUrl, source.Source, StringComparison.Ordinal));
}
