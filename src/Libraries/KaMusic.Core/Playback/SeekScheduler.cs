using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.Playback;

/// <summary>
///     串行最新值合并 Seek 调度器：快速拖动进度条时仅执行最新目标，且自动丢弃切歌前的过期 Seek 请求。
/// </summary>
public sealed class SeekScheduler(
    Action<TimeSpan> applySeek,
    Func<int> getCurrentPlayVersion,
    ILogger? logger = null)
{
    private readonly Lock _gate = new();
    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private TimeSpan? _pendingTarget;
    private int _pendingPlayVersion;
    private long _sequence;
    private bool _isWorkerRunning;
    private int _disposed;

    public bool HasPending
    {
        get
        {
            lock (_gate)
                return _isWorkerRunning || _pendingTarget.HasValue;
        }
    }

    public bool TryGetPendingTarget(int expectedPlayVersion, out TimeSpan target)
    {
        lock (_gate)
        {
            if (_pendingTarget.HasValue && _pendingPlayVersion == expectedPlayVersion)
            {
                target = _pendingTarget.Value;
                return true;
            }
        }

        target = default;
        return false;
    }

    public void Schedule(TimeSpan target)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var playVersion = getCurrentPlayVersion();
        var shouldStartWorker = false;
        lock (_gate)
        {
            _pendingTarget = target;
            _pendingPlayVersion = playVersion;
            _sequence++;
            if (!_isWorkerRunning)
            {
                _isWorkerRunning = true;
                shouldStartWorker = true;
            }
        }

        if (shouldStartWorker)
            _ = Task.Run(ProcessPendingSeeks);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _sequence++;
            _pendingTarget = null;
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        Clear();
    }

    private void ProcessPendingSeeks()
    {
        while (true)
        {
            TimeSpan target;
            int playVersion;
            long sequence;

            lock (_gate)
            {
                if (!_pendingTarget.HasValue)
                {
                    _isWorkerRunning = false;
                    return;
                }

                target = _pendingTarget.Value;
                playVersion = _pendingPlayVersion;
                sequence = _sequence;
            }

            if (Volatile.Read(ref _disposed) != 0 || playVersion != getCurrentPlayVersion())
            {
                lock (_gate)
                {
                    if (_sequence == sequence)
                    {
                        _pendingTarget = null;
                        _isWorkerRunning = false;
                        return;
                    }
                }

                continue;
            }

            try
            {
                applySeek(target);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "后台跳转音频进度失败: {Target}", target);
            }

            lock (_gate)
            {
                if (_sequence == sequence)
                {
                    _pendingTarget = null;
                    _isWorkerRunning = false;
                    return;
                }
            }
        }
    }
}
