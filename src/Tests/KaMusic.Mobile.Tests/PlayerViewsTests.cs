using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaLyrics;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Player;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class PlayerViewsTests
{
    [AvaloniaFact]
    public void DragInterpolatesArtworkAndDepthFromBothPlayerTabs()
    {
        using var host = new Host();
        host.SetTrack();
        var sheet = host.Sheet;
        var mini = Assert.IsType<MobileMiniPlayerBar>(sheet.CollapsedContent);
        var stack = host.View.Get<VelaNavigationStack>("MainNavStack");
        Assert.True(sheet.IsFloatingCollapsed);
        Assert.Equal(VelaSurfaceMaterial.LiquidGlass, sheet.SurfaceMaterial);
        Assert.Equal(new CornerRadius(28), sheet.CollapsedCornerRadius);
        Assert.Equal(default, sheet.ExpandedCornerRadius);
        Assert.Equal(new CornerRadius(11), sheet.CollapsedSharedCornerRadius);
        Assert.Equal(new CornerRadius(28), sheet.ExpandedSharedCornerRadius);
        Assert.Same(stack, sheet.BackdropTarget);
        Assert.Equal(new Size(393, 852), sheet.Bounds.Size);
        Assert.IsType<Grid>(sheet.SharedElementContent);
        var shared = Assert.Single(sheet.GetVisualDescendants().OfType<Border>(), b => b.Name == "PART_SharedElement");
        var from = Anchor(mini);
        Assert.Equal(new Size(40, 40), from.Bounds.Size);
        Assert.Equal(new CornerRadius(11), from.CornerRadius);
        Assert.False(shared.IsVisible);

        var start = host.Center(mini);
        var middle = start.WithY(start.Y - 338);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(middle, RawInputModifiers.LeftMouseButton);
        host.Layout();
        var cover = Anchor(host.Expanded);
        Assert.Equal(new CornerRadius(28), cover.CornerRadius);
        Assert.InRange(cover.Bounds.Width, 200, 350);
        Assert.Equal(cover.Bounds.Width, cover.Bounds.Height, 1);
        Assert.Equal(0.5, sheet.ExpansionProgress, 3);
        Assert.True(shared.IsEffectivelyVisible);
        Assert.Equal((40 + cover.Bounds.Width) / 2, shared.Width, 2);
        Assert.Equal(new CornerRadius(19.5), shared.CornerRadius);
        Assert.Equal(0, from.Opacity);
        Assert.Equal(0, cover.Opacity);
        var transform = Assert.IsType<TransformGroup>(stack.RenderTransform);
        var scale = Assert.Single(transform.Children.OfType<ScaleTransform>());
        Assert.Equal(0.97, scale.ScaleX, 3);
        Assert.Equal(13, Assert.IsType<RectangleGeometry>(stack.Clip).RadiusX, 2);
        host.Window.MouseUp(middle, MouseButton.Left);
        host.Layout();
        Assert.True(sheet.IsExpanded);
        Assert.Equal(0.94, scale.ScaleY, 3);
        Assert.False(shared.IsVisible);
        Assert.Equal(1, cover.Opacity);
        Assert.Equal(new Point(0, 0), host.Expanded.TranslatePoint(default, host.View));
        Assert.True(host.Center(host.Expanded.Get<Button>("Collapse")).Y >= 59 + 22);

        host.Click(host.Expanded.Get<VelaSegmentedItem>("LyricsTab"));
        var lyrics = Anchor(host.Expanded);
        Assert.True(lyrics.IsEffectivelyVisible);
        Assert.Equal(new Size(56, 56), lyrics.Bounds.Size);
        var grip = new Point(196, 69);
        host.Window.MouseDown(grip, MouseButton.Left);
        host.Window.MouseMove(grip.WithY(407), RawInputModifiers.LeftMouseButton);
        host.Layout();
        Assert.True(shared.IsEffectivelyVisible);
        Assert.Equal(48, shared.Width, 2);
        Assert.Equal(0, lyrics.Opacity);
        host.Window.MouseMove(grip.WithY(650), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(grip.WithY(650), MouseButton.Left);
        host.Layout();
        Assert.False(sheet.IsExpanded);
        Assert.False(shared.IsVisible);
        Assert.Equal(1, from.Opacity);
        Assert.Equal(1, lyrics.Opacity);
        Assert.Null(stack.RenderTransform);
        Assert.Null(stack.Clip);
        host.AssertClean();

        static Border Anchor(Control view) =>
            Assert.Single(view.GetVisualDescendants().OfType<Border>(), VelaExpandableSheet.GetIsSharedAnchor);
    }

    [AvaloniaFact]
    public void MiniPlayerDistinguishesSwipesTapsAndVerticalDrags()
    {
        using var host = new Host();
        var player = host.Player;
        var sheet = host.Sheet;
        var mini = Assert.IsType<MobileMiniPlayerBar>(sheet.CollapsedContent);
        Assert.False(sheet.IsSheetVisible);
        host.SetTrack();
        Assert.True(sheet.IsSheetVisible);
        Assert.Same(player, mini.DataContext);
        Assert.Equal(58, mini.Bounds.Height);
        Assert.Equal("起风了", mini.Get<TextBlock>("MiniTitle").Text);
        var progress = mini.Get<ProgressBar>("MiniProgress");
        Assert.Equal(210, progress.Maximum);
        Assert.Equal(30, progress.Value);
        host.Click(mini.ButtonFor(host.View.Shell.OpenQueueCommand));
        Assert.Single(host.View.GetVisualDescendants().OfType<MobilePlaybackQueueSheet>());
        Assert.False(sheet.IsExpanded);
        host.CloseActions();
        Assert.Equal(new Size(44, 44), mini.ButtonFor(player.TogglePlayPauseCommand).Bounds.Size);

        // Empty queue means these real commands complete without fetching a playback URL.
        var center = host.Center(mini);
        host.Drag(center, center.WithX(center.X - 80));
        Assert.NotNull(player.PlayNextCommand.ExecutionTask);
        Assert.Null(player.PlayPreviousCommand.ExecutionTask);
        Assert.False(sheet.IsExpanded);
        host.Drag(center, center.WithX(center.X + 80));
        Assert.NotNull(player.PlayPreviousCommand.ExecutionTask);
        Assert.False(sheet.IsExpanded);
        host.Click(mini);
        Assert.True(sheet.IsExpanded);
        host.Click(host.Expanded.Get<Button>("Collapse"));
        Assert.False(sheet.IsExpanded);
        host.Drag(center, center.WithY(center.Y - 500));
        Assert.True(sheet.IsExpanded);

        player.CurrentPlayingSong = null;
        host.Layout();
        Assert.False(sheet.IsSheetVisible);
        Assert.False(sheet.IsExpanded);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void EmptyTrackHasSafeFallbacksEvenWhenTheSheetIsPresented()
    {
        using var host = new Host();
        Assert.Null(host.Player.CurrentPlayingSong);
        // Exercise the views during the sheet's transition, before a song is available.
        host.Sheet.IsSheetVisible = true;
        host.Sheet.Expand();
        host.Layout();
        var expanded = host.Expanded;
        Assert.Equal("暂无播放", expanded.Get<TextBlock>("SongTitle").Text);
        Assert.False(expanded.ButtonFor(host.View.Shell.ShowSongActionsCommand).IsEffectivelyEnabled);
        host.Click(expanded.Get<VelaSegmentedItem>("LyricsTab"));
        Assert.Empty(expanded.Get<LyricView>("Karaoke").Lines!);
        host.Click(expanded.Get<VelaSegmentedItem>("CoverTab"));
        Assert.True(expanded.Get<Grid>("ArtworkStage").IsEffectivelyVisible);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void KaraokeFollowsPlayerAndTappingALineSeeks()
    {
        using var host = new Host();
        var player = host.Player;
        var expanded = host.Expanded;
        var model = host.View.Shell.NowPlaying;
        host.SetTrack();
        host.Sheet.Expand();
        host.Layout();
        Assert.Same(model, expanded.DataContext);
        Assert.Equal("起风了", expanded.Get<TextBlock>("SongTitle").Text);
        var cover = expanded.Get<Grid>("ArtworkStage");
        var lyrics = expanded.Get<Grid>("LyricsStage");
        var karaoke = expanded.Get<LyricView>("Karaoke");
        Assert.True(cover.IsEffectivelyVisible);
        Assert.False(karaoke.IsActive);
        var artwork = Assert.Single(cover.GetVisualDescendants().OfType<PlayingArtwork>());
        Assert.True(artwork.Bounds.Width > 200);
        player.IsPlayingAudio = true;
        Assert.True(artwork.IsPlaying);
        Assert.True(karaoke.IsPositionClockRunning);
        player.IsPlayingAudio = false;
        Assert.False(artwork.IsPlaying);
        Assert.Same(player.CurrentPlayingSong, expanded.ButtonFor(host.View.Shell.ShowSongActionsCommand).CommandParameter);
        Assert.Equal(62, expanded.ButtonFor(player.TogglePlayPauseCommand).Bounds.Width);
        host.Click(expanded.Get<VelaSegmentedItem>("LyricsTab"));
        Assert.False(cover.IsVisible);
        Assert.True(lyrics.IsEffectivelyVisible);
        Assert.True(karaoke.IsActive);
        Assert.Empty(player.RenderLyricLines);

        var start = TimeSpan.FromSeconds(42);
        var target = new LyricLine
        {
            Start = start, Duration = TimeSpan.FromSeconds(5), Text = "第二行",
            Translation = "Second", Romanization = "di er hang",
            Words = [new LyricWord { Text = "第二行", Start = start, Duration = TimeSpan.FromSeconds(5) }]
        };
        player.RenderLyricLines.Add(new LyricLine { Start = TimeSpan.Zero, Duration = start, Text = "第一行" });
        player.RenderLyricLines.Add(target);
        host.Layout();
        Assert.Same(player.RenderLyricLines, karaoke.Lines);
        Assert.Same(player.SeekToLyricLineCommand, karaoke.SeekCommand);
        Assert.Equal(player.CurrentPosition, karaoke.Position);
        var line = Assert.Single(karaoke.GetVisualDescendants().OfType<LyricLineControl>(), item => item.Line == target);
        host.Click(line);
        Assert.Equal(start, player.CurrentPosition);
        Assert.Same(target, karaoke.ActiveLine);
        var originalMode = model.NowPlayingLyricDisplayMode;
        host.Click(expanded.ButtonFor(model.ToggleLyricDisplayModeCommand));
        Assert.NotEqual(originalMode, model.NowPlayingLyricDisplayMode);
        Assert.Equal(model.IsTranslationVisible, karaoke.ShowTranslation);
        Assert.Equal(model.IsRomanizationVisible, karaoke.ShowRomanization);
        host.Click(expanded.Get<VelaSegmentedItem>("CoverTab"));
        Assert.True(cover.IsVisible);
        Assert.False(karaoke.IsActive);
        host.AssertClean();
    }

    [AvaloniaFact]
    public async Task EmbeddedArtworkCreatesAnAmbientBackdropAndClearsOnTrackChange()
    {
        using var host = new Host();
        var song = host.SetTrack();
        host.Sheet.Expand();
        host.Layout();
        var backdrop = Assert.Single(host.Expanded.GetVisualDescendants().OfType<AmbientCover>());
        Assert.Null(backdrop.Source);
        song.Cover = "avares://KaMusic.AppCore/Assets/LikeList.jpg";
        for (var i = 0; i < 100 && backdrop.Source == null; i++)
        {
            await Task.Delay(15, TestContext.Current.CancellationToken);
            host.Layout();
        }
        Assert.NotNull(backdrop.Source);
        Assert.NotSame(host.Expanded.Get<Image>("Artwork").Source, backdrop.Source);
        var start = new Point(196, 69);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(start.WithY(407), RawInputModifiers.LeftMouseButton);
        host.Layout();
        var shared = Assert.Single(Assert.IsType<Grid>(host.Sheet.SharedElementContent).Children.OfType<Image>());
        var mini = Assert.IsType<MobileMiniPlayerBar>(host.Sheet.CollapsedContent);
        Assert.NotNull(shared.Source);
        Assert.Same(host.Expanded.Get<Image>("Artwork").Source, shared.Source);
        Assert.Same(Assert.Single(mini.GetVisualDescendants().OfType<Image>()).Source, shared.Source);
        host.Player.CurrentPlayingSong = null;
        host.Layout();
        host.Window.MouseUp(start.WithY(407), MouseButton.Left);
        Assert.Null(backdrop.Source);
        Assert.Null(shared.Source);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void SeekCommitsOnReleaseAndPickersUseTheSharedSheet()
    {
        using var host = new Host();
        host.SetTrack();
        host.Sheet.Expand();
        host.Layout();
        var view = host.Expanded;
        var player = host.Player;
        var slider = view.Get<VelaElasticSlider>("ProgressSlider");
        Assert.True(slider.Bounds.Height >= 44);
        var start = host.Center(slider);
        var end = start.WithX(start.X + slider.Bounds.Width / 4);
        host.Window.MouseDown(start, MouseButton.Left);
        Assert.True(player.IsDraggingProgress);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.True(player.IsDraggingProgress);
        host.Window.MouseUp(end, MouseButton.Left);
        host.Layout();
        Assert.False(player.IsDraggingProgress);
        Assert.InRange(player.CurrentPositionSeconds, 150, 170);
        Assert.Equal(slider.Value, player.CurrentPositionSeconds);
        Assert.True(host.Sheet.IsExpanded);

        host.Click(view.Get<Button>("Speed"));
        Assert.Equal(player.PlaybackSpeedOptions, host.Actions.Items.Select(item => item.Title));
        host.Actions.Items.Single(item => item.Title == "1.25x").OnClick!();
        Assert.Equal(1.25f, player.PlaybackSpeed);
        host.CloseActions();
        host.Click(view.Get<Button>("Quality"));
        Assert.Equal(player.QualityOptions.Length, host.Actions.Items.Count);
        host.CloseActions();
        host.Click(view.Get<Button>("Sleep"));
        host.Actions.Items.First().OnClick!();
        host.CloseActions();
        var timer = PlayerSleepTimer.For(player);
        Assert.True(timer.IsScheduled);
        Assert.Equal(timer.Label, view.Get<TextBlock>("SleepLabel").Text);
        host.Click(view.Get<Button>("Sleep"));
        host.Actions.Items.Single(item => item.Title == "关闭定时").OnClick!();
        host.CloseActions();
        Assert.False(timer.IsScheduled);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void QueueTracksPlaybackModeCurrentSongAndRemovals()
    {
        using var host = new Host();
        var shell = host.View.Shell;
        var player = host.Player;
        shell.OpenQueueCommand.Execute(null);
        host.Layout();
        var view = Assert.Single(host.View.GetVisualDescendants().OfType<MobilePlaybackQueueSheet>());
        Assert.Same(player, view.DataContext);
        var list = view.Get<ListBox>("Queue");
        var empty = Assert.Single(view.GetVisualDescendants().OfType<VelaEmptyState>());
        Assert.True(empty.IsEffectivelyVisible);
        var current = host.SetTrack();
        var other = new SongItem { Name = "第二首歌的名字很长很长很长很长很长很长很长很长很长", Hash = "second", Cover = null };
        player.PlaybackQueue.AddRange([current, other]);
        host.Layout();
        Assert.Same(player.DisplayPlaybackQueue, list.ItemsSource);
        Assert.Equal("播放队列 (2)", view.Get<TextBlock>("QueueTitle").Text);
        Assert.False(empty.IsVisible);
        Assert.True(list.Bounds.Height > 100);
        var highlight = Assert.Single(list.GetVisualDescendants().OfType<Border>(), b => b.Name == "Highlight" && b.IsVisible);
        Assert.Same(current, highlight.DataContext);
        var mode = player.CurrentPlayMode;
        host.Click(view.ButtonFor(player.CyclePlayModeCommand));
        Assert.NotEqual(mode, player.CurrentPlayMode);
        var row = list.GetVisualDescendants().OfType<Button>().Where(b => ReferenceEquals(b.CommandParameter, other)).ToArray();
        Assert.Contains(row, b => b.Command == player.PlaySongCommand);
        host.Click(Assert.Single(row, b => b.Command == player.RemoveFromQueueCommand));
        Assert.Same(current, Assert.Single(player.PlaybackQueue));
        host.Click(view.ButtonFor(player.ClearQueueCommand));
        Assert.Empty(player.PlaybackQueue);
        Assert.True(empty.IsEffectivelyVisible);
        host.AssertClean();
    }

    [AvaloniaFact]
    public async Task RemovingAnFmSuggestionRequiresLeavingTheFmSession()
    {
        using var host = new Host();
        var player = host.Player;
        var current = host.SetTrack();
        var next = new SongItem { Name = "下一首", Hash = "next", Cover = null };
        player.PlaybackQueue.AddRange([current, next]);
        // The logged-out test platform creates the FM session but never loads an audio source.
        await player.StartPersonalFmAsync([current, next], player.CurrentPersonalFmMode, player.CurrentPersonalFmSongPoolId);
        host.View.Shell.OpenQueueCommand.Execute(null);
        host.Layout();
        var queue = Assert.Single(host.View.GetVisualDescendants().OfType<MobilePlaybackQueueSheet>());
        var remove = Assert.Single(queue.GetVisualDescendants().OfType<Button>(),
            button => button.Command == player.RemoveFromQueueCommand && ReferenceEquals(button.CommandParameter, next));
        var dialog = host.View.Get<VelaDialogHost>("DialogHost");
        host.Click(remove);
        Assert.True(dialog.IsDialogOpen);
        Assert.True(player.IsPersonalFmSessionActive);
        Assert.Contains(next, player.PlaybackQueue);
        host.Click(Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Content is "取消"));
        Assert.True(player.IsPersonalFmSessionActive);
        host.Click(remove);
        host.Click(Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Content is "移除"));
        Assert.False(player.IsPersonalFmSessionActive);
        Assert.Same(current, Assert.Single(player.DisplayPlaybackQueue));
        host.AssertClean();
    }

    [AvaloniaFact]
    public void RoamingShowsFmPreviewAndDailyCardsAndNavigatesToRecommendations()
    {
        using var host = new Host();
        var shell = host.View.Shell;
        shell.SelectedTabIndex = 1;
        host.Layout();
        var fm = Assert.Single(host.View.GetVisualDescendants().OfType<MobilePersonalFmView>());
        var daily = shell.DailyRecommend;
        Assert.Same(daily, fm.DataContext);
        Assert.Same(shell.Player, daily.Player);
        Assert.True(fm.ButtonFor(shell.Profile.OpenLoginCommand).IsEffectivelyVisible);
        Assert.False(fm.Get<Button>("PlayAll").IsEnabled);
        var song = host.SetTrack();
        daily.CurrentFmPreviewSong = song;
        daily.Songs.Add(song);
        daily.IsFmActive = true;
        shell.Player.CurrentLyricLine = new LyricLineViewModel { Content = "正在唱的这一句" };
        host.Layout();
        Assert.Equal(song.DisplayTitle, fm.Get<TextBlock>("FmTitle").Text);
        Assert.Equal(shell.Player.CurrentLyricLine.Content, fm.Get<TextBlock>("FmLyric").Text);
        Assert.True(fm.Get<Button>("PlayAll").IsEnabled);
        Assert.Same(song, fm.ButtonFor(daily.PlaySongCommand).CommandParameter);
        Assert.NotNull(fm.ButtonFor(daily.DislikePersonalFmCommand));
        Assert.NotNull(fm.ButtonFor(shell.Player.PlayNextCommand));
        Assert.NotNull(fm.ButtonFor(shell.Player.ToggleLikeCommand));
        host.Click(fm.Get<Button>("DailyPage"));
        Assert.Same(daily, shell.Navigation.CurrentPage);
        host.AssertClean();
    }

    private sealed class Host : IDisposable, ILogSink
    {
        private readonly MobileTestApp _app = Assert.IsType<MobileTestApp>(Application.Current);
        private readonly ILogSink? _previousSink = Logger.Sink;
        private readonly List<string> _bindingErrors = [];
        public Window Window { get; } = new() { Width = 393, Height = 852 };
        public MobileMainView View { get; }
        public PlayerViewModel Player => View.Shell.Player;
        public VelaExpandableSheet Sheet => View.Get<VelaExpandableSheet>("PlayerSheet");
        public MobileNowPlayingView Expanded => Assert.IsType<MobileNowPlayingView>(Sheet.ExpandedContent);
        public VelaActionSheet Actions => Assert.Single(View.GetVisualDescendants().OfType<VelaActionSheet>());

        public Host()
        {
            View = _app.CreateMainView();
            VelaSafeArea.SetSimulatedInsets(View, new Thickness(0, 59, 0, 34));
            Window.Content = View;
            Window.Show();
            Layout();
            Assert.Equal(new Size(393, 852), View.Bounds.Size);
            // Player content attaches lazily, after the initial discovery tab has loaded.
            Logger.Sink = this;
        }

        public SongItem SetTrack()
        {
            var song = new SongItem { Name = "歌手 - 起风了", Singer = "歌手", Cover = null, Hash = "track" };
            Player.CurrentPlayingSong = song;
            Player.TotalDurationSeconds = 210;
            Player.CurrentPositionSeconds = 30;
            Layout();
            return song;
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public Point Center(Control control) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;

        public void Click(Control control)
        {
            var point = Center(control);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Layout();
        }

        public void Drag(Point from, Point to)
        {
            Window.MouseDown(from, MouseButton.Left);
            Window.MouseMove(new Point((from.X + to.X) / 2, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
            Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            Window.MouseUp(to, MouseButton.Left);
            Layout();
        }

        public void CloseActions()
        {
            View.Shell.ActionSheets.Close();
            Layout();
        }

        public bool IsEnabled(LogEventLevel level, string area) => area == LogArea.Binding && level >= LogEventLevel.Warning;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
            Log(level, area, source, messageTemplate, []);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (IsEnabled(level, area))
                _bindingErrors.Add($"{source} {messageTemplate} {string.Join(" ", propertyValues)}");
        }

        public void AssertClean() => Assert.True(_bindingErrors.Count == 0, string.Join(Environment.NewLine, _bindingErrors));

        public void Dispose()
        {
            Logger.Sink = _previousSink;
            Window.Close();
            _app.Shutdown();
        }
    }
}

file static class PlayerTestControls
{
    public static T Get<T>(this Control root, string name) where T : Control =>
        Assert.IsType<T>(root.FindControl<T>(name));

    public static Button ButtonFor(this Control root, System.Windows.Input.ICommand command) =>
        Assert.Single(root.GetVisualDescendants().OfType<Button>(), button => button.Command == command);
}
