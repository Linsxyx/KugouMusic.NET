using Avalonia;
using Avalonia.Headless.XUnit;
using KaMusic.Android.Widgets;
using KaMusic.Core.Playback;
using KaMusic.Mobile;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class AndroidMusicWidgetTests
{
    [Theory]
    [InlineData(110, 40, nameof(WidgetLayoutKind.Compact))]
    [InlineData(209, 109, nameof(WidgetLayoutKind.Compact))]
    [InlineData(210, 40, nameof(WidgetLayoutKind.Bar))]
    [InlineData(320, 100, nameof(WidgetLayoutKind.Bar))]
    [InlineData(110, 110, nameof(WidgetLayoutKind.Square))]
    [InlineData(209, 229, nameof(WidgetLayoutKind.Square))]
    [InlineData(210, 110, nameof(WidgetLayoutKind.Medium))]
    [InlineData(289, 229, nameof(WidgetLayoutKind.Medium))]
    [InlineData(290, 110, nameof(WidgetLayoutKind.Card))]
    [InlineData(420, 229, nameof(WidgetLayoutKind.Card))]
    [InlineData(110, 230, nameof(WidgetLayoutKind.TallNarrow))]
    [InlineData(209, 360, nameof(WidgetLayoutKind.TallNarrow))]
    [InlineData(210, 230, nameof(WidgetLayoutKind.Large))]
    [InlineData(380, 400, nameof(WidgetLayoutKind.Large))]
    public void LegacyLayoutResolutionMatchesResponsiveBreakpoints(int minWidth, int minHeight, string expectedName)
    {
        var expected = Enum.Parse<WidgetLayoutKind>(expectedName);
        Assert.Equal(expected, AndroidMusicWidgetLogic.ResolveLegacyLayout(minWidth, minHeight));
    }

    [Fact]
    public void NonPlaybackWidgetActionsNeverStartForegroundService()
    {
        foreach (var action in new[]
                 {
                     WidgetActionKind.ToggleFavorite,
                     WidgetActionKind.CyclePlayMode,
                     WidgetActionKind.ToggleFloatingLyric
                 })
        {
            Assert.False(AndroidMusicWidgetLogic.ShouldUseForegroundServiceForAction(
                hasSession: false,
                hasSong: false,
                isPlaying: false,
                isForegroundServiceActive: false,
                isForegroundHostActive: false,
                action: action));
        }
    }

    [Fact]
    public void PlaybackWidgetActionsPromoteForegroundServiceOnlyWhenColdOrDetached()
    {
        // Cold start -> must promote FGS synchronously.
        Assert.True(AndroidMusicWidgetLogic.ShouldUseForegroundServiceForAction(
            hasSession: false,
            hasSong: false,
            isPlaying: false,
            isForegroundServiceActive: false,
            isForegroundHostActive: false,
            action: WidgetActionKind.PlayPause));

        // Background paused after FGS detached -> must promote FGS.
        Assert.True(AndroidMusicWidgetLogic.ShouldUseForegroundServiceForAction(
            hasSession: true,
            hasSong: true,
            isPlaying: false,
            isForegroundServiceActive: false,
            isForegroundHostActive: false,
            action: WidgetActionKind.PlayPause));

        // Empty queue even when session exists -> promote FGS so fallback playback can run.
        Assert.True(AndroidMusicWidgetLogic.ShouldUseForegroundServiceForAction(
            hasSession: true,
            hasSong: false,
            isPlaying: false,
            isForegroundServiceActive: false,
            isForegroundHostActive: true,
            action: WidgetActionKind.PlayPause));

        // Already playing -> handle directly in-process.
        Assert.False(AndroidMusicWidgetLogic.ShouldUseForegroundServiceForAction(
            hasSession: true,
            hasSong: true,
            isPlaying: true,
            isForegroundServiceActive: true,
            isForegroundHostActive: false,
            action: WidgetActionKind.PlayPause));

        // Foreground activity active with a loaded track -> handle directly in-process.
        Assert.False(AndroidMusicWidgetLogic.ShouldUseForegroundServiceForAction(
            hasSession: true,
            hasSong: true,
            isPlaying: false,
            isForegroundServiceActive: false,
            isForegroundHostActive: true,
            action: WidgetActionKind.Next));
    }

    [Fact]
    public void TimelineUpdateSkipsForegroundScreenOffInactiveAndRedundantTicks()
    {
        // No active widgets -> never push.
        Assert.False(AndroidMusicWidgetLogic.ShouldPushTimelineUpdate(
            hasActiveWidgets: false,
            isAppInBackground: true,
            isScreenInteractive: true,
            isPlaying: true,
            currentLyric: "line 2",
            lastPushedLyric: "line 1",
            currentPermille: 500,
            lastPushedPermille: 400,
            currentSecond: 60,
            lastPushedSecond: 58,
            nowTickMs: 10_000,
            lastPushTickMs: 0));

        // App in foreground -> skip high-frequency timeline IPC.
        Assert.False(AndroidMusicWidgetLogic.ShouldPushTimelineUpdate(
            hasActiveWidgets: true,
            isAppInBackground: false,
            isScreenInteractive: true,
            isPlaying: true,
            currentLyric: "line 2",
            lastPushedLyric: "line 1",
            currentPermille: 500,
            lastPushedPermille: 400,
            currentSecond: 60,
            lastPushedSecond: 58,
            nowTickMs: 10_000,
            lastPushTickMs: 0));

        // Background + screen on + lyric changed -> push immediately even within throttle window.
        Assert.True(AndroidMusicWidgetLogic.ShouldPushTimelineUpdate(
            hasActiveWidgets: true,
            isAppInBackground: true,
            isScreenInteractive: true,
            isPlaying: true,
            currentLyric: "line 2",
            lastPushedLyric: "line 1",
            currentPermille: 400,
            lastPushedPermille: 400,
            currentSecond: 58,
            lastPushedSecond: 58,
            nowTickMs: 100,
            lastPushTickMs: 0));

        // Background + same lyric + within throttle window -> skip.
        Assert.False(AndroidMusicWidgetLogic.ShouldPushTimelineUpdate(
            hasActiveWidgets: true,
            isAppInBackground: true,
            isScreenInteractive: true,
            isPlaying: true,
            currentLyric: "line 1",
            lastPushedLyric: "line 1",
            currentPermille: 410,
            lastPushedPermille: 400,
            currentSecond: 59,
            lastPushedSecond: 58,
            nowTickMs: 1000,
            lastPushTickMs: 0,
            throttleMs: 1500));

        // Background + past throttle + progress unchanged -> skip redundant IPC.
        Assert.False(AndroidMusicWidgetLogic.ShouldPushTimelineUpdate(
            hasActiveWidgets: true,
            isAppInBackground: true,
            isScreenInteractive: true,
            isPlaying: true,
            currentLyric: "line 1",
            lastPushedLyric: "line 1",
            currentPermille: 400,
            lastPushedPermille: 400,
            currentSecond: 58,
            lastPushedSecond: 58,
            nowTickMs: 5000,
            lastPushTickMs: 0,
            throttleMs: 1500));

        // Background + past throttle + progress changed -> push.
        Assert.True(AndroidMusicWidgetLogic.ShouldPushTimelineUpdate(
            hasActiveWidgets: true,
            isAppInBackground: true,
            isScreenInteractive: true,
            isPlaying: true,
            currentLyric: "line 1",
            lastPushedLyric: "line 1",
            currentPermille: 405,
            lastPushedPermille: 400,
            currentSecond: 59,
            lastPushedSecond: 58,
            nowTickMs: 2000,
            lastPushTickMs: 0,
            throttleMs: 1500));
    }

    [Fact]
    public void PaletteExtractionHandlesEmptyTransparentGrayAndVividColors()
    {
        Assert.Equal(AndroidMusicWidgetLogic.DefaultPalette, AndroidMusicWidgetLogic.ExtractPaletteColors([]));

        var transparent = Enumerable.Repeat(0x20FF0000, 16).ToArray();
        Assert.Equal(AndroidMusicWidgetLogic.DefaultPalette, AndroidMusicWidgetLogic.ExtractPaletteColors(transparent));

        var vividBlue = Enumerable.Repeat(unchecked((int)0xFF1E88E5), 32).ToArray();
        var palette = AndroidMusicWidgetLogic.ExtractPaletteColors(vividBlue);
        Assert.NotEqual(AndroidMusicWidgetLogic.DefaultPalette, palette);
        Assert.Equal(240, (palette.RingArgb >>> 24) & 0xFF);
        Assert.Equal(255, (palette.AmbientArgb >>> 24) & 0xFF);
        // Blue channel should remain dominant over red in both ring and ambient outputs.
        Assert.True((palette.AmbientArgb & 0xFF) > ((palette.AmbientArgb >>> 16) & 0xFF));
    }

    [Fact]
    public void WidgetSnapshotFormatsDisplayFieldsProgressAndTimestamps()
    {
        var empty = WidgetSnapshot.Empty;
        Assert.Equal("KaMusic", empty.GetDisplayTitleLine());
        Assert.Equal("点击播放开始听歌", empty.GetDisplaySubtitle());
        Assert.Equal("自定义空文案", empty.GetDisplaySubtitle("自定义空文案"));
        Assert.Equal(0, empty.ProgressPermille);
        Assert.Equal("00:00", WidgetSnapshot.FormatTime(-500));
        Assert.Equal("03:45", WidgetSnapshot.FormatTime(225_000));
        Assert.Equal("1:02:05", WidgetSnapshot.FormatTime(3_725_000));

        var playing = new WidgetSnapshot(
            Title: "晴天",
            Artist: "周杰伦",
            Album: "叶惠美",
            LyricLine: "故事的小黄花",
            HasSong: true,
            IsPlaying: true,
            IsLiked: true,
            CanFavorite: true,
            PlayMode: 1,
            IsFloatingLyricEnabled: true,
            PositionMs: 150_000,
            DurationMs: 300_000,
            CoverKey: "cover-1");
        Assert.Equal("晴天 - 周杰伦", playing.GetDisplayTitleLine());
        Assert.Equal("晴天", playing.GetDisplayCompactTitle());
        Assert.Equal("故事的小黄花", playing.GetDisplaySubtitle());
        Assert.Equal(500, playing.ProgressPermille);

        var noLyric = playing with { LyricLine = string.Empty };
        Assert.Equal("周杰伦 · 叶惠美", noLyric.GetDisplaySubtitle());
    }

    [Fact]
    public void PlaybackBackgroundPolicyKeepsIdleCadenceWhileSyncingLineLyricsForActiveWidgets()
    {
        var withWidget = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: true,
            isScreenInteractive: true,
            hasFloatingLyricOverlay: false,
            isCurrentLyricWordLevel: true,
            needsTransitionPreload: false,
            needsTransitionSampling: false,
            hasBackgroundLineLyricConsumer: true);

        Assert.Equal(PlaybackBackgroundPolicy.BackgroundIdleInterval, withWidget.Interval);
        Assert.True(withWidget.SuppressUiPositionUpdates);
        Assert.True(withWidget.SuppressVisualizer);
        Assert.True(withWidget.SyncLyrics);

        var screenOffWithWidget = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: true,
            isScreenInteractive: false,
            hasFloatingLyricOverlay: false,
            isCurrentLyricWordLevel: true,
            needsTransitionPreload: false,
            needsTransitionSampling: false,
            hasBackgroundLineLyricConsumer: true);

        Assert.Equal(PlaybackBackgroundPolicy.BackgroundIdleInterval, screenOffWithWidget.Interval);
        Assert.False(screenOffWithWidget.SyncLyrics);
    }

    [AvaloniaFact]
    public async Task HeadlessWidgetStartupMarksBackgroundModeAndShutdownResetsPlaybackCoreInitialization()
    {
        var app = Assert.IsType<MobileTestApp>(Application.Current);
        var fakePlatform = new FakeWidgetPlatform();
        app.Shutdown();
        try
        {
            MobileApp.ConfigurePlatform(fakePlatform);
            await app.EnsureHeadlessPlaybackReadyAsync();

            var root = app.EnsureRootInitialized();
            Assert.True(root.ShellViewModel.Player.IsBackgroundSuspended);
            Assert.Equal(1, fakePlatform.MediaSessionInitCount);
            Assert.Equal(true, fakePlatform.LastBackgroundState);

            // Shutdown must reset _playbackCoreInitialized so a subsequent lifecycle re-initializes media session.
            app.Shutdown();
            await app.EnsureHeadlessPlaybackReadyAsync();
            Assert.Equal(2, fakePlatform.MediaSessionInitCount);
        }
        finally
        {
            app.Shutdown();
            MobileApp.ConfigurePlatform(MobileTestApp.DefaultPlatform);
        }
    }

    private sealed class FakeWidgetPlatform : DefaultMobilePlatformServices, IMobilePlatformServices
    {
        public override string DataDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        public override bool IsHeadlessTest => true;
        public override bool IsAudioEnabled => true;
        public bool IsForegroundHostActive => false;
        public bool IsHomeScreenWidgetActive => true;
        public bool? LastBackgroundState { get; private set; }
        public int MediaSessionInitCount { get; private set; }

        public void OnAppBackgroundStateChanged(bool isInBackground) => LastBackgroundState = isInBackground;

        public override ISystemMediaSessionService CreateSystemMediaSessionService() => new CountingMediaSession(this);

        private sealed class CountingMediaSession(FakeWidgetPlatform owner) : ISystemMediaSessionService
        {
            public bool IsSupported => true;
            public void Initialize(object? platformHost, PlayerViewModel playerViewModel) => owner.MediaSessionInitCount++;
            public Task UpdateSongAsync(SongItem? song) => Task.CompletedTask;
            public void UpdatePlaybackState(bool isPlaying) { }
            public void UpdateTimeline(double positionSeconds, double durationSeconds) { }
            public void Shutdown() { }
            public void Dispose() { }
        }
    }
}
