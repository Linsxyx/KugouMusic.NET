using System;

namespace KugouAvaloniaPlayer.Models;

internal static class CoverAssets
{
    public const string Default = "avares://KaMusic.AvaloniaCore/Assets/Default.webp";
    public const string Song = "avares://KaMusic.AvaloniaCore/Assets/default_song.webp";
    public const string Playlist = "avares://KaMusic.AvaloniaCore/Assets/default_listcard.webp";
    public const string Singer = "avares://KaMusic.AvaloniaCore/Assets/default_singer.webp";
    public const string Favorites = "avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg";
    public const string AssetPrefix = "avares://KaMusic.AvaloniaCore/Assets/";

    internal static string NormalizeLegacyUri(string url) =>
        url.StartsWith("avares://KaMusic.AppCore/", StringComparison.OrdinalIgnoreCase)
            ? string.Concat("avares://KaMusic.AvaloniaCore/", url.AsSpan("avares://KaMusic.AppCore/".Length))
            : url;
}
