using AvaloniaLyrics;
using AvaloniaSilkEffects;
using KaMusic.Mobile.Controls.Player;
using KugouAvaloniaPlayer.Services;
using Vela.Avalonia.Motion;
using KaMusic.Core.Playback;

namespace KaMusic.Mobile.Services;

/// <summary>
/// Coordinates foreground/background visual suspension and memory trim notifications across
/// mobile views, Vela.Avalonia controls, shader surfaces, lyric clocks, and sleep-timer UI countdowns.
/// </summary>
public static class MobileBackgroundLifecycle
{
    private static bool _isBackgroundSuspended;

    public static bool IsBackgroundSuspended => _isBackgroundSuspended;

    public static event Action<bool>? SuspendedChanged;
    public static event Action<MemoryTrimSeverity>? MemoryTrimRequested;

    public static void SetBackgroundSuspended(bool suspended)
    {
        if (_isBackgroundSuspended == suspended)
            return;

        _isBackgroundSuspended = suspended;
        VelaAppLifecycle.SetBackgroundSuspended(suspended);
        SilkEffectControl.SetApplicationBackgrounded(suspended);
        LyricRenderingState.SetBackgroundSuspended(suspended);
        PlayerSleepTimer.SetBackgroundSuspended(suspended);
        SuspendedChanged?.Invoke(suspended);
    }

    public static void RequestMemoryTrim(MemoryTrimSeverity severity) =>
        MemoryTrimRequested?.Invoke(severity);
}
