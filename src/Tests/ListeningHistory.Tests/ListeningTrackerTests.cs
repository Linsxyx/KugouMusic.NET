using KugouPlayer.ListeningHistory;

// ListeningTracker 计时口径测试：墙钟计时、暂停、缓冲、拖动、休眠与倍速。

namespace ListeningHistory.Tests;

public sealed class ListeningTrackerTests
{
    /// <summary>以 16ms 步长模拟播放，返回累计实听毫秒。</summary>
    private static double Simulate(
        ListeningTracker tracker,
        ref double wall,
        ref double position,
        double seconds,
        double rate = 1.0,
        bool counting = true,
        bool advancePosition = true)
    {
        const double step = 0.016;
        var total = 0.0;
        var steps = (int)Math.Round(seconds / step);
        for (var i = 0; i < steps; i++)
        {
            wall += step;
            if (advancePosition)
                position += step * rate;
            total += tracker.Sample(wall, position, rate, counting);
        }

        return total;
    }

    [Fact]
    public void NormalPlayback_CountsWallClock()
    {
        var tracker = new ListeningTracker();
        double wall = 100, position = 0;
        tracker.Sample(wall, position, 1, true);
        var total = Simulate(tracker, ref wall, ref position, 10);
        total += tracker.Sample(wall, position, 1, false);

        Assert.InRange(total, 9_900, 10_050);
    }

    [Fact]
    public void DoubleSpeed_CountsWallClockNotAudio()
    {
        var tracker = new ListeningTracker();
        double wall = 0, position = 0;
        tracker.Sample(wall, position, 2, true);
        var total = Simulate(tracker, ref wall, ref position, 10, rate: 2);
        total += tracker.Sample(wall, position, 2, false);

        Assert.InRange(total, 9_900, 10_050);
    }

    [Fact]
    public void Paused_DoesNotCount()
    {
        var tracker = new ListeningTracker();
        double wall = 0, position = 0;
        tracker.Sample(wall, position, 1, true);
        var played = Simulate(tracker, ref wall, ref position, 2);
        var paused = Simulate(tracker, ref wall, ref position, 5, counting: false, advancePosition: false);
        var resumed = Simulate(tracker, ref wall, ref position, 2);

        Assert.True(paused <= 600, $"paused credited {paused}");
        Assert.InRange(played + paused + resumed, 3_400, 4_100);
    }

    [Fact]
    public void Stalled_PositionNotAdvancing_DoesNotCount()
    {
        var tracker = new ListeningTracker();
        double wall = 0, position = 0;
        tracker.Sample(wall, position, 1, true);
        var stalled = Simulate(tracker, ref wall, ref position, 5, advancePosition: false);

        Assert.Equal(0, stalled);
    }

    [Fact]
    public void ForwardSeek_DiscardsJumpWindow()
    {
        var tracker = new ListeningTracker();
        double wall = 0, position = 0;
        tracker.Sample(wall, position, 1, true);
        var before = Simulate(tracker, ref wall, ref position, 3);

        position += 60; // 向前拖动一分钟
        var after = Simulate(tracker, ref wall, ref position, 3);

        Assert.InRange(before + after, 5_000, 6_100);
    }

    [Fact]
    public void BackwardSeek_DiscardsWindowWithoutNegativeTime()
    {
        var tracker = new ListeningTracker();
        double wall = 0, position = 100;
        tracker.Sample(wall, position, 1, true);
        Simulate(tracker, ref wall, ref position, 2);
        position -= 50;
        var after = Simulate(tracker, ref wall, ref position, 2);

        Assert.True(after >= 0);
        Assert.InRange(after, 1_000, 2_100);
    }

    [Fact]
    public void LongFrameGap_TreatedAsSleep()
    {
        var tracker = new ListeningTracker();
        double wall = 0, position = 0;
        tracker.Sample(wall, position, 1, true);
        Simulate(tracker, ref wall, ref position, 1);

        wall += 3_600; // 系统休眠一小时
        position += 3_600;
        var credited = tracker.Sample(wall, position, 1, true);

        Assert.Equal(0, credited);
    }

    [Fact]
    public void BufferingWithinWindow_CreditsOnlyAdvancedPosition()
    {
        var tracker = new ListeningTracker(TimeSpan.FromSeconds(1));
        tracker.Sample(0, 0, 1, true);
        tracker.Sample(0.5, 0.5, 1, true);
        // 后半秒进度只前进了 0.1 秒（缓冲）
        var credited = tracker.Sample(1.0, 0.6, 1, true);

        Assert.InRange(credited, 590, 610);
    }
}
