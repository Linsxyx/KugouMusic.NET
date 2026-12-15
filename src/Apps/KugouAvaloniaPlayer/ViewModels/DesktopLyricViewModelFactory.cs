using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.DesktopLyric;

namespace KugouAvaloniaPlayer.ViewModels;

public interface IDesktopLyricViewModelFactory
{
    DesktopLyricViewModel Create(bool? canMousePassthrough = null);
}

public sealed class DesktopLyricViewModelFactory(
    PlayerViewModel playerViewModel,
    IUiPreferencesState uiPreferencesState,
    IDesktopLyricMousePassthroughService desktopLyricMousePassthroughService)
    : IDesktopLyricViewModelFactory
{
    public DesktopLyricViewModel Create(bool? canMousePassthrough = null)
    {
        return new DesktopLyricViewModel(
            playerViewModel,
            uiPreferencesState,
            canMousePassthrough ?? desktopLyricMousePassthroughService.IsSupported,
            usesSeparateLockOverlay: !desktopLyricMousePassthroughService.SupportsSelectiveHitTesting);
    }
}
