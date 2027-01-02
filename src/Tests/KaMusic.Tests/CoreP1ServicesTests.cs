using KaMusic.Core.Library;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Playback;
using KaMusic.Core.Storage;
using SimpleAudio;

namespace KaMusic.Tests;

public sealed class CoreP1ServicesTests
{
    [Fact]
    public void SleepTimerService_CountdownFadeOut_PausesAndRestoresFadeGainWithoutTouchingUserVolume()
    {
        var now = new DateTimeOffset(2027, 1, 3, 12, 0, 0, TimeSpan.Zero);
        var fadeGains = new List<float>();
        var paused = 0;
        SleepTimerMode? triggered = null;

        using var timer = new SleepTimerService(
            setFadeGain: g => fadeGains.Add(g),
            pausePlayback: () => paused++,
            getRemainingTrackSeconds: () => 120,
            utcNow: () => now,
            enableBackgroundTimer: false);

        timer.Triggered += mode => triggered = mode;
        timer.StartCountdown(TimeSpan.FromSeconds(30), finishCurrentTrack: false, fadeOut: true);

        Assert.Equal(SleepTimerMode.Countdown, timer.GetSnapshot().Mode);
        Assert.Equal("00:30", timer.GetSnapshot().FormatBadge());

        // Mid-countdown: not yet fading.
        now = now.AddSeconds(10);
        timer.EvaluateTick();
        Assert.False(timer.GetSnapshot().IsFadingOut);

        // 7.5s left (halfway through 15s fade window): FadeGain ~0.5.
        now = now.AddSeconds(12.5);
        timer.EvaluateTick();
        Assert.True(timer.GetSnapshot().IsFadingOut);
        Assert.InRange(fadeGains[^1], 0.45f, 0.55f);

        // Expire: pauses playback and resets FadeGain back to 1.0.
        now = now.AddSeconds(8);
        timer.EvaluateTick();
        Assert.Equal(1, paused);
        Assert.Equal(SleepTimerMode.Countdown, triggered);
        Assert.Equal(SleepTimerMode.Off, timer.GetSnapshot().Mode);
        Assert.Equal(1.0f, fadeGains[^1]);
    }

    [Fact]
    public void SleepTimerService_AfterCurrentTrack_AndCountdownThenFinishTrack_InterceptTrackCompletion()
    {
        var now = new DateTimeOffset(2027, 1, 3, 12, 0, 0, TimeSpan.Zero);
        var paused = 0;

        using var timer = new SleepTimerService(
            setFadeGain: _ => { },
            pausePlayback: () => paused++,
            getRemainingTrackSeconds: () => 45,
            utcNow: () => now,
            enableBackgroundTimer: false);

        timer.StartAfterCurrentTrack();
        Assert.True(timer.ShouldSuppressCrossfade());
        Assert.True(timer.ShouldStopAtTrackCompletion());
        Assert.Equal(SleepTimerMode.Off, timer.GetSnapshot().Mode);
        Assert.False(timer.ShouldStopAtTrackCompletion());

        timer.StartCountdown(TimeSpan.FromSeconds(10), finishCurrentTrack: true);
        now = now.AddSeconds(11);
        timer.EvaluateTick();
        // Still waiting for track end because 45s remain on the active track.
        Assert.Equal(0, paused);
        Assert.Equal(SleepTimerMode.CountdownThenFinishTrack, timer.GetSnapshot().Mode);
        Assert.True(timer.ShouldStopAtTrackCompletion());
        Assert.Equal(SleepTimerMode.Off, timer.GetSnapshot().Mode);
    }

    [Fact]
    public void LyricOffsetStore_PersistsGlobalAndPerTrackOffsets_AndClampsAndDeletesOnZero()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kamusic-offset-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var storage = new CoreStorageContext(dir, Path.Combine(dir, "cache"), configureAudioCache: false, databaseFileName: "test.db");
        try
        {
            var kv = new SqliteKvStore(storage);
            var store = new LyricOffsetStore(kv);

            Assert.Equal(0, store.GetGlobalOffsetMs());
            Assert.Equal(400, store.AdjustGlobalOffsetMs(400));
            Assert.Equal(LyricOffsetStore.MaxGlobalOffsetMs, store.SetGlobalOffsetMs(99_999));
            Assert.Equal(200, store.SetGlobalOffsetMs(200));

            Assert.Equal(-600, store.AdjustTrackOffsetMs("hash:abc", -600));
            Assert.Equal(-400, store.GetEffectiveOffsetMs("hash:abc"));
            Assert.Equal(1600, LyricClock.ApplyOffset(2000, store.GetEffectiveOffsetMs("hash:abc")));
            Assert.Equal(2400, LyricClock.ToPlaybackPositionMs(2000, store.GetEffectiveOffsetMs("hash:abc")));

            // Reload from same SQLite DB to prove persistence.
            var reloaded = new LyricOffsetStore(new SqliteKvStore(storage));
            Assert.Equal(200, reloaded.GetGlobalOffsetMs());
            Assert.Equal(-600, reloaded.GetTrackOffsetMs("hash:abc"));

            // Reset to 0 deletes KV entry cleanly.
            Assert.Equal(0, reloaded.ResetTrackOffset("hash:abc"));
            Assert.Null(kv.LoadValue("lyric_offset", "track:hash:abc"));
        }
        finally
        {
            storage.CloseAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TrackListQuery_MatchesChinesePinyinInitials_MultiWordAnd_AndSortsByFields()
    {
        var tracks = new (string Title, string Artist, string Album, double Duration)[]
        {
            ("晴天", "周杰伦", "叶惠美", 269),
            ("夜曲", "周杰伦", "十一月的萧邦", 226),
            ("稻香", "周杰伦", "魔杰座", 223),
            ("Hotel California", "Eagles", "Hotel California", 391)
        };

        var byInitials = TrackListQuery.FilterAndSort(
            tracks,
            "zjl qt",
            TrackSortField.Default,
            descending: false,
            x => x.Title,
            x => x.Artist,
            x => x.Album,
            x => x.Duration);
        Assert.Equal("晴天", Assert.Single(byInitials).Title);

        var byFullPinyin = TrackListQuery.FilterAndSort(
            tracks,
            "daoxiang",
            TrackSortField.Default,
            descending: false,
            x => x.Title,
            x => x.Artist,
            x => x.Album,
            x => x.Duration);
        Assert.Equal("稻香", Assert.Single(byFullPinyin).Title);

        var byDurationDesc = TrackListQuery.FilterAndSort(
            tracks,
            null,
            TrackSortField.Duration,
            descending: true,
            x => x.Title,
            x => x.Artist,
            x => x.Album,
            x => x.Duration);
        Assert.Equal("Hotel California", byDurationDesc[0].Title);
        Assert.Equal("稻香", byDurationDesc[^1].Title);

        Assert.True(TrackListQuery.Matches("第 1 首", "第 1 首", "歌手", "专辑"));
        Assert.False(TrackListQuery.Matches("第 1 首", "第 10 首", "歌手", "专辑"));
        Assert.True(TrackListQuery.Matches("10", "第 10 首", "歌手", "专辑"));
    }

    [Fact]
    public void DualTrackAudioPlayer_FadeGainAndDisconnectPauseFlag_ClampAndSync()
    {
        using var player = new DualTrackAudioPlayer();
        Assert.Equal(1.0f, player.FadeGain);
        Assert.False(player.PauseOnOutputDeviceDisconnect);

        player.SetFadeGain(0.35f);
        Assert.Equal(0.35f, player.FadeGain, 3);
        player.SetFadeGain(5.0f);
        Assert.Equal(1.0f, player.FadeGain, 3);

        player.SetPauseOnOutputDeviceDisconnect(true);
        Assert.True(player.PauseOnOutputDeviceDisconnect);
    }
}
