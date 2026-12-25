using KaMusic.Core.Playback;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    private void OnEnginePreparedNextChanged(PlaybackQueueEntry? nextEntry)
    {
        var cover = nextEntry != null ? _queueManager.ResolveSong(nextEntry).Cover : null;
        RunOnUiThread(() =>
        {
            if (Volatile.Read(ref _disposeState) == 0)
                PreparedNextCover = cover;
        });
    }
}
