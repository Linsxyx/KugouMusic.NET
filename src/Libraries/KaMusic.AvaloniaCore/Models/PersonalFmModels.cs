namespace KugouAvaloniaPlayer.Models;

public enum SongPlaybackSource
{
    Default,
    PersonalFm,
    UserCloud
}

public sealed record PersonalFmUiOptions(bool EnableHeartbeatInMainFm = true);
