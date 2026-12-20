using System;

namespace AvaloniaLyrics;

/// <summary>
/// Process-wide background suspension signal for lyric animation clocks on mobile and desktop hosts.
/// </summary>
public static class LyricRenderingState
{
    private static bool _isBackgroundSuspended;

    public static bool IsBackgroundSuspended => _isBackgroundSuspended;

    public static event Action<bool>? BackgroundSuspendedChanged;

    public static void SetBackgroundSuspended(bool suspended)
    {
        if (_isBackgroundSuspended == suspended)
            return;

        _isBackgroundSuspended = suspended;
        BackgroundSuspendedChanged?.Invoke(suspended);
    }
}
