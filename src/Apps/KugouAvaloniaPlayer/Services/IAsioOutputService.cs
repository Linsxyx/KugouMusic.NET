using System.Collections.Generic;
using System.Threading.Tasks;
using KugouAvaloniaPlayer.ViewModels;
using SimpleAudio;

namespace KugouAvaloniaPlayer.Services;

public interface IAsioOutputService
{
    bool IsSupported { get; }
    string? ActiveDeviceKey { get; }
    IReadOnlyList<AsioOutputDevice> GetDevices(out string? error);
    Task<string?> ChangeOutputAsync(PlayerViewModel player, string? deviceKey);
    Task<string?> OpenControlPanelAsync();
}
