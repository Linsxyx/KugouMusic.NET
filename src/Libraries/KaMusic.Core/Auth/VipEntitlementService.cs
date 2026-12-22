using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZLinq;

namespace KaMusic.Core.Auth;

public interface IVipEntitlementService
{
    Task<VipEntitlementResult> TryEnsureDailyVipAsync(CancellationToken cancellationToken = default);
}

public sealed class VipEntitlementService(
    UserClient userClient,
    ILogger<VipEntitlementService>? logger = null)
    : IVipEntitlementService
{
    private readonly ILogger<VipEntitlementService> _logger = logger ?? NullLogger<VipEntitlementService>.Instance;

    public async Task<VipEntitlementResult> TryEnsureDailyVipAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VipReceiveHistoryResponse? history;
        try
        {
            history = await userClient.GetVipRecordAsync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning(ex, "查询 VIP 领取记录异常");
            return VipEntitlementResult.Failed(VipEntitlementFailureReason.HistoryUnavailable, null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (history is not { Status: 1 })
        {
            _logger.LogWarning("查询 VIP 领取记录失败: {ErrorCode}", history?.ErrorCode);
            return VipEntitlementResult.Failed(
                VipEntitlementFailureReason.HistoryUnavailable,
                history?.ErrorCode);
        }

        var today = DateTime.Now.ToString("yyyy-MM-dd");
        var todayRecord = history.Items.AsValueEnumerable().FirstOrDefault(item => item.Day == today);
        switch (todayRecord)
        {
            case null:
                return await ReceiveAndUpgradeAsync(cancellationToken);
            case { VipType: "tvip" }:
                return await UpgradeAsync(cancellationToken);
            default:
                _logger.LogInformation("今日 VIP 已领取");
                return VipEntitlementResult.SuccessResult;
        }
    }

    private async Task<VipEntitlementResult> ReceiveAndUpgradeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var receiveResult = await userClient.ReceiveOneDayVipAsync();
        cancellationToken.ThrowIfCancellationRequested();
        var receiveSucceeded = receiveResult is { Status: 1 };
        if (receiveSucceeded)
            _logger.LogInformation("VIP 领取成功");
        else
            _logger.LogWarning("VIP 领取失败: {ErrorCode}", receiveResult?.ErrorCode);

        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        var upgradeResult = await userClient.UpgradeVipRewardAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (upgradeResult is not { Status: 1 })
            _logger.LogWarning("VIP 升级失败: {ErrorCode}", upgradeResult?.ErrorCode);

        if (!receiveSucceeded)
            return VipEntitlementResult.Failed(
                VipEntitlementFailureReason.ReceiveFailed,
                receiveResult?.ErrorCode);

        return upgradeResult is { Status: 1 }
            ? VipEntitlementResult.SuccessResult
            : VipEntitlementResult.Failed(
                VipEntitlementFailureReason.UpgradeFailed,
                upgradeResult?.ErrorCode);
    }

    private async Task<VipEntitlementResult> UpgradeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await userClient.UpgradeVipRewardAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (result is { Status: 1 })
            return VipEntitlementResult.SuccessResult;

        _logger.LogWarning("VIP 升级失败: {ErrorCode}", result?.ErrorCode);
        return VipEntitlementResult.Failed(
            VipEntitlementFailureReason.UpgradeFailed,
            result?.ErrorCode);
    }
}

public sealed record VipEntitlementResult(
    bool Success,
    VipEntitlementFailureReason FailureReason,
    int? ErrorCode)
{
    public static VipEntitlementResult SuccessResult { get; } =
        new(true, VipEntitlementFailureReason.None, null);

    public static VipEntitlementResult Failed(
        VipEntitlementFailureReason reason,
        int? errorCode) =>
        new(false, reason, errorCode);
}

public enum VipEntitlementFailureReason
{
    None,
    HistoryUnavailable,
    ReceiveFailed,
    UpgradeFailed
}
