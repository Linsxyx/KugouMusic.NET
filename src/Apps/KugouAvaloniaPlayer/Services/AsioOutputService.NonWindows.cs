#if !KUGOU_WINDOWS
using System.Collections.Generic;
using System.Threading.Tasks;
using KugouAvaloniaPlayer.ViewModels;
using SimpleAudio;

namespace KugouAvaloniaPlayer.Services;

public sealed class AsioOutputService : IAsioOutputService
{
    public bool IsSupported => false;

    public string? ActiveDeviceKey => null;

    public IReadOnlyList<AsioOutputDevice> GetDevices(out string? error)
    {
        error = null;
        return [];
    }

    public Task<string?> ChangeOutputAsync(PlayerViewModel player, string? deviceKey) =>
        Task.FromResult<string?>(null);

    public Task<string?> OpenControlPanelAsync() =>
        Task.FromResult<string?>(null);
}
#endif
