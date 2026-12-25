using KaMusic.Core.Auth;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.Playback;

public interface ITrackSourceRecoveryService
{
    Task<PlaybackSourceResult> ResolveWithRecoveryAsync(
        Track track,
        string quality,
        CancellationToken cancellationToken);
}

/// <summary>
///     播放音源解析与账号/VIP 自动恢复服务（带可注入时钟与 1 分钟冷却期）。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
public sealed class TrackSourceRecoveryService(
    ITrackSourceResolver sourceResolver,
    KgSessionManager sessionManager,
    LoginClient loginClient,
    IVipEntitlementService vipEntitlementService,
    ILogger<TrackSourceRecoveryService>? logger = null,
    Func<DateTimeOffset>? utcNow = null)
    : ITrackSourceRecoveryService
{
    private static readonly TimeSpan RecoveryCooldown = TimeSpan.FromMinutes(1);
    private readonly ILogger<TrackSourceRecoveryService> _logger = logger ?? NullLogger<TrackSourceRecoveryService>.Instance;
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    private readonly SemaphoreSlim _recoveryLock = new(1, 1);
    private DateTimeOffset _lastRecoveryAttemptUtc = DateTimeOffset.MinValue;
    private bool _lastRecoverySucceeded;

    public async Task<PlaybackSourceResult> ResolveWithRecoveryAsync(
        Track track,
        string quality,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(track);

        var initialResult = await ResolveSafelyAsync(track, quality, cancellationToken);
        if (initialResult.Success || !CanAttemptRecovery(initialResult))
            return initialResult;

        var recoverySucceeded = await TryRecoverAccountAsync(initialResult.Origin, cancellationToken);
        if (!recoverySucceeded)
            return initialResult;

        _logger.LogInformation(
            "账号状态恢复完成，重试播放源解析: {SongName}, Origin={Origin}",
            track.Name,
            initialResult.Origin);
        return await ResolveSafelyAsync(track, quality, cancellationToken);
    }

    private async Task<PlaybackSourceResult> ResolveSafelyAsync(
        Track track,
        string quality,
        CancellationToken cancellationToken)
    {
        try
        {
            return await sourceResolver.ResolveAsync(track, quality, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var origin = GetExpectedOrigin(track);
            _logger.LogWarning(
                ex,
                "播放源解析抛出异常: {SongName}, Origin={Origin}",
                track.Name,
                origin);
            return PlaybackSourceResult.Failed(PlaybackSourceFailureReason.Unavailable, origin);
        }
    }

    private static PlaybackSourceOrigin GetExpectedOrigin(Track track)
    {
        if (string.Equals(
                track.LocalSourceType,
                LocalMusicLibraryService.SourceTypeJellyfin,
                StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(track.LocalFilePath) &&
             track.LocalFilePath.StartsWith("jellyfin://", StringComparison.OrdinalIgnoreCase)))
        {
            return PlaybackSourceOrigin.Jellyfin;
        }

        return track.PlaybackSource == TrackPlaybackSource.UserCloud
            ? PlaybackSourceOrigin.KugouUserCloud
            : PlaybackSourceOrigin.KugouCatalog;
    }

    private bool CanAttemptRecovery(PlaybackSourceResult result)
    {
        if (result.Origin is not (PlaybackSourceOrigin.KugouCatalog or PlaybackSourceOrigin.KugouUserCloud))
            return false;

        var session = sessionManager.Session;
        return !string.IsNullOrWhiteSpace(session.Token) && session.UserId != "0";
    }

    private async Task<bool> TryRecoverAccountAsync(
        PlaybackSourceOrigin origin,
        CancellationToken cancellationToken)
    {
        await _recoveryLock.WaitAsync(cancellationToken);
        try
        {
            var now = _utcNow();
            if (now - _lastRecoveryAttemptUtc < RecoveryCooldown)
            {
                _logger.LogDebug(
                    "账号恢复仍在冷却期内，复用上次结果: Success={Success}",
                    _lastRecoverySucceeded);
                return _lastRecoverySucceeded;
            }

            _lastRecoveryAttemptUtc = now;
            _lastRecoverySucceeded = false;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var refreshResult = await loginClient.RefreshSessionAsync();
                cancellationToken.ThrowIfCancellationRequested();
                if (refreshResult is not { Status: 1 })
                {
                    _logger.LogWarning(
                        "播放源恢复时刷新 Session 失败: {ErrorCode}",
                        refreshResult.ErrorCode);
                    return false;
                }

                if (origin == PlaybackSourceOrigin.KugouCatalog)
                {
                    try
                    {
                        var vipResult = await vipEntitlementService.TryEnsureDailyVipAsync(cancellationToken);
                        if (!vipResult.Success)
                        {
                            _logger.LogWarning(
                                "播放源恢复时更新 VIP 权益未完全成功: Reason={Reason}, ErrorCode={ErrorCode}",
                                vipResult.FailureReason,
                                vipResult.ErrorCode);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "播放源恢复时更新 VIP 权益失败，继续重试播放源");
                    }
                }

                _lastRecoverySucceeded = true;
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _lastRecoveryAttemptUtc = DateTimeOffset.MinValue;
                _lastRecoverySucceeded = false;
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "播放源账号恢复失败");
                return false;
            }
        }
        finally
        {
            _recoveryLock.Release();
        }
    }
}
