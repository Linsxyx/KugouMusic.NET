using Avalonia;
using Avalonia.Headless.XUnit;
using KaMusic.Core.Playback;
using KuGou.Net.Abstractions;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class StartupSettingsTests : IDisposable
{
    private readonly MobileTestApp _app = Assert.IsType<MobileTestApp>(Application.Current);
    private readonly string _original;

    public StartupSettingsTests()
    {
        _app.EnsureRootInitialized();
        SettingsManager.Save();
        _original = StoredSettings();
        _app.Shutdown();
    }

    [AvaloniaFact]
    public void RestoringPreferencesLeavesTheOriginalSettingsJsonUntouched()
    {
        // Saving would expand this partial document with the defaults for all other preferences.
        const string json = """
            {
                "MusicVolume": 0.4, "PlaybackSpeed": 1.5, "MusicQuality": "320",
                "UserPlaylistSongSortMode": 1, "LocalPlaylistSongSortMode": 2,
                "PendoloMouseParallax": { "Enabled": true, "MaxTilt": 21 }
            }
            """;
        AppSqliteStore.SaveValue("settings", "app", json);
        var shell = _app.EnsureRootInitialized().ShellViewModel;

        Assert.Equal(0.4f, shell.Player.MusicVolume);
        Assert.Equal("1.5x", shell.Player.PlaybackSpeedSelection);
        Assert.Equal(AudioQuality.High, shell.Player.QualitySelection);
        Assert.Equal("按歌手排序", shell.Library.CurrentSortText);
        Assert.Equal("按专辑排序", shell.Profile.LocalMusic.CurrentSortText);
        Assert.True(shell.NowPlaying.PendoloParallaxTuning.Enabled);
        Assert.Equal(21, shell.NowPlaying.PendoloParallaxTuning.MaxTilt);
        Assert.Equal(json, StoredSettings());
    }

    [AvaloniaFact]
    public void EditingPreferencesPersistsEachChangeAfterStartup()
    {
        AppSqliteStore.SaveValue("settings", "app", "{}");
        var shell = _app.EnsureRootInitialized().ShellViewModel;

        AssertSaved(() =>
        {
            shell.Player.MusicVolume = 0.4f;
            // 音量调节采用防抖异步落盘（SettingsManager.ScheduleSave），退出/测试时显式刷盘验证持久化。
            SettingsManager.FlushPendingSave();
        });
        AssertSaved(() => shell.Player.PlaybackSpeed = 1.5f);
        AssertSaved(() => shell.Player.MusicQuality = AudioQuality.High);
        AssertSaved(() => shell.Library.CurrentSortText = "按歌手排序");
        AssertSaved(() => shell.Profile.LocalMusic.CurrentSortText = "按专辑排序");
        AssertSaved(() => shell.NowPlaying.FumeParallaxTuning.OriginX = 0.2);

        SettingsManager.Load();
        var settings = SettingsManager.Settings;
        Assert.Equal(0.4f, settings.MusicVolume);
        Assert.Equal(1.5f, settings.PlaybackSpeed);
        Assert.Equal(AudioQuality.High, settings.MusicQuality);
        Assert.Equal(PlaylistSongSortMode.Artist, settings.UserPlaylistSongSortMode);
        Assert.Equal(PlaylistSongSortMode.Album, settings.LocalPlaylistSongSortMode);
        Assert.Equal(0.2, settings.FumeMouseParallax.OriginX);
    }

    [AvaloniaFact]
    public void AutoPlayOnStartupDefaultsOffAndPersistsFromMobileSettings()
    {
        AppSqliteStore.SaveValue("settings", "app", "{}");
        var shell = _app.EnsureRootInitialized().ShellViewModel;
        Assert.False(shell.Profile.Settings.AutoPlayOnStartup);
        Assert.False(SettingsManager.Settings.AutoPlayOnStartup);

        AssertSaved(() => shell.Profile.Settings.AutoPlayOnStartup = true);
        SettingsManager.Load();
        Assert.True(SettingsManager.Settings.AutoPlayOnStartup);

        AssertSaved(() => shell.Profile.Settings.AutoPlayOnStartup = false);
        SettingsManager.Load();
        Assert.False(SettingsManager.Settings.AutoPlayOnStartup);
    }

    [AvaloniaFact]
    public async Task AutoPlayOnStartupResumesCachedQueueFirstBeforeDailyRecommend()
    {
        AppSqliteStore.SaveValue("settings", "app", """{"AutoPlayOnStartup":true}""");
        var shell = _app.EnsureRootInitialized().ShellViewModel;
        var player = shell.Player;
        using var cachedProbe = new PlaybackProbe();
        using var dailyProbe = new PlaybackProbe();
        var cachedSong = cachedProbe.Song;
        var dailySong = new SongItem
        {
            Name = "日推第一首",
            Singer = "日推歌手",
            Hash = "daily-1",
            LocalFilePath = dailyProbe.Song.LocalFilePath
        };
        shell.DailyRecommend.Songs.Add(dailySong);

        // Save a real cached queue snapshot and restore through RestoreCachedPlaybackQueueAsync(),
        // verifying that restore's internal StopAndResetCore version bump does not falsely preempt startup auto-play.
        var previousQueueCache = AppSqliteStore.LoadValue("playback_queue", "app");
        try
        {
            var cachedTrack = cachedSong.ToTrack();
            new PlaybackQueueCacheStore().Save([cachedTrack], cachedTrack, 0);

            var startupVersion = player.PlayRequestVersion;
            var restoreTask = player.RestoreCachedPlaybackQueueAsync();

            var dailyTcs = new TaskCompletionSource();
            var started = await shell.TryAutoPlayOnStartupAsync(
                startupVersion,
                restoreTask,
                dailyTcs.Task);

            Assert.True(started);
            Assert.True(player.PlayRequestVersion > startupVersion + 1);
            Assert.Equal(cachedSong.Hash, player.CurrentPlayingSong?.Hash);
            Assert.Single(player.DisplayPlaybackQueue);
            Assert.Equal(cachedSong.Hash, player.DisplayPlaybackQueue[0].Hash);
            Assert.False(dailyTcs.Task.IsCompleted);
            dailyTcs.TrySetResult();
        }
        finally
        {
            if (previousQueueCache is null)
                AppSqliteStore.DeleteValue("playback_queue", "app");
            else
                AppSqliteStore.SaveValue("playback_queue", "app", previousQueueCache);
        }
    }

    [AvaloniaFact]
    public async Task AutoPlayOnStartupFallsBackToDailyRecommendWhenNoCachedQueueExists()
    {
        AppSqliteStore.SaveValue("settings", "app", """{"AutoPlayOnStartup":true}""");
        var shell = _app.EnsureRootInitialized().ShellViewModel;
        var player = shell.Player;
        using var dailyProbe = new PlaybackProbe();
        var daily1 = new SongItem
        {
            Name = "日推一",
            Singer = "测试歌手",
            Hash = "daily-fallback-1",
            LocalFilePath = dailyProbe.Song.LocalFilePath
        };
        var daily2 = new SongItem
        {
            Name = "日推二",
            Singer = "测试歌手",
            Hash = "daily-fallback-2",
            LocalFilePath = dailyProbe.Song.LocalFilePath
        };

        var startupVersion = player.PlayRequestVersion;
        var dailyReady = new TaskCompletionSource();
        var autoPlayTask = shell.TryAutoPlayOnStartupAsync(startupVersion, Task.CompletedTask, dailyReady.Task);

        shell.DailyRecommend.Songs.Add(daily1);
        shell.DailyRecommend.Songs.Add(daily2);
        dailyReady.SetResult();

        Assert.True(await autoPlayTask);
        Assert.True(player.PlayRequestVersion > startupVersion);
        Assert.Equal(daily1.Hash, player.CurrentPlayingSong?.Hash);
        Assert.Equal([daily1.Hash, daily2.Hash], player.DisplayPlaybackQueue.Select(s => s.Hash));
    }

    [AvaloniaFact]
    public async Task AutoPlayOnStartupStandsDownWhenPreemptedDisabledOrDailyEmpty()
    {
        // 1. Disabled setting does nothing.
        AppSqliteStore.SaveValue("settings", "app", """{"AutoPlayOnStartup":false}""");
        var shell = _app.EnsureRootInitialized().ShellViewModel;
        var v0 = shell.Player.PlayRequestVersion;
        Assert.False(await shell.TryAutoPlayOnStartupAsync(v0, Task.CompletedTask, Task.CompletedTask));
        Assert.Equal(v0, shell.Player.PlayRequestVersion);

        // 2. Enabled but daily recommend empty or failed -> safe no-op.
        SettingsManager.Settings.AutoPlayOnStartup = true;
        Assert.False(await shell.TryAutoPlayOnStartupAsync(v0, Task.CompletedTask, Task.CompletedTask));
        Assert.False(await shell.TryAutoPlayOnStartupAsync(v0, Task.CompletedTask, Task.FromException(new InvalidOperationException("offline"))));
        Assert.Equal(v0, shell.Player.PlayRequestVersion);

        // 3. Enabled but user manually plays a track before daily recommend resolves -> never hijacks.
        using var userProbe = new PlaybackProbe();
        using var dailyProbe = new PlaybackProbe();
        var dailyReady = new TaskCompletionSource();
        var autoPlayTask = shell.TryAutoPlayOnStartupAsync(v0, Task.CompletedTask, dailyReady.Task);

        await shell.Player.PlaySongAsync(userProbe.Song, [userProbe.Song]);
        var versionAfterUserPlay = shell.Player.PlayRequestVersion;
        Assert.True(versionAfterUserPlay > v0);

        shell.DailyRecommend.Songs.Add(new SongItem
        {
            Name = "日推迟到",
            Singer = "测试",
            Hash = "daily-late",
            LocalFilePath = dailyProbe.Song.LocalFilePath
        });
        dailyReady.SetResult();

        Assert.False(await autoPlayTask);
        Assert.Equal(versionAfterUserPlay, shell.Player.PlayRequestVersion);
        Assert.Equal(userProbe.Song.Hash, shell.Player.CurrentPlayingSong?.Hash);
    }

    [AvaloniaFact]
    public void OutOfRangeParallaxPreferencesAreCorrectedOnDisk()
    {
        AppSqliteStore.SaveValue("settings", "app", """{"FumeMouseParallax":{"MaxTilt":82,"OriginY":-1}}""");
        var tuning = _app.EnsureRootInitialized().ShellViewModel.NowPlaying.FumeParallaxTuning;
        Assert.Equal(40, tuning.MaxTilt);
        Assert.Equal(0, tuning.OriginY);

        SettingsManager.Load();
        Assert.Equal(40, SettingsManager.Settings.FumeMouseParallax.MaxTilt);
        Assert.Equal(0, SettingsManager.Settings.FumeMouseParallax.OriginY);
    }

    private static string StoredSettings() => Assert.IsType<string>(AppSqliteStore.LoadValue("settings", "app"));

    private static void AssertSaved(Action edit)
    {
        var original = StoredSettings();
        edit();
        Assert.NotEqual(original, StoredSettings());
    }

    public void Dispose()
    {
        _app.Shutdown();
        AppSqliteStore.SaveValue("settings", "app", _original);
        SettingsManager.Load();
    }
}
