using KaMusic.Core.Library;

namespace KaMusic.Core.Storage;

public sealed class LocalLibrarySourceEntity
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string RootRef { get; set; } = "";
    public string? ServerFingerprint { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool IsOffline { get; set; }
    public string ExcludedSubpathsJson { get; set; } = "[]";
    public DateTime? LastScanUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class LocalTrackEntity
{
    public long Id { get; set; }
    public long? SourceId { get; set; }
    public string SourceType { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string ArtistDisplay { get; set; } = "";
    public string AlbumArtist { get; set; } = "";
    public string Album { get; set; } = "";
    public int Year { get; set; }
    public string Genre { get; set; } = "";
    public int TrackNumber { get; set; }
    public int DiscNumber { get; set; } = 1;
    public string DiscSubtitle { get; set; } = "";
    public bool IsCompilation { get; set; }
    public double DurationSeconds { get; set; }
    public int BitrateKbps { get; set; }
    public int SampleRateHz { get; set; }
    public int BitDepth { get; set; }
    public int Channels { get; set; }
    public string Codec { get; set; } = "";
    public LocalAudioQualityTier QualityTier { get; set; }
    public double? ReplayGainTrackDb { get; set; }
    public double? ReplayGainAlbumDb { get; set; }
    public string DirectoryPath { get; set; } = "";
    public string? CoverPath { get; set; }
    public string? CoverHash { get; set; }
    public string? RemoteUrl { get; set; }
    public long FileSize { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public string SortTitle { get; set; } = "";
    public string SortArtist { get; set; } = "";
    public string SortAlbum { get; set; } = "";
    public string SortBucket { get; set; } = "#";
    public string PinyinSearch { get; set; } = "";
    public bool IsMissing { get; set; }
    public DateTime? MissingSinceUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class LocalPlaylistEntity
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string? CoverPath { get; set; }
    public string Kind { get; set; } = "";
    public string? SourceRef { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
