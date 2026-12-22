using KaMusic.Core.Storage;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     兼容层：转发至 <see cref="CoreStorageContext.Default" />，供现有 Avalonia 服务与测试过渡。
/// </summary>
public static class AppStoragePaths
{
    public static string DataDirectory => CoreStorageContext.Default.DataDirectory;

    public static string CacheDirectory => CoreStorageContext.Default.CacheDirectory;

    /// <summary>Set app-specific directories once at startup, before loading settings or starting playback.</summary>
    public static void Configure(string dataDirectory, string cacheDirectory)
    {
        CoreStorageContext.Default.Configure(dataDirectory, cacheDirectory, configureAudioCache: true);
    }
}
