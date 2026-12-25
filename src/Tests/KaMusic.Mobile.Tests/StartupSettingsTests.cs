using Avalonia;
using Avalonia.Headless.XUnit;
using KuGou.Net.Abstractions;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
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
