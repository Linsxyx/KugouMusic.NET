using System.Text.Json.Serialization;
using ATL;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZLinq;
using Track = ATL.Track;

namespace KaMusic.Core.Library;

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(List<string>))]
internal partial class LocalLibraryJsonContext : JsonSerializerContext;

public interface ILocalMusicLibraryService
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    // ─── 兼容旧版接口（供 CLI 与现有调用方平滑过渡） ───
    Task<IReadOnlyList<LocalPlaylistSummary>> GetPlaylistsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalTrackItem>> GetPlaylistTracksAsync(
        long playlistId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalTrackSearchResult>> SearchTracksAsync(
        string keyword,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalTrackSearchResult>> SearchDistinctTracksAsync(
        string keyword,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalPlaylistSummary>> GetTrackPlaylistsAsync(
        long trackId,
        CancellationToken cancellationToken = default);

    Task<LocalPlaylistSummary> CreatePlaylistAsync(string name, CancellationToken cancellationToken = default);
    Task<LocalPlaylistSummary> ImportFolderAsync(string folderPath, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalPlaylistSummary>> ImportJellyfinLibraryAsync(
        JellyfinConnectionOptions options,
        JellyfinLibrary library,
        IProgress<JellyfinImportProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalPlaylistSummary>> RefreshImportedLibrariesAsync(
        CancellationToken cancellationToken = default);

    Task AddFilesToPlaylistAsync(
        long playlistId,
        IEnumerable<string> filePaths,
        CancellationToken cancellationToken = default);

    Task RemoveTrackFromPlaylistAsync(long playlistId, long trackId, CancellationToken cancellationToken = default);

    Task UpdatePlaylistAsync(
        long playlistId,
        string name,
        string? coverPath,
        CancellationToken cancellationToken = default);

    Task DeletePlaylistAsync(long playlistId, CancellationToken cancellationToken = default);
    Task SetTrackCoverAsync(long trackId, string coverPath, CancellationToken cancellationToken = default);

    // ─── v2 统一曲库引擎接口 ───
    Task<IReadOnlyList<LocalPlaylistSummary>> GetManualPlaylistsAsync(CancellationToken cancellationToken = default);

    Task AddTracksToManualPlaylistAsync(
        long playlistId,
        IReadOnlyList<long> trackIds,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalLibrarySourceSummary>> GetSourcesAsync(CancellationToken cancellationToken = default);

    Task<LocalScanResult> ImportFolderSourceAsync(
        string folderPath,
        IProgress<LocalScanProgress>? progress = null,
        bool forceFullRescan = false,
        CancellationToken cancellationToken = default);

    Task<LocalLibrarySourceSummary> ImportJellyfinSourceAsync(
        JellyfinConnectionOptions options,
        JellyfinLibrary library,
        IProgress<JellyfinImportProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<LocalScanResult?> RefreshSourceAsync(
        long sourceId,
        IProgress<LocalScanProgress>? localProgress = null,
        IProgress<JellyfinImportProgress>? jellyfinProgress = null,
        bool forceFullRescan = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalScanResult>> RefreshAllSourcesAsync(
        IProgress<LocalScanProgress>? localProgress = null,
        IProgress<JellyfinImportProgress>? jellyfinProgress = null,
        bool forceFullRescan = false,
        CancellationToken cancellationToken = default);

    Task RemoveSourceAsync(long sourceId, CancellationToken cancellationToken = default);

    Task UpdateSourceExclusionsAsync(
        long sourceId,
        IReadOnlyList<string> excludedSubpaths,
        CancellationToken cancellationToken = default);

    Task<int> CleanMissingTracksAsync(
        bool includePlaylistReferences = false,
        CancellationToken cancellationToken = default);

    Task<LocalLibraryStats> GetStatsAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        CancellationToken cancellationToken = default);

    Task<LocalLibraryOverview> GetOverviewAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        int itemLimit = 20,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalAlbumSummary>> GetAlbumsAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        string? keyword = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalTrackItem>> GetAlbumTracksAsync(
        string albumKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalArtistSummary>> GetArtistsAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        bool includeAllTrackArtists = false,
        string? keyword = null,
        CancellationToken cancellationToken = default);

    Task<LocalArtistDetail?> GetArtistDetailAsync(
        long artistId,
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalTrackItem>> GetTracksAsync(
        LocalTrackQuery query,
        CancellationToken cancellationToken = default);

    Task<LocalLibraryFacets> GetFacetsAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalFolderNode>> GetFoldersAsync(
        LocalFolderBrowseMode browseMode,
        string? parentPath = null,
        long? sourceId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalTrackItem>> GetFolderTracksAsync(
        string folderPath,
        bool includeSubfolders = false,
        CancellationToken cancellationToken = default);
}

public sealed record LocalPlaylistSummary(
    long Id,
    string Name,
    string? CoverPath,
    int TrackCount,
    DateTime UpdatedAt,
    string Kind = LocalMusicLibraryService.PlaylistKindManual,
    string? SourceRef = null);

public sealed record LocalTrackItem(
    long Id,
    string Title,
    string Artist,
    string Album,
    double DurationSeconds,
    string SourceType,
    string LocalPath,
    string? CoverPath,
    string? RemoteUrl,
    string AlbumArtist = "",
    int Year = 0,
    string Genre = "",
    int TrackNumber = 0,
    int DiscNumber = 1,
    string DiscSubtitle = "",
    int BitrateKbps = 0,
    int SampleRateHz = 0,
    int BitDepth = 0,
    int Channels = 0,
    string Codec = "",
    LocalAudioQualityTier QualityTier = LocalAudioQualityTier.Unknown,
    long FileSize = 0,
    string DirectoryPath = "",
    string SortKey = "",
    string SortBucket = "#",
    double? ReplayGainTrackDb = null,
    double? ReplayGainAlbumDb = null,
    DateTime CreatedAtUtc = default,
    bool IsMissing = false,
    long? SourceId = null);

public sealed record LocalTrackSearchResult(
    LocalTrackItem Track,
    long PlaylistId,
    string PlaylistName,
    int PlaylistPosition);

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
public sealed partial class LocalMusicLibraryService(
    IJellyfinClient jellyfinClient,
    ILocalMusicScanner scanner,
    ILogger<LocalMusicLibraryService>? logger = null,
    CoreStorageContext? storage = null,
    ICorePreferences? preferences = null)
    : ILocalMusicLibraryService
{
    private readonly CoreStorageContext _storage = storage ?? CoreStorageContext.Default;
    private readonly ICorePreferences _preferences = preferences ?? NullCorePreferences.Instance;
    private readonly ILogger<LocalMusicLibraryService> _logger = logger ?? NullLogger<LocalMusicLibraryService>.Instance;

    public const string PlaylistKindManual = "Manual";
    public const string PlaylistKindImportedFolder = "ImportedFolder";
    public const string PlaylistKindJellyfinLibrary = "JellyfinLibrary";
    public const string SourceKindLocalFolder = "LocalFolder";
    public const string SourceKindJellyfinLibrary = "JellyfinLibrary";
    public const string SourceTypeLocalFile = "LocalFile";
    public const string SourceTypeJellyfin = "Jellyfin";

    private const int LocalImportBatchSize = 32;

    private static readonly HashSet<string> _supportedLocalAudioExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".ape",
            ".mp3",
            ".flac",
            ".wav",
            ".ogg",
            ".opus",
            ".m4a",
            ".aac",
            ".webm",
            ".dsf",
            ".dff",
            ".wma",
            ".aiff",
            ".aif",
            ".wv",
            ".mka"
        };

    private static readonly ReadWriteOptions ScanReadWriteOptions = new()
    {
        LoadPicturesOnDemand = true,
        DisplayValueSeparator = LocalMetadataNormalizer.AtlMultiValueSeparator,
        ID3v2_separatev2v3Values = false
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
                return;

            _storage.EnsureDatabaseCreated();
            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }

        await BackfillMigratedTracksAsync(cancellationToken);
        await ImportLegacyJsonAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LocalPlaylistSummary>> GetPlaylistsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);

        // 兼容层：返回所有自建歌单 + 曲库源的虚拟摘要（负 ID），保持 CLI 与旧调用方 100% 兼容。
        var manual = await GetManualPlaylistSummariesAsync(connection, cancellationToken);
        var sources = await GetSourceSummariesInternalAsync(connection, null, cancellationToken);

        var combined = new List<LocalPlaylistSummary>(manual.Count + sources.Count);
        combined.AddRange(manual);
        foreach (var source in sources)
            combined.Add(ToVirtualPlaylistSummary(source));

        return combined;
    }

    public async Task<IReadOnlyList<LocalPlaylistSummary>> GetManualPlaylistsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        return await GetManualPlaylistSummariesAsync(connection, cancellationToken);
    }

    public async Task<IReadOnlyList<LocalTrackItem>> GetPlaylistTracksAsync(
        long playlistId,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);

        if (playlistId < 0)
        {
            var sourceId = -playlistId;
            return await GetTracksBySourceIdAsync(connection, sourceId, cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
                               SELECT {TrackSelectColumns("t")}
                               FROM playlist_tracks pt
                               INNER JOIN tracks t ON t.id = pt.track_id
                               WHERE pt.playlist_id = $playlistId
                               ORDER BY pt.position, pt.added_at, pt.track_id;
                               """;
        command.Parameters.AddWithValue("$playlistId", playlistId);

        var tracks = new List<LocalTrackItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tracks.Add(ReadTrackItem(reader));

        return tracks;
    }

    public async Task<IReadOnlyList<LocalPlaylistSummary>> GetTrackPlaylistsAsync(
        long trackId,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT p.id, p.name, p.cover_path, p.updated_at, p.kind, p.source_ref,
                                     (SELECT COUNT(*) FROM playlist_tracks pt2 WHERE pt2.playlist_id = p.id) AS track_count
                              FROM playlist_tracks pt
                              INNER JOIN playlists p ON p.id = pt.playlist_id
                              WHERE pt.track_id = $trackId
                              ORDER BY p.updated_at DESC, p.id DESC;
                              """;
        command.Parameters.AddWithValue("$trackId", trackId);

        var playlists = new List<LocalPlaylistSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            playlists.Add(ReadPlaylistSummary(reader));

        // 若该曲目属于某个曲库源（本地目录或 Jellyfin），同时附带其源虚拟条目，便于全局搜索结果直接展开点击。
        await using (var srcCmd = connection.CreateCommand())
        {
            srcCmd.CommandText = "SELECT source_id FROM tracks WHERE id = $trackId LIMIT 1;";
            srcCmd.Parameters.AddWithValue("$trackId", trackId);
            var rawSourceId = await srcCmd.ExecuteScalarAsync(cancellationToken);
            if (rawSourceId is long sourceId && sourceId > 0)
            {
                try
                {
                    var source = await GetSourceSummaryByIdAsync(connection, null, sourceId, cancellationToken);
                    playlists.Add(ToVirtualPlaylistSummary(source));
                }
                catch (InvalidOperationException)
                {
                    // 源已被移除时忽略
                }
            }
        }

        return playlists;
    }

    public async Task<LocalPlaylistSummary> CreatePlaylistAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var playlist = new LocalPlaylistEntity
        {
            Name = string.IsNullOrWhiteSpace(name) ? "新建本地歌单" : name.Trim(),
            Kind = PlaylistKindManual,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        playlist.Id = await InsertPlaylistAsync(connection, null, playlist, cancellationToken);
        return await GetPlaylistSummaryAsync(connection, null, playlist.Id, cancellationToken);
    }

    public async Task<LocalPlaylistSummary> ImportFolderAsync(
        string folderPath,
        CancellationToken cancellationToken = default)
    {
        var result = await ImportFolderSourceAsync(folderPath, null, forceFullRescan: false, cancellationToken);
        return ToVirtualPlaylistSummary(result.Source);
    }

    public async Task<IReadOnlyList<LocalPlaylistSummary>> ImportJellyfinLibraryAsync(
        JellyfinConnectionOptions options,
        JellyfinLibrary library,
        IProgress<JellyfinImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var source = await ImportJellyfinSourceAsync(options, library, progress, cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var tracks = await GetTracksBySourceIdAsync(connection, source.Id, cancellationToken);
        var albums = AggregateAlbumsFromTracks(tracks)
            .OrderBy(a => a.AlbumTitle, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return albums
            .Select(a => new LocalPlaylistSummary(
                Id: -source.Id,
                Name: a.AlbumTitle,
                CoverPath: a.CoverPath,
                TrackCount: a.TrackCount,
                UpdatedAt: source.UpdatedAtUtc,
                Kind: PlaylistKindJellyfinLibrary,
                SourceRef: $"{source.RootRef}:{a.AlbumKey}"))
            .ToList();
    }

    public async Task<IReadOnlyList<LocalPlaylistSummary>> RefreshImportedLibrariesAsync(
        CancellationToken cancellationToken = default)
    {
        var results = await RefreshAllSourcesAsync(null, null, forceFullRescan: false, cancellationToken);
        return results.Select(r => ToVirtualPlaylistSummary(r.Source)).ToList();
    }

    public async Task AddFilesToPlaylistAsync(
        long playlistId,
        IEnumerable<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        if (playlistId <= 0)
            throw new InvalidOperationException("只能向自建歌单添加单曲文件。");

        await EnsureInitializedAsync(cancellationToken);
        var files = filePaths.AsValueEnumerable()
                             .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                             .ToList();
        if (files.Count == 0)
            return;

        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var playlist = await GetPlaylistAsync(connection, null, playlistId, cancellationToken);
        if (playlist == null)
            return;

        var coverCache = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var scannedTracks = new List<LocalTrackImportData>(files.Count);
        for (var offset = 0; offset < files.Count; offset += LocalImportBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = files.GetRange(offset, Math.Min(LocalImportBatchSize, files.Count - offset));
            var prepared = await PrepareLocalTrackBatchAsync(slice, null, null, coverCache, cancellationToken);
            scannedTracks.AddRange(prepared);
        }

        await using var transaction = connection.BeginTransaction();
        var existingTrackIds = await GetPlaylistTrackIdsAsync(connection, transaction, playlist.Id, cancellationToken);
        var position = await GetNextPlaylistPositionAsync(connection, transaction, playlist.Id, cancellationToken);
        for (var i = 0; i < scannedTracks.Count; i++)
        {
            var track = await UpsertLocalTrackAsync(connection, transaction, scannedTracks[i], sourceId: null, preserveExistingSourceId: true, cancellationToken);
            if (existingTrackIds.Contains(track.Id))
                continue;

            await InsertPlaylistTrackAsync(
                connection,
                transaction,
                playlist.Id,
                track.Id,
                position++,
                DateTime.UtcNow,
                cancellationToken);
            existingTrackIds.Add(track.Id);
        }

        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await UpdatePlaylistAsync(connection, transaction, playlist, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task AddTracksToManualPlaylistAsync(
        long playlistId,
        IReadOnlyList<long> trackIds,
        CancellationToken cancellationToken = default)
    {
        if (playlistId <= 0 || trackIds.Count == 0)
            return;

        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var playlist = await GetPlaylistAsync(connection, null, playlistId, cancellationToken);
        if (playlist == null || !string.Equals(playlist.Kind, PlaylistKindManual, StringComparison.Ordinal))
            return;

        await using var transaction = connection.BeginTransaction();
        var existingTrackIds = await GetPlaylistTrackIdsAsync(connection, transaction, playlist.Id, cancellationToken);
        var position = await GetNextPlaylistPositionAsync(connection, transaction, playlist.Id, cancellationToken);
        var now = DateTime.UtcNow;

        foreach (var trackId in trackIds)
        {
            if (trackId <= 0 || !existingTrackIds.Add(trackId))
                continue;

            await InsertPlaylistTrackAsync(connection, transaction, playlist.Id, trackId, position++, now, cancellationToken);
        }

        playlist.UpdatedAtUtc = now;
        await UpdatePlaylistAsync(connection, transaction, playlist, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RemoveTrackFromPlaylistAsync(
        long playlistId,
        long trackId,
        CancellationToken cancellationToken = default)
    {
        if (playlistId <= 0)
            return;

        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var playlist = await GetPlaylistAsync(connection, null, playlistId, cancellationToken);
        if (playlist == null)
            return;

        await using var transaction = connection.BeginTransaction();
        var removed = await DeletePlaylistTrackAsync(connection, transaction, playlistId, trackId, cancellationToken);
        if (removed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await UpdatePlaylistAsync(connection, transaction, playlist, cancellationToken);
        await PruneUnownedOrphansAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpdatePlaylistAsync(
        long playlistId,
        string name,
        string? coverPath,
        CancellationToken cancellationToken = default)
    {
        if (playlistId <= 0)
            return;

        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var playlist = await GetPlaylistAsync(connection, null, playlistId, cancellationToken);
        if (playlist == null)
            return;

        playlist.Name = string.IsNullOrWhiteSpace(name) ? "本地歌单" : name.Trim();
        playlist.CoverPath = string.IsNullOrWhiteSpace(coverPath) ? null : coverPath;
        playlist.UpdatedAtUtc = DateTime.UtcNow;
        await UpdatePlaylistAsync(connection, null, playlist, cancellationToken);
    }

    public async Task DeletePlaylistAsync(long playlistId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (playlistId < 0)
        {
            await RemoveSourceAsync(-playlistId, cancellationToken);
            return;
        }

        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var playlist = await GetPlaylistAsync(connection, null, playlistId, cancellationToken);
        if (playlist == null)
            return;

        await using var transaction = connection.BeginTransaction();
        await DeletePlaylistAsync(connection, transaction, playlist.Id, cancellationToken);
        await PruneUnownedOrphansAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetTrackCoverAsync(
        long trackId,
        string coverPath,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var track = await GetTrackAsync(connection, null, trackId, cancellationToken);
        if (track == null)
            return;

        if (LocalMediaAccess.IsContentUri(track.LocalPath))
            throw new InvalidOperationException("此音频文档为只读，无法写入嵌入封面。");

        if (!string.Equals(track.SourceType, SourceTypeLocalFile, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(track.LocalPath) ||
            !File.Exists(track.LocalPath))
        {
            throw new InvalidOperationException("只有本地音频文件支持写入嵌入封面。");
        }

        var coverHash = await WriteEmbeddedCoverAsync(track.LocalPath, coverPath, cancellationToken);

        track.CoverPath = EmbeddedCoverUri.Build(track.LocalPath, File.GetLastWriteTimeUtc(track.LocalPath).Ticks);
        track.CoverHash = coverHash;
        track.LastWriteTimeUtc = File.GetLastWriteTimeUtc(track.LocalPath);
        track.UpdatedAtUtc = DateTime.UtcNow;
        await UpdateTrackAsync(connection, null, track, cancellationToken);
    }

    public static bool IsSupportedAudioFile(string? displayName, string? mimeType)
    {
        return (displayName != null && _supportedLocalAudioExtensions.Contains(Path.GetExtension(displayName))) ||
               mimeType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static LocalPlaylistSummary ToVirtualPlaylistSummary(LocalLibrarySourceSummary source)
    {
        var kind = string.Equals(source.Kind, SourceKindJellyfinLibrary, StringComparison.Ordinal)
            ? PlaylistKindJellyfinLibrary
            : PlaylistKindImportedFolder;
        return new LocalPlaylistSummary(
            Id: -source.Id,
            Name: source.Name,
            CoverPath: null,
            TrackCount: source.TrackCount,
            UpdatedAt: source.UpdatedAtUtc,
            Kind: kind,
            SourceRef: source.RootRef);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
            return;

        await InitializeAsync(cancellationToken);
    }

    private async Task BackfillMigratedTracksAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);

        // 仅对迁移后尚未生成排序键或未建立歌手关联的老曲目做轻量补齐（零磁盘 IO，秒级完成）。
        var pending = new List<LocalTrackEntity>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"""
                               SELECT {TrackSelectColumns("t")}
                               FROM tracks t
                               WHERE t.sort_title = ''
                                  OR NOT EXISTS (SELECT 1 FROM track_artists ta WHERE ta.track_id = t.id);
                               """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                pending.Add(ReadTrackEntity(reader));
        }

        if (pending.Count == 0)
            return;

        await using var transaction = connection.BeginTransaction();
        foreach (var track in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(track.DirectoryPath) &&
                string.Equals(track.SourceType, SourceTypeLocalFile, StringComparison.Ordinal))
            {
                track.DirectoryPath = LocalMetadataNormalizer.ExtractDirectoryPath(track.LocalPath);
            }

            if (string.IsNullOrWhiteSpace(track.ArtistDisplay))
                track.ArtistDisplay = LocalMetadataNormalizer.NormalizeArtistDisplay(track.Artist);
            if (string.IsNullOrWhiteSpace(track.AlbumArtist))
                track.AlbumArtist = LocalMetadataNormalizer.ResolveAlbumArtist(null, track.Artist, track.IsCompilation);
            if (string.IsNullOrWhiteSpace(track.Codec) &&
                string.Equals(track.SourceType, SourceTypeLocalFile, StringComparison.Ordinal))
            {
                track.Codec = LocalMetadataNormalizer.NormalizeCodec(null, track.LocalPath);
                track.QualityTier = LocalMetadataNormalizer.ClassifyQualityTier(track.Codec, null, track.BitDepth, track.SampleRateHz);
            }

            PopulateSortAndPinyinFields(track, explicitSortTitle: null, explicitSortArtist: null, explicitSortAlbum: null);
            await UpdateTrackAsync(connection, transaction, track, cancellationToken);

            var contributions = LocalMetadataNormalizer.ExtractArtistContributions(
                track.AlbumArtist,
                track.Artist,
                track.Title,
                track.IsCompilation);
            await SyncTrackArtistsAsync(connection, transaction, track.Id, contributions, cancellationToken);
            await UpsertTrackFtsAsync(connection, transaction, track, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static void PopulateSortAndPinyinFields(
        LocalTrackEntity track,
        string? explicitSortTitle,
        string? explicitSortArtist,
        string? explicitSortAlbum)
    {
        var titleSort = PinyinSortHelper.Build(track.Title, explicitSortTitle, stripLeadingArticle: true);
        var artistSource = string.IsNullOrWhiteSpace(track.AlbumArtist) ? track.ArtistDisplay : track.AlbumArtist;
        var artistSort = PinyinSortHelper.Build(artistSource, explicitSortArtist, stripLeadingArticle: true);
        var albumSort = PinyinSortHelper.Build(track.Album, explicitSortAlbum, stripLeadingArticle: true);

        track.SortTitle = titleSort.SortKey;
        track.SortArtist = artistSort.SortKey;
        track.SortAlbum = albumSort.SortKey;
        track.SortBucket = titleSort.SortBucket;

        var searchParts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(titleSort.PinyinSearch))
            searchParts.Add(titleSort.PinyinSearch);
        if (!string.IsNullOrWhiteSpace(artistSort.PinyinSearch))
            searchParts.Add(artistSort.PinyinSearch);
        if (!string.IsNullOrWhiteSpace(albumSort.PinyinSearch))
            searchParts.Add(albumSort.PinyinSearch);

        track.PinyinSearch = string.Join(' ', searchParts);
    }
}
