using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaLyrics;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Engine;
using AvaloniaSilkEffects.Koma;
using AvaloniaSilkEffects.Lumiere;
using AvaloniaSilkEffects.Sonnet;
using AvaloniaSilkEffects.Tempera;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Views.NowPlayingThemes;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KaMusic.Mobile.Views.Player;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class PlayerViewsTests
{
    [AvaloniaFact]
    public void ExpandedPlayerWaitsForFirstUseWithoutArtworkAndSurvivesTrackChanges()
    {
        using var host = new Host();
        Assert.Null(host.Sheet.ExpandedContent);
        host.SetTrack();
        Assert.Null(host.Sheet.ExpandedContent);

        host.View.Shell.OpenNowPlayingCommand.Execute(null);
        host.Layout();
        var expanded = host.Expanded;
        Assert.Same(host.View.Shell.NowPlaying, expanded.DataContext);
        Assert.Equal("起风了", expanded.Get<TextBlock>("SongTitle").Text);
        host.Sheet.Collapse();
        host.Player.CurrentPlayingSong = new SongItem { Name = "下一首" };
        host.Sheet.Expand();
        host.Layout();
        Assert.Same(expanded, host.Expanded);
        Assert.Equal("下一首", expanded.Get<TextBlock>("SongTitle").Text);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void QueuedArtworkPrewarmSkipsADetachedView()
    {
        using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg"));
        using var cover = new Bitmap(asset);
        using var host = new Host();
        host.SetTrack();
        host.View.TrackCover.Source = cover;
        Assert.Null(host.Sheet.ExpandedContent);
        host.Window.Content = null;
        host.Layout();
        Assert.Null(host.Sheet.ExpandedContent);
    }

    [AvaloniaFact]
    public void RotationMountsOnlyTheSelectedLandscapeRendererAndRestoresPortraitLyrics()
    {
        using var host = new Host();
        host.SetTrack();
        var model = host.View.Shell.NowPlaying;
        model.SelectedThemePreset = NowPlayingThemePreset.Koma;
        host.Player.SetNowPlayingVisualizerEnabled(false);
        host.Sheet.Expand();
        host.Layout();
        host.Click(host.Expanded.Get<Button>("LyricsDot"));
        var portrait = host.Expanded.Get<LyricView>("Karaoke");
        Assert.True(portrait.IsActive);
        Assert.Empty(host.Expanded.GetVisualDescendants().OfType<MobileLandscapeView>());
        AssertNoSurface();

        model.SelectedThemePreset = NowPlayingThemePreset.Standard;
        host.Rotate(true);
        var stage = Assert.Single(host.Expanded.GetVisualDescendants().OfType<MobileLandscapeView>());
        Assert.Equal(new Size(852, 393), stage.Bounds.Size);
        Assert.False(portrait.IsActive);
        Assert.True(stage.Get<LyricView>("Karaoke").IsActive);
        Assert.Equal("经典", stage.Get<TextBlock>("ThemeName").Text);
        Assert.Equal(NowPlayingThemePreset.Standard, SettingsManager.Settings.NowPlayingThemePreset);
        Assert.InRange(host.Center(stage.Get<Button>("ThemePicker")).X, 59, 852 - 59 - 22);
        AssertNoSurface();

        Choose("摆钟");
        var pendolo = Assert.Single(stage.GetVisualDescendants().OfType<PendoloVisualizerControl>());
        Assert.True(pendolo.IsActive);
        Assert.Equal(120, pendolo.MaxFrameRate);
        Assert.False(pendolo.ParallaxEnabled);
        Assert.Same(host.Player, pendolo.Player);
        Assert.True(host.Player.IsNowPlayingVisualizerEnabled);
        Assert.False(stage.Get<LyricView>("Karaoke").IsActive);
        Assert.Equal("摆钟", stage.Get<TextBlock>("ThemeName").Text);
        var chrome = stage.Get<Grid>("Chrome");
        var canvas = stage.Get<Border>("VisualStage");
        host.Player.IsPlayingAudio = true;
        host.Click(canvas);
        Assert.False(chrome.IsVisible);
        host.Click(canvas);
        Assert.True(chrome.IsVisible);

        ThemeSettingsStore.SetInt(KomaPlayback.KomaThemeId, KomaPlayback.KomaColorModeKey, 0);
        Choose("帧画");
        Assert.False(pendolo.IsAttachedToVisualTree());
        var silk = Assert.Single(stage.GetVisualDescendants().OfType<SilkEffectControl>());
        var scene = Assert.IsType<KomaEffectScene>(silk.Scene);
        Assert.Equal(120, silk.TargetFrameRate);
        Assert.Equal(KomaColorMode.PaperWhite, scene.Song.Theme.ColorMode);
        Assert.Equal(NowPlayingThemePreset.Koma, SettingsManager.Settings.NowPlayingThemePreset);
        Choose("切换到暗墨版画");
        Assert.Same(scene, silk.Scene);
        Assert.Equal(KomaColorMode.CharcoalInk, scene.Song.Theme.ColorMode);
        ThemeSettingsStore.SetDouble(KomaPlayback.KomaThemeId, KomaPlayback.KomaCameraIntensityKey, 0.5);
        ThemeSettingsStore.SetBool(KomaPlayback.KomaThemeId, KomaPlayback.KomaPolarityFlipKey, false);
        ThemeSettingsStore.SetBool(KomaPlayback.KomaThemeId, KomaPlayback.KomaKineticFxKey, false);
        Assert.Equal(0.5f, scene.Song.Theme.CameraIntensity);
        Assert.False(scene.Song.Theme.EnablePolarityFlips);
        Assert.False(scene.Song.Theme.EnableKineticFx);
        host.Click(canvas);
        Assert.False(chrome.IsVisible);
        host.Click(canvas);
        Assert.True(chrome.IsVisible);
        host.Rotate(false);
        Assert.False(silk.IsAttachedToVisualTree());
        Assert.Null(silk.Scene);
        ThemeSettingsStore.SetDouble(KomaPlayback.KomaThemeId, KomaPlayback.KomaCameraIntensityKey, 1);
        ThemeSettingsStore.SetBool(KomaPlayback.KomaThemeId, KomaPlayback.KomaPolarityFlipKey, true);
        ThemeSettingsStore.SetBool(KomaPlayback.KomaThemeId, KomaPlayback.KomaKineticFxKey, true);
        Assert.Equal(0.5f, scene.Song.Theme.CameraIntensity);
        Assert.True(portrait.IsActive);
        AssertNoSurface();

        host.Rotate(true);
        Assert.Single(host.Expanded.GetVisualDescendants().OfType<SilkEffectControl>());
        host.Sheet.Collapse();
        host.Layout();
        AssertNoSurface();
        Assert.False(host.Player.IsSeamlessTransitionEnabled);
        host.AssertClean();

        void AssertNoSurface()
        {
            Assert.Empty(host.Expanded.GetVisualDescendants().OfType<SilkEffectControl>());
            Assert.Empty(host.Expanded.GetVisualDescendants().OfType<PendoloVisualizerControl>());
            Assert.False(host.Player.IsNowPlayingVisualizerEnabled);
        }

        void Choose(string title)
        {
            host.Click(stage.Get<Button>("ThemePicker"));
            Assert.Equal(["帧画", "凝彩", "绘光", "十四行诗", "浮名", "摆钟", "经典"],
                host.Actions.Items.Take(7).Select(item => item.Title));
            Assert.Equal(model.CurrentThemePresetName, Assert.Single(host.Actions.Items, item => item.Icon is not null).Title);
            host.TapTheme(title);
        }
    }

    [AvaloniaFact]
    public async Task LandscapeChromeWaitsForTheSheetThenHidesAfterFiveIdleSecondsAndWakesOnTapOrPause()
    {
        using var host = new Host();
        host.SetTrack();
        var model = host.View.Shell.NowPlaying;
        model.SelectedThemePreset = NowPlayingThemePreset.Pendolo;
        host.Rotate(true);
        host.Sheet.Expand();
        host.Layout();
        var stage = Assert.Single(host.Expanded.GetVisualDescendants().OfType<MobileLandscapeView>());
        var chrome = stage.Get<Grid>("Chrome");
        var canvas = stage.Get<Border>("VisualStage");
        var picker = stage.Get<Button>("ThemePicker");
        host.Player.IsPlayingAudio = true;
        host.Click(picker);
        await Task.Delay(5300, TestContext.Current.CancellationToken);
        host.Layout();
        Assert.True(chrome.IsVisible);
        var cancel = Assert.Single(host.Actions.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_Cancel");
        Assert.Equal("取消", cancel.Content);
        host.Click(cancel);
        Assert.Empty(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        Assert.True(chrome.IsVisible);
        await Task.Delay(5300, TestContext.Current.CancellationToken);
        host.Layout();
        Assert.False(chrome.IsVisible);
        host.Click(canvas);
        Assert.True(chrome.IsVisible);
        host.Click(canvas);
        Assert.False(chrome.IsVisible);
        host.Player.IsPlayingAudio = false;
        Assert.True(chrome.IsVisible);
        host.Click(canvas);
        Assert.True(chrome.IsVisible);
        host.Click(picker);
        host.Rotate(false);
        Assert.Empty(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        host.AssertClean();
    }

    [AvaloniaFact]
    public void FoliaPresetsShareOneSurfaceWithLiveBackdropSwitchingAndReleaseItOnRotationAndCollapse()
    {
        using var host = new Host();
        host.SetTrack();
        var model = host.View.Shell.NowPlaying;
        host.Player.SetNowPlayingVisualizerEnabled(false);
        model.SelectedThemePreset = NowPlayingThemePreset.Standard;
        const string lyric = "星河落在远方";
        host.Player.RenderLyricLines.Add(new LyricLine { Start = TimeSpan.Zero, Duration = TimeSpan.FromSeconds(40), Text = lyric });
        host.Player.RenderLyricLines.Add(new LyricLine { Start = TimeSpan.FromSeconds(40), Duration = TimeSpan.FromSeconds(5), Text = "夜空に星が光る" });
        host.Rotate(true);
        host.Sheet.Expand();
        host.Layout();
        foreach (var option in model.ThemePresets.Where(item => item.UsesFoliaBackdrop))
        {
            model.FoliaBackgroundModeIndex = 0;
            var stage = Assert.Single(host.Expanded.GetVisualDescendants().OfType<MobileLandscapeView>());
            Choose(option.DisplayName);
            Assert.Equal(option.Preset, SettingsManager.Settings.NowPlayingThemePreset);
            Assert.Equal(option.DisplayName, stage.Get<TextBlock>("ThemeName").Text);
            var silk = Assert.Single(stage.GetVisualDescendants().OfType<SilkEffectControl>());
            Assert.Equal(120, silk.TargetFrameRate);
#if DEBUG
            Assert.True(silk.CheckGlErrors);
#else
            Assert.False(silk.CheckGlErrors);
#endif
            Assert.True(silk.PaceExplicitRedraws);
            Assert.True(silk.Bounds.Width > 0 && silk.Bounds.Width <= 1280);
            Assert.Equal(option.Preset != NowPlayingThemePreset.Tempera, host.Player.IsNowPlayingVisualizerEnabled);
            var backdrop = Assert.IsType<LatentBackdropPass>(silk.BackdropPass);
            var scene = silk.Scene;
            switch (option.Preset)
            {
                case NowPlayingThemePreset.Tempera:
                    Assert.NotEmpty(Assert.IsType<TemperaEffectScene>(scene).Program.Paragraphs);
                    break;
                case NowPlayingThemePreset.Lumiere:
                    Assert.NotEmpty(Assert.IsType<LumiereEffectScene>(scene).Program.Paragraphs);
                    break;
                case NowPlayingThemePreset.Sonnet:
                    var sonnet = Assert.IsType<SonnetScene>(scene);
                    Assert.Equal(1f, sonnet.Tuning.TextureResolution);
                    var lines = sonnet.Program.Paragraphs.SelectMany(p => p.Lines).ToList();
                    Assert.Contains(lines, line => line.Line.FullText == lyric && line.Segments.Count != 0);
                    Assert.Contains(lines, line => line.Line.FullText == "夜空に星が光る" && line.Segments.Count != 0);
                    break;
                case NowPlayingThemePreset.Fume:
                    var fume = Assert.IsType<FumeVisualizerControl>(silk);
                    Assert.IsType<FumeEffectScene>(scene);
                    Assert.Same(host.Player, fume.Player);
                    Assert.True(fume.IsActive);
                    Assert.False(fume.ParallaxEnabled);
                    Assert.Equal(model.LyricColor, fume.LyricColor);
                    Assert.Equal(model.LyricFontFamily, fume.LyricFontFamily);
                    Assert.Equal(model.FumeTuning.HeroScale, fume.HeroScale);
                    var article = FumeArticleLayoutEngine.Build(host.Player.RenderLyricLines, 852, 393,
                        fume.LyricFontFamily.ToString(), 1, fume.HeroScale);
                    Assert.NotNull(article);
                    Assert.Equal(lyric, article.BlocksBySourceIndex[0].Line.Text);
                    break;
            }

            Choose("切换到模糊封面");
            Assert.Null(silk.BackdropPass);
            Assert.True(model.IsBlurredCoverBackground);
            Assert.True(Assert.Single(host.Expanded.GetVisualDescendants().OfType<AmbientCover>()).IsEffectivelyVisible);
            Choose("切换到动态材质");
            Assert.Same(backdrop, silk.BackdropPass);
            Assert.Same(scene, silk.Scene);
            Assert.True(model.IsLatentMaterialBackground);
            host.Rotate(false);
            AssertReleased(silk);
            host.Rotate(true);
            var next = Assert.Single(host.Expanded.GetVisualDescendants().OfType<SilkEffectControl>());
            Assert.NotSame(silk, next);
            Assert.IsType<LatentBackdropPass>(next.BackdropPass);
            host.Sheet.Collapse();
            host.Layout();
            AssertReleased(next);
            host.Sheet.Expand();
            host.Layout();

            void Choose(string title)
            {
                host.Click(stage.Get<Button>("ThemePicker"));
                host.TapTheme(title);
            }
        }
        host.AssertClean();

        void AssertReleased(SilkEffectControl surface)
        {
            Assert.False(surface.IsAttachedToVisualTree());
            Assert.Null(surface.Scene);
            Assert.Null(surface.BackdropPass);
            Assert.False(host.Player.IsNowPlayingVisualizerEnabled);
            Assert.Empty(host.Expanded.GetVisualDescendants().OfType<MobileLandscapeView>());
            Assert.Empty(host.Expanded.GetVisualDescendants().OfType<SilkEffectControl>());
        }
    }

    [Theory]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(165)]
    [InlineData(240)]
    public void LandscapeAnimationPacingRespectsRefreshAndFrameBudget(int refreshRate)
    {
        var pacer = new EffectFramePacer();
        var frames = Enumerable.Range(0, refreshRate).Count(i =>
            pacer.ShouldPresent(TimeSpan.FromSeconds((double)i / refreshRate), 120));
        Assert.Equal(Math.Min(refreshRate, 120), frames);
    }

    [AvaloniaFact]
    public async Task KomaWithoutAnOpenGlContextShowsADiagnosticAndAllowsSwitchingBack()
    {
        using var host = new Host();
        var song = host.SetTrack();
        host.Player.SetNowPlayingVisualizerEnabled(false);
        host.View.Shell.NowPlaying.SelectedThemePreset = NowPlayingThemePreset.Koma;
        host.Player.RenderLyricLines.Add(new LyricLine
        {
            Start = TimeSpan.Zero, Duration = TimeSpan.FromSeconds(40), Text = "星河落在远方"
        });
        host.Rotate(true);
        host.Sheet.Expand();
        host.Layout();
        var stage = Assert.Single(host.Expanded.GetVisualDescendants().OfType<MobileLandscapeView>());
        var silk = Assert.Single(stage.GetVisualDescendants().OfType<SilkEffectControl>());
        var scene = Assert.IsType<KomaEffectScene>(silk.Scene);
        Assert.Equal(song.DisplayTitle, scene.Song.Metadata.Title);
        Assert.Equal("星河落在远方", Assert.Single(scene.Song.Program.Shots).Line.Text);
        await Task.Delay(550, TestContext.Current.CancellationToken);
        host.Layout();
        Assert.Contains(stage.GetVisualDescendants().OfType<TextBlock>(),
            text => text.IsEffectivelyVisible && text.Text?.Contains("OpenGL") == true);
        host.Click(stage.Get<Button>("ThemePicker"));
        host.Actions.Items.Single(item => item.Title == "经典").OnClick!();
        host.CloseActions();
        Assert.Null(silk.Scene);
        Assert.False(host.Player.IsNowPlayingVisualizerEnabled);
        Assert.True(stage.Get<LyricView>("Karaoke").IsActive);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void LandscapeCollapseAndClassicRespectAnAlreadyEnabledVisualizer()
    {
        using var host = new Host();
        host.SetTrack();
        var model = host.View.Shell.NowPlaying;
        model.SelectedThemePreset = NowPlayingThemePreset.Pendolo;
        host.Player.SetNowPlayingVisualizerEnabled(true);
        host.Rotate(true);
        Assert.Null(host.Sheet.ExpandedContent);
        host.Sheet.Expand();
        host.Layout();
        var surface = Assert.Single(host.Expanded.GetVisualDescendants().OfType<PendoloVisualizerControl>());
        model.SelectedThemePreset = NowPlayingThemePreset.Standard;
        host.Layout();
        Assert.False(surface.IsAttachedToVisualTree());
        Assert.True(host.Player.IsNowPlayingVisualizerEnabled);
        var stage = Assert.Single(host.Expanded.GetVisualDescendants().OfType<MobileLandscapeView>());
        var slider = stage.Get<VelaElasticSlider>("ProgressSlider");
        var start = host.Center(slider);
        host.Drag(start, start.WithX(start.X + slider.Bounds.Width / 4));
        Assert.False(host.Player.IsDraggingProgress);
        Assert.InRange(host.Player.CurrentPositionSeconds, 150, 175);
        model.SelectedThemePreset = NowPlayingThemePreset.Pendolo;
        host.Layout();
        host.Sheet.Collapse();
        host.Layout();
        Assert.Empty(host.Expanded.GetVisualDescendants().OfType<PendoloVisualizerControl>());
        Assert.True(host.Player.IsNowPlayingVisualizerEnabled);
        host.AssertClean();
    }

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
        Assert.Equal(default, sheet.ExpandedSharedCornerRadius);
        Assert.Same(stack, sheet.BackdropTarget);
        Assert.Equal(new Size(393, 852), sheet.Bounds.Size);
        Assert.IsType<Grid>(sheet.SharedElementContent);
        var shared = Assert.Single(sheet.GetVisualDescendants().OfType<Border>(), b => b.Name == "PART_SharedElement");
        var from = Anchor(mini);
        Assert.Equal(new Size(40, 40), from.Bounds.Size);
        Assert.Equal(new CornerRadius(11), from.CornerRadius);
        Assert.Equal(0, shared.Opacity);

        var start = host.Center(mini);
        var middle = start.WithY(start.Y - 338);
        Assert.Null(sheet.ExpandedContent);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(middle, RawInputModifiers.LeftMouseButton);
        host.Layout();
        var cover = Anchor(host.Expanded);
        Assert.Equal(default, cover.CornerRadius);
        Assert.Equal(393, cover.Bounds.Width);
        Assert.InRange(cover.Bounds.Height, 450, 550);
        Assert.Equal(new Point(0, 0), cover.TranslatePoint(default, host.Expanded));
        Assert.Equal(0.5, sheet.ExpansionProgress, 3);
        Assert.Equal(1, shared.Opacity);
        var flight = Assert.Single(Assert.IsType<TransformGroup>(shared.RenderTransform).Children.OfType<ScaleTransform>());
        Assert.Equal((40 + cover.Bounds.Width) / 2, shared.Bounds.Width * flight.ScaleX, 2);
        Assert.Equal((40 + cover.Bounds.Height) / 2, shared.Bounds.Height * flight.ScaleY, 2);
        Assert.Equal(5.5, shared.CornerRadius.TopLeft * flight.ScaleX, 2);
        Assert.Same(cover.OpacityMask, Assert.IsType<Grid>(sheet.SharedElementContent).OpacityMask);
        Assert.Equal(0, from.Opacity);
        Assert.Equal(0, cover.Opacity);
        var transform = Assert.IsType<TransformGroup>(stack.RenderTransform);
        var scale = Assert.Single(transform.Children.OfType<ScaleTransform>());
        Assert.Equal(0.97, scale.ScaleX, 3);
        Assert.Null(stack.Clip);
        host.Window.MouseUp(middle, MouseButton.Left);
        host.Layout();
        Assert.True(sheet.IsExpanded);
        Assert.Equal(0.94, scale.ScaleY, 3);
        Assert.Equal(0, shared.Opacity);
        Assert.Equal(1, cover.Opacity);
        Assert.Equal(new Point(0, 0), host.Expanded.TranslatePoint(default, host.View));
        Assert.True(host.Center(host.Expanded.Get<Button>("Collapse")).Y >= 59 + 22);

        host.Click(host.Expanded.Get<Button>("LyricsDot"));
        var lyrics = Anchor(host.Expanded);
        Assert.True(lyrics.IsEffectivelyVisible);
        Assert.Equal(new Size(40, 40), lyrics.Bounds.Size);
        Assert.Equal(new CornerRadius(20), sheet.ExpandedSharedCornerRadius);
        Assert.Null(Assert.IsType<Grid>(sheet.SharedElementContent).OpacityMask);
        var grip = new Point(196, 69);
        host.Window.MouseDown(grip, MouseButton.Left);
        host.Window.MouseMove(grip.WithY(407), RawInputModifiers.LeftMouseButton);
        host.Layout();
        Assert.Equal(1, shared.Opacity);
        Assert.Equal(40, shared.Bounds.Width * flight.ScaleX, 2);
        Assert.Equal(0, lyrics.Opacity);
        host.Window.MouseMove(grip.WithY(650), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(grip.WithY(650), MouseButton.Left);
        host.Layout();
        Assert.False(sheet.IsExpanded);
        Assert.Equal(0, shared.Opacity);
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
    public void MiniPlayerHidesQueueAtMinimizeStartAndCoalescesSubpixelProgressTicks()
    {
        using var host = new Host();
        var player = host.Player;
        var sheet = host.Sheet;
        var mini = Assert.IsType<MobileMiniPlayerBar>(sheet.CollapsedContent);
        var queue = mini.Get<Button>("Queue");
        var progress = mini.Get<ProgressBar>("MiniProgress");

        host.SetTrack();
        Assert.True(queue.IsVisible);
        Assert.Equal(30, progress.Value);

        // Hiding happens at the start of minimize while width is still > 260 DIP, avoiding a mid-flight jump.
        sheet.MinimizeProgress = 0.1;
        host.Layout();
        Assert.True(mini.Bounds.Width > 260);
        Assert.False(queue.IsVisible);
        sheet.MinimizeProgress = 0;
        host.Layout();
        Assert.True(queue.IsVisible);

        // Tiny 16ms playback ticks below 0.5 DIP do not churn ProgressBar.Value while playing.
        player.IsPlayingAudio = true;
        player.CurrentPositionSeconds = 30.05;
        Assert.Equal(30, progress.Value);
        player.CurrentPositionSeconds = 31.0;
        Assert.Equal(31.0, progress.Value);

        // Pausing immediately syncs exact position.
        player.CurrentPositionSeconds = 31.05;
        Assert.Equal(31.0, progress.Value);
        player.IsPlayingAudio = false;
        Assert.Equal(31.05, progress.Value);

        // Rebinding a paused player above RangeBase's default Maximum (100) must not clamp Value to 100.
        mini.DataContext = null;
        player.TotalDurationSeconds = 320;
        player.CurrentPositionSeconds = 280;
        mini.DataContext = player;
        host.Layout();
        Assert.Equal(320, progress.Maximum);
        Assert.Equal(280, progress.Value);

        // While the full player is collapsed, 16ms playback ticks do not churn its hidden slider.
        sheet.Expand();
        host.Layout();
        sheet.Collapse();
        host.Layout();
        var fullSlider = host.Expanded.Get<VelaElasticSlider>("ProgressSlider");
        var collapsedValue = fullSlider.Value;
        player.IsPlayingAudio = true;
        player.CurrentPositionSeconds = 285;
        Assert.Equal(collapsedValue, fullSlider.Value);
        host.Sheet.Expand();
        host.Layout();
        Assert.Equal(320, fullSlider.Maximum);
        Assert.Equal(285, fullSlider.Value);
        player.CurrentPositionSeconds = 285.05;
        Assert.Equal(285, fullSlider.Value);
        player.IsPlayingAudio = false;
        Assert.Equal(285.05, fullSlider.Value);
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
        host.Click(expanded.Get<Button>("LyricsDot"));
        Assert.Empty(expanded.Get<LyricView>("Karaoke").Lines!);
        host.Click(expanded.Get<Button>("CoverDot"));
        Assert.True(expanded.Get<Grid>("ArtworkStage").IsEffectivelyVisible);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void PortraitDotsAndTouchDragsMoveBothPagesAndTheirSharedAnchor()
    {
        using var host = new Host();
        host.SetTrack();
        host.Sheet.Expand();
        host.Layout();
        var view = host.Expanded;
        Assert.Empty(view.GetVisualDescendants().OfType<VelaSegmentedControl>());
        var dots = view.Get<StackPanel>("PageIndicator");
        Assert.True(dots.IsEffectivelyVisible);
        Assert.Equal(["封面", "歌词"], dots.Children.OfType<Button>().Select(AutomationProperties.GetName));
        var pager = view.Get<Grid>("StagePager");
        var cover = view.Get<Grid>("ArtworkStage");
        var lyrics = view.Get<Grid>("LyricsStage");
        var karaoke = view.Get<LyricView>("Karaoke");
        var coverOffset = Assert.IsType<TranslateTransform>(cover.RenderTransform);
        var lyricsOffset = Assert.IsType<TranslateTransform>(lyrics.RenderTransform);
        var shade = view.Get<Border>("LyricsShade");
        var width = pager.Bounds.Width;
        var start = host.Center(pager);
        Assert.True(pager.ClipToBounds);
        CheckPage(false);
        host.Click(view.Get<Button>("LyricsDot"));
        CheckPage(true);
        host.Click(view.Get<Button>("CoverDot"));
        CheckPage(false);

        using (var finger = host.Window.TouchBegin(start))
        {
            host.Window.TouchMove(finger, start.WithX(start.X + 72));
            Assert.InRange(coverOffset.X, 1, 30);
            host.Window.TouchEnd(finger, start.WithX(start.X + 72));
        }
        CheckPage(false);
        using (var finger = host.Window.TouchBegin(start))
        {
            host.Window.TouchMove(finger, start.WithX(start.X - 15));
            Assert.Equal(-15, coverOffset.X, 2);
            host.Window.TouchEnd(finger, start.WithX(start.X - 15));
        }
        CheckPage(false);

        using (var finger = host.Window.TouchBegin(start))
        {
            var left = start.WithX(start.X - 120);
            host.Window.TouchMove(finger, left);
            host.Layout();
            Assert.True(cover.IsEffectivelyVisible && lyrics.IsEffectivelyVisible);
            Assert.Equal(-120, coverOffset.X, 2);
            Assert.Equal(width - 120, lyricsOffset.X, 2);
            Assert.Equal(120 / width, shade.Opacity, 3);
            Assert.False(karaoke.IsActive);
            // A diagonal finish after horizontal lock must not pull down the sheet.
            host.Window.TouchMove(finger, left.WithY(left.Y + 160));
            Assert.Equal(1, host.Sheet.ExpansionProgress);
            host.Window.TouchEnd(finger, left.WithY(left.Y + 160));
        }
        CheckPage(true);
        using (var finger = host.Window.TouchBegin(start))
        {
            var right = start.WithX(start.X + 125);
            host.Window.TouchMove(finger, right);
            host.Window.TouchEnd(finger, right);
        }
        CheckPage(false);
        host.AssertClean();

        void CheckPage(bool isLyrics)
        {
            host.Layout();
            Assert.True(host.Sheet.IsExpanded);
            Assert.Equal(isLyrics, view.IsLyricsPageActive);
            Assert.Equal(isLyrics, karaoke.IsActive);
            Assert.Equal(isLyrics ? -width : 0, coverOffset.X, 2);
            Assert.Equal(isLyrics ? 0 : width, lyricsOffset.X, 2);
            Assert.Equal(isLyrics ? 1 : 0, shade.Opacity);
            var anchor = Assert.Single(view.GetVisualDescendants().OfType<Border>(), VelaExpandableSheet.GetIsSharedAnchor);
            Assert.True((isLyrics ? lyrics : cover).IsVisualAncestorOf(anchor));
            var active = view.Get<Border>(isLyrics ? "LyricsMark" : "CoverMark");
            var inactive = view.Get<Border>(isLyrics ? "CoverMark" : "LyricsMark");
            Assert.True(active.Width > inactive.Width && active.Opacity > inactive.Opacity);
        }
    }

    [AvaloniaFact]
    public void FullBleedCoverOwnsAllTransportAndThePreviewOpensOnlyLyrics()
    {
        using var host = new Host();
        host.SetTrack();
        host.Sheet.Expand();
        host.Layout();
        var view = host.Expanded;
        var cover = view.Get<Grid>("ArtworkStage");
        var preview = view.Get<Button>("LyricPreview");
        var pager = view.Get<Grid>("StagePager");
        var slider = view.Get<VelaElasticSlider>("ProgressSlider");
        var transport = view.Get<Grid>("Transport");
        var play = view.ButtonFor(host.Player.TogglePlayPauseCommand);
        Assert.Empty(view.GetVisualDescendants().OfType<VelaGlassCard>());
        Assert.Equal(393, pager.Bounds.Width);
        Assert.IsType<LinearGradientBrush>(view.Get<Border>("ArtworkAnchor").OpacityMask);
        Assert.Equal(25, view.Get<TextBlock>("SongTitle").FontSize);
        Assert.False(preview.IsVisible);
        Assert.True(cover.IsVisualAncestorOf(slider));
        Assert.True(cover.IsVisualAncestorOf(transport));
        Assert.Equal(new Size(64, 64), play.Bounds.Size);
        Assert.Equal(new CornerRadius(32), play.CornerRadius);
        Assert.Equal(new Thickness(1), play.BorderThickness);
        var metadata = view.Get<StackPanel>("Metadata");
        Assert.Equal(["Quality", "AudioEffects", "Speed"], metadata.Children.Select(c => c.Name));
        Assert.All(metadata.Children, c => Assert.InRange(c.Bounds.Width, 44, 80));
        var utilities = view.Get<Grid>("Utilities");
        Assert.Equal(5, utilities.Children.Count);
        Assert.All(utilities.Children, c => Assert.Equal(new Size(44, 44), c.Bounds.Size));
        Assert.True(utilities.IsVisualAncestorOf(view.Get<Button>("CommentsButton")));
        Assert.True(utilities.IsVisualAncestorOf(view.ButtonFor(host.View.Shell.Profile.OpenEqualizerCommand)));
        host.Player.CurrentLyricLine = new LyricLineViewModel { Content = "星河落在远方" };
        host.Layout();
        Assert.True(preview.IsEffectivelyVisible);
        var text = view.Get<TextBlock>("PreviewText");
        Assert.Equal("星河落在远方", text.Text);
        Assert.Equal(1, text.MaxLines);
        host.Click(preview);
        Assert.True(view.IsLyricsPageActive);
        Assert.False(cover.IsVisible);
        Assert.False(slider.IsEffectivelyVisible);
        Assert.False(transport.IsEffectivelyVisible);
        Assert.False(play.IsEffectivelyVisible);
        var karaoke = view.Get<LyricView>("Karaoke");
        Assert.True(karaoke.IsActive);
        Assert.True(karaoke.Bounds.Height >= 650);
        var bar = view.Get<StackPanel>("LyricsBar");
        Assert.Equal(3, bar.Children.Count);
        Assert.True(bar.IsVisualAncestorOf(view.ButtonFor(host.View.Shell.NowPlaying.ToggleLyricDisplayModeCommand)));
        Assert.True(bar.IsVisualAncestorOf(view.Get<Button>("LyricOffsetButton")));
        Assert.True(host.Center(bar).Y + bar.Bounds.Height / 2 <= 852 - 34);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void QuickSeekUsesTheWholePillOnFirstTouchAndMouseClick()
    {
        using var host = new Host();
        host.SetTrack();
        for (var i = 0; i < 24; i++)
            host.Player.RenderLyricLines.Add(new LyricLine
            {
                Start = TimeSpan.FromSeconds(i * 5), Duration = TimeSpan.FromSeconds(5), Text = $"我们沿着海岸第 {i} 行"
            });
        host.Sheet.Expand();
        host.Layout();
        host.Click(host.Expanded.Get<Button>("LyricsDot"));
        var lyrics = host.Expanded.Get<LyricView>("Karaoke");
        var start = host.Center(lyrics);
        using (var finger = host.Window.TouchBegin(start))
        {
            var end = start.WithY(start.Y - 160);
            host.Window.TouchMove(finger, end);
            host.Window.TouchEnd(finger, end);
        }
        host.Layout();
        var layer = Part<Canvas>("PART_SeekIndicatorLayer");
        var line = Part<Border>("PART_SeekIndicatorLine");
        var panel = Part<Border>("PART_SeekIndicatorPanel");
        var button = Part<Button>("PART_SeekIndicatorButton");
        var time = Part<TextBlock>("PART_SeekIndicatorTime");
        Assert.True(layer.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        Assert.Equal(new Size(92, 36), panel.Bounds.Size);
        Assert.Equal(panel.Bounds.Size, button.Bounds.Size);
        Assert.Equal(new Thickness(12, 0), button.Padding);
        Assert.Equal(393 - 10, panel.Bounds.Right);
        Assert.Equal(panel.Bounds.Left - 8, line.Bounds.Right);
        Assert.Equal(1, line.Bounds.Height);
        Assert.False(line.IsHitTestVisible);
        var triangle = Assert.Single(button.GetVisualDescendants().OfType<PathIcon>());
        Assert.True(host.Center(time).X + time.Bounds.Width / 2 < host.Center(triangle).X - triangle.Bounds.Width / 2);
        Assert.InRange(host.Center(time).Y, host.Center(panel).Y - 1, host.Center(panel).Y + 1);
        Assert.InRange(Math.Abs(host.Center(line).Y - host.Center(panel).Y), 0, 1);
        var target = TimeSpan.ParseExact(time.Text!, @"mm\:ss", null);
        Assert.True(target > host.Player.CurrentPosition);
        var timestamp = host.Center(time);
        using (var tap = host.Window.TouchBegin(timestamp))
            host.Window.TouchEnd(tap, timestamp);
        host.Layout();
        Assert.Equal(target, host.Player.CurrentPosition);
        Assert.False(layer.IsVisible);
        Assert.True(host.Expanded.IsLyricsPageActive && host.Sheet.IsExpanded);
        lyrics.ScrollBy(120);
        host.Layout();
        var previous = TimeSpan.ParseExact(time.Text!, @"mm\:ss", null);
        Assert.True(previous < target);
        host.Click(triangle);
        Assert.Equal(previous, host.Player.CurrentPosition);
        Assert.False(layer.IsVisible);
        host.AssertClean();

        T Part<T>(string name) where T : Control =>
            Assert.Single(lyrics.GetVisualDescendants().OfType<T>(), c => c.Name == name);
    }

    [AvaloniaFact]
    public void VerticalTouchScrollsPopulatedLyricsWithoutMovingThePagerOrSheet()
    {
        using var host = new Host();
        host.SetTrack();
        for (var i = 0; i < 16; i++)
            host.Player.RenderLyricLines.Add(new LyricLine
            {
                Start = TimeSpan.FromSeconds(i * 5), Duration = TimeSpan.FromSeconds(5), Text = $"第 {i} 行"
            });
        host.Sheet.Expand();
        host.Layout();
        var view = host.Expanded;
        host.Click(view.Get<Button>("LyricsDot"));
        var karaoke = view.Get<LyricView>("Karaoke");
        var line = Assert.Single(karaoke.GetVisualDescendants().OfType<LyricLineControl>(), l => l.Line == karaoke.ActiveLine);
        var start = host.Center(line);
        using var finger = host.Window.TouchBegin(start);
        var up = start.WithY(start.Y - 60);
        host.Window.TouchMove(finger, up);
        host.Layout();
        Assert.Equal(up.Y, host.Center(line).Y, 1);
        var down = start.WithY(start.Y + 50);
        host.Window.TouchMove(finger, down);
        host.Layout();
        Assert.Equal(down.Y, host.Center(line).Y, 1);
        Assert.Equal(1, host.Sheet.ExpansionProgress);
        host.Window.TouchEnd(finger, down);
        host.Layout();
        Assert.True(view.IsLyricsPageActive && karaoke.IsActive);
        Assert.Equal(30, host.Player.CurrentPositionSeconds);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void PortraitVerticalDragBelongsToTheSheetAndSeekBypassesThePager()
    {
        using var host = new Host();
        host.SetTrack();
        host.Sheet.Expand();
        host.Layout();
        var view = host.Expanded;
        var slider = host.Center(view.Get<VelaElasticSlider>("ProgressSlider"));
        host.Drag(slider.WithX(slider.X + 100), slider.WithX(slider.X - 100));
        Assert.False(view.IsLyricsPageActive);
        Assert.True(host.Sheet.IsExpanded);
        var start = host.Center(view.Get<Grid>("StagePager")).WithY(220);
        using var finger = host.Window.TouchBegin(start);
        host.Window.TouchMove(finger, start.WithY(295));
        Assert.InRange(host.Sheet.ExpansionProgress, 0.7, 0.99);
        var end = new Point(start.X - 110, 730);
        host.Window.TouchMove(finger, end);
        host.Window.TouchEnd(finger, end);
        host.Layout();
        Assert.False(host.Sheet.IsExpanded);
        Assert.False(view.IsLyricsPageActive);
        Assert.False(view.Get<LyricView>("Karaoke").IsActive);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void KaraokeFollowsPlayerAndTappingALineSeeks()
    {
        using var host = new Host();
        var player = host.Player;
        var model = host.View.Shell.NowPlaying;
        host.SetTrack();
        host.Sheet.Expand();
        host.Layout();
        var expanded = host.Expanded;
        Assert.Same(model, expanded.DataContext);
        Assert.Equal("起风了", expanded.Get<TextBlock>("SongTitle").Text);
        var cover = expanded.Get<Grid>("ArtworkStage");
        var lyrics = expanded.Get<Grid>("LyricsStage");
        var karaoke = expanded.Get<LyricView>("Karaoke");
        Assert.True(cover.IsEffectivelyVisible);
        Assert.False(karaoke.IsActive);
        var artwork = expanded.Get<Image>("Artwork");
        Assert.Equal(Stretch.UniformToFill, artwork.Stretch);
        Assert.Equal(393, expanded.Get<Border>("ArtworkAnchor").Bounds.Width);
        player.IsPlayingAudio = true;
        Assert.True(karaoke.IsPositionClockRunning);
        player.IsPlayingAudio = false;
        Assert.Equal(393, expanded.Get<Border>("ArtworkAnchor").Bounds.Width);
        Assert.Same(player.CurrentPlayingSong, expanded.ButtonFor(host.View.Shell.ShowSongActionsCommand).CommandParameter);
        Assert.Equal(64, expanded.ButtonFor(player.TogglePlayPauseCommand).Bounds.Width);
        host.Click(expanded.Get<Button>("LyricsDot"));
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
        host.Click(expanded.Get<Button>("CoverDot"));
        Assert.True(cover.IsVisible);
        Assert.False(karaoke.IsActive);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void ClassicLyricsWrapLongLinesAndRespectCenterAlignment()
    {
        using var host = new Host();
        var player = host.Player;
        var model = host.View.Shell.NowPlaying;
        model.LyricFontSize = 36;
        model.LyricTextAlignment = TextAlignment.Center;
        host.SetTrack();
        host.Sheet.Expand();
        host.Layout();

        var expanded = host.Expanded;
        host.Click(expanded.Get<Button>("LyricsDot"));
        var karaoke = expanded.Get<LyricView>("Karaoke");
        Assert.True(karaoke.IsActive);

        static LyricLine TimedLine(string text, TimeSpan start)
        {
            var words = text.Select((ch, i) => new LyricWord
            {
                Text = ch.ToString(),
                Start = start + TimeSpan.FromMilliseconds(i * 250),
                Duration = TimeSpan.FromMilliseconds(250)
            }).ToArray();
            return new LyricLine
            {
                Text = text,
                Start = start,
                Duration = TimeSpan.FromSeconds(5),
                Words = words
            };
        }

        var shortLine = TimedLine("Hi", TimeSpan.Zero);
        // Use ASCII wide glyphs so unwrapped width reliably exceeds 393px even on Linux CI runners without CJK fonts.
        var longLine = TimedLine(new string('W', 24), TimeSpan.FromSeconds(5));
        player.RenderLyricLines.Add(shortLine);
        player.RenderLyricLines.Add(longLine);
        player.CurrentPositionSeconds = 8;
        host.Layout();

        // Containers inside Canvas must be constrained to LyricView's viewport width (never left as NaN).
        for (var i = 0; i < player.RenderLyricLines.Count; i++)
        {
            var container = Assert.IsAssignableFrom<Control>(karaoke.ContainerFromIndex(i));
            Assert.Equal(karaoke.Bounds.Width, container.Width, precision: 2);
            Assert.Equal(karaoke.Bounds.Width, container.Bounds.Width, precision: 2);
        }

        // The long active KRC line must wrap onto multiple rows with every word inside the viewport.
        var activeControl = Assert.Single(
            karaoke.GetVisualDescendants().OfType<LyricLineControl>(),
            item => ReferenceEquals(item.Line, longLine));
        var wordBlocks = activeControl.GetVisualDescendants().OfType<KaraokeTextBlock>().ToList();
        Assert.Equal(24, wordBlocks.Count);
        Assert.True(wordBlocks.Sum(static w => w.Bounds.Width) > activeControl.Bounds.Width);
        Assert.True(wordBlocks[^1].Bounds.Bottom > wordBlocks[0].Bounds.Bottom);

        foreach (var word in wordBlocks)
        {
            var topLeft = word.TranslatePoint(new Point(0, 0), karaoke);
            var bottomRight = word.TranslatePoint(new Point(word.Bounds.Width, word.Bounds.Height), karaoke);
            Assert.NotNull(topLeft);
            Assert.NotNull(bottomRight);
            Assert.True(topLeft.Value.X >= 0d && bottomRight.Value.X <= karaoke.Bounds.Width + 0.5d);
        }

        // Center-aligned short line must be centered rather than pinned to the left edge.
        player.CurrentPositionSeconds = 1;
        host.Layout();
        var shortControl = Assert.Single(
            karaoke.GetVisualDescendants().OfType<LyricLineControl>(),
            item => ReferenceEquals(item.Line, shortLine));
        var shortWords = shortControl.GetVisualDescendants().OfType<KaraokeTextBlock>().ToList();
        var firstWordLeft = shortWords[0].TranslatePoint(new Point(0, 0), karaoke)!.Value.X;
        var lastWordRight = shortWords[^1].TranslatePoint(new Point(shortWords[^1].Bounds.Width, 0), karaoke)!.Value.X;
        Assert.InRange((firstWordLeft + lastWordRight) / 2d, karaoke.Bounds.Width / 2d - 2d, karaoke.Bounds.Width / 2d + 2d);
        host.AssertClean();
    }

    [AvaloniaFact]
    public async Task ArtworkPrewarmsWhileCollapsedAndReusesTheSameBitmapAcrossFiveFlights()
    {
        using var host = new Host();
        var song = host.SetTrack();
        Assert.False(host.Sheet.IsExpanded);
        Assert.Null(host.Sheet.ExpandedContent);
        song.Cover = "avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg";
        await host.WaitForArtworkAsync(host.View.TrackCover);
        var backdrop = Assert.Single(host.Expanded.GetVisualDescendants().OfType<AmbientCover>());
        for (var i = 0; i < 100 && backdrop.Source == null; i++)
        {
            await Task.Delay(15, TestContext.Current.CancellationToken);
            host.Layout();
        }
        Assert.NotNull(backdrop.Source);
        var warmed = backdrop.Source;
        Assert.NotSame(host.Expanded.Get<Image>("Artwork").Source, warmed);
        var changes = 0;
        backdrop.PropertyChanged += (_, change) =>
        {
            if (change.Property == Image.SourceProperty) changes++;
        };
        for (var i = 0; i < 5; ++i)
        {
            host.Sheet.Expand();
            host.Layout();
            Assert.Same(warmed, backdrop.Source);
            host.Sheet.Collapse();
            host.Layout();
            Assert.Same(warmed, backdrop.Source);
        }
        host.Sheet.Expand();
        host.Layout();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(0, changes);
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
        var countdown = view.Get<TextBlock>("SleepLabel");
        Assert.True(countdown.IsEffectivelyVisible);
        Assert.Matches(@"^\d{2}:\d{2}$", countdown.Text!);
        host.Click(view.Get<Button>("Sleep"));
        host.Actions.Items.Single(item => item.Title == "关闭定时").OnClick!();
        host.CloseActions();
        Assert.False(timer.IsScheduled);
        Assert.False(countdown.IsVisible);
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
        var dialog = host.View.Get<VelaDialogHost>("DialogHost");
        host.Click(view.Get<Button>("ClearQueueButton"));
        Assert.True(dialog.IsDialogOpen);
        Assert.Single(player.PlaybackQueue);
        host.Click(Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Content is "清空"));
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
    public async Task QueueSheetJumpsToAnotherSongWithoutRebuildingTheQueue()
    {
        using var host = new Host();
        using var probe = new PlaybackProbe();
        var player = host.Player;
        var songs = new[] { host.SetTrack(), probe.Song, new SongItem { Name = "下一首", Hash = "next" } };
        player.PlaybackQueue.AddRange(songs);
        host.View.Shell.OpenQueueCommand.Execute(null);
        host.Layout();
        var sheet = Assert.Single(host.View.GetVisualDescendants().OfType<MobilePlaybackQueueSheet>());
        var play = Assert.Single(sheet.GetVisualDescendants().OfType<Button>(),
            b => b.Command == player.PlaySongCommand && ReferenceEquals(b.CommandParameter, probe.Song));
        await probe.AssertSelectionAsync(player, songs, play, host.Click, preserveQueue: true);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void QueueSheetHighlightsOnlyActiveDuplicateSongInstance()
    {
        using var host = new Host();
        var player = host.Player;
        var dup1 = new SongItem { Name = "重复歌-前", Hash = "dup-hash", Cover = null };
        var mid = new SongItem { Name = "中间歌", Hash = "mid-hash", Cover = null };
        var dup2 = new SongItem { Name = "重复歌-后", Hash = "dup-hash", Cover = null };
        player.PlaybackQueue.AddRange([dup1, mid, dup2]);
        player.CurrentPlayingSong = dup2;

        host.View.Shell.OpenQueueCommand.Execute(null);
        host.Layout();
        var view = Assert.Single(host.View.GetVisualDescendants().OfType<MobilePlaybackQueueSheet>());
        var list = view.Get<ListBox>("Queue");

        var highlight = Assert.Single(list.GetVisualDescendants().OfType<Border>(), b => b.Name == "Highlight" && b.IsVisible);
        Assert.Same(dup2, highlight.DataContext);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void PlaybackArtworkUsesHighQualityInterpolationAcrossLayouts()
    {
        using var host = new Host();
        host.SetTrack();
        host.Sheet.Expand();
        host.Layout();
        AssertHighQuality(host.Expanded.Get<Image>("Artwork"));
        AssertHighQuality(Assert.Single(host.Expanded.Get<StackPanel>("LyricsBar").GetVisualDescendants().OfType<Image>()));
        AssertHighQuality(Assert.Single(Assert.IsType<Grid>(host.Sheet.SharedElementContent).GetVisualDescendants().OfType<Image>()));
        host.View.Shell.NowPlaying.SelectedThemePreset = NowPlayingThemePreset.Standard;
        host.Rotate(true);
        var landscape = Assert.Single(host.Expanded.GetVisualDescendants().OfType<MobileLandscapeView>());
        AssertHighQuality(Assert.Single(landscape.Get<Grid>("Classic").GetVisualDescendants().OfType<Image>()));
        host.AssertClean();

        static void AssertHighQuality(Image image) =>
            Assert.Equal(BitmapInterpolationMode.HighQuality, RenderOptions.GetBitmapInterpolationMode(image));
    }

    [AvaloniaFact]
    public void RoamingBackdropDoesNotMoveChannelsWhenArtworkArrives()
    {
        using var host = new Host();
        var fm = OpenRoaming(host);
        var channel = fm.Get<Image>("ChannelArtwork");
        var before = host.Center(channel);
        var ambient = fm.GetVisualDescendants().OfType<AmbientCover>().First();
        using var frame = host.Window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        ambient.Source = frame;
        host.Layout();
        Assert.Equal(before, host.Center(channel));
        host.AssertClean();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RoamingPullRefreshesChannelsAndOnlySignedInFm(bool signedIn)
    {
        using var host = new Host();
        var shell = host.View.Shell;
        var daily = shell.DailyRecommend;
        if (signedIn)
            SignIn(daily);
        var fm = OpenRoaming(host);
        var refresh = fm.Get<VelaPullToRefresh>("RoamingRefresh");
        Assert.Same(shell.RefreshRoamingCommand, refresh.RefreshCommand);
        Assert.Same(host.View.ActiveScroll, refresh.Content);
        var discover = shell.Discover;
        var previous = discover.TopCards[1];
        previous.CardId = 2;
        discover.SelectTopCardCommand.Execute(previous);
        var transport = new ChannelTransport();
        DiscoveryClient(discover) = new RecommendClient(transport, SessionManager(daily));

        var start = host.Center(fm.Get<Border>("FmArtworkFrame"));
        using var finger = host.Window.TouchBegin(start);
        host.Window.TouchMove(finger, start + new Vector(0, 80));
        host.Layout();
        host.Window.TouchMove(finger, start + new Vector(0, 200));
        host.Layout();
        host.Window.TouchEnd(finger, start + new Vector(0, 200));
        host.Layout();
        Assert.True(refresh.IsRefreshing);
        Assert.True(shell.RefreshRoamingCommand.IsRunning);
        Assert.True(discover.RetryTopCardsCommand.IsRunning);
        Assert.Equal(signedIn, daily.RefreshPersonalFmCommand.ExecutionTask != null);
        Assert.Same(previous, discover.ActiveTopCard);

        transport.Release.SetResult();
        await shell.RefreshRoamingCommand.ExecutionTask!.WaitAsync(TestContext.Current.CancellationToken);
        host.Layout();
        Assert.False(refresh.IsRefreshing);
        Assert.False(shell.RefreshRoamingCommand.IsRunning);
        Assert.False(daily.IsFmLoading);
        Assert.False(discover.IsTopCardsLoading);
        Assert.NotSame(previous, discover.ActiveTopCard);
        Assert.Equal(2, discover.ActiveTopCard?.CardId);
        Assert.Same(discover.ActiveTopCard, Assert.Single(discover.TopCards, card => card.IsActive));
        Assert.Equal("新推荐", Assert.Single(discover.ActiveTopCard!.Songs).Name);

        transport.Fail = true;
        var active = discover.ActiveTopCard;
        await shell.RefreshRoamingCommand.ExecuteAsync(null);
        host.Layout();
        Assert.False(refresh.IsRefreshing);
        Assert.Same(active, discover.ActiveTopCard);
        host.AssertClean();
    }

    private sealed class ChannelTransport : IKgTransport
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Fail { get; set; }

        public async Task<JsonElement> SendAsync(KgRequest request)
        {
            await Release.Task;
            if (Fail)
                throw new HttpRequestException();
            return JsonSerializer.SerializeToElement(new { song_list = new[] { new { songname = "新推荐" } } });
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_discoveryClient")]
    private static extern ref RecommendClient DiscoveryClient(DiscoverViewModel discover);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sessionManager")]
    private static extern ref KgSessionManager SessionManager(DailyRecommendViewModel daily);

    private static void SignIn(DailyRecommendViewModel daily)
    {
        var session = SessionManager(daily).Session;
        session.UserId = "42";
        session.Token = "test";
    }

    [AvaloniaFact]
    public async Task RoamingFmTunesAndShowsTheCurrentTransportWithoutUpcomingPreview()
    {
        using var host = new Host();
        var daily = host.View.Shell.DailyRecommend;
        SignIn(daily);
        var fm = OpenRoaming(host);
        var mode = fm.ButtonFor(daily.CyclePersonalFmModeCommand);
        var pool = fm.ButtonFor(daily.TogglePersonalFmSongPoolCommand);
        Assert.True(mode.IsEffectivelyVisible && pool.IsEffectivelyVisible);
        Assert.Equal(daily.FmModeShortLabel, mode.Content);
        Assert.Equal(daily.FmSongPoolButtonText, pool.Content);
        var retry = Assert.Single(fm.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "重新获取");
        Assert.True(retry.IsEffectivelyVisible);
        Assert.Same(daily.RefreshPersonalFmCommand, retry.Command);
        daily.IsFmLoading = true;
        host.Layout();
        Assert.False(mode.IsEffectivelyEnabled || pool.IsEffectivelyEnabled);
        Assert.False(retry.IsEffectivelyVisible);
        Assert.Contains(fm.GetVisualDescendants().OfType<VelaSpinnerRing>(), ring => ring.IsEffectivelyVisible && ring.IsActive);
        daily.IsFmLoading = false;
        var songs = Enumerable.Range(1, 5).Select(i => new SongItem { Name = $"推荐 {i}", Singer = "歌手" }).ToArray();
        daily.PersonalFmSongs.Add(songs[0]);
        daily.CurrentFmPreviewSong = songs[0];
        host.Layout();
        Assert.Empty(Upcoming());
        Assert.False(retry.IsEffectivelyVisible);
        Assert.Equal("开启漫游", VisiblePlay().Content);
        Assert.True(mode.IsEffectivelyEnabled && pool.IsEffectivelyEnabled);
        var artwork = fm.Get<Image>("FmArtwork");
        Assert.Equal(new Size(184, 184), fm.Get<Border>("FmArtworkFrame").Bounds.Size);
        await host.WaitForArtworkAsync(artwork);
        Assert.Equal(new Size(184, 184), artwork.Bounds.Size);
        Assert.Equal(BitmapInterpolationMode.HighQuality, RenderOptions.GetBitmapInterpolationMode(artwork));
        daily.PersonalFmSongs.AddRange(songs.Skip(1));
        host.Layout();
        Assert.Equal(songs.Skip(1).Take(3), Upcoming());
        Assert.True(fm.Get<Button>("UpcomingSleeve0Button").IsEffectivelyVisible);
        Assert.True(fm.Get<Button>("NextApproachingCue").IsEffectivelyVisible);
        daily.PersonalFmSongs.RemoveAt(0);
        daily.CurrentFmPreviewSong = songs[1];
        daily.IsFmActive = true;
        host.Player.IsPlayingAudio = true;
        host.Layout();
        Assert.Equal(songs.Skip(2).Take(3), Upcoming());
        Assert.Equal(songs[1].DisplayTitle, fm.Get<TextBlock>("FmTitle").Text);
        Assert.Same(PlayerIcons.Pause, Assert.IsType<PathIcon>(VisiblePlay().Content).Data);
        Assert.True(fm.ButtonFor(daily.DislikePersonalFmCommand).IsEffectivelyVisible);
        Assert.True(fm.ButtonFor(host.Player.PlayNextCommand).IsEffectivelyVisible);
        Assert.True(fm.ButtonFor(host.Player.ToggleLikeCommand).IsEffectivelyVisible);
        host.AssertClean();

        Button VisiblePlay() => Assert.Single(fm.GetVisualDescendants().OfType<Button>(),
            b => b.Command == daily.PlayPersonalFmCommand && b.IsEffectivelyVisible);
        SongItem[] Upcoming() => fm.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Command == daily.SelectPersonalFmSongCommand && b.IsEffectivelyVisible)
            .Select(b => Assert.IsType<SongItem>(b.CommandParameter)).ToArray();
    }

    [AvaloniaFact]
    public void RoamingKeepsPersonalFmAndShowsLoadingAndRetryForEmptyChannels()
    {
        using var host = new Host();
        var shell = host.View.Shell;
        shell.SelectedTabIndex = 1;
        shell.Discover.IsTopCardsLoading = true;
        host.Layout();
        var fm = Assert.Single(host.View.GetVisualDescendants().OfType<MobilePersonalFmView>());
        var daily = shell.DailyRecommend;
        Assert.Same(daily, fm.DataContext);
        Assert.Same(shell.Player, daily.Player);
        Assert.True(fm.ButtonFor(shell.Profile.OpenLoginCommand).IsEffectivelyVisible);
        var rail = fm.Get<VelaSegmentedControl>("RoamingChannelRail");
        Assert.Equal(0, rail.SelectedIndex);
        Assert.DoesNotContain(fm.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "今日推荐");
        Assert.DoesNotContain(fm.GetVisualDescendants().OfType<Image>(), img =>
            img.Source is Avalonia.Media.Imaging.Bitmap && img.Bounds.Width == 166);
        var skeleton = Assert.Single(fm.GetVisualDescendants().OfType<VelaSkeleton>());
        var retry = fm.ButtonFor(shell.Discover.RetryTopCardsCommand);
        Assert.True(skeleton.IsEffectivelyVisible);
        Assert.False(retry.IsEffectivelyVisible);
        Assert.False(fm.ButtonFor(shell.Discover.OpenActiveTopCardCommand).IsEffectivelyVisible);
        shell.Discover.IsTopCardsLoading = false;
        host.Layout();
        Assert.False(skeleton.IsEffectivelyVisible);
        Assert.True(retry.IsEffectivelyVisible);
        host.Click(retry);
        Assert.NotNull(shell.Discover.RetryTopCardsCommand.ExecutionTask);
        var song = host.SetTrack();
        daily.PersonalFmSongs.Add(song);
        daily.PersonalFmSongs.Add(new SongItem { Name = "一首非常长会超出胶囊控件宽度的即将漫游测试歌曲名", Singer = "测试歌手", Hash = "fm-upcoming" });
        daily.CurrentFmPreviewSong = song;
        daily.IsFmActive = true;
        shell.Player.CurrentLyricLine = new LyricLineViewModel { Content = "正在唱的这一句" };
        host.Layout();
        Assert.True(fm.Get<StackPanel>("PersonalStreamSection").IsEffectivelyVisible);
        Assert.False(fm.Get<StackPanel>("ChannelStreamSection").IsEffectivelyVisible);
        Assert.Equal(song.DisplayTitle, fm.Get<TextBlock>("FmTitle").Text);
        Assert.Equal(shell.Player.CurrentLyricLine.Content, fm.Get<TextBlock>("FmLyric").Text);
        Assert.NotNull(fm.ButtonFor(daily.DislikePersonalFmCommand));
        Assert.NotNull(fm.ButtonFor(shell.Player.PlayNextCommand));
        Assert.NotNull(fm.ButtonFor(shell.Player.ToggleLikeCommand));
        host.AssertClean();
    }

    [AvaloniaFact]
    public async Task RoamingSwitchesChannelsPushesImmersiveDetailAndReturnsToTheSameTab()
    {
        using var host = new Host();
        var shell = host.View.Shell;
        var discover = shell.Discover;
        var fm = OpenRoaming(host);
        var scroll = fm.Get<ScrollViewer>("TabScroll");
        var rail = fm.Get<VelaSegmentedControl>("RoamingChannelRail");
        var segments = rail.GetVisualDescendants().OfType<VelaSegmentedItem>().ToArray();
        Assert.Equal(["私人漫游", ..discover.TopCards.Select(c => c.TagLabel)],
            segments.Select(item => Assert.IsType<RoamChannelOption>(item.DataContext).Label));
        Assert.Equal(0, rail.SelectedIndex);
        Assert.True(fm.Get<StackPanel>("PersonalStreamSection").IsEffectivelyVisible);
        Assert.False(fm.Get<StackPanel>("ChannelStreamSection").IsEffectivelyVisible);

        // Select channel #1 (TopCards[0]) -> unified stream swaps cleanly to channel 0
        rail.SelectedIndex = 1;
        host.Layout();
        Assert.False(fm.Get<StackPanel>("PersonalStreamSection").IsEffectivelyVisible);
        Assert.True(fm.Get<StackPanel>("ChannelStreamSection").IsEffectivelyVisible);
        Assert.Contains(fm.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == discover.TopCards[0].Description);

        // Select channel #2 (TopCards[1]) -> stage + unified stream stay in lockstep
        discover.TopCards[1].Description = discover.TopCards[1].Title;
        rail.SelectedIndex = 2;
        host.Layout();
        var card = discover.TopCards[1];
        Assert.Same(card, discover.ActiveTopCard);
        Assert.Equal(2, rail.SelectedIndex);
        Assert.Single(fm.Get<StackPanel>("ChannelStreamSection").GetVisualDescendants().OfType<TextBlock>(), t => t.Text == card.Title);
        Assert.Contains(fm.Get<StackPanel>("ChannelStreamSection").GetVisualDescendants().OfType<TextBlock>(), t => t.Text == card.TrackCountText);
        await host.WaitForArtworkAsync(fm.Get<Image>("ChannelArtwork"));
        Assert.Equal(new Size(64, 64), fm.Get<Image>("ChannelArtwork").Bounds.Size);
        Assert.Equal(card.PreviewSongs,
            fm.Get<StackPanel>("ChannelStreamSection").GetVisualDescendants().OfType<MobileMediaInfo>().Select(info => info.DataContext));
        discover.IsTopCardsLoading = true;
        host.Layout();
        Assert.False(Assert.Single(fm.GetVisualDescendants().OfType<VelaSkeleton>()).IsEffectivelyVisible);
        discover.IsTopCardsLoading = false;
        scroll.ScrollToEnd();
        host.Layout();
        var actions = Assert.Single(fm.Get<StackPanel>("ChannelStreamSection").GetVisualDescendants().OfType<Button>(), b =>
            b.Command == shell.ShowSongActionsCommand && ReferenceEquals(b.CommandParameter, card.Songs[1]));
        host.Click(actions);
        Assert.NotEmpty(host.Actions.Items);
        host.CloseActions();
        var stack = host.View.Get<VelaNavigationStack>("MainNavStack");
        host.Click(fm.ButtonFor(discover.OpenActiveTopCardCommand));
        Assert.Equal(2, stack.Depth);
        var detail = Assert.IsType<MobileCollectionDetailView>(stack.CurrentContent);
        Assert.Same(discover, detail.DataContext);
        Assert.Same(card, discover.SelectedTopCard);
        Assert.Contains(detail.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == card.TrackCountText);
        Assert.Equal(card.Songs, detail.Get<MobileTrackList>("Tracks").Songs);
        var back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
        host.Window.RaiseEvent(back);
        host.Layout();
        Assert.True(back.Handled);
        Assert.Equal(1, stack.Depth);
        Assert.False(discover.IsShowingSongs);
        Assert.Equal(1, shell.SelectedTabIndex);
        Assert.Same(scroll, host.View.ActiveScroll);
        Assert.Same(card, discover.ActiveTopCard);
        Assert.Equal(2, rail.SelectedIndex);
        Assert.True(fm.IsEffectivelyVisible);

        shell.SelectedTabIndex = 0;
        host.Layout();
        var home = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDiscoverView>());
        home.Get<ScrollViewer>("TabScroll").ScrollToEnd();
        host.Layout();
        var theme = Assert.Single(home.GetVisualDescendants().OfType<Button>(),
            b => b.Command == discover.OpenTopCardCommand && ReferenceEquals(b.CommandParameter, discover.TopCards[0]));
        host.Click(theme);
        Assert.IsType<MobileCollectionDetailView>(stack.CurrentContent);
        Assert.Same(discover.TopCards[0], discover.SelectedTopCard);
        Assert.True(shell.Navigation.PopPage());
        Assert.Equal(0, shell.SelectedTabIndex);
        host.AssertClean();
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RoamingPlaysTheWholeActiveChannelFromItsHeaderOrPreview(int startIndex)
    {
        using var host = new Host();
        using var probe = new PlaybackProbe();
        var discover = host.View.Shell.Discover;
        var fm = OpenRoaming(host, probe.Song, startIndex);
        fm.Get<VelaSegmentedControl>("RoamingChannelRail").SelectedIndex = 1;
        host.Layout();
        fm.Get<ScrollViewer>("TabScroll").ScrollToEnd();
        host.Layout();
        var card = discover.TopCards[0];
        var header = fm.ButtonFor(discover.PlayActiveTopCardCommand);
        Assert.Equal("播放当前频道", AutomationProperties.GetName(header));
        var rows = fm.Get<StackPanel>("ChannelStreamSection").GetVisualDescendants().OfType<Button>()
            .Where(b => b.Command == discover.PlayTopCardSongCommand).ToArray();
        Assert.Equal(card.PreviewSongs, rows.Select(b => b.CommandParameter));
        Assert.True(rows.Length < card.Songs.Count);
        host.Player.PlaybackQueue.Add(new SongItem { Name = "旧队列", Hash = "previous" });
        await probe.AssertSelectionAsync(host.Player, card.Songs, startIndex == 0 ? header : rows[startIndex], host.Click);
        host.AssertClean();
    }

    [AvaloniaFact]
    public void RoamingVinylCrateSwitchesDividersAndFlipsThroughChannelRecords()
    {
        using var host = new Host();
        var daily = host.View.Shell.DailyRecommend;
        var discover = host.View.Shell.Discover;
        SignIn(daily);
        var fmSongs = Enumerable.Range(1, 4).Select(i => new SongItem { Name = $"漫游 {i}", Singer = "歌手", Hash = $"fm-{i}" }).ToArray();
        daily.PersonalFmSongs.AddRange(fmSongs);
        daily.CurrentFmPreviewSong = fmSongs[0];
        var fm = OpenRoaming(host);

        var rail = fm.Get<VelaSegmentedControl>("RoamingChannelRail");
        Assert.Equal(0, rail.SelectedIndex);
        Assert.True(fm.Get<StackPanel>("FmTextBlock").IsEffectivelyVisible);
        Assert.True(fm.Get<StackPanel>("PersonalStreamSection").IsEffectivelyVisible);
        Assert.False(fm.Get<StackPanel>("ChannelStreamSection").IsEffectivelyVisible);
        Assert.True(fm.Get<Button>("UpcomingSleeve0Button").IsEffectivelyVisible);

        rail.SelectedIndex = 2;
        host.Layout();
        Assert.True(fm.Get<StackPanel>("ChannelTextBlock").IsEffectivelyVisible);
        Assert.True(fm.Get<StackPanel>("ChannelStreamSection").IsEffectivelyVisible);
        Assert.False(fm.Get<StackPanel>("PersonalStreamSection").IsEffectivelyVisible);
        Assert.Equal(discover.TopCards[1].TagLabel, fm.Get<TextBlock>("CrateBadgeText").Text);
        Assert.Equal(discover.TopCards[1].Songs[0].DisplayTitle, fm.Get<TextBlock>("ChannelTrackTitle").Text);

        var carousel = fm.Get<Grid>("CrateCarousel");
        var center = host.Center(carousel);
        host.Drag(center.WithX(center.X + 70), center.WithX(center.X - 70));
        Assert.Equal(discover.TopCards[1].Songs[1].DisplayTitle, fm.Get<TextBlock>("ChannelTrackTitle").Text);
        host.Drag(center.WithX(center.X - 70), center.WithX(center.X + 70));
        Assert.Equal(discover.TopCards[1].Songs[0].DisplayTitle, fm.Get<TextBlock>("ChannelTrackTitle").Text);

        rail.SelectedIndex = 0;
        host.Layout();
        Assert.True(fm.Get<StackPanel>("FmTextBlock").IsEffectivelyVisible);
        Assert.True(fm.Get<Grid>("FmStateBar").IsEffectivelyVisible);
        Assert.True(fm.Get<StackPanel>("PersonalStreamSection").IsEffectivelyVisible);
        Assert.False(fm.Get<StackPanel>("ChannelStreamSection").IsEffectivelyVisible);
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Dark, Avalonia.Styling.ThemeVariant.Light })
        {
            host.Window.RequestedThemeVariant = theme;
            host.Layout();
            Assert.NotNull(host.Window.CaptureRenderedFrame());
        }
        host.AssertClean();
    }

    [AvaloniaFact]
    public void NowPlayingOpensCommentsSheetWithOrdersRepliesPreviewAndComposer()
    {
        using var host = new Host();
        var onlineSong = new SongItem
        {
            Name = "星河曲",
            Singer = "示例歌手",
            Hash = "cmt88",
            AlbumAudioId = 88001
        };
        host.Player.CurrentPlayingSong = onlineSong;
        host.Sheet.Expand();
        host.Layout();

        var comments = host.View.Shell.Comments;
        Assert.True(comments.CanViewComments);
        comments.TotalCount = 1234;
        host.Layout();

        var commentButton = host.Expanded.Get<Button>("CommentsButton");
        Assert.True(commentButton.IsEffectivelyEnabled);
        Assert.Equal("999+", host.Expanded.Get<TextBlock>("CommentCountLabel").Text);

        // 点击播放页评论按钮拉起底部评论 Sheet
        host.Click(commentButton);
        var sheet = Assert.Single(host.View.GetVisualDescendants().OfType<MobileSongCommentsSheet>());
        var orderTabs = sheet.Get<VelaSegmentedControl>("OrderTabs");
        Assert.Equal(3, orderTabs.Items.Count);

        // 验证展示模型解析（引用拆分、歌手说/热评、楼层展开、删除按钮权限、图片预览与回复输入状态）
        var (body, quoteAuthor, quoteContent) = CommentItemViewModel.SplitQuote("同意！//@前排:前奏绝了", allowQuote: true);
        Assert.Equal("同意！", body);
        Assert.Equal("前排", quoteAuthor);
        Assert.Equal("前奏绝了", quoteContent);

        comments.IsLoading = false;
        comments.HasLoadedOnce = true;
        comments.IsLoggedIn = true;
        comments.StarComments.Clear();
        comments.Comments.Clear();
        var starItem = new CommentItemViewModel(
            new KuGou.Net.Abstractions.Models.MusicCommentItem
            {
                Id = 1,
                CommentIdText = "1",
                UserId = 99,
                UserName = "官方歌手",
                Content = "感谢大家支持",
                IsStar = true
            },
            "sp-1",
            currentUserId: 6688);
        var ownHotItem = new CommentItemViewModel(
            new KuGou.Net.Abstractions.Models.MusicCommentItem
            {
                Id = 2,
                CommentIdText = "2",
                UserId = 6688,
                UserName = "测试本人",
                Content = "单曲循环一整天",
                LikeCount = 12500,
                ReplyNum = 1,
                IsHot = true,
                Images = [new KuGou.Net.Abstractions.Models.CommentImage { Url = "https://imge.kugou.com/demo.jpg", Width = 200, Height = 200 }]
            },
            "sp-1",
            currentUserId: 6688);
        comments.StarComments.Add(starItem);
        comments.Comments.Add(ownHotItem);
        comments.HasStarComments = true;
        comments.HasComments = true;
        host.Layout();

        // 模拟真实首次点击展开：先置 IsRepliesExpanded=true（此时 Replies 为空），随后异步加载中与加载完成都必须立刻通知 ShowRepliesPanel
        Assert.False(ownHotItem.ShowRepliesPanel);
        ownHotItem.IsRepliesExpanded = true;
        Assert.False(ownHotItem.ShowRepliesPanel);
        ownHotItem.IsLoadingReplies = true;
        host.Layout();
        Assert.True(ownHotItem.ShowRepliesPanel);

        ownHotItem.Replies.Add(new CommentItemViewModel(
            new KuGou.Net.Abstractions.Models.MusicCommentItem
            {
                Id = 3,
                CommentIdText = "3",
                Tid = "2",
                Pid = "2",
                UserId = 777,
                UserName = "楼层网友",
                Content = "我也喜欢//@测试本人:单曲循环一整天",
                IsReply = true
            },
            "sp-1",
            currentUserId: 6688,
            isFloorReply: true,
            rootParent: ownHotItem));
        ownHotItem.IsLoadingReplies = false;
        host.Layout();

        Assert.True(ownHotItem.ShowRepliesPanel);
        Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "我也喜欢" && t.IsEffectivelyVisible);

        Assert.True(comments.ShowList);
        Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "歌手说");
        Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "单曲循环一整天");
        Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "1.2万" || t.Text == "1.3万");
        Assert.Contains(sheet.GetVisualDescendants().OfType<Button>(), b => b.Command == comments.DeleteCommentCommand && b.IsEffectivelyVisible);

        // 点击图片缩略图打开全屏预览并可关闭
        var imgBtn = Assert.Single(sheet.GetVisualDescendants().OfType<Button>(), b => b.Command == comments.OpenImagePreviewCommand);
        host.Click(imgBtn);
        Assert.True(comments.HasPreviewImage);
        comments.CloseImagePreviewCommand.Execute(null);
        host.Layout();
        Assert.False(comments.HasPreviewImage);

        // 点击回复切换底部输入栏回复态，验证按钮文案、禁用态与按 Unicode 码点计数的超限提示
        var draftBox = sheet.Get<TextBox>("DraftBox");
        var submitBtn = sheet.Get<Button>("SubmitCommentButton");
        var cancelReplyBtn = sheet.Get<Button>("CancelReplyButton");
        var draftCounter = sheet.Get<TextBlock>("DraftLengthLabel");

        Assert.Equal("发送", submitBtn.Content);
        Assert.False(comments.ShowDraftCounter);

        comments.DraftText = string.Concat(Enumerable.Repeat("😀", 200));
        host.Layout();
        Assert.True(comments.ShowDraftCounter);
        Assert.Equal("200/200", draftCounter.Text);
        Assert.False(comments.IsDraftOverLimit);
        Assert.True(comments.CanSubmit);

        comments.DraftText = string.Concat(Enumerable.Repeat("😀", 201));
        host.Layout();
        Assert.Equal("201/200", draftCounter.Text);
        Assert.True(comments.IsDraftOverLimit);
        Assert.Contains("over-limit", draftCounter.Classes);
        Assert.False(comments.CanSubmit);
        comments.DraftText = "正常回复";

        comments.BeginReplyCommand.Execute(ownHotItem);
        host.Layout();
        Assert.True(comments.IsReplying);
        Assert.Equal("回复 @测试本人", comments.ReplyBannerText);
        Assert.Equal("回复", submitBtn.Content);

        comments.IsSubmitting = true;
        host.Layout();
        Assert.Equal("发送中…", submitBtn.Content);
        Assert.False(draftBox.IsEnabled);
        Assert.False(cancelReplyBtn.IsEnabled);
        comments.IsSubmitting = false;
        host.Layout();

        comments.CancelReplyCommand.Execute(null);
        host.Layout();
        Assert.False(comments.IsReplying);
        Assert.Equal("发送", submitBtn.Content);
        comments.DraftText = "";

        host.CloseActions();

        // 歌曲操作菜单对在线歌曲显示「查看评论」，对本地音频禁用评论按钮并隐藏菜单项
        host.View.Shell.ShowSongActionsCommand.Execute(onlineSong);
        host.Layout();
        Assert.Contains(host.Actions.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "查看评论");
        host.CloseActions();

        var localSong = new SongItem { Name = "本地无损", Singer = "本地歌手", LocalFilePath = "/music/local.flac" };
        host.Player.CurrentPlayingSong = localSong;
        host.Layout();
        Assert.False(comments.CanViewComments);
        Assert.False(commentButton.IsEffectivelyEnabled);
        host.View.Shell.ShowSongActionsCommand.Execute(localSong);
        host.Layout();
        Assert.DoesNotContain(host.Actions.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "查看评论");
        host.CloseActions();

        host.AssertClean();
    }

    [AvaloniaFact]
    public async Task SongCommentSubmissionLifecycle_IsolatesRefreshErrorsAndPreventsRaces()
    {
        using var host = new Host();
        var transport = new ControllableCommentTransport();
        var session = new KgSessionManager(new System.Net.CookieContainer());
        session.Session.UserId = "6688";
        session.Session.Token = "tok-a";
        session.Session.Dfid = "dfid-a";
        session.Session.Mid = "mid-a";
        var toasts = new RecordingToastManager();
        var dialogs = new AutoConfirmDialogManager();
        var messenger = new CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger();

        using var vm = new SongCommentViewModel(
            host.Player,
            new CommentClient(transport, session),
            new SongClient(transport, session),
            session,
            toasts,
            dialogs,
            messenger,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SongCommentViewModel>.Instance)
        {
            DeleteRefreshDelay = TimeSpan.FromMilliseconds(20)
        };

        var songA = new SongItem { Name = "歌A", Singer = "歌手A", Hash = "hashA", AlbumAudioId = 10001 };
        var songB = new SongItem { Name = "歌B", Singer = "歌手B", Hash = "hashB", AlbumAudioId = 10002 };
        host.Player.CurrentPlayingSong = songA;
        host.Layout();
        vm.OpenForSong(songA);
        await WaitUntilAsync(() => vm.HasLoadedOnce && !vm.IsLoading);
        Assert.Equal(100, vm.TotalCount);

        // 1. 发评成功后若后台刷新抛异常，不能误报「发送失败」，也不能假增 TotalCount
        transport.FailNextMainList = true;
        toasts.Items.Clear();
        vm.DraftText = "第一条评论";
        await vm.SubmitCommentCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => !vm.IsLoading);

        Assert.False(vm.IsSubmitting);
        Assert.Equal("", vm.DraftText);
        Assert.Equal(100, vm.TotalCount);
        Assert.Contains(toasts.Items, t => t.Title == "评论已提交" && (t.Description?.Contains("审核") ?? false));
        Assert.DoesNotContain(toasts.Items, t => t.Title == "发送失败");

        // 2. 楼中楼回复必须透传 RawContent（保留嵌套 //@），且在楼层刷新完成前即释放 IsSubmitting 并退出回复态
        var rootItem = new CommentItemViewModel(
            new KuGou.Net.Abstractions.Models.MusicCommentItem
            {
                Id = 200,
                CommentIdText = "200",
                Tid = "200",
                SpecialChildId = "sp-10001",
                UserId = 6688,
                UserName = "我自己",
                Content = "主评内容"
            },
            "sp-10001",
            currentUserId: 6688);
        var childItem = new CommentItemViewModel(
            new KuGou.Net.Abstractions.Models.MusicCommentItem
            {
                Id = 201,
                CommentIdText = "201",
                Tid = "200",
                Pid = "200",
                SpecialChildId = "sp-10001",
                UserId = 777,
                UserName = "楼层网友",
                Content = "我同意//@原楼主:原话",
                IsReply = true
            },
            "sp-10001",
            currentUserId: 6688,
            isFloorReply: true,
            rootParent: rootItem);
        vm.Comments.Add(rootItem);
        vm.HasComments = true;

        var pendingFloorRefresh = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.NextFloorListTask = pendingFloorRefresh.Task;
        toasts.Items.Clear();

        vm.BeginReplyCommand.Execute(childItem);
        vm.DraftText = "加一";
        await vm.SubmitCommentCommand.ExecuteAsync(null);

        // 此时楼层刷新仍在挂起，但发送态与回复态已经立刻结束
        Assert.False(vm.IsSubmitting);
        Assert.False(vm.IsReplying);
        Assert.Equal("", vm.DraftText);
        Assert.True(rootItem.IsRepliesExpanded);
        var replyReq = transport.Captured.Last(r => r.Params.TryGetValue("r", out var rVal) && rVal == "commentsv2/reply");
        Assert.Equal("201", replyReq.Params["pid"]);
        Assert.Equal("0", replyReq.Params["is_t"]);
        Assert.Equal("加一//@楼层网友:我同意//@原楼主:原话", replyReq.Params["content"]);
        Assert.Contains(toasts.Items, t => t.Title == "回复已提交" && (t.Description?.Contains("审核") ?? false));

        pendingFloorRefresh.SetResult(ControllableCommentTransport.Parse("""{"status":1,"err_code":0,"count":1,"list":[]}"""));
        await WaitUntilAsync(() => !rootItem.IsLoadingReplies);

        // 3. 发送在途切歌：立刻清草稿与提交态，旧请求晚到不得污染新歌草稿或弹过期 Toast
        var staleSend = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.NextSendTask = staleSend.Task;
        toasts.Items.Clear();
        vm.DraftText = "歌A未完成草稿";
        var staleTask = vm.SubmitCommentCommand.ExecuteAsync(null);
        Assert.True(vm.IsSubmitting);

        host.Player.CurrentPlayingSong = songB;
        host.Layout();
        Assert.False(vm.IsSubmitting);
        Assert.Equal("", vm.DraftText);

        vm.DraftText = "歌B新草稿";
        staleSend.SetResult(ControllableCommentTransport.Parse("""{"status":1,"err_code":0,"data":{"id":"stale-1"}}"""));
        await staleTask;
        Assert.Equal("歌B新草稿", vm.DraftText);
        Assert.Empty(toasts.Items);

        // 4. 切换账号（同为已登录但 UserId/Token 改变）必须清空草稿
        session.Session.UserId = "9999";
        session.Session.Token = "tok-b";
        CommunityToolkit.Mvvm.Messaging.IMessengerExtensions.Send(messenger, new AuthStateChangedEvent(true));
        host.Layout();
        Assert.Equal("", vm.DraftText);

        // 5. 删除防连点（并发双击仅发一次请求）+ 延迟自动刷新主列表
        var ownForDelete = new CommentItemViewModel(
            new KuGou.Net.Abstractions.Models.MusicCommentItem
            {
                Id = 300,
                CommentIdText = "300",
                SpecialChildId = "sp-10002",
                UserId = 9999,
                UserName = "账号B",
                Content = "待删除评论"
            },
            "sp-10002",
            currentUserId: 9999);
        vm.Comments.Add(ownForDelete);
        vm.HasComments = true;

        var pendingDelete = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.NextDeleteTask = pendingDelete.Task;
        var mainLoadsBeforeDelete = transport.Captured.Count(r => r.Path == "/commentmain/v1/cmtlist");

        var del1 = vm.DeleteCommentCommand.ExecuteAsync(ownForDelete);
        var del2 = vm.DeleteCommentCommand.ExecuteAsync(ownForDelete);
        await del2;
        Assert.Equal(1, transport.Captured.Count(r => r.Params.TryGetValue("r", out var rv) && rv == "commentsv2/delcomment"));

        pendingDelete.SetResult(ControllableCommentTransport.Parse("""{"status":1,"err_code":0}"""));
        await del1;
        Assert.DoesNotContain(ownForDelete, vm.Comments);
        await WaitUntilAsync(() => transport.Captured.Count(r => r.Path == "/commentmain/v1/cmtlist") > mainLoadsBeforeDelete);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int maxAttempts = 100)
    {
        for (var i = 0; i < maxAttempts && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition());
    }

    private sealed class ControllableCommentTransport : IKgTransport
    {
        public List<KgRequest> Captured { get; } = [];
        public bool FailNextMainList { get; set; }
        public Task<JsonElement>? NextSendTask { get; set; }
        public Task<JsonElement>? NextFloorListTask { get; set; }
        public Task<JsonElement>? NextDeleteTask { get; set; }

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            Captured.Add(request);

            if (request.Path == "/commentmain/v1/cmtlist")
            {
                if (FailNextMainList)
                {
                    FailNextMainList = false;
                    throw new HttpRequestException("simulated network blip");
                }

                return Task.FromResult(Parse("""
                {"status":1,"err_code":0,"childrenid":"sp-10001","count":100,"maxPage":1,"list":[]}
                """));
            }

            if (request.Path == "/mcomment/v1/cmtlist")
            {
                return Task.FromResult(Parse("""
                {"status":1,"err_code":0,"childrenid":"sp-10001","count":1,"list":[{"id":1,"special_child_id":"sp-10001","special_child_name":"歌手A - 歌A","content":"x"}]}
                """));
            }

            if (request.Path == "/mcomment/v1/hot_replylist")
            {
                if (NextFloorListTask is { } floorTask)
                {
                    NextFloorListTask = null;
                    return floorTask;
                }

                return Task.FromResult(Parse("""{"status":1,"err_code":0,"count":0,"list":[]}"""));
            }

            if (request.Path == "/index.php" && request.Params.TryGetValue("r", out var r))
            {
                if (r == "commentsv3/add")
                {
                    if (NextSendTask is { } sendTask)
                    {
                        NextSendTask = null;
                        return sendTask;
                    }

                    return Task.FromResult(Parse("""{"status":1,"err_code":0,"data":{"id":"new-1"}}"""));
                }

                if (r == "commentsv2/reply")
                    return Task.FromResult(Parse("""{"status":1,"err_code":0}"""));

                if (r == "commentsv2/delcomment")
                {
                    if (NextDeleteTask is { } delTask)
                    {
                        NextDeleteTask = null;
                        return delTask;
                    }

                    return Task.FromResult(Parse("""{"status":1,"err_code":0}"""));
                }
            }

            return Task.FromResult(Parse("""{"status":1,"err_code":0}"""));
        }

        public static JsonElement Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
    }

    private sealed class RecordingToastManager : IKugouToastManager
    {
        public List<(Avalonia.Controls.Notifications.NotificationType Type, string Title, string? Description)> Items { get; } = [];

        public KugouToastBuilder CreateToast() => new(builder =>
        {
            Items.Add((builder.Type, builder.Title, builder.Description));
            return new NoopToast();
        });

        public void Dismiss(IKugouToast? toast) { }

        private sealed class NoopToast : IKugouToast
        {
            public void Dismiss() { }
        }
    }

    private sealed class AutoConfirmDialogManager : IKugouDialogManager
    {
        public event EventHandler<KugouDialogManagerEventArgs>? OnDialogShown;
        public event EventHandler<KugouDialogManagerEventArgs>? OnDialogDismissed;

        public KugouDialogBuilder CreateDialog() => new(this, builder =>
        {
            OnDialogShown?.Invoke(this, new KugouDialogManagerEventArgs(builder.Dialog));
            if (builder.Buttons.Count > 0)
                builder.Buttons[^1].OnClick(builder.Dialog);
            OnDialogDismissed?.Invoke(this, new KugouDialogManagerEventArgs(builder.Dialog));
            return true;
        });

        public void DismissDialog() { }
        public bool TryDismissDialog(IKugouDialog? dialog) => true;
    }

    private static MobilePersonalFmView OpenRoaming(Host host, SongItem? target = null, int startIndex = 0)
    {
        var shell = host.View.Shell;
        var discover = shell.Discover;
        string[] labels = ["私人定制", "时光金曲", "热播精选", "小众宝藏", "前沿新声", "VIP 甄选"];
        foreach (var label in labels)
        {
            var card = new DiscoverTopCard { TagLabel = label, Title = label + "好歌", Description = label + "精选介绍" };
            for (var i = 0; i < 6; i++)
                card.Songs.Add(discover.TopCards.Count == 0 && target is not null && i == startIndex
                    ? target : new SongItem { Name = $"{label} {i}", Singer = "歌手", Hash = $"{label}-{i}" });
            card.PreviewSongs.AddRange(card.Songs.Take(3));
            discover.TopCards.Add(card);
        }
        discover.SelectTopCardCommand.Execute(discover.TopCards[0]);
        shell.SelectedTabIndex = 1;
        host.Layout();
        return Assert.Single(host.View.GetVisualDescendants().OfType<MobilePersonalFmView>());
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

        public void Rotate(bool landscape)
        {
            VelaSafeArea.SetSimulatedInsets(View, landscape ? new Thickness(59, 0, 59, 20) : new Thickness(0, 59, 0, 34));
            Window.Width = landscape ? 852 : 393;
            Window.Height = landscape ? 393 : 852;
            Layout();
        }

        public async Task WaitForArtworkAsync(Image image)
        {
            // An Image without a decoded source can still have zero bounds inside a fixed-size frame.
            for (var i = 0; i < 100 && image.Source is null; i++)
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.NotNull(image.Source);
            Layout();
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

        public void TapTheme(string title)
        {
            var sheet = Actions;
            var options = sheet.GetVisualDescendants().OfType<Button>().Where(b => b.Name != "PART_Cancel").ToList();
            Assert.Equal(sheet.Items.Count, options.Count);
            foreach (var option in options)
            {
                Assert.True(option.Bounds.Height >= 44);
                Assert.InRange(Center(option).X, 59 + 22, 852 - 59 - 22);
                Assert.InRange(Center(option).Y, 22, 393 - 20 - 22);
            }
            var label = Assert.Single(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == title);
            Click(label.FindAncestorOfType<Button>()!);
            Assert.Empty(View.GetVisualDescendants().OfType<VelaActionSheet>());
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
