// 实听计时器（纯逻辑、无 IO）：用「墙钟 + 播放进度」双门控判断一段时间是否真的在听，供宿主在播放进度回调里高频调用。

namespace KugouPlayer.ListeningHistory;

/// <summary>
///     实听计时器。宿主在播放进度回调中调用 <see cref="Sample" />，返回值是本次新确认的实听毫秒数。
///     <list type="bullet">
///         <item>按墙钟计时：2 倍速播放 4 分钟的歌只记 2 分钟。</item>
///         <item>暂停 / 缓冲 / 拖动进度：宿主传 <c>counting = false</c>，或进度不前进时自动不计。</item>
///         <item>两次采样间隔过大（休眠、UI 卡死）时丢弃该段。</item>
///         <item>进度前进远超墙钟（向前拖动）时丢弃该段。</item>
///     </list>
///     为避免 16ms 级别回调里进度粒度不足导致的误判，采样按 <see cref="EvaluationWindow" /> 聚合后再结算。
/// </summary>
public sealed class ListeningTracker
{
    private readonly double _evaluationWindowSec;
    private readonly double _maxFrameGapSec;
    private readonly double _positionToleranceSec;

    private bool _hasBaseline;
    private double _baseWall;
    private double _basePosition;
    private double _lastFrameWall;

    public ListeningTracker(
        TimeSpan? evaluationWindow = null,
        TimeSpan? maxFrameGap = null,
        double positionToleranceSeconds = 0.75)
    {
        _evaluationWindowSec = (evaluationWindow ?? TimeSpan.FromMilliseconds(500)).TotalSeconds;
        _maxFrameGapSec = (maxFrameGap ?? TimeSpan.FromSeconds(2)).TotalSeconds;
        _positionToleranceSec = Math.Max(0, positionToleranceSeconds);
    }

    public TimeSpan EvaluationWindow => TimeSpan.FromSeconds(_evaluationWindowSec);

    /// <summary>
    ///     送入一次采样。
    /// </summary>
    /// <param name="wallSeconds">单调递增的墙钟秒数（如 Stopwatch 时间戳换算）。</param>
    /// <param name="positionSeconds">当前播放进度（秒）。</param>
    /// <param name="playbackRate">当前倍速，非正数按 1 处理。</param>
    /// <param name="counting">宿主判断是否处于可计时状态（播放中且非缓冲 / 拖动）。</param>
    /// <returns>本次新确认的实听毫秒数。</returns>
    public double Sample(double wallSeconds, double positionSeconds, double playbackRate, bool counting)
    {
        if (!double.IsFinite(wallSeconds) || !double.IsFinite(positionSeconds))
        {
            Reset();
            return 0;
        }

        if (!_hasBaseline)
        {
            if (counting)
                Rebase(wallSeconds, positionSeconds);
            return 0;
        }

        var frameGap = wallSeconds - _lastFrameWall;
        _lastFrameWall = wallSeconds;
        if (frameGap < 0 || frameGap > _maxFrameGapSec)
        {
            // 休眠 / 卡死：丢弃整个窗口，从当前点重新开始。
            if (counting)
                Rebase(wallSeconds, positionSeconds);
            else
                Reset();
            return 0;
        }

        if (!counting)
        {
            // 状态切到不可计时（暂停等）：把未满窗口的部分结算掉再停。
            var settled = Evaluate(wallSeconds, positionSeconds, playbackRate);
            Reset();
            return settled;
        }

        if (wallSeconds - _baseWall < _evaluationWindowSec)
            return 0;

        var credited = Evaluate(wallSeconds, positionSeconds, playbackRate);
        Rebase(wallSeconds, positionSeconds);
        return credited;
    }

    /// <summary>清除基线（切歌、seek 完成时调用）。</summary>
    public void Reset()
    {
        _hasBaseline = false;
    }

    private double Evaluate(double wallSeconds, double positionSeconds, double playbackRate)
    {
        var deltaWall = wallSeconds - _baseWall;
        var deltaPosition = positionSeconds - _basePosition;
        if (deltaWall <= 0 || deltaPosition <= 0)
            return 0;

        var rate = playbackRate > 0 && double.IsFinite(playbackRate) ? playbackRate : 1.0;
        if (deltaPosition > deltaWall * rate + _positionToleranceSec)
            return 0;

        // 缓冲导致进度落后时按实际推进的进度折算，不超过墙钟。
        return Math.Min(deltaWall, deltaPosition / rate) * 1000.0;
    }

    private void Rebase(double wallSeconds, double positionSeconds)
    {
        _hasBaseline = true;
        _baseWall = wallSeconds;
        _basePosition = positionSeconds;
        _lastFrameWall = wallSeconds;
    }
}
