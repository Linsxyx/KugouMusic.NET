using System.Diagnostics;

// 云端播放历史上传阈值与听歌等级时长同步状态机（纯逻辑、无网络依赖，便于两端复用与单测）。

namespace KugouPlayer.ListeningHistory;

/// <summary>
///     云端播放历史上传门控：每首歌单次播放达到「至少 15 秒且过半（短歌播完）」后仅触发一次上传。
/// </summary>
public sealed class CloudPlayHistoryUploadGate
{
    public const double MinUploadSeconds = 15.0;
    public const double ProgressRatio = 0.5;

    private readonly Lock _gate = new();
    private long _activeMixSongId;
    private bool _uploaded;

    /// <summary>切歌时重置当前曲目的上传状态。</summary>
    public void Reset(long mixSongId)
    {
        lock (_gate)
        {
            _activeMixSongId = mixSongId > 0 ? mixSongId : 0;
            _uploaded = false;
        }
    }

    /// <summary>计算歌曲需要播放达到的门槛秒数。</summary>
    public static double RequiredSeconds(double durationSeconds)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
            return MinUploadSeconds;

        return Math.Min(Math.Max(durationSeconds * ProgressRatio, MinUploadSeconds), durationSeconds);
    }

    /// <summary>达到门槛且当前播放会话尚未上传时返回 true，并立即标记已提交以防重复。</summary>
    public bool TryAcquireUpload(long mixSongId, double positionSeconds, double durationSeconds)
    {
        if (mixSongId <= 0 || !double.IsFinite(positionSeconds) || positionSeconds < 0)
            return false;

        if (positionSeconds < RequiredSeconds(durationSeconds))
            return false;

        lock (_gate)
        {
            if (_activeMixSongId != mixSongId || _uploaded)
                return false;

            _uploaded = true;
            return true;
        }
    }
}

/// <summary>
///     听歌等级时长同步状态机：
///     <list type="bullet">
///         <item>复用实听毫秒数，每满 60 秒按固定 60 秒整数上报，避免零碎或重复入账。</item>
///         <item>维护单调递增的本地账本 <see cref="GradeLedgerSeconds" />，防止服务端结算延迟导致旧值覆盖新值。</item>
///         <item>服务端明确拒绝时保留待上报时长等待下轮重试；网络超时/不确定时直接冲减防双计。</item>
///     </list>
/// </summary>
public sealed class CloudGradeSyncCoordinator
{
    public const int SyncDiffSeconds = 60;
    public const double SyncIntervalSeconds = 60.0;

    private readonly Func<string> _accountKeyProvider;
    private readonly Func<Task<long?>> _fetchServerTotalSecondsAsync;
    private readonly Func<long, int, Task<bool>> _reportProgressAsync;
    private readonly Action<long>? _onLedgerUpdated;
    private readonly Action<string, Exception?>? _onWarning;
    private readonly Func<double> _clock;
    private readonly Lock _gate = new();

    private string _accountKey = "";
    private double _pendingMs;
    private long _gradeLedger;
    private double _lastSyncAttemptAt;
    private bool _syncing;

    public CloudGradeSyncCoordinator(
        Func<string> accountKeyProvider,
        Func<Task<long?>> fetchServerTotalSecondsAsync,
        Func<long, int, Task<bool>> reportProgressAsync,
        Action<long>? onLedgerUpdated = null,
        Action<string, Exception?>? onWarning = null,
        Func<double>? clock = null)
    {
        _accountKeyProvider = accountKeyProvider;
        _fetchServerTotalSecondsAsync = fetchServerTotalSecondsAsync;
        _reportProgressAsync = reportProgressAsync;
        _onLedgerUpdated = onLedgerUpdated;
        _onWarning = onWarning;
        _clock = clock ?? (static () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _lastSyncAttemptAt = double.NegativeInfinity;
    }

    public double PendingMilliseconds
    {
        get
        {
            lock (_gate)
                return _pendingMs;
        }
    }

    public long GradeLedgerSeconds
    {
        get
        {
            lock (_gate)
                return _gradeLedger;
        }
    }

    /// <summary>累加有效实听毫秒数；满足 60 秒窗口且账号有效时触发一次后台同步。</summary>
    public Task<bool>? RecordCreditedMs(double deltaMs)
    {
        if (!double.IsFinite(deltaMs) || deltaMs <= 0)
            return null;

        string accountKey;
        lock (_gate)
        {
            accountKey = SyncAccountLocked();
            if (string.IsNullOrEmpty(accountKey))
                return null;

            _pendingMs += deltaMs;
            var now = _clock();
            if (_syncing || _pendingMs < SyncDiffSeconds * 1000.0 || now - _lastSyncAttemptAt < SyncIntervalSeconds)
                return null;

            _syncing = true;
            _lastSyncAttemptAt = now;
        }

        return ExecuteSyncAsync(accountKey);
    }

    /// <summary>外部查询到服务端最新累计秒数时对齐账本（只升不降）。</summary>
    public void AlignLedgerFromServer(string accountKey, long serverTotalSeconds)
    {
        if (string.IsNullOrEmpty(accountKey) || serverTotalSeconds < 0)
            return;

        lock (_gate)
        {
            var current = SyncAccountLocked();
            if (!string.Equals(current, accountKey, StringComparison.Ordinal))
                return;

            if (serverTotalSeconds > _gradeLedger)
                _gradeLedger = serverTotalSeconds;
        }
    }

    /// <summary>登出或切换账号时立即清空未上报时长与本地账本。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _accountKey = "";
            _pendingMs = 0;
            _gradeLedger = 0;
            _lastSyncAttemptAt = double.NegativeInfinity;
        }
    }

    private string SyncAccountLocked()
    {
        var current = _accountKeyProvider() ?? "";
        if (!string.Equals(_accountKey, current, StringComparison.Ordinal))
        {
            _accountKey = current;
            _pendingMs = 0;
            _gradeLedger = 0;
            _lastSyncAttemptAt = double.NegativeInfinity;
        }

        return current;
    }

    private async Task<bool> ExecuteSyncAsync(string accountKey)
    {
        try
        {
            long? latest;
            try
            {
                latest = await _fetchServerTotalSecondsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 基线查询失败时尚未发生 POST，跳过本轮且保留 pending。
                _onWarning?.Invoke("查询听歌等级基线失败，下个周期重试。", ex);
                return false;
            }

            if (latest is null or < 0)
            {
                _onWarning?.Invoke("听歌等级基线无效，下个周期重试。", null);
                return false;
            }

            long baseline;
            lock (_gate)
            {
                if (!string.Equals(SyncAccountLocked(), accountKey, StringComparison.Ordinal))
                    return false;

                // 服务端结算有延迟：仅当服务端值大于本地账本时抬高基线，绝不回退。
                if (latest.Value > _gradeLedger)
                    _gradeLedger = latest.Value;

                baseline = _gradeLedger;
            }

            bool accepted;
            try
            {
                accepted = await _reportProgressAsync(baseline, SyncDiffSeconds).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 网络超时/异常时服务端可能已入账：直接冲减防重复计入，不重试。
                lock (_gate)
                {
                    if (string.Equals(SyncAccountLocked(), accountKey, StringComparison.Ordinal))
                        _pendingMs = Math.Max(0, _pendingMs - SyncDiffSeconds * 1000.0);
                }

                _onWarning?.Invoke("上报听歌等级时长网络状态不确定，已放弃本轮窗口以避免重复记账。", ex);
                return false;
            }

            if (!accepted)
            {
                // 上游明确拒绝（未入账）：保留 pending 等待下个 60 秒窗口重试。
                _onWarning?.Invoke($"听歌等级时长上报被服务端拒绝 (d_sec={baseline}, diff_sec={SyncDiffSeconds})，下个周期重试。", null);
                return false;
            }

            long updatedLedger;
            lock (_gate)
            {
                if (!string.Equals(SyncAccountLocked(), accountKey, StringComparison.Ordinal))
                    return false;

                _gradeLedger = Math.Max(_gradeLedger, baseline) + SyncDiffSeconds;
                _pendingMs = Math.Max(0, _pendingMs - SyncDiffSeconds * 1000.0);
                updatedLedger = _gradeLedger;
            }

            _onLedgerUpdated?.Invoke(updatedLedger);
            return true;
        }
        finally
        {
            lock (_gate)
                _syncing = false;
        }
    }
}
