using KuGou.Net.Abstractions.Models;

namespace KaMusic.Core.Contracts;

public enum TrackPlaybackSource
{
    Default = 0,
    PersonalFm = 1,
    UserCloud = 2
}

/// <summary>
///     纯领域歌曲值模型（零 UI 框架 / 零 MVVM 绑定依赖）。
/// </summary>
public sealed record Track
{
    public string Hash { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Singer { get; init; } = string.Empty;
    public IReadOnlyList<SingerLite> Singers { get; init; } = [];
    public string AlbumId { get; init; } = string.Empty;
    public long AlbumAudioId { get; init; }
    public string AlbumName { get; init; } = string.Empty;
    public long AudioId { get; init; }
    public long FileId { get; init; }
    public double DurationSeconds { get; init; }
    public string? CoverUrl { get; init; }
    public string? LocalFilePath { get; init; }
    public string? LocalSourceType { get; init; }
    public long LocalTrackId { get; init; }
    public string? RemoteUrl { get; init; }
    public TrackPlaybackSource PlaybackSource { get; init; } = TrackPlaybackSource.Default;
    public string TemporaryLyricHash { get; init; } = string.Empty;
    public string TemporaryLyricName { get; init; } = string.Empty;

    /// <summary>
    ///     归一化身份键：本地曲目优先以本地路径为准，在线曲目以歌曲 Hash 为准。
    /// </summary>
    public string IdentityKey =>
        !string.IsNullOrWhiteSpace(LocalFilePath)
            ? $"local:{LocalFilePath}"
            : !string.IsNullOrWhiteSpace(Hash)
                ? $"hash:{Hash.ToUpperInvariant()}"
                : !string.IsNullOrWhiteSpace(RemoteUrl)
                    ? $"remote:{RemoteUrl}"
                    : $"meta:{Name}|{Singer}";

    public bool IsLocalFile => !string.IsNullOrWhiteSpace(LocalFilePath);

    public string DisplayTitle => NormalizeDisplayTitle(Name, Singer);

    public bool HasSameIdentity(Track? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;
        if (!string.IsNullOrWhiteSpace(LocalFilePath) &&
            string.Equals(LocalFilePath, other.LocalFilePath, StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrWhiteSpace(Hash) &&
            string.Equals(Hash, other.Hash, StringComparison.Ordinal))
            return true;
        return false;
    }

    public static string NormalizeDisplayTitle(string name, string singer)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        if (string.IsNullOrWhiteSpace(singer))
            return name;

        var trimmedName = name.Trim();
        var trimmedSinger = singer.Trim();
        ReadOnlySpan<string> separators = [" - ", "-", "–", "—", ":", "："];

        foreach (var separator in separators)
        {
            var prefix = trimmedSinger + separator;
            if (trimmedName.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase))
                return trimmedName[prefix.Length..].Trim();
        }

        return trimmedName;
    }
}
