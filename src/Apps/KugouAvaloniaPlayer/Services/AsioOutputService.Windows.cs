#if KUGOU_WINDOWS
using System.Collections.Generic;
using System.Threading.Tasks;
using KugouAvaloniaPlayer.ViewModels;
using SimpleAudio;

namespace KugouAvaloniaPlayer.Services;

public sealed class AsioOutputService : IAsioOutputService
{
    public bool IsSupported => SimpleAudioPlayer.IsAsioSupported;

    public string? ActiveDeviceKey => SimpleAudioPlayer.ActiveAsioDeviceKey;

    public IReadOnlyList<AsioOutputDevice> GetDevices(out string? error) =>
        SimpleAudioPlayer.GetAsioOutputDevices(out error);

    public Task<string?> ChangeOutputAsync(PlayerViewModel player, string? deviceKey)
    {
        if (!IsSupported)
            return Task.FromResult<string?>(deviceKey == null ? null : "ASIO 输出需要 Windows x64 版播放器。");

        string? previousDeviceKey = null;
        return player.SwitchAudioOutputBackendAsync(
            applyBackend: () =>
            {
                previousDeviceKey = SimpleAudioPlayer.ActiveAsioDeviceKey;
                if (previousDeviceKey == deviceKey)
                    return AudioOutputBackendSwitchResult.Unchanged;

                return SimpleAudioPlayer.SetAsioOutputDevice(deviceKey, out var error)
                    ? AudioOutputBackendSwitchResult.Succeeded
                    : AudioOutputBackendSwitchResult.Failed(error ?? "无法切换 ASIO 输出。");
            },
            rollbackBackend: () =>
            {
                if (SimpleAudioPlayer.SetAsioOutputDevice(previousDeviceKey, out var restoreError))
                    return null;

                SimpleAudioPlayer.SetAsioOutputDevice(null, out _);
                return $"{restoreError} 已切回系统输出。";
            });
    }

    public Task<string?> OpenControlPanelAsync()
    {
        if (!IsSupported)
            return Task.FromResult<string?>("ASIO 输出需要 Windows x64 版播放器。");

        return Task.Run(() =>
            SimpleAudioPlayer.OpenAsioControlPanel(out var detail) ? null : detail ?? "无法打开 ASIO 控制面板。");
    }
}
#endif
