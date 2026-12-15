namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

/// <summary>Subscriptions and scene lifetime follow the visual tree of a single player surface.</summary>
public interface ISilkThemePlayback
{
    void Attach();
    void Detach();
}
