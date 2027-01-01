using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using KaMusic.Core.Library;

namespace KugouAvaloniaPlayer.ViewModels;

public enum LocalLibrarySection
{
    Overview = 0,
    Albums = 1,
    Artists = 2,
    Songs = 3,
    Folders = 4,
    Playlists = 5
}

public enum FocusChipState
{
    Off = 0,
    Include = 1,
    Exclude = 2
}

public enum FocusChipCategory
{
    Quality = 0,
    Codec = 1,
    Genre = 2,
    Decade = 3
}

public enum LocalDetailKind
{
    None = 0,
    ManualPlaylist = 1,
    Album = 2,
    Artist = 3,
    SmartView = 4,
    Folder = 5
}

public sealed partial class FocusChipItem : ObservableObject
{
    public FocusChipCategory Category { get; init; }
    public string Value { get; init; } = "";
    public string Label { get; init; } = "";
    public LocalAudioQualityTier? QualityTier { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIncluded))]
    [NotifyPropertyChangedFor(nameof(IsExcluded))]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial FocusChipState State { get; set; }

    public bool IsIncluded => State == FocusChipState.Include;
    public bool IsExcluded => State == FocusChipState.Exclude;
    public bool IsActive => State != FocusChipState.Off;

    public string DisplayText => State switch
    {
        FocusChipState.Include => $"+ {Label}",
        FocusChipState.Exclude => $"− {Label}",
        _ => Label
    };

    public void CycleState()
    {
        State = State switch
        {
            FocusChipState.Off => FocusChipState.Include,
            FocusChipState.Include => FocusChipState.Exclude,
            _ => FocusChipState.Off
        };
    }
}

public sealed partial class LocalAlbumItem : ObservableObject
{
    public required LocalAlbumSummary Summary { get; init; }
    public string AlbumKey => Summary.AlbumKey;
    public string RawAlbumTitle => Summary.AlbumTitle;
    public string AlbumArtist => Summary.AlbumArtist.Trim().Trim('\u3000');
    public string Title => string.Equals(Summary.AlbumTitle, "未分专辑", StringComparison.Ordinal)
        ? (string.IsNullOrWhiteSpace(AlbumArtist) || AlbumArtist == LocalMetadataNormalizer.UnknownArtist
            ? "未归档单曲"
            : $"{AlbumArtist} · 单曲")
        : Summary.AlbumTitle;
    public int Year => Summary.Year;
    public int TrackCount => Summary.TrackCount;
    public int DiscCount => Summary.DiscCount;
    public string Cover { get; init; } = "";
    public string SortBucket => Summary.SortBucket;
    public bool IsJellyfin => string.Equals(Summary.SourceType, LocalMusicLibraryService.SourceTypeJellyfin, StringComparison.Ordinal);
    public string SourceBadgeText => IsJellyfin ? "Jellyfin" : "本地";

    public string AudioBadgeText => Summary.QualityTier switch
    {
        LocalAudioQualityTier.Dsd => "DSD",
        LocalAudioQualityTier.HiRes => "HI-RES",
        LocalAudioQualityTier.Lossless => "SQ",
        _ => ""
    };

    public bool HasAudioBadge => !string.IsNullOrEmpty(AudioBadgeText);

    public string Subtitle
    {
        get
        {
            var parts = new List<string>(3) { AlbumArtist };
            if (Year > 0)
                parts.Add(Year.ToString(CultureInfo.InvariantCulture));
            parts.Add($"{TrackCount} 首");
            return string.Join(" · ", parts);
        }
    }

    public string SpecHeaderText
    {
        get
        {
            var parts = new List<string>(4);
            if (Year > 0)
                parts.Add(Year.ToString(CultureInfo.InvariantCulture));
            parts.Add($"{TrackCount} 首");
            if (Summary.TotalDurationSeconds > 0)
            {
                var ts = TimeSpan.FromSeconds(Summary.TotalDurationSeconds);
                parts.Add(ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss"));
            }

            var specParts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(Summary.DominantCodec))
                specParts.Add(Summary.DominantCodec.ToUpperInvariant());
            if (Summary.MaxBitDepth > 0 && Summary.MaxSampleRateHz > 0)
                specParts.Add($"{Summary.MaxBitDepth}-bit/{FormatSampleRate(Summary.MaxSampleRateHz)}");
            else if (Summary.MaxSampleRateHz > 0)
                specParts.Add(FormatSampleRate(Summary.MaxSampleRateHz));
            if (specParts.Count > 0)
                parts.Add(string.Join(" ", specParts));

            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty]
    public partial bool TracksLoaded { get; set; }

    public AvaloniaList<SongItem> InlineTracks { get; } = new();

    private static string FormatSampleRate(int hz) => hz >= 1_000_000
        ? string.Format(CultureInfo.InvariantCulture, "{0:0.##} MHz", hz / 1_000_000.0)
        : string.Format(CultureInfo.InvariantCulture, "{0:0.#} kHz", hz / 1000.0);
}

public sealed record LocalDiscGroup(
    int DiscNumber,
    string Header,
    bool ShowHeader,
    IReadOnlyList<SongItem> Tracks);

public sealed record LocalArtistItem(
    long Id,
    string Name,
    int AlbumCount,
    int TrackCount,
    string Cover,
    string SortBucket,
    bool IsAlbumArtist)
{
    public string Subtitle => AlbumCount > 0
        ? $"{AlbumCount} 张专辑 · {TrackCount} 首"
        : $"{TrackCount} 首歌曲";
}

public sealed record LocalFolderItem(
    LocalFolderNode Node,
    string Cover)
{
    public string FolderPath => Node.FolderPath;
    public string DisplayName => Node.DisplayName;
    public string RelativePath => Node.RelativePath;
    public long SourceId => Node.SourceId;
    public string SourceName => Node.SourceName;
    public int DirectTrackCount => Node.DirectTrackCount;
    public int TotalTrackCount => Node.TotalTrackCount;
    public int SubfolderCount => Node.SubfolderCount;
    public bool HasSubfolders => Node.SubfolderCount > 0;

    public string Subtitle => Node.SubfolderCount > 0
        ? $"{Node.SubfolderCount} 个子目录 · {Node.TotalTrackCount} 首"
        : $"{Node.TotalTrackCount} 首歌曲";
}

public sealed record LocalFolderBreadcrumbItem(string Label, string? Path, long? SourceId);

public sealed record LocalExcludedFolderItem(long SourceId, string SourceName, string ExcludedPath);

public sealed record LocalSourceItem(LocalLibrarySourceSummary Summary)
{
    public long Id => Summary.Id;
    public string Name => Summary.Name;
    public string RootRef => Summary.RootRef;
    public bool IsLocalFolder => string.Equals(Summary.Kind, LocalMusicLibraryService.SourceKindLocalFolder, StringComparison.Ordinal);
    public bool IsJellyfin => string.Equals(Summary.Kind, LocalMusicLibraryService.SourceKindJellyfinLibrary, StringComparison.Ordinal);
    public bool IsOffline => Summary.IsOffline;
    public int TrackCount => Summary.TrackCount;
    public int MissingTrackCount => Summary.MissingTrackCount;
    public bool HasMissingTracks => Summary.MissingTrackCount > 0;
    public IReadOnlyList<string> ExcludedSubpaths => Summary.ExcludedSubpaths;
    public bool HasExcludedSubpaths => Summary.ExcludedSubpaths.Count > 0;
    public string KindLabel => IsJellyfin ? "Jellyfin 媒体库" : "本地文件夹";

    public string StatusText
    {
        get
        {
            if (IsOffline)
                return $"目录离线（已保护 {TrackCount} 首曲目）";
            if (MissingTrackCount > 0)
                return $"{TrackCount} 首正常 · {MissingTrackCount} 首失效";
            return $"{TrackCount} 首曲目";
        }
    }

    public string LastScanText
    {
        get
        {
            if (!Summary.LastScanUtc.HasValue)
                return "尚未扫描";
            var local = Summary.LastScanUtc.Value.ToLocalTime();
            return $"上次扫描 {local:MM/dd HH:mm}";
        }
    }
}

public sealed record LocalSmartViewCard(
    LocalSmartViewKind Kind,
    string Title,
    string Subtitle,
    int TrackCount,
    string Cover,
    string TagLabel,
    bool HasRealCover,
    string? SecondaryCover = null)
{
    public string CountText => TrackCount > 0 ? $"{TrackCount} 首曲目" : "暂无曲目";
    public string CombinedMetaText => TrackCount > 0
        ? $"{TrackCount} 首曲目 · {Subtitle}"
        : $"暂无曲目 · {Subtitle}";
    public bool HasTracks => TrackCount > 0;
    public bool IsEmpty => TrackCount <= 0;
    public bool HasSecondaryCover => HasRealCover && !string.IsNullOrWhiteSpace(SecondaryCover);
    public bool IsMostPlayed => Kind == LocalSmartViewKind.MostPlayed;
    public bool IsRecentlyPlayed => Kind == LocalSmartViewKind.RecentlyPlayed;
    public bool IsNeverPlayed => Kind == LocalSmartViewKind.NeverPlayed;
    public bool IsHiResLossless => Kind == LocalSmartViewKind.HiResLossless;
}

public sealed record LocalSongSortOption(LocalTrackSortField Field, string Label)
{
    public static readonly IReadOnlyList<LocalSongSortOption> All =
    [
        new(LocalTrackSortField.Title, "按标题 (自然/拼音)"),
        new(LocalTrackSortField.Artist, "按歌手"),
        new(LocalTrackSortField.Album, "按专辑"),
        new(LocalTrackSortField.TrackNumber, "按音轨号"),
        new(LocalTrackSortField.Year, "按年代"),
        new(LocalTrackSortField.DateAdded, "按最近添加"),
        new(LocalTrackSortField.Duration, "按时长"),
        new(LocalTrackSortField.FileSize, "按文件大小"),
        new(LocalTrackSortField.Quality, "按音质档位")
    ];

    public static LocalSongSortOption Find(LocalTrackSortField field)
    {
        foreach (var opt in All)
        {
            if (opt.Field == field)
                return opt;
        }

        return All[0];
    }
}
