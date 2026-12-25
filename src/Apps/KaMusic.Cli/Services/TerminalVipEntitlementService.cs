using KaMusic.Core.Auth;

namespace KaMusic.Cli.Services;

internal enum TerminalVipFailureReason
{
    None,
    HistoryUnavailable,
    ReceiveFailed,
    UpgradeFailed
}

internal readonly record struct TerminalVipEntitlementResult(
    bool Success,
    TerminalVipFailureReason FailureReason,
    int? ErrorCode,
    string Summary)
{
    public static TerminalVipEntitlementResult Ok(string summary) =>
        new(true, TerminalVipFailureReason.None, null, summary);

    public static TerminalVipEntitlementResult Failed(
        TerminalVipFailureReason reason,
        int? errorCode,
        string summary) =>
        new(false, reason, errorCode, summary);
}

/// <summary>
///     终端版 VIP 权益与播放账号恢复适配壳：每日 VIP 领取与升级委托至 <see cref="IVipEntitlementService" />。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
internal sealed class TerminalVipEntitlementService(TerminalKugouClients clients)
{
    private static readonly TimeSpan RecoveryCooldown = TimeSpan.FromMinutes(1);
    private readonly IVipEntitlementService _coreVip = clients.Runtime.VipEntitlement;
    private readonly SemaphoreSlim _recoveryLock = new(1, 1);
    private DateTimeOffset _lastRecoveryAttemptUtc = DateTimeOffset.MinValue;
    private bool _lastRecoverySucceeded;

    public async Task<TerminalVipEntitlementResult> TryEnsureDailyVipAsync(CancellationToken cancellationToken = default)
    {
        if (!clients.User.IsLoggedIn())
            return TerminalVipEntitlementResult.Failed(TerminalVipFailureReason.HistoryUnavailable, null, "未登录");

        var result = await _coreVip.TryEnsureDailyVipAsync(cancellationToken).ConfigureAwait(false);
        if (result.Success)
            return TerminalVipEntitlementResult.Ok("今日 VIP 已就绪");

        return result.FailureReason switch
        {
            VipEntitlementFailureReason.ReceiveFailed => TerminalVipEntitlementResult.Failed(
                TerminalVipFailureReason.ReceiveFailed,
                result.ErrorCode,
                $"领取每日 VIP 失败 ({result.ErrorCode})"),
            VipEntitlementFailureReason.UpgradeFailed => TerminalVipEntitlementResult.Failed(
                TerminalVipFailureReason.UpgradeFailed,
                result.ErrorCode,
                $"VIP 升级失败 ({result.ErrorCode})"),
            _ => TerminalVipEntitlementResult.Failed(
                TerminalVipFailureReason.HistoryUnavailable,
                result.ErrorCode,
                result.ErrorCode.HasValue ? $"查询 VIP 记录失败 ({result.ErrorCode})" : "查询 VIP 领取记录异常")
        };
    }

    public async Task<bool> TryRecoverPlaybackAccountAsync(CancellationToken cancellationToken = default)
    {
        var session = clients.SessionManager.Session;
        if (string.IsNullOrWhiteSpace(session.Token) || session.UserId == "0")
            return false;

        await _recoveryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _lastRecoveryAttemptUtc < RecoveryCooldown)
                return _lastRecoverySucceeded;

            _lastRecoveryAttemptUtc = now;
            _lastRecoverySucceeded = false;

            try
            {
                var refresh = await clients.Login.RefreshSessionAsync().ConfigureAwait(false);
                if (refresh is not { Status: 1 })
                    return false;

                try
                {
                    await _coreVip.TryEnsureDailyVipAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // VIP 补领失败不阻断重试播放源。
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
            catch
            {
                return false;
            }
        }
        finally
        {
            _recoveryLock.Release();
        }
    }
}
