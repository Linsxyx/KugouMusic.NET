using System;
using KugouAvaloniaPlayer.Models;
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

    /// <summary>校验已保存的音频输出设备是否可用；不可用时回退为系统默认设备。</summary>
    public bool ValidateConfiguredOutputDevice(Func<int, bool>? isDeviceAvailable = null) =>
        SettingsManager.ValidateAudioOutputDevice(isDeviceAvailable ?? SimpleAudioPlayer.IsOutputDeviceAvailable);

    /// <summary>应用并持久化音频输出设备选择；目标设备不可用或切换失败时回退到系统默认设备。</summary>
    public bool SetOutputDevice(int deviceId, Func<int, bool>? isDeviceAvailable = null)
    {
        var validator = isDeviceAvailable ?? SimpleAudioPlayer.IsOutputDeviceAvailable;
        var isTargetAvailable = deviceId == AppSettings.SystemDefaultAudioOutputDeviceId;
        if (!isTargetAvailable && deviceId > AppSettings.SystemDefaultAudioOutputDeviceId)
        {
            try
            {
                isTargetAvailable = validator(deviceId);
            }
            catch
            {
                isTargetAvailable = false;
            }
        }

        var targetDeviceId = isTargetAvailable
            ? deviceId
            : AppSettings.SystemDefaultAudioOutputDeviceId;

        if (player.SetOutputDevice(targetDeviceId))
        {
            SettingsManager.Settings.AudioOutputDeviceId = targetDeviceId;
            SettingsManager.Save();
            return targetDeviceId == deviceId;
        }

        if (targetDeviceId != AppSettings.SystemDefaultAudioOutputDeviceId &&
            player.SetOutputDevice(AppSettings.SystemDefaultAudioOutputDeviceId))
        {
            SettingsManager.Settings.AudioOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
            SettingsManager.Save();
        }

        return false;
    }
}
