namespace KugouAvaloniaPlayer.ViewModels;

/// <summary>Hosts that defer initial loads start them when the corresponding page becomes active.</summary>
public sealed class PageLoadOptions
{
    public bool DeferInitialLoad { get; init; }

    // Desktop needs the sidebar playlists immediately once online, while discovery is a separate tab.
    public bool DeferDiscoveryLoad { get; init; }

    // Desktop gates online playlist loading behind startup connectivity check so offline boot fires zero Kugou requests.
    public bool DeferOnlinePlaylistsLoad { get; init; }
}
