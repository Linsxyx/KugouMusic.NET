using System;
using System.IO;
using SimpleAudio;

namespace KugouAvaloniaPlayer.Services;

public static class AppStoragePaths
{
    public static string DataDirectory { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "kugou");

    public static string CacheDirectory { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "kugou");

    /// <summary>Set app-specific directories once at startup, before loading settings or starting playback.</summary>
    public static void Configure(string dataDirectory, string cacheDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        var data = Path.GetFullPath(dataDirectory);
        var cache = Path.GetFullPath(cacheDirectory);
        RemoteAudioCache.ConfigureCacheRoot(Path.Combine(cache, "simple-audio-cache"));
        DataDirectory = data;
        CacheDirectory = cache;
    }
}
