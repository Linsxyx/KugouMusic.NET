using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using AvaloniaLyrics;

namespace KaMusic.Tests;

public sealed class AvaloniaLyricsPerfTests
{
    [Fact]
    public void LyricView_DoesNotEagerlyMaterializeWordVisualsForInactiveLinesOnSongLoad()
    {
        const int lineCount = 100;
        const int wordsPerLine = 15;
        var lines = CreateTimedSong(lineCount, wordsPerLine);

        var view = new TestLyricView
        {
            IsActive = true,
            Lines = lines,
            Position = TimeSpan.FromMilliseconds(500)
        };
        var controls = view.MaterializeContainers(lines);

        Assert.Equal(lineCount, controls.Count);
        Assert.Same(lines[0], view.ActiveLine);

        // Only the active line materializes KaraokeTextBlock word visuals.
        Assert.Equal(wordsPerLine, controls[0].MaterializedWordVisualCount);
        Assert.True(controls[0].IsPrimaryWordPanelVisible);
        Assert.False(controls[0].IsPrimaryTextBlockVisible);

        var totalWordVisuals = controls[0].MaterializedWordVisualCount;
        for (var i = 1; i < lineCount; i++)
        {
            Assert.Equal(0, controls[i].MaterializedWordVisualCount);
            Assert.False(controls[i].IsPrimaryWordPanelVisible);
            Assert.True(controls[i].IsPrimaryTextBlockVisible);
            totalWordVisuals += controls[i].MaterializedWordVisualCount;
        }

        Assert.Equal(wordsPerLine, totalWordVisuals);
    }

    [Fact]
    public void LyricView_PushesRenderPositionOnlyToActiveLineWithoutBroadcastingToInactiveLines()
    {
        const int lineCount = 80;
        const int wordsPerLine = 12;
        var lines = CreateTimedSong(lineCount, wordsPerLine);

        var view = new TestLyricView
        {
            IsActive = true,
            Lines = lines,
            Position = TimeSpan.FromMilliseconds(100)
        };
        var controls = view.MaterializeContainers(lines);

        var positionNotifications = new int[lineCount];
        var activeLineNotifications = new int[lineCount];
        for (var i = 0; i < lineCount; i++)
        {
            var index = i;
            controls[i].PropertyChanged += (_, e) =>
            {
                if (e.Property == LyricLineControl.PositionProperty)
                    positionNotifications[index]++;
                else if (e.Property == LyricLineControl.ActiveLineProperty)
                    activeLineNotifications[index]++;
            };
        }

        // Simulate 60 frames advancing within line 0 ([0s, 5s)).
        for (var frame = 1; frame <= 60; frame++)
        {
            view.Position = TimeSpan.FromMilliseconds(100 + frame * 50);
        }

        Assert.Same(lines[0], view.ActiveLine);
        Assert.Equal(60, positionNotifications[0]);
        Assert.Equal(0, activeLineNotifications[0]);

        // Zero broadcasts to any inactive line.
        for (var i = 1; i < lineCount; i++)
        {
            Assert.Equal(0, positionNotifications[i]);
            Assert.Equal(0, activeLineNotifications[i]);
            Assert.Equal(0, controls[i].MaterializedWordVisualCount);
        }

        // Verify active line's KaraokeTextBlock progress reflects the latest pushed position (3100ms).
        var firstWord = Assert.IsType<KaraokeTextBlock>(controls[0].GetWordVisualControl(0));
        var lastWord = Assert.IsType<KaraokeTextBlock>(controls[0].GetWordVisualControl(wordsPerLine - 1));
        Assert.Equal(1d, firstWord.Progress, precision: 3);
        Assert.Equal(0d, lastWord.Progress, precision: 3);
    }

    [Fact]
    public void LyricView_ActiveLineTransitionActivatesNewLineAndClearsPreviousWithoutBroadcasting()
    {
        const int lineCount = 60;
        const int wordsPerLine = 10;
        var lines = CreateTimedSong(lineCount, wordsPerLine);

        var view = new TestLyricView
        {
            IsActive = true,
            Lines = lines,
            Position = TimeSpan.FromMilliseconds(1500)
        };
        var controls = view.MaterializeContainers(lines);

        Assert.Same(lines[0], view.ActiveLine);
        Assert.Equal(wordsPerLine, controls[0].MaterializedWordVisualCount);
        Assert.Equal(0, controls[1].MaterializedWordVisualCount);

        var positionNotifications = new int[lineCount];
        var activeLineNotifications = new int[lineCount];
        for (var i = 0; i < lineCount; i++)
        {
            var index = i;
            controls[i].PropertyChanged += (_, e) =>
            {
                if (e.Property == LyricLineControl.PositionProperty)
                    positionNotifications[index]++;
                else if (e.Property == LyricLineControl.ActiveLineProperty)
                    activeLineNotifications[index]++;
            };
        }

        // Transition to line 1 (starts at 5000ms; word 0 is [5000, 5400), word 1 is [5400, 5800)).
        view.Position = TimeSpan.FromMilliseconds(5600);

        Assert.Same(lines[1], view.ActiveLine);

        // Previous active line cleanly clears word visuals and reverts to lightweight inactive TextBlock.
        Assert.Null(controls[0].ActiveLine);
        Assert.Equal(TimeSpan.Zero, controls[0].Position);
        Assert.Equal(0, controls[0].MaterializedWordVisualCount);
        Assert.False(controls[0].IsPrimaryWordPanelVisible);
        Assert.True(controls[0].IsPrimaryTextBlockVisible);

        // New active line materializes its words with accurate progress for 5600ms.
        Assert.Same(lines[1], controls[1].ActiveLine);
        Assert.Equal(TimeSpan.FromMilliseconds(5600), controls[1].Position);
        Assert.Equal(wordsPerLine, controls[1].MaterializedWordVisualCount);
        Assert.True(controls[1].IsPrimaryWordPanelVisible);
        Assert.False(controls[1].IsPrimaryTextBlockVisible);

        var word0 = Assert.IsType<KaraokeTextBlock>(controls[1].GetWordVisualControl(0));
        var word1 = Assert.IsType<KaraokeTextBlock>(controls[1].GetWordVisualControl(1));
        var word2 = Assert.IsType<KaraokeTextBlock>(controls[1].GetWordVisualControl(2));
        Assert.Equal(1d, word0.Progress, precision: 3);
        Assert.Equal(0.5d, word1.Progress, precision: 3);
        Assert.Equal(0d, word2.Progress, precision: 3);

        // Uninvolved inactive lines received zero Position or ActiveLine broadcasts.
        for (var i = 2; i < lineCount; i++)
        {
            Assert.Equal(0, positionNotifications[i]);
            Assert.Equal(0, activeLineNotifications[i]);
            Assert.Equal(0, controls[i].MaterializedWordVisualCount);
        }

        // Seeking backwards back to line 0 cleanly re-materializes line 0 and clears line 1.
        view.Position = TimeSpan.FromMilliseconds(200);
        Assert.Same(lines[0], view.ActiveLine);
        Assert.Equal(wordsPerLine, controls[0].MaterializedWordVisualCount);
        Assert.Equal(0, controls[1].MaterializedWordVisualCount);
        Assert.True(controls[0].IsPrimaryWordPanelVisible);
        Assert.True(controls[1].IsPrimaryTextBlockVisible);

        var line0Word0 = Assert.IsType<KaraokeTextBlock>(controls[0].GetWordVisualControl(0));
        Assert.Equal(0.5d, line0Word0.Progress, precision: 3);
    }

    [Fact]
    public void LyricLineControl_ShortCircuitsWhenInactiveOrNullAndCachesTopLevel()
    {
        var lineA = CreateTimedSong(1, 6)[0];
        var lineB = new LyricLine
        {
            Text = "Other line",
            Start = TimeSpan.FromSeconds(5),
            Duration = TimeSpan.FromSeconds(5),
            Words = [new LyricWord { Text = "Other", Start = TimeSpan.FromSeconds(5), Duration = TimeSpan.FromSeconds(2) }]
        };

        var control = new LyricLineControl
        {
            IsPositionClockRunning = true
        };

        // Null Line + Null ActiveLine must never treat ReferenceEquals(null, null) as active.
        Assert.Null(control.CachedTopLevel);
        Assert.False(control.ShouldRunPositionClock());
        Assert.Equal(0, control.MaterializedWordVisualCount);

        control.Line = lineA;
        Assert.Equal(0, control.MaterializedWordVisualCount);
        Assert.True(control.IsPrimaryTextBlockVisible);
        Assert.False(control.IsPrimaryWordPanelVisible);

        // Inactive Position updates short-circuit without materializing words.
        for (var i = 1; i <= 10; i++)
            control.Position = TimeSpan.FromMilliseconds(i * 100);
        Assert.Equal(0, control.MaterializedWordVisualCount);
        Assert.False(control.ShouldRunPositionClock());

        // Activating materializes words and reflects the latest Position.
        control.Position = TimeSpan.FromMilliseconds(200);
        control.ActiveLine = lineA;
        Assert.Equal(6, control.MaterializedWordVisualCount);
        Assert.True(control.IsPrimaryWordPanelVisible);
        Assert.False(control.IsPrimaryTextBlockVisible);
        var activeWord0 = Assert.IsType<KaraokeTextBlock>(control.GetWordVisualControl(0));
        Assert.Equal(0.5d, activeWord0.Progress, precision: 3);

        // Deactivating to another line clears materialized word visuals cleanly.
        control.ActiveLine = lineB;
        Assert.Equal(0, control.MaterializedWordVisualCount);
        Assert.False(control.IsPrimaryWordPanelVisible);
        Assert.True(control.IsPrimaryTextBlockVisible);
    }

    [Fact]
    public void VerticalLyricLineControl_DefersWordMaterializationUntilActive()
    {
        var line = CreateTimedSong(1, 5)[0];
        var control = new VerticalLyricLineControl
        {
            Line = line,
            Position = TimeSpan.FromMilliseconds(200)
        };

        Assert.Equal(0, control.MaterializedWordVisualCount);

        control.ActiveLine = line;
        Assert.Equal(5, control.MaterializedWordVisualCount);

        control.ActiveLine = null;
        Assert.Equal(0, control.MaterializedWordVisualCount);
    }

    [Fact]
    public void LyricView_ViewportCullingLimitsTrackedSpringsAndParksOffscreenContainers()
    {
        const int lineCount = 120;
        var lines = CreateTimedSong(lineCount, 4);
        var view = new TestLyricView
        {
            Preset = LyricViewPreset.AppleMusicClassic,
            IsActive = true,
            Lines = lines,
            Position = TimeSpan.FromSeconds(50 * 5 + 1) // activeIndex = 50
        };
        view.Arrange(new Rect(0, 0, 520, 600));
        view.MaterializeContainers(lines, containerHeight: 60);

        view.ApplyMeasuredLayout();

        var activeCount = view.Presenters.Count(static p => p.IsHitTestVisible);
        Assert.InRange(activeCount, 8, 26);
        Assert.Equal(activeCount, view.TrackedSpringCount);
        Assert.True(view.Presenters[50].IsHitTestVisible);
        Assert.False(view.Presenters[0].IsHitTestVisible);
        Assert.Equal(0d, view.Presenters[0].Opacity);
        Assert.False(view.Presenters[119].IsHitTestVisible);
        Assert.Equal(0d, view.Presenters[119].Opacity);
        // Containers stay IsVisible=true so culling never triggers Canvas Measure/Arrange spikes.
        Assert.All(view.Presenters, static p => Assert.True(p.IsVisible));

        // Settle entrance animation, then advance one line and verify only viewport-band lines activate.
        for (var frame = 0; frame < 120; frame++)
            if (!view.StepAnimationFrame(1d / 60d))
                break;

        Assert.Equal(0, view.ActiveSpringCount);

        view.Position = TimeSpan.FromSeconds(51 * 5 + 1); // activeIndex = 51
        view.ApplyMeasuredLayout();
        Assert.InRange(view.ActiveSpringCount, 8, 26);
        Assert.False(view.Presenters[0].IsHitTestVisible);
        Assert.False(view.Presenters[119].IsHitTestVisible);

        // Run animation to completion; lines that exited the buffer must be parked and evicted.
        var stillRunning = true;
        for (var frame = 0; frame < 120; frame++)
        {
            stillRunning = view.StepAnimationFrame(1d / 60d);
            if (!stillRunning)
                break;
        }

        Assert.False(stillRunning);
        Assert.Equal(0, view.ActiveSpringCount);
        Assert.Equal(view.Presenters.Count(static p => p.IsHitTestVisible), view.TrackedSpringCount);
    }

    [Fact]
    public void LyricView_StaggerAnimationDoesNotStallWhenAllLinesWaitForDelay()
    {
        // Short 6-line song: every line sits inside the viewport and can have non-zero stagger delay.
        var lines = CreateTimedSong(6, 3);
        var view = new TestLyricView
        {
            Preset = LyricViewPreset.AppleMusicClassic,
            IsActive = true,
            Lines = lines,
            Position = TimeSpan.FromSeconds(1) // activeIndex = 0
        };
        view.Arrange(new Rect(0, 0, 520, 600));
        view.MaterializeContainers(lines, containerHeight: 60);

        view.ApplyMeasuredLayout();
        for (var frame = 0; frame < 120; frame++)
            if (!view.StepAnimationFrame(1d / 60d))
                break;

        var initialTopLine0 = GetTranslateY(view.Presenters[0]);
        var initialTopLine5 = GetTranslateY(view.Presenters[5]);

        // Advance active line 0 -> 1.
        // Line 0 leads immediately (0ms), while line 5 waits 100ms before starting its cascade rise.
        view.Position = TimeSpan.FromSeconds(6);
        view.ApplyMeasuredLayout();

        // First frame (16.7ms): line 0 begins moving while line 5 is still waiting on its stagger delay.
        Assert.True(view.StepAnimationFrame(1d / 60d));
        Assert.True(GetTranslateY(view.Presenters[0]) < initialTopLine0);
        Assert.Equal(initialTopLine5, GetTranslateY(view.Presenters[5]), precision: 3);

        var frames = 0;
        while (frames < 120 && view.StepAnimationFrame(1d / 60d))
            frames++;

        Assert.InRange(frames, 10, 119);
        Assert.Equal(0, view.ActiveSpringCount);
        Assert.True(GetTranslateY(view.Presenters[0]) < initialTopLine0 - 40d);
        Assert.True(GetTranslateY(view.Presenters[5]) < initialTopLine5 - 40d);
    }

    [Fact]
    public void LyricView_ViewportStaggerAnchorsToFirstVisibleLineAndReversesOnBackStep()
    {
        // Forward step: top visible line starts immediately (0ms), active line starts after only visible predecessors.
        Assert.Equal(TimeSpan.Zero, LyricView.GetViewportStaggerDelay(
            index: 12, activeIndex: 15, previousActiveIndex: 14, firstVisibleIndex: 12, lastVisibleIndex: 20));
        Assert.Equal(TimeSpan.FromMilliseconds(60), LyricView.GetViewportStaggerDelay(
            index: 15, activeIndex: 15, previousActiveIndex: 14, firstVisibleIndex: 12, lastVisibleIndex: 20));
        Assert.Equal(TimeSpan.Zero, LyricView.GetViewportStaggerDelay(
            index: 10, activeIndex: 15, previousActiveIndex: 14, firstVisibleIndex: 12, lastVisibleIndex: 20));

        // Backward step: wave leads from bottom visible line to avoid downward overlap.
        Assert.Equal(TimeSpan.Zero, LyricView.GetViewportStaggerDelay(
            index: 20, activeIndex: 14, previousActiveIndex: 15, firstVisibleIndex: 12, lastVisibleIndex: 20));
        Assert.Equal(TimeSpan.FromMilliseconds(120), LyricView.GetViewportStaggerDelay(
            index: 14, activeIndex: 14, previousActiveIndex: 15, firstVisibleIndex: 12, lastVisibleIndex: 20));

        // Large seek jump or unchanged active index: no stagger delay.
        Assert.Equal(TimeSpan.Zero, LyricView.GetViewportStaggerDelay(
            index: 50, activeIndex: 50, previousActiveIndex: 10, firstVisibleIndex: 47, lastVisibleIndex: 56));
        Assert.Equal(TimeSpan.Zero, LyricView.GetViewportStaggerDelay(
            index: 15, activeIndex: 15, previousActiveIndex: 15, firstVisibleIndex: 12, lastVisibleIndex: 20));
    }

    [Fact]
    public void LyricView_AssignsViewportWidthToDefaultNaNContainersAndUpdatesOnResize()
    {
        const int lineCount = 80;
        var lines = CreateTimedSong(lineCount, 9);
        var view = new TestLyricView
        {
            Preset = LyricViewPreset.AppleMusicClassic,
            IsActive = true,
            Lines = lines,
            Position = TimeSpan.FromSeconds(40 * 5 + 1)
        };
        view.Arrange(new Rect(0, 0, 520, 600));
        view.MaterializeContainers(lines, containerHeight: 60);

        // Fresh ContentPresenter containers start with Width = NaN.
        Assert.All(view.Presenters, static p => Assert.True(double.IsNaN(p.Width)));

        // PrepareContainerForItemOverride must assign finite Bounds.Width even when container.Width is NaN.
        var prepared = new ContentPresenter();
        Assert.True(double.IsNaN(prepared.Width));
        view.InvokePrepareContainer(prepared, lines[0], 0);
        Assert.Equal(520d, prepared.Width);

        // ApplyMeasuredLayout must assign viewport width to both visible and off-screen containers.
        view.ApplyMeasuredLayout();
        Assert.All(view.Presenters, static p => Assert.Equal(520d, p.Width));

        // Resizing Bounds.Width must propagate the new width to every container (not swallowed by BoundsProperty).
        view.Arrange(new Rect(0, 0, 360, 600));
        view.ApplyMeasuredLayout();
        Assert.All(view.Presenters, static p => Assert.Equal(360d, p.Width));
    }

    private static double GetTranslateY(Control container) =>
        container.RenderTransform switch
        {
            TranslateTransform t => t.Y,
            TransformGroup g => g.Children.OfType<TranslateTransform>().First().Y,
            _ => 0d
        };

    private static List<LyricLine> CreateTimedSong(int lineCount, int wordsPerLine)
    {
        var lines = new List<LyricLine>(lineCount);
        for (var i = 0; i < lineCount; i++)
        {
            var lineStart = TimeSpan.FromSeconds(i * 5);
            var words = new List<LyricWord>(wordsPerLine);
            for (var w = 0; w < wordsPerLine; w++)
            {
                words.Add(new LyricWord
                {
                    Text = $"词{w}",
                    Start = lineStart + TimeSpan.FromMilliseconds(w * 400),
                    Duration = TimeSpan.FromMilliseconds(400)
                });
            }

            lines.Add(new LyricLine
            {
                Text = string.Concat(words.Select(static word => word.Text)),
                Translation = $"Translation line {i}",
                Romanization = $"romanization {i}",
                Start = lineStart,
                Duration = TimeSpan.FromSeconds(5),
                Words = words
            });
        }

        return lines;
    }

    private sealed class TestLyricView : LyricView
    {
        private readonly List<ContentPresenter> _presenters = [];

        public IReadOnlyList<ContentPresenter> Presenters => _presenters;

        public IReadOnlyList<LyricLineControl> MaterializeContainers(IReadOnlyList<LyricLine> lines, double containerHeight = 0d)
        {
            _presenters.Clear();
            var controls = new List<LyricLineControl>(lines.Count);
            var template = ItemTemplate!;
            foreach (var line in lines)
            {
                var built = Assert.IsType<LyricLineControl>(template.Build(line));
                built.DataContext = line;
                // Outside a live Avalonia Window/logical tree, DataContext-bound CompiledBindings
                // do not activate until logical attachment; mirror ItemsControl's binding result
                // while still exercising the real template's ActiveLine/Position setup.
                built.Line = line;
                var presenter = new ContentPresenter
                {
                    Content = built
                };
                presenter.UpdateChild();
                if (containerHeight > 0d)
                    presenter.Arrange(new Rect(0, 0, Math.Max(1d, Bounds.Width), containerHeight));
                Assert.Same(built, presenter.Child);
                _presenters.Add(presenter);
                controls.Add(built);
            }

            return controls;
        }

        public void InvokePrepareContainer(Control container, object? item, int index) =>
            PrepareContainerForItemOverride(container, item, index);

        internal override Control? GetContainerForIndex(int index) =>
            index >= 0 && index < _presenters.Count ? _presenters[index] : null;

        internal override bool ShouldRunLayoutPass() =>
            IsActive && IsVisible && ItemCount > 0 && Bounds.Height > 0d && Bounds.Width > 0d;
    }
}
