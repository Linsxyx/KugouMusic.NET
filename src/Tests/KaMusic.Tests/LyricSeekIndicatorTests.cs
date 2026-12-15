using Avalonia;
using AvaloniaLyrics;

namespace KaMusic.Tests;

public sealed class LyricSeekIndicatorTests
{
    [Theory]
    [InlineData(320, -40)]
    [InlineData(360, 120)]
    [InlineData(393, 184)]
    [InlineData(1280, 700)]
    public void GuideStopsBeforeThePillAndStaysCenteredAtViewportEdges(double width, double y)
    {
        var viewport = new Size(width, 640);
        var (pill, guide) = LyricView.GetSeekIndicatorBounds(viewport, y);

        Assert.Equal(new Size(92, 36), pill.Size);
        Assert.Equal(width - 10, pill.Right);
        Assert.InRange(pill.Top, 0, viewport.Height - pill.Height);
        Assert.Equal(Math.Clamp(y, 18, viewport.Height - 18), pill.Center.Y);
        Assert.Equal(1, guide.Height);
        Assert.Equal(10, guide.Left);
        Assert.Equal(pill.Left - 8, guide.Right);
        Assert.Equal(pill.Center.Y, guide.Center.Y);
    }
}
