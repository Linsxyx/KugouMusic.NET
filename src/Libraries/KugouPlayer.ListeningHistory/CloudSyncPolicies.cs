using System.Diagnostics;

// 云端播放历史上传门控、CSCC 真实播放会话状态机与听歌等级时长同步状态机（纯逻辑、无网络依赖，便于全端复用与单测）。

namespace KugouPlayer.ListeningHistory;

/// <summary>
///     云端播放历史上传门控（对齐概念版起播即报语义）：
///     每次新起播（换歌 / 重新点播）仅允许触发一次上传，提交前即锁定标记，失败不自动重放。
/// </summary>
public sealed class CloudPlayHistoryUploadGate
{
    private readonly Lock _gate = new();
    private long _activeMixSongId;
    private bool _uploaded;

    /// <summary>每次新起播或停止时重置本次起播的上传标记。</summary>
    public void Reset(long mixSongId)
    {
        lock (_gate)
        {
            _activeMixSongId = mixSongId > 0 ? mixSongId : 0;
            _uploaded = false;
        }
    }

    /// <summary>
    ///     歌曲实际起播后立即获取本次起播的唯一上传资格；同一 occurrence 内重复调用（暂停恢复/音质切换）返回 false。
    /// </summary>
    public bool TryAcquireImmediateUpload(long mixSongId)
    {
        if (mixSongId <= 0)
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
///     CSCC 真实播放事件（start / end）会话协调器（对齐 EchoMusic listeningSession + listeningTime）：
///     <list type="bullet">
///         <item>所有 start/end 上报严格串行执行，相邻事件强制间隔至少 <see cref="EventMinGapSeconds" /> 秒以规避上游 1203 节流。</item>
///         <item>每次等待节流间隔前后都重新校验登录态与账号修订号，切号/登出立即作废旧事件。</item>
///         <item>与听歌等级（d_sec）同步完全解耦，失败不自动重放，避免重复记账。</item>
///     </list>
/// </summary>
public sealed class CsccListeningSessionCoordinator
{
    public const double EventMinGapSeconds = 3.0;
    public const string StateCompleted = "完整播放";
    public const string StateInterrupted = "中断播放";

    private readonly Func<string> _accountKeyProvider;
    private readonly Func<long, Task<bool>> _sendStartAsync;
    private readonly Func<long, long, string, Task<bool>> _sendEndAsync;
    private readonly Action<string, Exception?>? _onWarning;
    private readonly Func<double> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Lock _gate = new();

    private Segment? _segment;
    private Task _queue = Task.CompletedTask;
    private double _lastEventAt = double.NegativeInfinity;
    private bool _disposed;

    public CsccListeningSessionCoordinator(
        Func<string> accountKeyProvider,
        Func<long, Task<bool>> sendStartAsync,
        Func<long, long, string, Task<bool>> sendEndAsync,
        Action<string, Exception?>? onWarning = null,
        Func<double>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _accountKeyProvider = accountKeyProvider;
        _sendStartAsync = sendStartAsync;
        _sendEndAsync = sendEndAsync;
        _onWarning = onWarning;
        _clock = clock ?? (static () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _delayAsync = delayAsync ?? (static (delay, ct) => Task.Delay(delay, ct));
    }

    public bool HasActiveSegment
    {
        get
        {
            lock (_gate)
                return _segment is not null;
        }
    }

    /// <summary>开始播放一首在线曲目：若上一首尚未结算，先以「中断播放」结算，再排队发送新曲 start 事件。</summary>
    public Task BeginTrack(long mixSongId)
    {
        lock (_gate)
        {
            if (_disposed)
                return Task.CompletedTask;

            FlushLocked(StateInterrupted);

            var accountKey = _accountKeyProvider() ?? "";
            if (string.IsNullOrEmpty(accountKey) || mixSongId <= 0)
                return _queue;

            StartSegmentLocked(accountKey, mixSongId);
            return _queue;
        }
    }

    /// <summary>累加实听毫秒数；若当前尚未建立对应曲目的 CSCC 会话（如中途登录），自动补建并发送 start。</summary>
    public void RecordCreditedMs(long mixSongId, double deltaMs)
    {
        if (!double.IsFinite(deltaMs) || deltaMs <= 0 || mixSongId <= 0)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            var accountKey = _accountKeyProvider() ?? "";
            if (string.IsNullOrEmpty(accountKey))
            {
                FlushLocked(StateInterrupted);
                return;
            }

            if (_segment is not null &&
                (!string.Equals(_segment.AccountKey, accountKey, StringComparison.Ordinal) ||
                 _segment.MixSongId != mixSongId))
            {
                FlushLocked(StateInterrupted);
            }

            if (_segment is null)
                StartSegmentLocked(accountKey, mixSongId);

            _segment!.AccumulatedMs += deltaMs;
        }
    }

    /// <summary>结算当前 CSCC 播放段（自然播完传「完整播放」，切歌/停止/登出传「中断播放」）。</summary>
    public Task Flush(string state = StateInterrupted)
    {
        lock (_gate)
        {
            FlushLocked(state);
            return _queue;
        }
    }

    /// <summary>释放协调器，停止接收新事件并清空活动段。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _segment = null;
        }
    }

    private void StartSegmentLocked(string accountKey, long mixSongId)
    {
        var previous = _queue;
        var segment = new Segment(accountKey, mixSongId);
        var started = RunStartAfterAsync(previous, segment);
        segment.StartedTask = started;
        _queue = started.ContinueWith(static _ => { }, TaskScheduler.Default);
        _segment = segment;
    }

    private void FlushLocked(string state)
    {
        var completed = _segment;
        _segment = null;
        if (completed is null)
            return;

        var durationMs = Math.Max(0L, (long)Math.Floor(completed.AccumulatedMs));
        var resolvedState = string.IsNullOrWhiteSpace(state) ? StateInterrupted : state;
        var previous = _queue;
        _queue = RunEndAfterAsync(previous, completed, durationMs, resolvedState);
    }

    private async Task<bool> RunStartAfterAsync(Task previous, Segment segment)
    {
        await AwaitQuietlyAsync(previous).ConfigureAwait(false);
        if (!IsAccountActive(segment.AccountKey))
            return false;

        await WaitForEventGapAsync().ConfigureAwait(false);
        if (!IsAccountActive(segment.AccountKey))
            return false;

        MarkEventSent();
        try
        {
            var ok = await _sendStartAsync(segment.MixSongId).ConfigureAwait(false);
            segment.MarkStartCompleted(_clock());
            if (!ok)
                _onWarning?.Invoke($"CSCC start 事件被服务端拒绝 (mixSongId={segment.MixSongId})，不自动重放。", null);
            return ok;
        }
        catch (Exception ex)
        {
            segment.MarkStartCompleted(_clock());
            _onWarning?.Invoke($"CSCC start 事件上报异常 (mixSongId={segment.MixSongId})，不自动重放。", ex);
            return false;
        }
    }

    private async Task RunEndAfterAsync(Task previous, Segment completed, long durationMs, string state)
    {
        await AwaitQuietlyAsync(previous).ConfigureAwait(false);
        // 保持 start 先完成后再发 end，即便 start 失败也不丢弃已发生的实听时长。
        await AwaitQuietlyAsync(completed.StartedTask).ConfigureAwait(false);
        if (!IsAccountActive(completed.AccountKey))
            return;

        await WaitForEventGapAsync().ConfigureAwait(false);
        if (!IsAccountActive(completed.AccountKey))
            return;

        var endSentAt = MarkEventSent();
        var effectiveDurationMs = ClampDurationToSessionWindow(completed, durationMs, endSentAt);
        try
        {
            var ok = await _sendEndAsync(completed.MixSongId, effectiveDurationMs, state).ConfigureAwait(false);
            if (!ok)
                _onWarning?.Invoke($"CSCC end 事件被服务端拒绝 (mixSongId={completed.MixSongId}, durationMs={effectiveDurationMs}, state={state})，不自动重放。", null);
        }
        catch (Exception ex)
        {
            _onWarning?.Invoke($"CSCC end 事件上报异常 (mixSongId={completed.MixSongId}, durationMs={effectiveDurationMs}, state={state})，不自动重放。", ex);
        }
    }

    private static long ClampDurationToSessionWindow(Segment completed, long durationMs, double endSentAt)
    {
        if (durationMs <= 0 || !completed.TryGetStartCompletedAt(out var startCompletedAt))
            return Math.Max(0L, durationMs);

        var elapsedSeconds = endSentAt - startCompletedAt;
        if (!double.IsFinite(elapsedSeconds))
            return Math.Max(0L, durationMs);

        var maxElapsedMs = Math.Max(0L, (long)Math.Floor(elapsedSeconds * 1000.0 + 1e-6));
        return Math.Min(durationMs, maxElapsedMs);
    }

    private async Task WaitForEventGapAsync()
    {
        double waitSeconds;
        lock (_gate)
        {
            if (_disposed)
                return;
            var elapsed = _clock() - _lastEventAt;
            waitSeconds = EventMinGapSeconds - elapsed;
        }

        if (waitSeconds > 0 && double.IsFinite(waitSeconds))
        {
            try
            {
                await _delayAsync(TimeSpan.FromSeconds(waitSeconds), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 延迟被外部取消时直接返回，由外层状态检查决定是否继续。
            }
        }
    }

    private double MarkEventSent()
    {
        lock (_gate)
        {
            var now = _clock();
            _lastEventAt = now;
            return now;
        }
    }

    private bool IsAccountActive(string accountKey)
    {
        if (string.IsNullOrEmpty(accountKey))
            return false;

        lock (_gate)
        {
            if (_disposed)
                return false;
        }

        return string.Equals(_accountKeyProvider() ?? "", accountKey, StringComparison.Ordinal);
    }

    private static async Task AwaitQuietlyAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // 单步异常已在各自步骤记录，不阻塞后续队列。
        }
    }

    private sealed class Segment(string accountKey, long mixSongId)
    {
        private double _startCompletedAt = double.NaN;

        public string AccountKey { get; } = accountKey;
        public long MixSongId { get; } = mixSongId;
        public Task<bool> StartedTask { get; set; } = Task.FromResult(false);
        public double AccumulatedMs { get; set; }

        public void MarkStartCompleted(double timestamp) =>
            Volatile.Write(ref _startCompletedAt, timestamp);

        public bool TryGetStartCompletedAt(out double timestamp)
        {
            timestamp = Volatile.Read(ref _startCompletedAt);
            return double.IsFinite(timestamp);
        }
    }
}

/// <summary>
///     听歌等级时长同步状态机：
///     <list type="bullet">
///         <item>复用实听毫秒数，每满 60 秒按固定 60 秒整数上报，避免零碎或重复入账。</item>
///         <item>维护单调递增的本地账本 <see cref="GradeLedgerSeconds" />，防止服务端结算延迟（约 15 分钟批次）导致旧值覆盖新值。</item>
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

                // 服务端按批次延迟结算：以单调递增的本地账本为准，仅当服务端已确认值超过账本时才抬高（只升不降）。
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
