using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KaMusic.Cli.Services.MediaSession;
using KaMusic.Cli.Tui;
using KaMusic.Core.Lyrics;

namespace KaMusic.Cli.Tests;

public sealed class TerminalMediaSessionTests
{
    [Fact]
    public void LyricsService_FormatAsLrc_OutputsTimestampsAndTranslations_AndCachesResult()
    {
        using var test = new TerminalTestContext();
        var lyrics = new TerminalLyricsService(test.Clients.Runtime.Lyrics);

        Assert.Null(lyrics.FormatAsLrc());

        lyrics.SetDocumentForTest(new ParsedLyricDocument(
        [
            new ParsedLyricLine { StartTime = 12340, Content = "故事的小黄花", Translation = "Little yellow flower" },
            new ParsedLyricLine { StartTime = 65090, Content = "从出生那年就飘着" }
        ]));

        var first = lyrics.FormatAsLrc();
        Assert.NotNull(first);
        Assert.Contains("[00:12.34]故事的小黄花", first, StringComparison.Ordinal);
        Assert.Contains("[00:12.34]Little yellow flower", first, StringComparison.Ordinal);
        Assert.Contains("[01:05.09]从出生那年就飘着", first, StringComparison.Ordinal);

        // Second call returns cached reference without rebuilding.
        Assert.Same(first, lyrics.FormatAsLrc());

        lyrics.Clear();
        Assert.Null(lyrics.FormatAsLrc());
    }

    [Fact]
    public void PlaybackCommands_ForMediaSession_UpdateVolumeSpeedAndModes()
    {
        using var test = new TerminalTestContext();
        test.Playback.SetVolume(0.42f);
        Assert.Equal(0.42f, test.Settings.Volume, 3);

        test.Playback.SetPlaybackSpeed(1.5f);
        Assert.Equal(1.5f, test.Playback.PlaybackSpeed, 3);

        test.Playback.SetShuffle(true);
        Assert.True(test.Settings.Shuffle);
        Assert.False(test.Settings.RepeatOne);

        test.Playback.SetRepeatOne(true);
        Assert.True(test.Settings.RepeatOne);
        Assert.False(test.Settings.Shuffle);
    }

    [Fact]
    public void MediaSessionFactory_RespectsDisableEnvVar_AndLifecycleSmokeTestSucceeds()
    {
        var original = Environment.GetEnvironmentVariable("KAMUSIC_DISABLE_MEDIA_SESSION");
        try
        {
            using var test = new TerminalTestContext();
            using var dispatcher = new UiDispatcher();

            Environment.SetEnvironmentVariable("KAMUSIC_DISABLE_MEDIA_SESSION", "1");
            using var disabled = TerminalMediaSessionFactory.Create(
                test.Playback,
                dispatcher,
                test.Clients.Runtime.HttpClientFactory);
            Assert.Same(NoOpTerminalMediaSession.Instance, disabled);

            // Live platform lifecycle smoke test (macOS NowPlaying / Linux MPRIS / Windows Win7-safe NoOp).
            Environment.SetEnvironmentVariable("KAMUSIC_DISABLE_MEDIA_SESSION", null);
            using var session = TerminalMediaSessionFactory.Create(
                test.Playback,
                dispatcher,
                test.Clients.Runtime.HttpClientFactory);
            session.Start();
            session.SyncSnapshot(
                new PlaybackStateSnapshot
                {
                    CurrentSong = new TerminalSongItem { Name = "Smoke", Singer = "Artist", Hash = "H1", DurationSeconds = 180 },
                    IsPlaying = true,
                    PlaybackSpeed = 1.25f,
                    Position = TimeSpan.FromSeconds(15),
                    Duration = TimeSpan.FromSeconds(180),
                    Volume = 0.7f
                },
                "[00:10.00]Hello");
            session.SyncSnapshot(new PlaybackStateSnapshot());
        }
        finally
        {
            Environment.SetEnvironmentVariable("KAMUSIC_DISABLE_MEDIA_SESSION", original);
        }
    }
}
