using KugouAvaloniaPlayer.ViewModels;
using SimpleAudio;

namespace KugouAvaloniaPlayer.Services;

/// <summary>Persist playback preferences and apply them to the active player.</summary>
public sealed class PlaybackSettingsService(PlayerViewModel player)
{
    public void SetEqualizerPreset(string value)
    {
        SettingsManager.Settings.EQPreset = value;
        SettingsManager.Save();
        player.UpdateAudioEffects(value, SettingsManager.Settings.EnableSurround);
    }

    public void SetSurround(bool value)
    {
        SettingsManager.Settings.EnableSurround = value;
        SettingsManager.Save();
        player.UpdateAudioEffects(SettingsManager.Settings.EQPreset, value);
    }

    public void SetVolumeNormalization(bool value)
    {
        SettingsManager.Settings.EnableVolumeNormalization = value;
        SettingsManager.Save();
        player.SetVolumeNormalizationEnabled(value);
    }

    public void SetSeamlessTransition(bool value)
    {
        SettingsManager.Settings.EnableSeamlessTransition = value;
        SettingsManager.Save();
        player.SetSeamlessTransitionEnabled(value);
    }

    public void SetPreserveOutro(bool value)
    {
        SettingsManager.Settings.PreserveOutro = value;
        SettingsManager.Save();
        player.SetPreserveOutro(value);
    }

    public void SetNowPlayingVisualizer(bool value)
    {
        SettingsManager.Settings.EnableNowPlayingVisualizer = value;
        SettingsManager.Save();
        player.SetNowPlayingVisualizerEnabled(value);
    }

    public void SetChannelMode(AudioChannelMode value)
    {
        SettingsManager.Settings.AudioChannelMode = value;
        SettingsManager.Save();
        player.SetChannelMode(value);
    }
}
