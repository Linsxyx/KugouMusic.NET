using System;

namespace AvaloniaLyrics;

/// <summary>
/// Process-wide background suspension signal for lyric animation clocks on mobile and desktop hosts.
/// </summary>
public static class LyricRenderingState
{
    private static bool _isBackgroundSuspended;

    public static bool IsBackgroundSuspended => _isBackgroundSuspended;

    internal static bool ShouldTrackActivatableLifetime(bool isAndroid, bool isIOS, bool isBrowser) =>
        isAndroid || isIOS || isBrowser;

    /// <summary>
    /// On macOS desktop, Avalonia's <c>MacOSActivatableLifetime</c> maps <c>applicationDidResignActive:</c>
    /// (focus loss) to <c>Deactivated(ActivationKind.Background)</c> even while windows or floating lyrics
    /// remain visible on screen. Only subscribe automatically on mobile/browser platforms.
    /// </summary>
    internal static bool ShouldTrackActivatableLifetime() =>
        ShouldTrackActivatableLifetime(
            OperatingSystem.IsAndroid(),
            OperatingSystem.IsIOS(),
            OperatingSystem.IsBrowser());

    public static event Action<bool>? BackgroundSuspendedChanged;

    public static void SetBackgroundSuspended(bool suspended)
    {
        if (_isBackgroundSuspended == suspended)
            return;

        _isBackgroundSuspended = suspended;
        BackgroundSuspendedChanged?.Invoke(suspended);
    }
}
