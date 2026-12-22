using KaMusic.Core.Radio;

namespace KaMusic.Cli.Models;

// 终端私人 FM 的频道模式、选曲池与播放请求模型（展示文案委托至 KaMusic.Core.Radio.PersonalFmPresentation）。

internal enum TerminalPersonalFmMode
{
    Normal,
    Small,
    Peak
}

internal enum TerminalPersonalFmSongPoolId
{
    Taste = 0,
    Style = 1
}

internal sealed record TerminalPersonalFmPlaybackRequest(
    TerminalSongItem Song,
    IReadOnlyList<TerminalSongItem> ContextList);

internal sealed record TerminalPersonalFmAdvanceResult(
    bool Success,
    TerminalPersonalFmPlaybackRequest? PlaybackRequest = null,
    string? UnavailableMessage = null);

internal static class TerminalPersonalFmPresentation
{
    private static PersonalFmMode ToCore(TerminalPersonalFmMode mode) => mode switch
    {
        TerminalPersonalFmMode.Small => PersonalFmMode.Small,
        TerminalPersonalFmMode.Peak => PersonalFmMode.Peak,
        _ => PersonalFmMode.Normal
    };

    private static PersonalFmSongPoolId ToCore(TerminalPersonalFmSongPoolId poolId) =>
        poolId == TerminalPersonalFmSongPoolId.Style ? PersonalFmSongPoolId.Style : PersonalFmSongPoolId.Taste;

    public static string GetModeApiValue(TerminalPersonalFmMode mode) => PersonalFmPresentation.GetModeApiValue(ToCore(mode));

    public static TerminalPersonalFmMode ParseMode(string? mode) => PersonalFmPresentation.ParseMode(mode) switch
    {
        PersonalFmMode.Small => TerminalPersonalFmMode.Small,
        PersonalFmMode.Peak => TerminalPersonalFmMode.Peak,
        _ => TerminalPersonalFmMode.Normal
    };

    public static TerminalPersonalFmMode GetNextMode(TerminalPersonalFmMode mode) => mode switch
    {
        TerminalPersonalFmMode.Normal => TerminalPersonalFmMode.Small,
        TerminalPersonalFmMode.Small => TerminalPersonalFmMode.Peak,
        _ => TerminalPersonalFmMode.Normal
    };

    public static string GetTitle(TerminalPersonalFmMode mode) => PersonalFmPresentation.GetTitle(ToCore(mode));

    public static string GetModeLabel(TerminalPersonalFmMode mode) => PersonalFmPresentation.GetModeLabel(ToCore(mode));

    public static string GetSubtitle(TerminalPersonalFmMode mode) => PersonalFmPresentation.GetSubtitle(ToCore(mode));

    public static string GetSongPoolLabel(TerminalPersonalFmSongPoolId songPoolId) =>
        PersonalFmPresentation.GetSongPoolLabel(ToCore(songPoolId));

    public static string GetSongPoolShortLabel(TerminalPersonalFmSongPoolId songPoolId) =>
        songPoolId == TerminalPersonalFmSongPoolId.Style ? "风格" : "口味";
}
