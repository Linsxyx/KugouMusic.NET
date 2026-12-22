using KaMusic.Core.Contracts;

namespace KaMusic.Core.Radio;

public enum PersonalFmMode
{
    Normal,
    Small,
    Peak,
    NeteaseHeartbeat
}

public enum PersonalFmSongPoolId
{
    Taste = 0,
    Style = 1
}

public sealed record PersonalFmSongPoolOption(PersonalFmSongPoolId Value, string Label);

public sealed record PersonalFmTrackRequest(Track Track, IReadOnlyList<Track> ContextTracks);

public sealed record PersonalFmTrackAdvanceResult(
    bool Success,
    PersonalFmTrackRequest? PlaybackRequest = null,
    string? UnavailableMessage = null);

public static class PersonalFmPresentation
{
    public static string GetModeApiValue(PersonalFmMode mode)
    {
        return mode switch
        {
            PersonalFmMode.Small => "small",
            PersonalFmMode.Peak => "peak",
            _ => "normal"
        };
    }

    public static PersonalFmMode ParseMode(string? mode)
    {
        return mode?.ToLowerInvariant() switch
        {
            "small" => PersonalFmMode.Small,
            "peak" => PersonalFmMode.Peak,
            "netease_heartbeat" => PersonalFmMode.NeteaseHeartbeat,
            _ => PersonalFmMode.Normal
        };
    }

    public static string GetTitle(PersonalFmMode mode)
    {
        return mode switch
        {
            PersonalFmMode.NeteaseHeartbeat => "心动 Radio",
            PersonalFmMode.Small => "小众 Radio",
            PersonalFmMode.Peak => "速览 Radio",
            _ => "红心 Radio"
        };
    }

    public static string GetModeLabel(PersonalFmMode mode)
    {
        return mode switch
        {
            PersonalFmMode.NeteaseHeartbeat => "心动",
            PersonalFmMode.Small => "小众",
            PersonalFmMode.Peak => "速览",
            _ => "红心"
        };
    }

    public static string GetSubtitle(PersonalFmMode mode)
    {
        return mode switch
        {
            PersonalFmMode.NeteaseHeartbeat => "网易云心动推荐 · 红心与新歌交织",
            PersonalFmMode.Small => "给你一点不那么主流的惊喜",
            PersonalFmMode.Peak => "切到更带劲的高能推荐频道",
            _ => "根据你的口味持续刷新"
        };
    }

    public static string GetSongPoolLabel(PersonalFmSongPoolId songPoolId)
    {
        return songPoolId == PersonalFmSongPoolId.Style ? "根据风格" : "根据口味";
    }

    public static string GetSongPoolLabel(PersonalFmMode mode, PersonalFmSongPoolId songPoolId)
    {
        if (mode == PersonalFmMode.NeteaseHeartbeat)
            return songPoolId == PersonalFmSongPoolId.Style ? "全新发现" : "红心混排";

        return GetSongPoolLabel(songPoolId);
    }

    public static string GetSongPoolButtonText(PersonalFmMode mode, PersonalFmSongPoolId songPoolId)
    {
        if (mode == PersonalFmMode.NeteaseHeartbeat)
            return songPoolId == PersonalFmSongPoolId.Style ? "全新" : "混排";

        return songPoolId == PersonalFmSongPoolId.Style ? "风格" : "口味";
    }
}
