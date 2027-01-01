using System.Globalization;
using System.Text;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using KugouPlayer.ListeningHistory;
using Microsoft.Data.Sqlite;
using ZLinq;

namespace KaMusic.Core.Library;

public sealed partial class LocalMusicLibraryService
{
    public async Task<IReadOnlyList<LocalLibrarySourceSummary>> GetSourcesAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        return await GetSourceSummariesInternalAsync(connection, null, cancellationToken);
    }

    public async Task<LocalLibraryStats> GetStatsAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        return await GetStatsInternalAsync(connection, sourceFilter, cancellationToken);
    }

    public async Task<LocalLibraryOverview> GetOverviewAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        int itemLimit = 20,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var limit = Math.Clamp(itemLimit, 1, 100);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);

        var stats = await GetStatsInternalAsync(connection, sourceFilter, cancellationToken);
        var allAlbums = await GetAlbumsInternalAsync(connection, sourceFilter, keyword: null, cancellationToken);
        var recentlyAddedAlbums = allAlbums
            .OrderByDescending(a => a.LatestAddedUtc)
            .ThenBy(a => a.SortKey, NaturalStringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();

        var hiResTracks = await GetTracksInternalAsync(
            connection,
            new LocalTrackQuery
            {
                SourceFilter = sourceFilter,
                IncludedQualityTiers = [LocalAudioQualityTier.Dsd, LocalAudioQualityTier.HiRes, LocalAudioQualityTier.Lossless],
                SortField = LocalTrackSortField.Quality,
                Descending = true,
                Limit = limit
            },
            cancellationToken);

        var hasPlayEventsTable = await TableExistsAsync(connection, "play_events", cancellationToken);
        var mostPlayed = new List<LocalTrackItem>();
        var recentlyPlayed = new List<LocalTrackItem>();
        var neverPlayed = new List<LocalTrackItem>();
        var hasPlayHistory = false;

        var allActiveTracks = await GetTracksInternalAsync(
            connection,
            new LocalTrackQuery
            {
                SourceFilter = sourceFilter,
                SortField = LocalTrackSortField.DateAdded,
                Descending = true
            },
            cancellationToken);

        if (hasPlayEventsTable)
        {
            var playStats = new Dictionary<string, (long PlayCount, long LastPlayed)>(StringComparer.Ordinal);
            await using (var peCmd = connection.CreateCommand())
            {
                peCmd.CommandText =
                    """
                    SELECT song_key, COUNT(*) AS play_count, MAX(started_at) AS last_played
                    FROM play_events
                    WHERE song_key LIKE 'local:%' OR song_key LIKE 'jf:%'
                    GROUP BY song_key;
                    """;
                await using var reader = await peCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    playStats[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
                }
            }

            var playedList = new List<(LocalTrackItem Track, long PlayCount, long LastPlayed)>();
            foreach (var track in allActiveTracks)
            {
                var sourceKind = string.Equals(track.SourceType, SourceTypeJellyfin, StringComparison.Ordinal)
                    ? ListeningSource.Jellyfin
                    : ListeningSource.Local;
                var songKey = SongKeyResolver.ResolveSongKey(sourceKind, 0, null, track.LocalPath, track.Title, track.Artist);
                if (songKey is not null && playStats.TryGetValue(songKey, out var stat))
                    playedList.Add((track, stat.PlayCount, stat.LastPlayed));
                else if (neverPlayed.Count < limit)
                    neverPlayed.Add(track);
            }

            mostPlayed = playedList
                .OrderByDescending(x => x.PlayCount)
                .ThenByDescending(x => x.LastPlayed)
                .Take(limit)
                .Select(x => x.Track)
                .ToList();

            recentlyPlayed = playedList
                .OrderByDescending(x => x.LastPlayed)
                .Take(limit)
                .Select(x => x.Track)
                .ToList();

            hasPlayHistory = playedList.Count > 0;
        }
        else
        {
            // play_events 表尚未初始化时，所有曲目均属于“从未听过”
            neverPlayed = allActiveTracks.Take(limit).ToList();
        }

        return new LocalLibraryOverview(
            stats,
            recentlyAddedAlbums,
            mostPlayed,
            recentlyPlayed,
            neverPlayed,
            hiResTracks,
            hasPlayHistory);
    }

    public async Task<IReadOnlyList<LocalAlbumSummary>> GetAlbumsAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        string? keyword = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        return await GetAlbumsInternalAsync(connection, sourceFilter, keyword, cancellationToken);
    }

    public async Task<IReadOnlyList<LocalTrackItem>> GetAlbumTracksAsync(
        string albumKey,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(albumKey))
            return [];

        var parts = albumKey.Split('\u001F');
        if (parts.Length < 3)
            return [];

        var sourceType = parts[0];
        var albumArtistKey = parts[1];
        var albumTitleKey = parts[2];

        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
                           SELECT {TrackSelectColumns("t")}
                           FROM tracks t
                           WHERE t.is_missing = 0
                             AND t.source_type = $sourceType
                             AND LOWER(TRIM(COALESCE(NULLIF(t.album_artist, ''), t.artist_display, t.artist))) = $albumArtist
                             AND LOWER(TRIM(t.album)) = $albumTitle;
                           """;
        cmd.Parameters.AddWithValue("$sourceType", sourceType);
        cmd.Parameters.AddWithValue("$albumArtist", albumArtistKey);
        cmd.Parameters.AddWithValue("$albumTitle", albumTitleKey);

        var tracks = new List<LocalTrackItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tracks.Add(ReadTrackItem(reader));

        return tracks
            .OrderBy(t => t.DiscNumber <= 0 ? 1 : t.DiscNumber)
            .ThenBy(t => t.TrackNumber <= 0 ? int.MaxValue : t.TrackNumber)
            .ThenBy(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<LocalArtistSummary>> GetArtistsAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        bool includeAllTrackArtists = false,
        string? keyword = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);

        var sourcePredicate = BuildSourceFilterSql("t", sourceFilter);
        var rolePredicate = includeAllTrackArtists ? string.Empty : "AND ta.role = 0";

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
                           SELECT a.id,
                                  a.name,
                                  a.sort_key,
                                  a.sort_bucket,
                                  COUNT(DISTINCT t.id) AS track_count,
                                  COUNT(DISTINCT LOWER(TRIM(t.album)) || '|' || t.source_type) AS album_count,
                                  MAX(CASE WHEN ta.role = 0 THEN 1 ELSE 0 END) AS is_album_artist,
                                  (SELECT t2.cover_path
                                   FROM track_artists ta2
                                   INNER JOIN tracks t2 ON t2.id = ta2.track_id
                                   WHERE ta2.artist_id = a.id
                                     AND t2.is_missing = 0
                                     AND t2.cover_path IS NOT NULL
                                     AND t2.cover_path <> ''
                                     {BuildSourceFilterSql("t2", sourceFilter)}
                                   ORDER BY ta2.role ASC, t2.created_at DESC
                                   LIMIT 1) AS cover_path
                           FROM artists a
                           INNER JOIN track_artists ta ON ta.artist_id = a.id
                           INNER JOIN tracks t ON t.id = ta.track_id
                           WHERE t.is_missing = 0
                             {sourcePredicate}
                             {rolePredicate}
                           GROUP BY a.id, a.name, a.sort_key, a.sort_bucket;
                           """;

        var trimmedKeyword = keyword?.Trim();
        var artists = new List<LocalArtistSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(reader.GetOrdinal("name"));
            var sortKey = reader.GetString(reader.GetOrdinal("sort_key"));
            if (!string.IsNullOrWhiteSpace(trimmedKeyword) &&
                !name.Contains(trimmedKeyword, StringComparison.OrdinalIgnoreCase) &&
                !sortKey.Contains(trimmedKeyword, StringComparison.OrdinalIgnoreCase))
            {
                var py = PinyinSortHelper.Build(name);
                if (!py.PinyinSearch.Contains(trimmedKeyword, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            artists.Add(new LocalArtistSummary(
                Id: reader.GetInt64(reader.GetOrdinal("id")),
                Name: name,
                AlbumCount: Convert.ToInt32(reader.GetInt64(reader.GetOrdinal("album_count")), CultureInfo.InvariantCulture),
                TrackCount: Convert.ToInt32(reader.GetInt64(reader.GetOrdinal("track_count")), CultureInfo.InvariantCulture),
                CoverPath: GetNullableString(reader, "cover_path"),
                SortKey: sortKey,
                SortBucket: reader.GetString(reader.GetOrdinal("sort_bucket")),
                IsAlbumArtist: reader.GetInt64(reader.GetOrdinal("is_album_artist")) > 0));
        }

        return artists
            .OrderBy(a => a.SortBucket == "#" ? 1 : 0)
            .ThenBy(a => a.SortKey, NaturalStringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Name, NaturalStringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<LocalArtistDetail?> GetArtistDetailAsync(
        long artistId,
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);

        // 查询该艺人信息及其全部关联曲目（含角色）
        string? artistName = null;
        string sortKey = string.Empty;
        string sortBucket = "#";

        await using (var artistCmd = connection.CreateCommand())
        {
            artistCmd.CommandText = "SELECT name, sort_key, sort_bucket FROM artists WHERE id = $id LIMIT 1;";
            artistCmd.Parameters.AddWithValue("$id", artistId);
            await using var reader = await artistCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                artistName = reader.GetString(0);
                sortKey = reader.GetString(1);
                sortBucket = reader.GetString(2);
            }
        }

        if (artistName is null)
            return null;

        var sourcePredicate = BuildSourceFilterSql("t", sourceFilter);
        var albumArtistTracks = new List<LocalTrackItem>();
        var appearsOnTracks = new List<LocalTrackItem>();
        var albumArtistTrackIds = new HashSet<long>();
        var appearsOnTrackIds = new HashSet<long>();

        await using (var tracksCmd = connection.CreateCommand())
        {
            tracksCmd.CommandText = $"""
                                     SELECT {TrackSelectColumns("t")}, ta.role AS artist_role
                                     FROM track_artists ta
                                     INNER JOIN tracks t ON t.id = ta.track_id
                                     WHERE ta.artist_id = $artistId
                                       AND t.is_missing = 0
                                       {sourcePredicate}
                                     ORDER BY ta.role ASC, t.year DESC, t.album COLLATE NOCASE, t.disc_number, t.track_number;
                                     """;
            tracksCmd.Parameters.AddWithValue("$artistId", artistId);

            await using var reader = await tracksCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var track = ReadTrackItem(reader);
                var role = (LocalArtistRole)reader.GetInt32(reader.GetOrdinal("artist_role"));
                if (role == LocalArtistRole.AlbumArtist)
                {
                    if (albumArtistTrackIds.Add(track.Id))
                        albumArtistTracks.Add(track);
                }
                else
                {
                    if (!albumArtistTrackIds.Contains(track.Id) && appearsOnTrackIds.Add(track.Id))
                        appearsOnTracks.Add(track);
                }
            }
        }

        // 去重：若某首歌既是 AlbumArtist 又是 TrackArtist，不重复放进「参与作品」
        appearsOnTracks.RemoveAll(t => albumArtistTrackIds.Contains(t.Id));

        var albums = AggregateAlbumsFromTracks(albumArtistTracks)
            .OrderByDescending(a => a.Year)
            .ThenBy(a => a.SortKey, NaturalStringComparer.OrdinalIgnoreCase)
            .ToList();

        var cover = albums.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.CoverPath))?.CoverPath
                    ?? appearsOnTracks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.CoverPath))?.CoverPath;

        var summary = new LocalArtistSummary(
            artistId,
            artistName,
            albums.Count,
            albumArtistTracks.Count + appearsOnTracks.Count,
            cover,
            sortKey,
            sortBucket,
            albumArtistTracks.Count > 0);

        return new LocalArtistDetail(summary, albums, appearsOnTracks);
    }

    public async Task<IReadOnlyList<LocalTrackItem>> GetTracksAsync(
        LocalTrackQuery query,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        return await GetTracksInternalAsync(connection, query, cancellationToken);
    }

    public async Task<LocalLibraryFacets> GetFacetsAsync(
        LocalSourceFilter sourceFilter = LocalSourceFilter.All,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var sourcePredicate = BuildSourceFilterSql("t", sourceFilter);

        var tiers = new SortedSet<LocalAudioQualityTier>();
        var codecs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var genres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var decades = new SortedSet<string>(StringComparer.Ordinal);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
                           SELECT DISTINCT t.quality_tier, t.codec, t.genre, t.year
                           FROM tracks t
                           WHERE t.is_missing = 0 {sourcePredicate};
                           """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var tier = (LocalAudioQualityTier)reader.GetInt32(0);
            if (tier != LocalAudioQualityTier.Unknown)
                tiers.Add(tier);

            var codec = reader.GetString(1);
            if (!string.IsNullOrWhiteSpace(codec))
                codecs.Add(codec.Trim().ToUpperInvariant());

            var genre = reader.GetString(2);
            if (!string.IsNullOrWhiteSpace(genre))
                genres.Add(genre.Trim());

            var year = reader.GetInt32(3);
            if (LocalMetadataNormalizer.ResolveDecadeLabel(year) is { } decade)
                decades.Add(decade);
        }

        return new LocalLibraryFacets(
            QualityTiers: tiers.OrderByDescending(t => (int)t).ToList(),
            Codecs: codecs.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList(),
            Genres: genres.OrderBy(g => PinyinSortHelper.Build(g).SortKey, NaturalStringComparer.OrdinalIgnoreCase).ToList(),
            Decades: decades.OrderByDescending(d => d, StringComparer.Ordinal).ToList());
    }

    public async Task<IReadOnlyList<LocalFolderNode>> GetFoldersAsync(
        LocalFolderBrowseMode browseMode,
        string? parentPath = null,
        long? sourceId = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);

        var sources = (await GetSourceSummariesInternalAsync(connection, null, cancellationToken))
            .Where(s => string.Equals(s.Kind, SourceKindLocalFolder, StringComparison.Ordinal))
            .Where(s => sourceId is null || s.Id == sourceId.Value)
            .ToList();

        if (sources.Count == 0)
            return [];

        var sourceById = sources.ToDictionary(s => s.Id);
        var tracks = new List<(long SourceId, string DirectoryPath, string? CoverPath)>();

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = sourceId is null
                ? """
                  SELECT source_id, directory_path, cover_path
                  FROM tracks
                  WHERE is_missing = 0 AND source_type = 'LocalFile' AND source_id IS NOT NULL;
                  """
                : """
                  SELECT source_id, directory_path, cover_path
                  FROM tracks
                  WHERE is_missing = 0 AND source_type = 'LocalFile' AND source_id = $sourceId;
                  """;
            if (sourceId is not null)
                cmd.Parameters.AddWithValue("$sourceId", sourceId.Value);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sid = reader.GetInt64(0);
                if (!sourceById.ContainsKey(sid))
                    continue;
                tracks.Add((sid, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        if (browseMode == LocalFolderBrowseMode.Flat)
        {
            // 平铺叶子目录：直接列出每个包含音频文件的目录
            return tracks
                .Where(t => !string.IsNullOrWhiteSpace(t.DirectoryPath))
                .GroupBy(t => (t.SourceId, Dir: NormalizeDirectoryForComparison(t.DirectoryPath)))
                .Select(g =>
                {
                    var src = sourceById[g.Key.SourceId];
                    var rel = ComputeRelativePath(src.RootRef, g.Key.Dir);
                    var display = string.IsNullOrEmpty(rel) ? src.Name : Path.GetFileName(g.Key.Dir);
                    if (string.IsNullOrWhiteSpace(display))
                        display = src.Name;

                    return new LocalFolderNode(
                        FolderPath: g.Key.Dir,
                        RelativePath: string.IsNullOrEmpty(rel) ? src.Name : $"{src.Name}/{rel}",
                        DisplayName: display,
                        SourceId: src.Id,
                        SourceName: src.Name,
                        DirectTrackCount: g.Count(),
                        TotalTrackCount: g.Count(),
                        SubfolderCount: 0,
                        IsExcluded: false,
                        CoverPath: g.Select(x => x.CoverPath).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)));
                })
                .OrderBy(n => PinyinSortHelper.Build(n.DisplayName).SortKey, NaturalStringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Tree 模式：
        // 若 parentPath 为空，返回所有本地源根目录节点
        if (string.IsNullOrWhiteSpace(parentPath))
        {
            var roots = new List<LocalFolderNode>(sources.Count);
            foreach (var src in sources)
            {
                var normalizedRoot = NormalizeDirectoryForComparison(src.RootRef);
                var srcTracks = tracks.Where(t => t.SourceId == src.Id).ToList();
                var directCount = srcTracks.Count(t => NormalizeDirectoryForComparison(t.DirectoryPath).Equals(normalizedRoot, PathComparison));
                var childFolders = new HashSet<string>(PathComparer);
                foreach (var t in srcTracks)
                {
                    var firstSeg = GetImmediateChildSegment(normalizedRoot, t.DirectoryPath);
                    if (!string.IsNullOrEmpty(firstSeg))
                        childFolders.Add(firstSeg);
                }

                roots.Add(new LocalFolderNode(
                    FolderPath: normalizedRoot,
                    RelativePath: src.Name,
                    DisplayName: src.Name,
                    SourceId: src.Id,
                    SourceName: src.Name,
                    DirectTrackCount: directCount,
                    TotalTrackCount: srcTracks.Count,
                    SubfolderCount: childFolders.Count,
                    IsExcluded: false,
                    CoverPath: srcTracks.Select(x => x.CoverPath).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))));
            }

            return roots.OrderBy(n => PinyinSortHelper.Build(n.DisplayName).SortKey, NaturalStringComparer.OrdinalIgnoreCase).ToList();
        }

        // 若指定了 parentPath，列出其直接子目录节点
        var normalizedParent = NormalizeDirectoryForComparison(parentPath);
        var ownerSource = sources.FirstOrDefault(s => IsSameOrSubPath(normalizedParent, s.RootRef));
        if (ownerSource == null)
            return [];

        var childrenMap = new Dictionary<string, (string FullPath, int Direct, int Total, HashSet<string> SubDirs, string? Cover)>(PathComparer);
        foreach (var t in tracks.Where(t => t.SourceId == ownerSource.Id))
        {
            var seg = GetImmediateChildSegment(normalizedParent, t.DirectoryPath);
            if (string.IsNullOrEmpty(seg))
                continue;

            var childPath = CombinePathLike(normalizedParent, seg);
            if (!childrenMap.TryGetValue(seg, out var agg))
                agg = (childPath, 0, 0, new HashSet<string>(PathComparer), null);

            agg.Total++;
            var trackDirNorm = NormalizeDirectoryForComparison(t.DirectoryPath);
            if (trackDirNorm.Equals(childPath, PathComparison))
            {
                agg.Direct++;
            }
            else
            {
                var grandChild = GetImmediateChildSegment(childPath, trackDirNorm);
                if (!string.IsNullOrEmpty(grandChild))
                    agg.SubDirs.Add(grandChild);
            }

            if (string.IsNullOrWhiteSpace(agg.Cover) && !string.IsNullOrWhiteSpace(t.CoverPath))
                agg.Cover = t.CoverPath;

            childrenMap[seg] = agg;
        }

        return childrenMap
            .Select(kv => new LocalFolderNode(
                FolderPath: kv.Value.FullPath,
                RelativePath: ComputeRelativePath(ownerSource.RootRef, kv.Value.FullPath),
                DisplayName: kv.Key,
                SourceId: ownerSource.Id,
                SourceName: ownerSource.Name,
                DirectTrackCount: kv.Value.Direct,
                TotalTrackCount: kv.Value.Total,
                SubfolderCount: kv.Value.SubDirs.Count,
                IsExcluded: false,
                CoverPath: kv.Value.Cover))
            .OrderBy(n => PinyinSortHelper.Build(n.DisplayName).SortKey, NaturalStringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<LocalTrackItem>> GetFolderTracksAsync(
        string folderPath,
        bool includeSubfolders = false,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(folderPath))
            return [];

        var normalized = NormalizeDirectoryForComparison(folderPath);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
                           SELECT {TrackSelectColumns("t")}
                           FROM tracks t
                           WHERE t.is_missing = 0
                             AND t.source_type = 'LocalFile'
                             AND t.directory_path <> '';
                           """;

        var matched = new List<LocalTrackItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = ReadTrackItem(reader);
            var itemDir = NormalizeDirectoryForComparison(item.DirectoryPath);
            var isMatch = includeSubfolders
                ? IsSameOrSubPath(itemDir, normalized)
                : itemDir.Equals(normalized, PathComparison);
            if (isMatch)
                matched.Add(item);
        }

        return matched
            .OrderBy(t => t.DirectoryPath, NaturalStringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.DiscNumber <= 0 ? 1 : t.DiscNumber)
            .ThenBy(t => t.TrackNumber <= 0 ? int.MaxValue : t.TrackNumber)
            .ThenBy(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<LocalTrackSearchResult>> SearchTracksAsync(
        string keyword,
        CancellationToken cancellationToken = default)
    {
        var normalizedKeyword = keyword.Trim();
        if (normalizedKeyword.Length == 0)
            return [];

        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
                               SELECT {TrackSelectColumns("t")},
                                      p.id AS playlist_id, p.name AS playlist_name, pt.position AS playlist_position
                               FROM playlist_tracks pt
                               INNER JOIN tracks t ON t.id = pt.track_id
                               INNER JOIN playlists p ON p.id = pt.playlist_id
                               WHERE t.is_missing = 0
                                 AND (t.title LIKE $pattern ESCAPE '\'
                                   OR t.artist LIKE $pattern ESCAPE '\'
                                   OR t.album_artist LIKE $pattern ESCAPE '\'
                                   OR t.album LIKE $pattern ESCAPE '\'
                                   OR t.pinyin_search LIKE $pattern ESCAPE '\'
                                   OR p.name LIKE $pattern ESCAPE '\')
                               ORDER BY
                                   CASE
                                       WHEN t.title = $keyword COLLATE NOCASE THEN 0
                                       WHEN t.title LIKE $prefix ESCAPE '\' THEN 1
                                       ELSE 2
                                   END,
                                   t.title COLLATE NOCASE,
                                   p.name COLLATE NOCASE,
                                   pt.position,
                                   t.id;
                               """;

        var escapedKeyword = EscapeLikePattern(normalizedKeyword);
        command.Parameters.AddWithValue("$keyword", normalizedKeyword);
        command.Parameters.AddWithValue("$prefix", escapedKeyword + "%");
        command.Parameters.AddWithValue("$pattern", "%" + escapedKeyword + "%");

        var results = new List<LocalTrackSearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new LocalTrackSearchResult(
                ReadTrackItem(reader),
                reader.GetInt64(reader.GetOrdinal("playlist_id")),
                reader.GetString(reader.GetOrdinal("playlist_name")),
                reader.GetInt32(reader.GetOrdinal("playlist_position"))));
        }

        return results;
    }

    public async Task<IReadOnlyList<LocalTrackSearchResult>> SearchDistinctTracksAsync(
        string keyword,
        CancellationToken cancellationToken = default)
    {
        var normalizedKeyword = keyword.Trim();
        if (normalizedKeyword.Length == 0)
            return [];

        await EnsureInitializedAsync(cancellationToken);
        var tracks = await GetTracksAsync(
            new LocalTrackQuery
            {
                SourceFilter = LocalSourceFilter.All,
                Keyword = normalizedKeyword,
                SortField = LocalTrackSortField.Title
            },
            cancellationToken);

        return tracks
            .Select(t => new LocalTrackSearchResult(t, 0, string.Empty, 0))
            .ToList();
    }

    private async Task<LocalLibraryStats> GetStatsInternalAsync(
        SqliteConnection connection,
        LocalSourceFilter sourceFilter,
        CancellationToken cancellationToken)
    {
        var sourcePredicate = BuildSourceFilterSql("t", sourceFilter);
        int totalTracks = 0, localTracks = 0, jellyfinTracks = 0, totalAlbums = 0, totalArtists = 0, missingTracks = 0;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"""
                               SELECT
                                   COUNT(*) AS total_tracks,
                                   SUM(CASE WHEN t.source_type = 'LocalFile' THEN 1 ELSE 0 END) AS local_tracks,
                                   SUM(CASE WHEN t.source_type = 'Jellyfin' THEN 1 ELSE 0 END) AS jellyfin_tracks,
                                   COUNT(DISTINCT t.source_type || char(31) || LOWER(TRIM(COALESCE(NULLIF(t.album_artist, ''), t.artist_display, t.artist))) || char(31) || LOWER(TRIM(t.album))) AS total_albums
                               FROM tracks t
                               WHERE t.is_missing = 0 {sourcePredicate};
                               """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                totalTracks = Convert.ToInt32(reader.GetInt64(0), CultureInfo.InvariantCulture);
                localTracks = reader.IsDBNull(1) ? 0 : Convert.ToInt32(reader.GetInt64(1), CultureInfo.InvariantCulture);
                jellyfinTracks = reader.IsDBNull(2) ? 0 : Convert.ToInt32(reader.GetInt64(2), CultureInfo.InvariantCulture);
                totalAlbums = Convert.ToInt32(reader.GetInt64(3), CultureInfo.InvariantCulture);
            }
        }

        await using (var artistCmd = connection.CreateCommand())
        {
            artistCmd.CommandText = $"""
                                     SELECT COUNT(DISTINCT ta.artist_id)
                                     FROM track_artists ta
                                     INNER JOIN tracks t ON t.id = ta.track_id
                                     WHERE t.is_missing = 0 AND ta.role = 0 {sourcePredicate};
                                     """;
            totalArtists = Convert.ToInt32(await artistCmd.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
        }

        await using (var missingCmd = connection.CreateCommand())
        {
            missingCmd.CommandText = $"SELECT COUNT(*) FROM tracks t WHERE t.is_missing = 1 {sourcePredicate};";
            missingTracks = Convert.ToInt32(await missingCmd.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
        }

        int manualPlaylists = 0, totalSources = 0, offlineSources = 0;
        await using (var playlistCmd = connection.CreateCommand())
        {
            playlistCmd.CommandText = "SELECT COUNT(*) FROM playlists WHERE kind = 'Manual';";
            manualPlaylists = Convert.ToInt32(await playlistCmd.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
        }

        await using (var srcCmd = connection.CreateCommand())
        {
            srcCmd.CommandText = "SELECT COUNT(*), SUM(CASE WHEN is_offline = 1 THEN 1 ELSE 0 END) FROM library_sources;";
            await using var reader = await srcCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                totalSources = Convert.ToInt32(reader.GetInt64(0), CultureInfo.InvariantCulture);
                offlineSources = reader.IsDBNull(1) ? 0 : Convert.ToInt32(reader.GetInt64(1), CultureInfo.InvariantCulture);
            }
        }

        return new LocalLibraryStats(
            totalTracks,
            localTracks,
            jellyfinTracks,
            totalAlbums,
            totalArtists,
            manualPlaylists,
            totalSources,
            offlineSources,
            missingTracks);
    }

    private async Task<IReadOnlyList<LocalAlbumSummary>> GetAlbumsInternalAsync(
        SqliteConnection connection,
        LocalSourceFilter sourceFilter,
        string? keyword,
        CancellationToken cancellationToken)
    {
        var sourcePredicate = BuildSourceFilterSql("t", sourceFilter);
        var tracks = new List<LocalTrackItem>();

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"""
                               SELECT {TrackSelectColumns("t")}
                               FROM tracks t
                               WHERE t.is_missing = 0 {sourcePredicate};
                               """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                tracks.Add(ReadTrackItem(reader));
        }

        var albums = AggregateAlbumsFromTracks(tracks);
        var trimmed = keyword?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed))
        {
            albums = albums.Where(a =>
                a.AlbumTitle.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                a.AlbumArtist.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                a.SortKey.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                PinyinSortHelper.Build(a.AlbumTitle).PinyinSearch.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                PinyinSortHelper.Build(a.AlbumArtist).PinyinSearch.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return albums
            .OrderBy(a => a.SortBucket == "#" ? 1 : 0)
            .ThenBy(a => a.SortKey, NaturalStringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.AlbumTitle, NaturalStringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<IReadOnlyList<LocalTrackItem>> GetTracksInternalAsync(
        SqliteConnection connection,
        LocalTrackQuery query,
        CancellationToken cancellationToken)
    {
        var whereClauses = new List<string> { "t.is_missing = 0" };
        await using var cmd = connection.CreateCommand();

        if (query.SourceFilter == LocalSourceFilter.LocalOnly)
            whereClauses.Add("t.source_type = 'LocalFile'");
        else if (query.SourceFilter == LocalSourceFilter.JellyfinOnly)
            whereClauses.Add("t.source_type = 'Jellyfin'");

        // Focus 三态筛选：音质档位
        AppendInFilter(whereClauses, cmd, "t.quality_tier", query.IncludedQualityTiers.Select(t => (object)(int)t).ToList(), "$incTier", negate: false);
        AppendInFilter(whereClauses, cmd, "t.quality_tier", query.ExcludedQualityTiers.Select(t => (object)(int)t).ToList(), "$excTier", negate: true);

        // Focus 三态筛选：编码格式
        AppendInFilter(whereClauses, cmd, "UPPER(t.codec)", query.IncludedCodecs.Select(c => (object)c.Trim().ToUpperInvariant()).ToList(), "$incCodec", negate: false);
        AppendInFilter(whereClauses, cmd, "UPPER(t.codec)", query.ExcludedCodecs.Select(c => (object)c.Trim().ToUpperInvariant()).ToList(), "$excCodec", negate: true);

        // Focus 三态筛选：流派
        AppendInFilter(whereClauses, cmd, "LOWER(t.genre)", query.IncludedGenres.Select(g => (object)g.Trim().ToLowerInvariant()).ToList(), "$incGenre", negate: false);
        AppendInFilter(whereClauses, cmd, "LOWER(t.genre)", query.ExcludedGenres.Select(g => (object)g.Trim().ToLowerInvariant()).ToList(), "$excGenre", negate: true);

        // Focus 三态筛选：年代（如 "2020s" -> year BETWEEN 2020 AND 2029）
        AppendDecadeFilter(whereClauses, query.IncludedDecades, negate: false);
        AppendDecadeFilter(whereClauses, query.ExcludedDecades, negate: true);

        // 关键词搜索（优先尝试 FTS5 前缀匹配，不可用或含特殊符号时平滑回退 LIKE）
        var keyword = query.Keyword?.Trim();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var escaped = EscapeLikePattern(keyword);
            cmd.Parameters.AddWithValue("$kwPattern", "%" + escaped + "%");

            if (_storage.SupportsFts5 && TryBuildFtsMatchExpression(keyword, out var ftsExpr))
            {
                cmd.Parameters.AddWithValue("$ftsExpr", ftsExpr);
                whereClauses.Add(
                    """
                    (t.id IN (SELECT rowid FROM tracks_fts WHERE tracks_fts MATCH $ftsExpr)
                     OR t.title LIKE $kwPattern ESCAPE '\'
                     OR t.artist_display LIKE $kwPattern ESCAPE '\'
                     OR t.album_artist LIKE $kwPattern ESCAPE '\'
                     OR t.album LIKE $kwPattern ESCAPE '\'
                     OR t.genre LIKE $kwPattern ESCAPE '\'
                     OR t.pinyin_search LIKE $kwPattern ESCAPE '\')
                    """);
            }
            else
            {
                whereClauses.Add(
                    """
                    (t.title LIKE $kwPattern ESCAPE '\'
                     OR t.artist LIKE $kwPattern ESCAPE '\'
                     OR t.artist_display LIKE $kwPattern ESCAPE '\'
                     OR t.album_artist LIKE $kwPattern ESCAPE '\'
                     OR t.album LIKE $kwPattern ESCAPE '\'
                     OR t.genre LIKE $kwPattern ESCAPE '\'
                     OR t.pinyin_search LIKE $kwPattern ESCAPE '\')
                    """);
            }
        }

        cmd.CommandText = $"""
                           SELECT {TrackSelectColumns("t")}
                           FROM tracks t
                           WHERE {string.Join(" AND ", whereClauses)};
                           """;

        var tracks = new List<LocalTrackItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tracks.Add(ReadTrackItem(reader));

        // 应用自然排序（C# 内存自然序保证 Track 2 < Track 10 且无缝融合拼音排序键）
        IOrderedEnumerable<LocalTrackItem> ordered = query.SortField switch
        {
            LocalTrackSortField.Artist => query.Descending
                ? tracks.OrderByDescending(t => PinyinSortHelper.Build(t.AlbumArtist.Length > 0 ? t.AlbumArtist : t.Artist).SortKey, NaturalStringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.Album, NaturalStringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber)
                : tracks.OrderBy(t => PinyinSortHelper.Build(t.AlbumArtist.Length > 0 ? t.AlbumArtist : t.Artist).SortKey, NaturalStringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.Album, NaturalStringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber),

            LocalTrackSortField.Album => query.Descending
                ? tracks.OrderByDescending(t => PinyinSortHelper.Build(t.Album).SortKey, NaturalStringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber)
                : tracks.OrderBy(t => PinyinSortHelper.Build(t.Album).SortKey, NaturalStringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber),

            LocalTrackSortField.TrackNumber => query.Descending
                ? tracks.OrderByDescending(t => t.DiscNumber)
                    .ThenByDescending(t => t.TrackNumber)
                    .ThenBy(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase)
                : tracks.OrderBy(t => t.DiscNumber)
                    .ThenBy(t => t.TrackNumber <= 0 ? int.MaxValue : t.TrackNumber)
                    .ThenBy(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase),

            LocalTrackSortField.Year => query.Descending
                ? tracks.OrderByDescending(t => t.Year)
                    .ThenBy(t => t.SortKey, NaturalStringComparer.OrdinalIgnoreCase)
                : tracks.OrderBy(t => t.Year <= 0 ? int.MaxValue : t.Year)
                    .ThenBy(t => t.SortKey, NaturalStringComparer.OrdinalIgnoreCase),

            LocalTrackSortField.DateAdded => query.Descending
                ? tracks.OrderByDescending(t => t.CreatedAtUtc)
                    .ThenByDescending(t => t.Id)
                : tracks.OrderBy(t => t.CreatedAtUtc)
                    .ThenBy(t => t.Id),

            LocalTrackSortField.Duration => query.Descending
                ? tracks.OrderByDescending(t => t.DurationSeconds)
                    .ThenBy(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase)
                : tracks.OrderBy(t => t.DurationSeconds)
                    .ThenBy(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase),

            LocalTrackSortField.FileSize => query.Descending
                ? tracks.OrderByDescending(t => t.FileSize)
                    .ThenBy(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase)
                : tracks.OrderBy(t => t.FileSize)
                    .ThenBy(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase),

            LocalTrackSortField.Quality => query.Descending
                ? tracks.OrderByDescending(t => (int)t.QualityTier)
                    .ThenByDescending(t => t.BitDepth)
                    .ThenByDescending(t => t.SampleRateHz)
                    .ThenByDescending(t => t.BitrateKbps)
                    .ThenBy(t => t.SortKey, NaturalStringComparer.OrdinalIgnoreCase)
                : tracks.OrderBy(t => (int)t.QualityTier)
                    .ThenBy(t => t.BitDepth)
                    .ThenBy(t => t.SampleRateHz)
                    .ThenBy(t => t.SortKey, NaturalStringComparer.OrdinalIgnoreCase),

            _ => query.Descending
                ? tracks.OrderByDescending(t => t.SortBucket == "#" ? 0 : 1)
                    .ThenByDescending(t => t.SortKey, NaturalStringComparer.OrdinalIgnoreCase)
                    .ThenByDescending(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase)
                : tracks.OrderBy(t => t.SortBucket == "#" ? 1 : 0)
                    .ThenBy(t => t.SortKey, NaturalStringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.Title, NaturalStringComparer.OrdinalIgnoreCase)
        };

        IEnumerable<LocalTrackItem> finalSeq = ordered;
        if (query.Offset > 0)
            finalSeq = finalSeq.Skip(query.Offset);
        if (query.Limit is > 0)
            finalSeq = finalSeq.Take(query.Limit.Value);

        return finalSeq.ToList();
    }

    private static List<LocalAlbumSummary> AggregateAlbumsFromTracks(IReadOnlyList<LocalTrackItem> tracks)
    {
        return tracks
            .GroupBy(t =>
            {
                var groupArtist = !string.IsNullOrWhiteSpace(t.AlbumArtist) ? t.AlbumArtist.Trim() : t.Artist.Trim();
                var albumName = t.Album.Trim();
                return $"{t.SourceType}\u001F{groupArtist.ToLowerInvariant()}\u001F{albumName.ToLowerInvariant()}";
            })
            .Select(g =>
            {
                var items = g.ToList();
                var first = items[0];
                var albumTitle = string.IsNullOrWhiteSpace(first.Album) ? "未分专辑" : first.Album.Trim();
                var albumArtist = !string.IsNullOrWhiteSpace(first.AlbumArtist)
                    ? first.AlbumArtist.Trim()
                    : (string.IsNullOrWhiteSpace(first.Artist) ? LocalMetadataNormalizer.UnknownArtist : first.Artist.Trim());
                var year = items.Where(x => x.Year > 0).Select(x => x.Year).DefaultIfEmpty(0).Max();
                var maxTier = items.Max(x => x.QualityTier);
                var maxBitDepth = items.Max(x => x.BitDepth);
                var maxSampleRate = items.Max(x => x.SampleRateHz);
                var maxBitrate = items.Max(x => x.BitrateKbps);
                var dominantCodec = items
                    .Where(x => !string.IsNullOrWhiteSpace(x.Codec))
                    .GroupBy(x => x.Codec, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(cg => cg.Count())
                    .Select(cg => cg.Key)
                    .FirstOrDefault() ?? string.Empty;
                var cover = items.Select(x => x.CoverPath).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
                var latestAdded = items.Max(x => x.CreatedAtUtc);
                var discCount = items.Select(x => x.DiscNumber <= 0 ? 1 : x.DiscNumber).Distinct().Count();
                var sortInfo = PinyinSortHelper.Build(albumTitle, stripLeadingArticle: true);

                return new LocalAlbumSummary(
                    AlbumKey: g.Key,
                    AlbumTitle: albumTitle,
                    AlbumArtist: albumArtist,
                    Year: year,
                    TrackCount: items.Count,
                    TotalDurationSeconds: items.Sum(x => x.DurationSeconds),
                    SourceType: first.SourceType,
                    DominantCodec: dominantCodec,
                    MaxBitDepth: maxBitDepth,
                    MaxSampleRateHz: maxSampleRate,
                    MaxBitrateKbps: maxBitrate,
                    QualityTier: maxTier,
                    CoverPath: cover,
                    SortKey: sortInfo.SortKey,
                    SortBucket: sortInfo.SortBucket,
                    LatestAddedUtc: latestAdded,
                    DiscCount: discCount);
            })
            .ToList();
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return await cmd.ExecuteScalarAsync(cancellationToken) != null;
    }

    private static string BuildSourceFilterSql(string alias, LocalSourceFilter filter) => filter switch
    {
        LocalSourceFilter.LocalOnly => $"AND {alias}.source_type = 'LocalFile'",
        LocalSourceFilter.JellyfinOnly => $"AND {alias}.source_type = 'Jellyfin'",
        _ => string.Empty
    };

    private static void AppendInFilter(
        List<string> whereClauses,
        SqliteCommand cmd,
        string columnExpr,
        List<object> values,
        string paramPrefix,
        bool negate)
    {
        if (values.Count == 0)
            return;

        var placeholders = new StringBuilder();
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
                placeholders.Append(", ");
            var p = paramPrefix + i;
            placeholders.Append(p);
            cmd.Parameters.AddWithValue(p, values[i]);
        }

        var op = negate ? "NOT IN" : "IN";
        whereClauses.Add($"{columnExpr} {op} ({placeholders})");
    }

    private static void AppendDecadeFilter(
        List<string> whereClauses,
        IReadOnlyList<string> decades,
        bool negate)
    {
        if (decades.Count == 0)
            return;

        var ranges = new List<string>();
        foreach (var raw in decades)
        {
            var trimmed = raw.Trim().TrimEnd('s', 'S');
            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var startYear) &&
                startYear is >= 1900 and <= 2100)
            {
                ranges.Add($"(t.year >= {startYear} AND t.year <= {startYear + 9})");
            }
        }

        if (ranges.Count == 0)
            return;

        var combined = string.Join(" OR ", ranges);
        whereClauses.Add(negate ? $"NOT ({combined})" : $"({combined})");
    }

    private static bool TryBuildFtsMatchExpression(string keyword, out string ftsExpr)
    {
        var tokens = keyword
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => new string(t.Where(c => char.IsLetterOrDigit(c)).ToArray()))
            .Where(t => t.Length > 0)
            .ToArray();

        if (tokens.Length == 0)
        {
            ftsExpr = string.Empty;
            return false;
        }

        ftsExpr = string.Join(" ", tokens.Select(t => $"{t}*"));
        return true;
    }

    private static string ComputeRelativePath(string rootPath, string targetPath)
    {
        var normRoot = NormalizeDirectoryForComparison(rootPath);
        var normTarget = NormalizeDirectoryForComparison(targetPath);
        if (normTarget.Equals(normRoot, PathComparison))
            return string.Empty;

        if (!IsSameOrSubPath(normTarget, normRoot))
            return normTarget;

        return normTarget[normRoot.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/');
    }

    private static string? GetImmediateChildSegment(string parentDir, string descendantDir)
    {
        var rel = ComputeRelativePath(parentDir, descendantDir);
        if (string.IsNullOrEmpty(rel))
            return null;

        var sepIdx = rel.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/']);
        return sepIdx < 0 ? rel : rel[..sepIdx];
    }

    private static string CombinePathLike(string parentDir, string childSegment)
    {
        if (LocalMediaAccess.IsContentUri(parentDir))
            return $"{parentDir.TrimEnd('/')}/{childSegment}";

        return Path.Combine(parentDir, childSegment);
    }
}
