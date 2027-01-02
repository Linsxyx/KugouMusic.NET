using KaMusic.Cli.Models;
using KaMusic.Cli.Tui;

namespace KaMusic.Cli.Services.MediaSession;

internal interface ITerminalMediaSession : IDisposable
{
    bool IsSupported { get; }
    void Start();
    void SyncSnapshot(PlaybackStateSnapshot snapshot, string? formattedLrcLyrics = null);
}

internal sealed class NoOpTerminalMediaSession : ITerminalMediaSession
{
    public static readonly NoOpTerminalMediaSession Instance = new();

    public bool IsSupported => false;

    public void Start()
    {
    }

    public void SyncSnapshot(PlaybackStateSnapshot snapshot, string? formattedLrcLyrics = null)
    {
    }

    public void Dispose()
    {
    }
}

internal static class TerminalMediaSessionFactory
{
    public static ITerminalMediaSession Create(
        TerminalPlaybackService playback,
        UiDispatcher dispatcher,
        IHttpClientFactory httpClientFactory)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("KAMUSIC_DISABLE_MEDIA_SESSION"), "1", StringComparison.Ordinal))
            return NoOpTerminalMediaSession.Instance;

#if KUGOU_LINUX
        return new LinuxMprisMediaSession(playback, dispatcher);
#elif KUGOU_MACOS
        return new MacOsNowPlayingMediaSession(playback, dispatcher, httpClientFactory);
#else
        // Windows intentionally uses a no-op session in pure net10.0 to avoid static WinRT DLL imports that break Win7.
        _ = playback;
        _ = dispatcher;
        _ = httpClientFactory;
        return NoOpTerminalMediaSession.Instance;
#endif
    }
}
