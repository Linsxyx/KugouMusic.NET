using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class SongItem : ObservableObject
{
    [ObservableProperty]
    public partial string AlbumId { get; set; } = "";

    [ObservableProperty]
    public partial long AlbumAudioId { get; set; }

    [ObservableProperty]
    public partial string AlbumName { get; set; } = "";

    [ObservableProperty]
    public partial long AudioId { get; set; }

    [ObservableProperty]
    public partial string? Cover { get; set; } = CoverAssets.Song;

    [ObservableProperty]
    public partial double DurationSeconds { get; set; }

    [ObservableProperty]
    public partial long FileId { get; set; }

    public string Hash { get; init; } = "";

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    public string? LocalFilePath { get; init; }

    [ObservableProperty]
    public partial string? LocalSourceType { get; set; }

    [ObservableProperty]
    public partial long LocalTrackId { get; set; }

    public string? RemoteUrl { get; init; }

    [JsonIgnore]
    public string TemporaryLyricHash { get; set; } = "";

    [JsonIgnore]
    public string TemporaryLyricName { get; set; } = "";

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial SongPlaybackSource PlaybackSource { get; set; } = SongPlaybackSource.Default;

    [ObservableProperty]
    public partial string Singer { get; set; } = "";

    public List<SingerLite> Singers { get; set; } = new();

    // ─── 本地 / Jellyfin 音频规格轻量字段 ───
    public string AlbumArtist { get; init; } = "";
    public int Year { get; init; }
    public string Genre { get; init; } = "";
    public int TrackNumber { get; init; }
    public int DiscNumber { get; init; } = 1;
    public string DiscSubtitle { get; init; } = "";
    public string Codec { get; init; } = "";
    public int BitrateKbps { get; init; }
    public int SampleRateHz { get; init; }
    public int BitDepth { get; init; }
    public int Channels { get; init; }
    public long FileSize { get; init; }
    public LocalAudioQualityTier QualityTier { get; init; }
    public double? ReplayGainTrackDb { get; init; }
    public double? ReplayGainAlbumDb { get; init; }
    public string DirectoryPath { get; init; } = "";
    public string SortBucket { get; init; } = "#";

    [JsonIgnore]
    public bool IsJellyfinTrack =>
        string.Equals(LocalSourceType, LocalMusicLibraryService.SourceTypeJellyfin, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsLocalLibraryTrack => LocalTrackId > 0 || !string.IsNullOrWhiteSpace(LocalFilePath);

    [JsonIgnore]
    public bool IsLocalFile => !string.IsNullOrWhiteSpace(LocalFilePath) && !IsJellyfinTrack &&
                               !LocalFilePath.StartsWith("jellyfin://", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string AudioBadgeText => QualityTier switch
    {
        LocalAudioQualityTier.Dsd => "DSD",
        LocalAudioQualityTier.HiRes => "HI-RES",
        LocalAudioQualityTier.Lossless => "SQ",
        _ => ""
    };

    [JsonIgnore]
    public bool HasAudioBadge => !string.IsNullOrEmpty(AudioBadgeText);

    [JsonIgnore]
    public string SampleRateText => SampleRateHz switch
    {
        >= 1_000_000 => string.Format(CultureInfo.InvariantCulture, "{0:0.##} MHz", SampleRateHz / 1_000_000.0),
        > 0 => string.Format(CultureInfo.InvariantCulture, "{0:0.#} kHz", SampleRateHz / 1000.0),
        _ => ""
    };

    [JsonIgnore]
    public string ChannelsText => Channels switch
    {
        1 => "单声道 (1.0)",
        2 => "立体声 (2.0)",
        6 => "5.1 环绕",
        8 => "7.1 环绕",
        > 0 => $"{Channels} 声道",
        _ => "未知"
    };

    [JsonIgnore]
    public string FileSizeText => FileSize switch
    {
        >= 1024L * 1024 * 1024 => string.Format(CultureInfo.InvariantCulture, "{0:0.00} GB", FileSize / (1024.0 * 1024 * 1024)),
        >= 1024L * 1024 => string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB", FileSize / (1024.0 * 1024)),
        >= 1024L => string.Format(CultureInfo.InvariantCulture, "{0:0} KB", FileSize / 1024.0),
        > 0 => $"{FileSize} B",
        _ => "未知"
    };

    [JsonIgnore]
    public string AudioSpecSummary
    {
        get
        {
            var parts = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(Codec))
                parts.Add(Codec.ToUpperInvariant());

            if (BitDepth > 0 && SampleRateHz > 0)
                parts.Add($"{BitDepth}-bit / {SampleRateText}");
            else if (SampleRateHz > 0)
                parts.Add(SampleRateText);
            else if (BitDepth > 0)
                parts.Add($"{BitDepth}-bit");

            if (BitrateKbps > 0)
                parts.Add($"{BitrateKbps} kbps");

            return parts.Count > 0 ? string.Join(" · ", parts) : "未知音频规格";
        }
    }

    public string DisplayTitle => Track.NormalizeDisplayTitle(Name, Singer);

    partial void OnNameChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayTitle));
    }

    partial void OnSingerChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayTitle));
    }

    /// <summary>
    ///     转换为领域歌曲模型 <see cref="Track" />。
    /// </summary>
    public Track ToTrack() => new()
    {
        Hash = Hash,
        Name = Name,
        Singer = Singer,
        Singers = Singers.Count == 0 ? [] : [.. Singers],
        AlbumId = AlbumId,
        AlbumAudioId = AlbumAudioId,
        AlbumName = AlbumName,
        AudioId = AudioId,
        FileId = FileId,
        DurationSeconds = DurationSeconds,
        CoverUrl = Cover,
        LocalFilePath = LocalFilePath,
        LocalSourceType = LocalSourceType,
        LocalTrackId = LocalTrackId,
        RemoteUrl = RemoteUrl,
        PlaybackSource = (TrackPlaybackSource)PlaybackSource,
        TemporaryLyricHash = TemporaryLyricHash,
        TemporaryLyricName = TemporaryLyricName
    };

    /// <summary>
    ///     从纯领域歌曲模型 <see cref="Track" /> 构造 UI 可绑定项。
    /// </summary>
    public static SongItem FromTrack(Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        return new SongItem
        {
            Hash = track.Hash,
            Name = track.Name,
            Singer = track.Singer,
            Singers = track.Singers.Count == 0 ? new List<SingerLite>() : new List<SingerLite>(track.Singers),
            AlbumId = track.AlbumId,
            AlbumAudioId = track.AlbumAudioId,
            AlbumName = track.AlbumName,
            AudioId = track.AudioId,
            FileId = track.FileId,
            DurationSeconds = track.DurationSeconds,
            Cover = string.IsNullOrWhiteSpace(track.CoverUrl) ? CoverAssets.Song : track.CoverUrl,
            LocalFilePath = track.LocalFilePath,
            LocalSourceType = track.LocalSourceType,
            LocalTrackId = track.LocalTrackId,
            RemoteUrl = track.RemoteUrl,
            PlaybackSource = (SongPlaybackSource)track.PlaybackSource,
            TemporaryLyricHash = track.TemporaryLyricHash,
            TemporaryLyricName = track.TemporaryLyricName
        };
    }

    /// <summary>
    ///     构造用于队列独立槽位的浅拷贝，避免同一对象引用重复出现在队列中导致状态串扰。
    /// </summary>
    public SongItem Clone() => new()
    {
        Hash = Hash,
        Name = Name,
        Singer = Singer,
        Singers = Singers.Count == 0 ? new List<SingerLite>() : new List<SingerLite>(Singers),
        AlbumId = AlbumId,
        AlbumAudioId = AlbumAudioId,
        AlbumName = AlbumName,
        AudioId = AudioId,
        FileId = FileId,
        DurationSeconds = DurationSeconds,
        Cover = Cover,
        IsPlaying = false,
        LocalFilePath = LocalFilePath,
        LocalSourceType = LocalSourceType,
        LocalTrackId = LocalTrackId,
        RemoteUrl = RemoteUrl,
        PlaybackSource = PlaybackSource,
        TemporaryLyricHash = TemporaryLyricHash,
        TemporaryLyricName = TemporaryLyricName,
        AlbumArtist = AlbumArtist,
        Year = Year,
        Genre = Genre,
        TrackNumber = TrackNumber,
        DiscNumber = DiscNumber,
        DiscSubtitle = DiscSubtitle,
        Codec = Codec,
        BitrateKbps = BitrateKbps,
        SampleRateHz = SampleRateHz,
        BitDepth = BitDepth,
        Channels = Channels,
        FileSize = FileSize,
        QualityTier = QualityTier,
        ReplayGainTrackDb = ReplayGainTrackDb,
        ReplayGainAlbumDb = ReplayGainAlbumDb,
        DirectoryPath = DirectoryPath,
        SortBucket = SortBucket
    };

    public static bool operator ==(SongItem? a, SongItem? b) =>
        ReferenceEquals(a, b) ||
        (!string.IsNullOrWhiteSpace(a?.LocalFilePath) && a.LocalFilePath == b?.LocalFilePath) ||
        (!string.IsNullOrWhiteSpace(a?.Hash) && a.Hash == b?.Hash);

    public static bool operator !=(SongItem? a, SongItem? b) => !(a == b);

    public override bool Equals(object? obj) => obj is SongItem item && this == item;

    public override int GetHashCode() => HashCode.Combine(string.IsNullOrWhiteSpace(LocalFilePath) ? Hash : LocalFilePath);
}

public partial class PlaylistItem : ObservableObject
{
    [ObservableProperty]
    public partial int Count { get; set; }

    [ObservableProperty]
    public partial string Cover { get; set; } = CoverAssets.Song;

    [ObservableProperty]
    public partial string Id { get; set; } = "";

    [ObservableProperty]
    public partial long ListId { get; set; }

    [ObservableProperty]
    public partial string? LocalPath { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Subtitle { get; set; } = "";

    [ObservableProperty]
    public partial PlaylistType Type { get; set; }

    [ObservableProperty]
    public partial int UserPlaylistType { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool IsLikePlaylist { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceBadgeText))]
    [NotifyPropertyChangedFor(nameof(IsFolderSource))]
    [NotifyPropertyChangedFor(nameof(IsJellyfinSource))]
    [NotifyPropertyChangedFor(nameof(IsManualSource))]
    public partial string LocalKind { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdatedAtText))]
    public partial DateTime UpdatedAt { get; set; }

    public bool IsFolderSource => string.Equals(LocalKind, "ImportedFolder", StringComparison.Ordinal);

    public bool IsJellyfinSource => string.Equals(LocalKind, "JellyfinLibrary", StringComparison.Ordinal);

    public bool IsManualSource => !IsFolderSource && !IsJellyfinSource;

    public string SourceBadgeText => LocalKind switch
    {
        "ImportedFolder" => "本地文件夹",
        "JellyfinLibrary" => "Jellyfin",
        _ => "自建"
    };

    public string UpdatedAtText
    {
        get
        {
            if (UpdatedAt == default)
                return "";

            var localTime = UpdatedAt.Kind == DateTimeKind.Utc ? UpdatedAt.ToLocalTime() : UpdatedAt;
            var today = DateTime.Today;
            if (localTime.Date == today)
                return $"今天 {localTime:HH:mm}";
            if (localTime.Date == today.AddDays(-1))
                return $"昨天 {localTime:HH:mm}";
            return localTime.Year == today.Year
                ? localTime.ToString("MM/dd HH:mm")
                : localTime.ToString("yyyy/MM/dd");
        }
    }
}
