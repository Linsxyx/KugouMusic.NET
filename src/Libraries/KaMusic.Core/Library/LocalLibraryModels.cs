namespace KaMusic.Core.Library;

public enum LocalAudioQualityTier
{
    Unknown = 0,
    Lossy = 1,
    Lossless = 2,
    HiRes = 3,
    Dsd = 4
}

public enum LocalSourceFilter
{
    All = 0,
    LocalOnly = 1,
    JellyfinOnly = 2
}

public enum LocalFolderBrowseMode
{
    Tree = 0,
    Flat = 1
}

public enum LocalTrackSortField
{
    Title = 0,
    Artist = 1,
    Album = 2,
    TrackNumber = 3,
    Year = 4,
    DateAdded = 5,
    Duration = 6,
    FileSize = 7,
    Quality = 8
}

public enum LocalSmartViewKind
{
    RecentlyAddedAlbums = 0,
    MostPlayed = 1,
    RecentlyPlayed = 2,
    NeverPlayed = 3,
    HiResLossless = 4
}

public enum LocalArtistRole
{
    AlbumArtist = 0,
    TrackArtist = 1,
    Featured = 2
}

public sealed record LocalLibrarySourceSummary(
    long Id,
    string Kind,
    string Name,
    string RootRef,
    string? ServerFingerprint,
    bool IsEnabled,
    bool IsOffline,
    IReadOnlyList<string> ExcludedSubpaths,
    int TrackCount,
    int MissingTrackCount,
    DateTime? LastScanUtc,
    DateTime UpdatedAtUtc);

public sealed record LocalAlbumSummary(
    string AlbumKey,
    string AlbumTitle,
    string AlbumArtist,
    int Year,
    int TrackCount,
    double TotalDurationSeconds,
    string SourceType,
    string DominantCodec,
    int MaxBitDepth,
    int MaxSampleRateHz,
    int MaxBitrateKbps,
    LocalAudioQualityTier QualityTier,
    string? CoverPath,
    string SortKey,
    string SortBucket,
    DateTime LatestAddedUtc,
    int DiscCount);

public sealed record LocalArtistSummary(
    long Id,
    string Name,
    int AlbumCount,
    int TrackCount,
    string? CoverPath,
    string SortKey,
    string SortBucket,
    bool IsAlbumArtist);

public sealed record LocalArtistDetail(
    LocalArtistSummary Artist,
    IReadOnlyList<LocalAlbumSummary> Albums,
    IReadOnlyList<LocalTrackItem> AppearsOnTracks);

public sealed record LocalFolderNode(
    string FolderPath,
    string RelativePath,
    string DisplayName,
    long SourceId,
    string SourceName,
    int DirectTrackCount,
    int TotalTrackCount,
    int SubfolderCount,
    bool IsExcluded,
    string? CoverPath);

public sealed record LocalLibraryStats(
    int TotalTracks,
    int LocalTracks,
    int JellyfinTracks,
    int TotalAlbums,
    int TotalArtists,
    int TotalManualPlaylists,
    int TotalSources,
    int OfflineSources,
    int MissingTracks);

public sealed record LocalLibraryOverview(
    LocalLibraryStats Stats,
    IReadOnlyList<LocalAlbumSummary> RecentlyAddedAlbums,
    IReadOnlyList<LocalTrackItem> MostPlayed,
    IReadOnlyList<LocalTrackItem> RecentlyPlayed,
    IReadOnlyList<LocalTrackItem> NeverPlayed,
    IReadOnlyList<LocalTrackItem> HiResLossless,
    bool HasPlayHistory);

public sealed record LocalTrackQuery
{
    public LocalSourceFilter SourceFilter { get; init; } = LocalSourceFilter.All;
    public string? Keyword { get; init; }
    public IReadOnlyList<LocalAudioQualityTier> IncludedQualityTiers { get; init; } = [];
    public IReadOnlyList<LocalAudioQualityTier> ExcludedQualityTiers { get; init; } = [];
    public IReadOnlyList<string> IncludedCodecs { get; init; } = [];
    public IReadOnlyList<string> ExcludedCodecs { get; init; } = [];
    public IReadOnlyList<string> IncludedGenres { get; init; } = [];
    public IReadOnlyList<string> ExcludedGenres { get; init; } = [];
    public IReadOnlyList<string> IncludedDecades { get; init; } = [];
    public IReadOnlyList<string> ExcludedDecades { get; init; } = [];
    public LocalTrackSortField SortField { get; init; } = LocalTrackSortField.Title;
    public bool Descending { get; init; }
    public int? Limit { get; init; }
    public int Offset { get; init; }
}

public sealed record LocalLibraryFacets(
    IReadOnlyList<LocalAudioQualityTier> QualityTiers,
    IReadOnlyList<string> Codecs,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Decades);

public sealed record LocalScanProgress
{
    public string SourceName { get; init; } = string.Empty;
    public int ScannedFiles { get; init; }
    public int TotalFiles { get; init; }
    public int SkippedUnchanged { get; init; }
    public int UpdatedFiles { get; init; }
    public double Percentage => TotalFiles <= 0 ? 0 : Math.Clamp(ScannedFiles * 100.0 / TotalFiles, 0, 100);
    public string Message { get; init; } = string.Empty;
}

public sealed record LocalScanResult(
    LocalLibrarySourceSummary Source,
    int TotalFiles,
    int SkippedUnchanged,
    int UpdatedFiles,
    int RelinkedFiles,
    int MarkedMissingFiles,
    bool SkippedOffline);
