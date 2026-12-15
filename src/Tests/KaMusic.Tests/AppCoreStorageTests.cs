using System.Text;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Tests;

[CollectionDefinition("App storage", DisableParallelization = true)]
public class AppStorageCollection;

[Collection("App storage")]
public sealed class AppCoreStorageTests : IDisposable
{
    private readonly string _originalData = AppStoragePaths.DataDirectory;
    private readonly string _originalCache = AppStoragePaths.CacheDirectory;
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, $"storage-{Guid.NewGuid():N}");

    public AppCoreStorageTests()
    {
        AppStoragePaths.Configure(Path.Combine(_root, "files"), Path.Combine(_root, "cache"));
        Directory.CreateDirectory(AppStoragePaths.DataDirectory);
    }

    [Fact]
    public void LegacySettingsAndSessionMigrateToConfiguredDatabase()
    {
        var settingsPath = Path.Combine(_root, "files", "AvaloniaPlayerSettings.json");
        var sessionPath = Path.Combine(_root, "files", "session.json");
        File.WriteAllText(settingsPath, """{"BottomPlaybackBarMaterial":3}""");
        File.WriteAllText(sessionPath, """{"UserId":"42"}""");

        SettingsManager.Load();
        var persistence = new KugouSessionPersistence();
        Assert.Equal("42", persistence.Load()?.UserId);
        Assert.Equal(PlaybackBarMaterial.GlassCard, new UiPreferencesState().Current.BottomPlaybackBarMaterial);
        Assert.False(File.Exists(settingsPath));
        Assert.False(File.Exists(sessionPath));
        Assert.True(File.Exists(Path.Combine(_root, "files", "kugou-player.db")));
        Assert.Equal("42", persistence.Load()?.UserId);

        SettingsManager.Settings.BottomPlaybackBarMaterial = PlaybackBarMaterial.LiquidGlass;
        SettingsManager.Save();
        SettingsManager.Load();
        Assert.Equal(PlaybackBarMaterial.LiquidGlass, SettingsManager.Settings.BottomPlaybackBarMaterial);
    }

    [Fact]
    public void SessionUsesHostProtectorForBothStorageAndRetrieval()
    {
        var persistence = new KugouSessionPersistence(new TestProtector());
        persistence.Save(new KgSession { UserId = "42", Token = "test-token" });
        var stored = AppSqliteStore.LoadValue("session", "default");
        Assert.NotNull(stored);
        Assert.DoesNotContain("test-token", stored);
        Assert.Equal("test-token", persistence.Load()?.Token);
        persistence.Clear();
        Assert.Null(persistence.Load());
    }

    [Fact]
    public async Task ImageAndLyricCachesUseCacheDirectory()
    {
        Assert.Equal(Path.Combine(_root, "cache", "image-cache"), BoundedDiskCachedWebImageLoader.DefaultCacheDirectory);
        using var http = new HttpClient();
        var client = new LyricClient(new RawLyricApi(new KgHttpTransport(http)));
        var lyrics = new LyricsService(client, NullLogger<LyricsService>.Instance);
        File.WriteAllText(Path.Combine(_root, "track.lrc"), "[00:01.00]A local lyric");
        await lyrics.LoadLocalLyricsAsync(Path.Combine(_root, "track.mp3"));
        Assert.Equal("A local lyric", Assert.Single(lyrics.LyricLines).Content);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "cache", "lyric-parse-cache"), "*.mpack"));
    }

    public void Dispose()
    {
        AppDatabase.CloseAllPools();
        AppStoragePaths.Configure(_originalData, _originalCache);
        Directory.Delete(_root, recursive: true);
    }

    private sealed class TestProtector : ISessionProtector
    {
        public string Protect(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        public string Unprotect(string content) => Encoding.UTF8.GetString(Convert.FromBase64String(content));
    }
}
