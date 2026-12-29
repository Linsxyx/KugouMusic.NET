#if !KUGOU_WINDOWS
using System;

namespace KugouAvaloniaPlayer.Services;

public sealed class TaskbarLyricsService : ITaskbarLyricsService
{
    public bool IsSupported => false;
    public bool IsEnabled => false;

    public event Action<bool>? IsEnabledChanged
    {
        add { }
        remove { }
    }

    public void SetEnabled(bool enabled)
    {
    }

    public void Refresh()
    {
    }

    public void Dispose()
    {
    }
}
#endif
