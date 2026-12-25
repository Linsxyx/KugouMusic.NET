using Avalonia.Controls;
using Avalonia.Controls.Presenters;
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

        public IReadOnlyList<LyricLineControl> MaterializeContainers(IReadOnlyList<LyricLine> lines)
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
                Assert.Same(built, presenter.Child);
                _presenters.Add(presenter);
                controls.Add(built);
            }

            return controls;
        }

        internal override Control? GetContainerForIndex(int index) =>
            index >= 0 && index < _presenters.Count ? _presenters[index] : null;
    }
}
