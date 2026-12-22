using System.Net;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaLyrics;
using AvaloniaSilkEffects;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Player;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views.NowPlayingThemes;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Motion;
using Xunit;
using KaMusic.Core.Playback;

namespace KaMusic.Mobile.Tests;

public sealed class MobileBackgroundPerformanceTests
{
    [Fact]
    public void PlaybackPolicyUses16MsOnlyWhenForegroundAndInteractive()
    {
        var policy = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: false,
            isScreenInteractive: true,
            hasFloatingLyricOverlay: false,
            isCurrentLyricWordLevel: false,
            needsTransitionPreload: false,
            needsTransitionSampling: false);

        Assert.Equal(PlaybackBackgroundPolicy.ForegroundInterval, policy.Interval);
        Assert.False(policy.SuppressUiPositionUpdates);
        Assert.False(policy.SuppressVisualizer);
        Assert.True(policy.SyncLyrics);
    }

    [Fact]
    public void PlaybackPolicyThrottlesTo500MsAndDisablesVisualizerInBackgroundOrScreenOff()
    {
        var background = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: true,
            isScreenInteractive: true,
            hasFloatingLyricOverlay: false,
            isCurrentLyricWordLevel: true,
            needsTransitionPreload: false,
            needsTransitionSampling: false);

        Assert.Equal(PlaybackBackgroundPolicy.BackgroundIdleInterval, background.Interval);
        Assert.True(background.SuppressUiPositionUpdates);
        Assert.True(background.SuppressVisualizer);
        Assert.False(background.SyncLyrics);

        // Even with floating lyrics enabled, screen-off drops to deep background cadence.
        var screenOffWithOverlay = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: true,
            isScreenInteractive: false,
            hasFloatingLyricOverlay: true,
            isCurrentLyricWordLevel: true,
            needsTransitionPreload: false,
            needsTransitionSampling: false);

        Assert.Equal(PlaybackBackgroundPolicy.BackgroundIdleInterval, screenOffWithOverlay.Interval);
        Assert.True(screenOffWithOverlay.SuppressUiPositionUpdates);
        Assert.True(screenOffWithOverlay.SuppressVisualizer);
        Assert.False(screenOffWithOverlay.SyncLyrics);
    }

    [Fact]
    public void PlaybackPolicyAdaptsIntervalForFloatingLyricsAndTransitionWindows()
    {
        var lineOverlay = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: true,
            isScreenInteractive: true,
            hasFloatingLyricOverlay: true,
            isCurrentLyricWordLevel: false,
            needsTransitionPreload: false,
            needsTransitionSampling: false);

        Assert.Equal(PlaybackBackgroundPolicy.BackgroundLineLyricInterval, lineOverlay.Interval);
        Assert.True(lineOverlay.SyncLyrics);
        Assert.True(lineOverlay.SuppressUiPositionUpdates);
        Assert.True(lineOverlay.SuppressVisualizer);

        var wordOverlay = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: true,
            isScreenInteractive: true,
            hasFloatingLyricOverlay: true,
            isCurrentLyricWordLevel: true,
            needsTransitionPreload: false,
            needsTransitionSampling: false);

        Assert.Equal(PlaybackBackgroundPolicy.BackgroundWordLyricInterval, wordOverlay.Interval);
        Assert.True(wordOverlay.SyncLyrics);

        var transitionSampling = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: true,
            isScreenInteractive: false,
            hasFloatingLyricOverlay: false,
            isCurrentLyricWordLevel: false,
            needsTransitionPreload: true,
            needsTransitionSampling: true);

        Assert.Equal(PlaybackBackgroundPolicy.BackgroundTransitionSamplingInterval, transitionSampling.Interval);
        Assert.True(transitionSampling.SuppressVisualizer);
    }

    [AvaloniaFact]
    public void PlayerViewModelThrottlesTimerSkipsVisualTransitionsAndResyncsOnForeground()
    {
        var root = ((MobileApp)Application.Current!).EnsureRootInitialized();
        var player = root.ShellViewModel.Player;
        try
        {
            player.SetBackgroundExecutionState(isInBackground: false, isScreenInteractive: true, hasActiveFloatingLyrics: false);
            Assert.Equal(PlaybackBackgroundPolicy.ForegroundInterval, PlaybackTimer(player).Interval);

            // Enter pure background -> 500ms interval, skip artwork/lyric render transitions.
            player.SetBackgroundExecutionState(isInBackground: true, isScreenInteractive: true, hasActiveFloatingLyrics: false);
            Assert.True(player.IsBackgroundSuspended);
            Assert.Equal(PlaybackBackgroundPolicy.BackgroundIdleInterval, PlaybackTimer(player).Interval);

            BeginNowPlayingSongTransition(player);
            Assert.Equal(1d, player.NowPlayingArtworkOpacity);
            Assert.Equal(0d, player.NowPlayingArtworkTranslateY);

            // Enable LRC floating lyric on screen-on -> 250ms.
            player.CurrentLyricLine = new LyricLineViewModel { Content = "Line lyric", StartTime = 1000, Duration = 3000 };
            player.SetBackgroundExecutionState(isInBackground: true, isScreenInteractive: true, hasActiveFloatingLyrics: true);
            Assert.Equal(PlaybackBackgroundPolicy.BackgroundLineLyricInterval, PlaybackTimer(player).Interval);

            // Word-level KRC floating lyric -> 33ms.
            player.CurrentLyricLine = new LyricLineViewModel
            {
                Content = "Word lyric",
                StartTime = 1000,
                Duration = 3000,
                IsKrcWordLevel = true,
                Words = { new LyricWordViewModel { Text = "Word", StartTime = 1000, Duration = 500 } }
            };
            player.SetBackgroundExecutionState(isInBackground: true, isScreenInteractive: true, hasActiveFloatingLyrics: true);
            Assert.Equal(PlaybackBackgroundPolicy.BackgroundWordLyricInterval, PlaybackTimer(player).Interval);

            // Screen turns off -> drops back to 500ms even while floating lyric stays enabled.
            player.SetBackgroundExecutionState(isInBackground: true, isScreenInteractive: false, hasActiveFloatingLyrics: true);
            Assert.Equal(PlaybackBackgroundPolicy.BackgroundIdleInterval, PlaybackTimer(player).Interval);

            // Simulate background playback advancing _lastKnownPositionSeconds without churning UI CurrentPositionSeconds.
            LastKnownPosition(player) = 42.5;
            Assert.Equal(42.5, player.CurrentPlaybackPositionSeconds, precision: 3);

            // Returning to foreground restores 16ms and snaps UI CurrentPositionSeconds.
            player.SetBackgroundExecutionState(isInBackground: false, isScreenInteractive: true, hasActiveFloatingLyrics: false);
            Assert.False(player.IsBackgroundSuspended);
            Assert.Equal(PlaybackBackgroundPolicy.ForegroundInterval, PlaybackTimer(player).Interval);
            Assert.Equal(42.5, player.CurrentPositionSeconds, precision: 3);
        }
        finally
        {
            player.CurrentLyricLine = null;
            player.SetBackgroundExecutionState(isInBackground: false, isScreenInteractive: true, hasActiveFloatingLyrics: false);
        }
    }

    [AvaloniaFact]
    public void SilkEffectControlSuspendsAndResumesOnMobileBackgroundLifecycle()
    {
        var control = new SilkEffectControl { Width = 200, Height = 200 };
        var transitions = new List<bool>();
        control.RenderingActivityChanged += (_, _) => transitions.Add(control.IsEffectivelyRendering);
        var window = new Window { Width = 320, Height = 320, Content = control };
        try
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Show();
            Assert.True(control.IsEffectivelyRendering);

            MobileBackgroundLifecycle.SetBackgroundSuspended(true);
            Assert.False(control.IsEffectivelyRendering);
            Assert.True(LyricRenderingState.IsBackgroundSuspended);

            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            Assert.True(control.IsEffectivelyRendering);
            Assert.False(LyricRenderingState.IsBackgroundSuspended);
            Assert.Equal([true, false, true], transitions);
        }
        finally
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task AmbientCoverDefersBlurWorkUntilReturningToForeground()
    {
        var token = TestContext.Current.CancellationToken;
        using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/default_song.webp"));
        using var cover = new Bitmap(asset);

        var ambient = new AmbientCover { Width = 200, Height = 200 };
        var window = new Window { Width = 320, Height = 320, Content = ambient };
        try
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(true);
            window.Show();
            ambient.Artwork = cover;

            await Task.Delay(80, token);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(ambient.Source);

            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            for (var i = 0; i < 100 && ambient.Source is null; i++)
            {
                await Task.Delay(15, token);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.NotNull(ambient.Source);
        }
        finally
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SleepTimerPausesUiCountdownInBackgroundWhileKeepingScheduledPause()
    {
        var root = ((MobileApp)Application.Current!).EnsureRootInitialized();
        var timer = PlayerSleepTimer.For(root.ShellViewModel.Player);
        try
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            timer.Schedule(TimeSpan.FromMinutes(15));
            Assert.True(timer.IsScheduled);
            Assert.NotNull(SleepCountdown(timer));

            MobileBackgroundLifecycle.SetBackgroundSuspended(true);
            Assert.True(timer.IsScheduled);
            Assert.Null(SleepCountdown(timer));

            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            Assert.True(timer.IsScheduled);
            Assert.NotNull(SleepCountdown(timer));
        }
        finally
        {
            timer.Cancel();
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
        }
    }

    [AvaloniaFact]
    public async Task ImageLoaderTrimMemoryClearsCachesWithoutDisposingLiveBitmaps()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg"));
            using var buffer = new MemoryStream();
            await asset.CopyToAsync(buffer, token);
            var bytes = buffer.ToArray();

            using var client = new HttpClient(new StaticImageHandler(bytes));
            using var loader = new BoundedDiskCachedWebImageLoader(
                directory.FullName,
                TimeSpan.FromDays(7),
                client,
                maxMemoryEntries: 16,
                maxMemoryBytes: 8L * 1024 * 1024,
                maxDiskBytes: 32L * 1024 * 1024,
                maxDecodedCoverEntries: 8,
                maxDecodedCoverBytes: 8L * 1024 * 1024);

            var covers = new List<Bitmap>();
            for (var i = 0; i < 6; i++)
            {
                var cover = await loader.ProvideImageAsync($"https://img.kugou.com/400/cover-{i}.jpg", decodePixelWidth: 192);
                Assert.NotNull(cover);
                covers.Add(cover);
            }

            var heldPortrait = await loader.ProvidePortraitImageAsync("https://img.kugou.com/400/portrait-held.jpg", 192);
            var releasedPortrait = await loader.ProvidePortraitImageAsync("https://img.kugou.com/400/portrait-released.jpg", 192);
            Assert.NotNull(heldPortrait);
            Assert.NotNull(releasedPortrait);
            loader.ReleasePortraitBitmap(releasedPortrait);

            Assert.True(loader.MemoryCacheBytes > 0);
            Assert.True(loader.DecodedCoverCacheBytes > 0);
            var portraitBytesBefore = loader.DecodedBitmapCacheBytes;
            var coverBytesBefore = loader.DecodedCoverCacheBytes;

            // UiHidden drops encoded byte cache, evicts unreferenced portrait, and trims decoded cover index.
            loader.TrimMemory(MemoryTrimSeverity.UiHidden);
            Assert.Equal(0, loader.MemoryCacheBytes);
            Assert.True(loader.DecodedBitmapCacheBytes < portraitBytesBefore);
            Assert.True(loader.DecodedBitmapCacheBytes > 0);
            Assert.True(loader.DecodedCoverCacheBytes < coverBytesBefore);

            // Moderate drops the entire decoded cover index while keeping live Bitmaps valid.
            loader.TrimMemory(MemoryTrimSeverity.Moderate);
            Assert.Equal(0, loader.DecodedCoverCacheBytes);
            foreach (var cover in covers)
                Assert.True(cover.PixelSize.Width > 0);
            Assert.True(heldPortrait.PixelSize.Width > 0);

            loader.ReleasePortraitBitmap(heldPortrait);
            loader.TrimMemory(MemoryTrimSeverity.Critical);
            Assert.Equal(0, loader.DecodedBitmapCacheBytes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public void ModerateMemoryTrimInBackgroundUnloadsLandscapeStageAndRestoresOnForeground()
    {
        var root = ((MobileApp)Application.Current!).EnsureRootInitialized();
        var nowPlaying = root.ShellViewModel.NowPlaying;
        var previousOpen = nowPlaying.IsOpen;
        var previousTheme = nowPlaying.SelectedThemePreset;
        var view = new MobileNowPlayingView { DataContext = nowPlaying };
        var window = new Window { Width = 840, Height = 390, Content = view };
        try
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            nowPlaying.SelectedThemePreset = NowPlayingThemePreset.Standard;
            nowPlaying.IsOpen = true;
            window.Show();
            window.UpdateLayout();

            var host = view.FindControl<Decorator>("LandscapeHost");
            Assert.NotNull(host);
            Assert.IsType<MobileLandscapeView>(host.Child);

            MobileBackgroundLifecycle.SetBackgroundSuspended(true);
            MobileBackgroundLifecycle.RequestMemoryTrim(MemoryTrimSeverity.Moderate);
            Assert.Null(host.Child);

            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            Assert.IsType<MobileLandscapeView>(host.Child);
        }
        finally
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Close();
            nowPlaying.IsOpen = previousOpen;
            nowPlaying.SelectedThemePreset = previousTheme;
        }
    }

    [AvaloniaFact]
    public void SilkThemeCoordinatorStopsDiagnosticTimerAndDefersSceneBuildInBackground()
    {
        var root = ((MobileApp)Application.Current!).EnsureRootInitialized();
        var surface = new SilkEffectControl { Width = 240, Height = 180 };
        var host = new UserControl { Content = surface, DataContext = root.ShellViewModel.NowPlaying };
        var builds = 0;
        var coordinator = new SilkThemePlaybackCoordinator(
            host,
            surface,
            "TestTheme",
            diagnosticOverlay: null,
            diagnosticText: null,
            rebuildScene: (_, _) => builds++);
        var window = new Window { Width = 320, Height = 240, Content = host };
        try
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Show();
            coordinator.OnAttachedToVisualTree();
            Dispatcher.UIThread.RunJobs();

            Assert.True(CoordinatorDiagnosticTimer(coordinator).IsEnabled);
            var buildsBefore = builds;
            Assert.True(buildsBefore >= 1);

            MobileBackgroundLifecycle.SetBackgroundSuspended(true);
            Assert.False(CoordinatorDiagnosticTimer(coordinator).IsEnabled);

            coordinator.QueueSceneBuild();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(buildsBefore, builds);

            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            Dispatcher.UIThread.RunJobs();
            Assert.True(CoordinatorDiagnosticTimer(coordinator).IsEnabled);
            Assert.Equal(buildsBefore + 1, builds);
        }
        finally
        {
            coordinator.OnDetachedFromVisualTree();
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void LyricViewSuspendsPositionClockInBackgroundAndResumesOnForeground()
    {
        var lines = new[]
        {
            new LyricLine { Start = TimeSpan.Zero, Duration = TimeSpan.FromSeconds(5), Text = "Line 1" },
            new LyricLine { Start = TimeSpan.FromSeconds(5), Duration = TimeSpan.FromSeconds(5), Text = "Line 2" }
        };
        var view = new LyricView
        {
            Width = 300,
            Height = 300,
            Lines = lines,
            Position = TimeSpan.FromSeconds(1),
            IsActive = true,
            IsPositionClockRunning = true
        };
        var window = new Window { Width = 320, Height = 320, Content = view };
        try
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Show();
            window.UpdateLayout();
            Assert.True(LyricShouldRunPositionClock(view));

            MobileBackgroundLifecycle.SetBackgroundSuspended(true);
            Assert.False(LyricShouldRunPositionClock(view));
            Assert.False(LyricPositionFrameQueued(view));

            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            Assert.True(LyricShouldRunPositionClock(view));
        }
        finally
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MobileMainView_BridgesVelaAppLifecycleForGlassCachesAndEvictsInactiveTabsOnlyOnCritical()
    {
        var app = (MobileApp)Application.Current!;
        var mainView = app.CreateMainView();
        var window = new Window { Width = 393, Height = 852, Content = mainView };
        try
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Show();
            window.UpdateLayout();

            // Visit two tabs so PageDeck holds multiple KeepAlive tabs.
            mainView.Shell.SelectedTabIndex = 0;
            window.UpdateLayout();
            mainView.Shell.SelectedTabIndex = 2;
            window.UpdateLayout();

            var deck = mainView.FindControl<VelaPageDeck>("PageDeck");
            Assert.NotNull(deck);
            Assert.True(deck.CachedPageCount >= 2);

            var glassHosts = mainView.GetVisualDescendants()
                .OfType<VelaLiquidGlass>()
                .Select(g => g.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_BackdropHost"))
                .Where(b => b is not null)
                .Cast<Border>()
                .ToList();
            Assert.NotEmpty(glassHosts);
            Assert.Contains(glassHosts, host => host.BackdropEffectCache is not null);

            // Entering background bridges to VelaAppLifecycle and releases VelaLiquidGlass GPU caches.
            MobileBackgroundLifecycle.SetBackgroundSuspended(true);
            Assert.True(VelaAppLifecycle.IsBackgroundSuspended);
            Assert.All(glassHosts, host => Assert.Null(host.BackdropEffectCache));

            // UiHidden and Moderate preserve KeepAlive root tabs.
            var cachedBeforeTrim = deck.CachedPageCount;
            MobileBackgroundLifecycle.RequestMemoryTrim(MemoryTrimSeverity.UiHidden);
            Assert.Equal(cachedBeforeTrim, deck.CachedPageCount);
            MobileBackgroundLifecycle.RequestMemoryTrim(MemoryTrimSeverity.Moderate);
            Assert.Equal(cachedBeforeTrim, deck.CachedPageCount);

            // Critical in background evicts inactive tabs to protect background audio playback.
            MobileBackgroundLifecycle.RequestMemoryTrim(MemoryTrimSeverity.Critical);
            Assert.Equal(1, deck.CachedPageCount);

            // Returning to foreground restores VelaLiquidGlass caches and seamlessly rebuilds evicted tabs on demand.
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            Assert.False(VelaAppLifecycle.IsBackgroundSuspended);
            Assert.Contains(glassHosts, host => host.BackdropEffectCache is not null);

            mainView.Shell.SelectedTabIndex = 0;
            window.UpdateLayout();
            Assert.Equal(2, deck.CachedPageCount);
        }
        finally
        {
            MobileBackgroundLifecycle.SetBackgroundSuspended(false);
            window.Close();
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_playbackTimer")]
    private static extern ref DispatcherTimer PlaybackTimer(PlayerViewModel player);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lastKnownPositionSeconds")]
    private static extern ref double LastKnownPosition(PlayerViewModel player);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BeginNowPlayingSongTransition")]
    private static extern void BeginNowPlayingSongTransition(PlayerViewModel player);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_countdown")]
    private static extern ref IDisposable? SleepCountdown(PlayerSleepTimer timer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_diagnosticTimer")]
    private static extern ref DispatcherTimer CoordinatorDiagnosticTimer(SilkThemePlaybackCoordinator coordinator);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ShouldRunPositionClock")]
    private static extern bool LyricShouldRunPositionClock(LyricView view);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_positionFrameQueued")]
    private static extern ref bool LyricPositionFrameQueued(LyricView view);

    private sealed class StaticImageHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }
}
