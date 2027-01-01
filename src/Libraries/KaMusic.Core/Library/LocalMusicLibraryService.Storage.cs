using System.Globalization;
using System.Text;
using System.Text.Json;
using KaMusic.Core.Storage;
using Microsoft.Data.Sqlite;

namespace KaMusic.Core.Library;

public sealed partial class LocalMusicLibraryService
{
    private static string TrackSelectColumns(string alias) =>
        $"{alias}.id, {alias}.source_id, {alias}.source_type, {alias}.local_path, {alias}.title, {alias}.artist, " +
        $"{alias}.artist_display, {alias}.album_artist, {alias}.album, {alias}.year, {alias}.genre, " +
        $"{alias}.track_number, {alias}.disc_number, {alias}.disc_subtitle, {alias}.is_compilation, " +
        $"{alias}.duration_seconds, {alias}.bitrate_kbps, {alias}.sample_rate_hz, {alias}.bit_depth, " +
        $"{alias}.channels, {alias}.codec, {alias}.quality_tier, {alias}.replay_gain_track_db, " +
        $"{alias}.replay_gain_album_db, {alias}.directory_path, {alias}.cover_path, {alias}.cover_hash, " +
        $"{alias}.remote_url, {alias}.file_size, {alias}.last_write_time_utc, {alias}.sort_title, " +
        $"{alias}.sort_artist, {alias}.sort_album, {alias}.sort_bucket, {alias}.pinyin_search, " +
        $"{alias}.is_missing, {alias}.missing_since_utc, {alias}.created_at, {alias}.updated_at";

    private async Task<LocalTrackEntity> UpsertLocalTrackAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        LocalTrackImportData importedTrack,
        long? sourceId,
        bool preserveExistingSourceId,
        CancellationToken cancellationToken)
    {
        var meta = importedTrack.Metadata;
        var now = DateTime.UtcNow;
        var existing = await GetTrackByLocalPathAsync(connection, transaction, importedTrack.FilePath, cancellationToken);
        var track = existing ?? new LocalTrackEntity
        {
            SourceType = SourceTypeLocalFile,
            LocalPath = importedTrack.FilePath,
            CreatedAtUtc = now
        };

        track.SourceId = preserveExistingSourceId ? (existing?.SourceId ?? sourceId) : sourceId;
        track.SourceType = SourceTypeLocalFile;
        track.Title = meta.Title;
        track.Artist = meta.Artist;
        track.ArtistDisplay = meta.ArtistDisplay;
        track.AlbumArtist = meta.AlbumArtist;
        track.Album = meta.Album;
        track.Year = meta.Year;
        track.Genre = meta.Genre;
        track.TrackNumber = meta.TrackNumber;
        track.DiscNumber = meta.DiscNumber;
        track.DiscSubtitle = meta.DiscSubtitle;
        track.IsCompilation = meta.IsCompilation;
        track.DurationSeconds = meta.DurationSeconds;
        track.BitrateKbps = meta.BitrateKbps;
        track.SampleRateHz = meta.SampleRateHz;
        track.BitDepth = meta.BitDepth;
        track.Channels = meta.Channels;
        track.Codec = meta.Codec;
        track.QualityTier = meta.QualityTier;
        track.ReplayGainTrackDb = meta.ReplayGainTrackDb;
        track.ReplayGainAlbumDb = meta.ReplayGainAlbumDb;
        track.DirectoryPath = meta.DirectoryPath;
        track.CoverPath = string.IsNullOrWhiteSpace(meta.CoverPath) ? track.CoverPath : meta.CoverPath;
        track.CoverHash = string.IsNullOrWhiteSpace(meta.CoverHash) ? track.CoverHash : meta.CoverHash;
        track.RemoteUrl = null;
        track.FileSize = importedTrack.FileSize;
        track.LastWriteTimeUtc = importedTrack.LastWriteTimeUtc;
        track.IsMissing = false;
        track.MissingSinceUtc = null;
        track.UpdatedAtUtc = now;

        PopulateSortAndPinyinFields(track, meta.ExplicitSortTitle, meta.ExplicitSortArtist, meta.ExplicitSortAlbum);
        await UpsertTrackEntityAsync(connection, transaction, track, cancellationToken);
        await SyncTrackArtistsAsync(connection, transaction, track.Id, meta.ArtistContributions, cancellationToken);
        await UpsertTrackFtsAsync(connection, transaction, track, cancellationToken);
        return track;
    }

    private async Task<LocalTrackEntity> UpsertJellyfinTrackAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long sourceId,
        string serverFingerprint,
        JellyfinAudioItem item,
        CancellationToken cancellationToken)
    {
        var pseudoPath = jellyfinClient.BuildPseudoPath(serverFingerprint, item.Id);
        var now = DateTime.UtcNow;
        var track = await GetTrackByLocalPathAsync(connection, transaction, pseudoPath, cancellationToken) ??
                    new LocalTrackEntity
                    {
                        SourceType = SourceTypeJellyfin,
                        LocalPath = pseudoPath,
                        CreatedAtUtc = now
                    };

        var rawArtists = item.Artists is { Count: > 0 }
            ? string.Join(LocalMetadataNormalizer.AtlMultiValueSeparator, item.Artists.Where(a => !string.IsNullOrWhiteSpace(a)))
            : item.Artist;
        var artistDisplay = string.IsNullOrWhiteSpace(item.Artist) ? LocalMetadataNormalizer.UnknownArtist : item.Artist.Trim();
        var albumArtist = LocalMetadataNormalizer.ResolveAlbumArtist(item.AlbumArtist, rawArtists, isCompilation: false);
        var primaryGenre = item.Genres?.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g))?.Trim() ?? string.Empty;
        var codec = LocalMetadataNormalizer.NormalizeCodec(item.Codec, null);
        var bitDepth = item.BitDepth > 0 ? item.BitDepth : 0;
        var qualityTier = LocalMetadataNormalizer.ClassifyQualityTier(codec, null, bitDepth, item.SampleRateHz);

        track.SourceId = sourceId;
        track.SourceType = SourceTypeJellyfin;
        track.Title = string.IsNullOrWhiteSpace(item.Name) ? "未知歌曲" : item.Name.Trim();
        track.Artist = artistDisplay;
        track.ArtistDisplay = artistDisplay;
        track.AlbumArtist = albumArtist;
        track.Album = item.Album?.Trim() ?? string.Empty;
        track.Year = item.ProductionYear is > 0 and <= 2100 ? item.ProductionYear : 0;
        track.Genre = primaryGenre;
        track.TrackNumber = item.TrackNumber > 0 ? item.TrackNumber : 0;
        track.DiscNumber = item.DiscNumber > 0 ? item.DiscNumber : 1;
        track.DiscSubtitle = string.Empty;
        track.IsCompilation = false;
        track.DurationSeconds = item.DurationSeconds;
        track.BitrateKbps = item.BitrateKbps;
        track.SampleRateHz = item.SampleRateHz;
        track.BitDepth = bitDepth;
        track.Channels = item.Channels;
        track.Codec = codec;
        track.QualityTier = qualityTier;
        track.DirectoryPath = string.Empty;
        track.CoverPath = string.IsNullOrWhiteSpace(item.CoverUrl) ? track.CoverPath : item.CoverUrl;
        track.CoverHash = string.IsNullOrWhiteSpace(track.CoverPath) ? null : ComputeStringHash(track.CoverPath);
        track.RemoteUrl = string.IsNullOrWhiteSpace(item.StreamUrl) ? track.RemoteUrl : item.StreamUrl;
        track.FileSize = item.FileSize;
        track.LastWriteTimeUtc = now;
        track.IsMissing = false;
        track.MissingSinceUtc = null;
        track.UpdatedAtUtc = now;

        PopulateSortAndPinyinFields(track, explicitSortTitle: null, explicitSortArtist: null, explicitSortAlbum: null);
        await UpsertTrackEntityAsync(connection, transaction, track, cancellationToken);

        var contributions = LocalMetadataNormalizer.ExtractArtistContributions(
            item.AlbumArtist,
            rawArtists,
            track.Title,
            isCompilation: false);
        await SyncTrackArtistsAsync(connection, transaction, track.Id, contributions, cancellationToken);
        await UpsertTrackFtsAsync(connection, transaction, track, cancellationToken);
        return track;
    }

    private async Task<LocalTrackEntity?> FindMissingTrackForRelinkAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        LocalTrackImportData imported,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
                           SELECT {TrackSelectColumns("t")}
                           FROM tracks t
                           WHERE t.is_missing = 1
                             AND t.source_type = 'LocalFile'
                             AND t.file_size = $fileSize
                             AND ABS(t.duration_seconds - $duration) < 1.5
                             AND LOWER(t.title) = LOWER($title)
                             AND LOWER(t.album) = LOWER($album)
                           LIMIT 1;
                           """;
        cmd.Parameters.AddWithValue("$fileSize", imported.FileSize);
        cmd.Parameters.AddWithValue("$duration", imported.Metadata.DurationSeconds);
        cmd.Parameters.AddWithValue("$title", imported.Metadata.Title);
        cmd.Parameters.AddWithValue("$album", imported.Metadata.Album);
        return await ReadSingleTrackAsync(cmd, cancellationToken);
    }

    private async Task RelinkMovedTrackAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        LocalTrackEntity target,
        LocalTrackImportData imported,
        long sourceId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var meta = imported.Metadata;
        target.SourceId = sourceId;
        target.LocalPath = imported.FilePath;
        target.DirectoryPath = meta.DirectoryPath;
        target.Title = meta.Title;
        target.Artist = meta.Artist;
        target.ArtistDisplay = meta.ArtistDisplay;
        target.AlbumArtist = meta.AlbumArtist;
        target.Album = meta.Album;
        target.Year = meta.Year;
        target.Genre = meta.Genre;
        target.TrackNumber = meta.TrackNumber;
        target.DiscNumber = meta.DiscNumber;
        target.DiscSubtitle = meta.DiscSubtitle;
        target.IsCompilation = meta.IsCompilation;
        target.DurationSeconds = meta.DurationSeconds;
        target.BitrateKbps = meta.BitrateKbps;
        target.SampleRateHz = meta.SampleRateHz;
        target.BitDepth = meta.BitDepth;
        target.Channels = meta.Channels;
        target.Codec = meta.Codec;
        target.QualityTier = meta.QualityTier;
        target.ReplayGainTrackDb = meta.ReplayGainTrackDb;
        target.ReplayGainAlbumDb = meta.ReplayGainAlbumDb;
        target.CoverPath = string.IsNullOrWhiteSpace(meta.CoverPath) ? target.CoverPath : meta.CoverPath;
        target.CoverHash = string.IsNullOrWhiteSpace(meta.CoverHash) ? target.CoverHash : meta.CoverHash;
        target.FileSize = imported.FileSize;
        target.LastWriteTimeUtc = imported.LastWriteTimeUtc;
        target.IsMissing = false;
        target.MissingSinceUtc = null;
        target.UpdatedAtUtc = now;

        PopulateSortAndPinyinFields(target, meta.ExplicitSortTitle, meta.ExplicitSortArtist, meta.ExplicitSortAlbum);
        await UpdateTrackAsync(connection, transaction, target, cancellationToken);
        await SyncTrackArtistsAsync(connection, transaction, target.Id, meta.ArtistContributions, cancellationToken);
        await UpsertTrackFtsAsync(connection, transaction, target, cancellationToken);
    }

    private async Task SyncTrackArtistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long trackId,
        IReadOnlyList<ParsedArtistContribution> contributions,
        CancellationToken cancellationToken)
    {
        await using (var del = connection.CreateCommand())
        {
            del.Transaction = transaction;
            del.CommandText = "DELETE FROM track_artists WHERE track_id = $trackId;";
            del.Parameters.AddWithValue("$trackId", trackId);
            await del.ExecuteNonQueryAsync(cancellationToken);
        }

        for (var i = 0; i < contributions.Count; i++)
        {
            var contribution = contributions[i];
            var normalizedName = LocalMetadataNormalizer.NormalizeArtistKey(contribution.Name);
            if (normalizedName.Length == 0)
                continue;

            var sortInfo = PinyinSortHelper.Build(contribution.Name, stripLeadingArticle: true);
            var artistId = await UpsertArtistAsync(connection, transaction, contribution.Name, normalizedName, sortInfo.SortKey, sortInfo.SortBucket, cancellationToken);

            await using var ins = connection.CreateCommand();
            ins.Transaction = transaction;
            ins.CommandText = """
                              INSERT OR IGNORE INTO track_artists (track_id, artist_id, role, ord)
                              VALUES ($trackId, $artistId, $role, $ord);
                              """;
            ins.Parameters.AddWithValue("$trackId", trackId);
            ins.Parameters.AddWithValue("$artistId", artistId);
            ins.Parameters.AddWithValue("$role", (int)contribution.Role);
            ins.Parameters.AddWithValue("$ord", i);
            await ins.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<long> UpsertArtistAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string name,
        string normalizedName,
        string sortKey,
        string sortBucket,
        CancellationToken cancellationToken)
    {
        await using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                                 INSERT INTO artists (name, normalized_name, sort_key, sort_bucket)
                                 VALUES ($name, $normalizedName, $sortKey, $sortBucket)
                                 ON CONFLICT(normalized_name) DO UPDATE SET
                                     sort_key = excluded.sort_key,
                                     sort_bucket = excluded.sort_bucket;
                                 """;
            upsert.Parameters.AddWithValue("$name", name);
            upsert.Parameters.AddWithValue("$normalizedName", normalizedName);
            upsert.Parameters.AddWithValue("$sortKey", sortKey);
            upsert.Parameters.AddWithValue("$sortBucket", sortBucket);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT id FROM artists WHERE normalized_name = $normalizedName LIMIT 1;";
        select.Parameters.AddWithValue("$normalizedName", normalizedName);
        return (long)(await select.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    private async Task UpsertTrackFtsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        LocalTrackEntity track,
        CancellationToken cancellationToken)
    {
        if (!_storage.SupportsFts5 || track.Id <= 0)
            return;

        await using (var del = connection.CreateCommand())
        {
            del.Transaction = transaction;
            del.CommandText = "DELETE FROM tracks_fts WHERE rowid = $id;";
            del.Parameters.AddWithValue("$id", track.Id);
            await del.ExecuteNonQueryAsync(cancellationToken);
        }

        if (track.IsMissing)
            return;

        await using var ins = connection.CreateCommand();
        ins.Transaction = transaction;
        ins.CommandText = """
                          INSERT INTO tracks_fts (rowid, title, artist_display, album_artist, album, genre, pinyin_search)
                          VALUES ($id, $title, $artistDisplay, $albumArtist, $album, $genre, $pinyinSearch);
                          """;
        ins.Parameters.AddWithValue("$id", track.Id);
        ins.Parameters.AddWithValue("$title", track.Title);
        ins.Parameters.AddWithValue("$artistDisplay", track.ArtistDisplay);
        ins.Parameters.AddWithValue("$albumArtist", track.AlbumArtist);
        ins.Parameters.AddWithValue("$album", track.Album);
        ins.Parameters.AddWithValue("$genre", track.Genre);
        ins.Parameters.AddWithValue("$pinyinSearch", track.PinyinSearch);
        await ins.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task DeleteTrackFtsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long trackId,
        CancellationToken cancellationToken)
    {
        if (!_storage.SupportsFts5)
            return;

        await using var del = connection.CreateCommand();
        del.Transaction = transaction;
        del.CommandText = "DELETE FROM tracks_fts WHERE rowid = $id;";
        del.Parameters.AddWithValue("$id", trackId);
        await del.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task MarkTrackMissingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long trackId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """
                              UPDATE tracks
                              SET is_missing = 1,
                                  missing_since_utc = COALESCE(missing_since_utc, $now),
                                  updated_at = $now
                              WHERE id = $id;
                              """;
            cmd.Parameters.AddWithValue("$id", trackId);
            cmd.Parameters.AddWithValue("$now", CoreStorageContext.FormatDateTime(now));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await DeleteTrackFtsAsync(connection, transaction, trackId, cancellationToken);
    }

    private static async Task ClearTrackMissingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long trackId,
        long sourceId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
                          UPDATE tracks
                          SET is_missing = 0,
                              missing_since_utc = NULL,
                              source_id = $sourceId,
                              updated_at = $now
                          WHERE id = $id;
                          """;
        cmd.Parameters.AddWithValue("$id", trackId);
        cmd.Parameters.AddWithValue("$sourceId", sourceId);
        cmd.Parameters.AddWithValue("$now", CoreStorageContext.FormatDateTime(now));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DetachTrackFromSourceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long trackId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "UPDATE tracks SET source_id = NULL, updated_at = $now WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", trackId);
        cmd.Parameters.AddWithValue("$now", CoreStorageContext.FormatDateTime(now));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>仅清理不再属于任何曲库源且未被任何自建歌单引用的孤立散文件曲目，绝不误删源曲目。</summary>
    private async Task PruneUnownedOrphansAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var orphanIds = new List<long>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                                 SELECT id FROM tracks
                                 WHERE source_id IS NULL
                                   AND NOT EXISTS (SELECT 1 FROM playlist_tracks pt WHERE pt.track_id = tracks.id);
                                 """;
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                orphanIds.Add(reader.GetInt64(0));
        }

        if (orphanIds.Count > 0)
            await DeleteTracksByIdsAsync(connection, transaction, orphanIds, cancellationToken);

        // 清理已无任何曲目关联的孤立歌手行
        await using var pruneArtists = connection.CreateCommand();
        pruneArtists.Transaction = transaction;
        pruneArtists.CommandText = """
                                   DELETE FROM artists
                                   WHERE NOT EXISTS (SELECT 1 FROM track_artists ta WHERE ta.artist_id = artists.id);
                                   """;
        await pruneArtists.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task DeleteTracksByIdsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<long> trackIds,
        CancellationToken cancellationToken)
    {
        foreach (var chunk in trackIds.Chunk(400))
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            var placeholders = new StringBuilder();
            for (var i = 0; i < chunk.Length; i++)
            {
                if (i > 0)
                    placeholders.Append(", ");
                var p = "$id" + i;
                placeholders.Append(p);
                cmd.Parameters.AddWithValue(p, chunk[i]);
            }

            cmd.CommandText = $"DELETE FROM tracks WHERE id IN ({placeholders});";
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            if (_storage.SupportsFts5)
            {
                await using var ftsDel = connection.CreateCommand();
                ftsDel.Transaction = transaction;
                for (var i = 0; i < chunk.Length; i++)
                    ftsDel.Parameters.AddWithValue("$id" + i, chunk[i]);
                ftsDel.CommandText = $"DELETE FROM tracks_fts WHERE rowid IN ({placeholders});";
                await ftsDel.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private static async Task<Dictionary<string, SourceTrackSnapshot>> GetSourceTrackStateMapAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long sourceId,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, SourceTrackSnapshot>(PathComparer);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
                          SELECT id, local_path, file_size, last_write_time_utc, is_missing, sort_title, codec
                          FROM tracks
                          WHERE source_id = $sourceId;
                          """;
        cmd.Parameters.AddWithValue("$sourceId", sourceId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var path = reader.GetString(1);
            result[path] = new SourceTrackSnapshot(
                TrackId: reader.GetInt64(0),
                FileSize: reader.GetInt64(2),
                LastWriteTimeUtc: CoreStorageContext.ReadDateTime(reader, "last_write_time_utc"),
                IsMissing: reader.GetInt64(4) != 0,
                SortTitle: reader.GetString(5),
                Codec: reader.GetString(6));
        }

        return result;
    }

    private static async Task<List<LocalTrackItem>> GetTracksBySourceIdAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
                           SELECT {TrackSelectColumns("t")}
                           FROM tracks t
                           WHERE t.source_id = $sourceId AND t.is_missing = 0
                           ORDER BY t.directory_path COLLATE NOCASE, t.disc_number, t.track_number, t.title COLLATE NOCASE;
                           """;
        cmd.Parameters.AddWithValue("$sourceId", sourceId);

        var tracks = new List<LocalTrackItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tracks.Add(ReadTrackItem(reader));
        return tracks;
    }

    private static async Task<List<LocalLibrarySourceSummary>> GetSourceSummariesInternalAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
                          SELECT s.id, s.kind, s.name, s.root_ref, s.server_fingerprint,
                                 s.is_enabled, s.is_offline, s.excluded_subpaths_json,
                                 s.last_scan_utc, s.updated_at,
                                 SUM(CASE WHEN t.id IS NOT NULL AND t.is_missing = 0 THEN 1 ELSE 0 END) AS track_count,
                                 SUM(CASE WHEN t.id IS NOT NULL AND t.is_missing = 1 THEN 1 ELSE 0 END) AS missing_count
                          FROM library_sources s
                          LEFT JOIN tracks t ON t.source_id = s.id
                          GROUP BY s.id, s.kind, s.name, s.root_ref, s.server_fingerprint,
                                   s.is_enabled, s.is_offline, s.excluded_subpaths_json,
                                   s.last_scan_utc, s.updated_at
                          ORDER BY s.kind, s.updated_at DESC, s.id DESC;
                          """;

        var list = new List<LocalLibrarySourceSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            list.Add(ReadSourceSummary(reader));
        return list;
    }

    private static async Task<LocalLibrarySourceSummary> GetSourceSummaryByIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long sourceId,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
                          SELECT s.id, s.kind, s.name, s.root_ref, s.server_fingerprint,
                                 s.is_enabled, s.is_offline, s.excluded_subpaths_json,
                                 s.last_scan_utc, s.updated_at,
                                 SUM(CASE WHEN t.id IS NOT NULL AND t.is_missing = 0 THEN 1 ELSE 0 END) AS track_count,
                                 SUM(CASE WHEN t.id IS NOT NULL AND t.is_missing = 1 THEN 1 ELSE 0 END) AS missing_count
                          FROM library_sources s
                          LEFT JOIN tracks t ON t.source_id = s.id
                          WHERE s.id = $id
                          GROUP BY s.id, s.kind, s.name, s.root_ref, s.server_fingerprint,
                                   s.is_enabled, s.is_offline, s.excluded_subpaths_json,
                                   s.last_scan_utc, s.updated_at
                          LIMIT 1;
                          """;
        cmd.Parameters.AddWithValue("$id", sourceId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
            return ReadSourceSummary(reader);

        throw new InvalidOperationException($"Library source not found: {sourceId}");
    }

    private static async Task<LocalLibrarySourceEntity?> GetSourceByIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long sourceId,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
                          SELECT id, kind, name, root_ref, server_fingerprint, is_enabled, is_offline,
                                 excluded_subpaths_json, last_scan_utc, created_at, updated_at
                          FROM library_sources
                          WHERE id = $id
                          LIMIT 1;
                          """;
        cmd.Parameters.AddWithValue("$id", sourceId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSourceEntity(reader) : null;
    }

    private static async Task<LocalLibrarySourceEntity?> FindSourceByRootRefAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string rootRef,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
                          SELECT id, kind, name, root_ref, server_fingerprint, is_enabled, is_offline,
                                 excluded_subpaths_json, last_scan_utc, created_at, updated_at
                          FROM library_sources
                          WHERE root_ref = $rootRef
                          LIMIT 1;
                          """;
        cmd.Parameters.AddWithValue("$rootRef", rootRef);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSourceEntity(reader) : null;
    }

    private static async Task<long> InsertSourceAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        LocalLibrarySourceEntity source,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
                          INSERT INTO library_sources (
                              kind, name, root_ref, server_fingerprint, is_enabled, is_offline,
                              excluded_subpaths_json, last_scan_utc, created_at, updated_at
                          )
                          VALUES (
                              $kind, $name, $rootRef, $serverFingerprint, $isEnabled, $isOffline,
                              $excludedJson, $lastScanUtc, $createdAt, $updatedAt
                          );
                          """;
        AddSourceParameters(cmd, source);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        source.Id = await GetLastInsertRowIdAsync(connection, transaction, cancellationToken);
        return source.Id;
    }

    private static async Task UpdateSourceAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        LocalLibrarySourceEntity source,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
                          UPDATE library_sources
                          SET kind = $kind,
                              name = $name,
                              root_ref = $rootRef,
                              server_fingerprint = $serverFingerprint,
                              is_enabled = $isEnabled,
                              is_offline = $isOffline,
                              excluded_subpaths_json = $excludedJson,
                              last_scan_utc = $lastScanUtc,
                              updated_at = $updatedAt
                          WHERE id = $id;
                          """;
        cmd.Parameters.AddWithValue("$id", source.Id);
        AddSourceParameters(cmd, source);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<LocalPlaylistSummary>> GetManualPlaylistSummariesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT p.id, p.name, p.cover_path, p.updated_at, p.kind, p.source_ref, COUNT(pt.track_id) AS track_count
                              FROM playlists p
                              LEFT JOIN playlist_tracks pt ON pt.playlist_id = p.id
                              WHERE p.kind = 'Manual'
                              GROUP BY p.id, p.name, p.cover_path, p.updated_at, p.kind, p.source_ref
                              ORDER BY p.updated_at DESC, p.id DESC;
                              """;

        var playlists = new List<LocalPlaylistSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            playlists.Add(ReadPlaylistSummary(reader));
        return playlists;
    }

    private static async Task<LocalPlaylistSummary> GetPlaylistSummaryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long playlistId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              SELECT p.id, p.name, p.cover_path, p.updated_at, p.kind, p.source_ref, COUNT(pt.track_id) AS track_count
                              FROM playlists p
                              LEFT JOIN playlist_tracks pt ON pt.playlist_id = p.id
                              WHERE p.id = $playlistId
                              GROUP BY p.id, p.name, p.cover_path, p.updated_at, p.kind, p.source_ref
                              LIMIT 1;
                              """;
        command.Parameters.AddWithValue("$playlistId", playlistId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
            return ReadPlaylistSummary(reader);

        throw new InvalidOperationException($"Local playlist not found: {playlistId}");
    }

    private static async Task<LocalPlaylistEntity?> GetPlaylistAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long playlistId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              SELECT id, name, cover_path, kind, source_ref, created_at, updated_at
                              FROM playlists
                              WHERE id = $playlistId
                              LIMIT 1;
                              """;
        command.Parameters.AddWithValue("$playlistId", playlistId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadPlaylist(reader) : null;
    }

    private static async Task<LocalTrackEntity?> GetTrackAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long trackId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {TrackSelectColumns("t")} FROM tracks t WHERE t.id = $trackId LIMIT 1;";
        command.Parameters.AddWithValue("$trackId", trackId);
        return await ReadSingleTrackAsync(command, cancellationToken);
    }

    private static async Task<LocalTrackEntity?> GetTrackByLocalPathAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string localPath,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {TrackSelectColumns("t")} FROM tracks t WHERE t.local_path = $localPath LIMIT 1;";
        command.Parameters.AddWithValue("$localPath", localPath);
        return await ReadSingleTrackAsync(command, cancellationToken);
    }

    private static async Task<long> InsertPlaylistAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        LocalPlaylistEntity playlist,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              INSERT INTO playlists (name, cover_path, kind, source_ref, created_at, updated_at)
                              VALUES ($name, $coverPath, $kind, $sourceRef, $createdAt, $updatedAt);
                              """;
        AddPlaylistParameters(command, playlist);
        await command.ExecuteNonQueryAsync(cancellationToken);
        playlist.Id = await GetLastInsertRowIdAsync(connection, transaction, cancellationToken);
        return playlist.Id;
    }

    private static async Task UpdatePlaylistAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        LocalPlaylistEntity playlist,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              UPDATE playlists
                              SET name = $name,
                                  cover_path = $coverPath,
                                  kind = $kind,
                                  source_ref = $sourceRef,
                                  created_at = $createdAt,
                                  updated_at = $updatedAt
                              WHERE id = $id;
                              """;
        command.Parameters.AddWithValue("$id", playlist.Id);
        AddPlaylistParameters(command, playlist);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DeletePlaylistAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long playlistId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM playlists WHERE id = $playlistId;";
        command.Parameters.AddWithValue("$playlistId", playlistId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> DeletePlaylistTrackAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long playlistId,
        long trackId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM playlist_tracks WHERE playlist_id = $playlistId AND track_id = $trackId;";
        command.Parameters.AddWithValue("$playlistId", playlistId);
        command.Parameters.AddWithValue("$trackId", trackId);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<HashSet<long>> GetPlaylistTrackIdsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long playlistId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT track_id FROM playlist_tracks WHERE playlist_id = $playlistId;";
        command.Parameters.AddWithValue("$playlistId", playlistId);

        var ids = new HashSet<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    private static async Task<int> GetNextPlaylistPositionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long playlistId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(position) + 1, 0) FROM playlist_tracks WHERE playlist_id = $playlistId;";
        command.Parameters.AddWithValue("$playlistId", playlistId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
    }

    private static async Task InsertPlaylistTrackAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long playlistId,
        long trackId,
        int position,
        DateTime addedAt,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              INSERT OR IGNORE INTO playlist_tracks (playlist_id, track_id, position, added_at)
                              VALUES ($playlistId, $trackId, $position, $addedAt);
                              """;
        command.Parameters.AddWithValue("$playlistId", playlistId);
        command.Parameters.AddWithValue("$trackId", trackId);
        command.Parameters.AddWithValue("$position", position);
        command.Parameters.AddWithValue("$addedAt", CoreStorageContext.FormatDateTime(addedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertTrackEntityAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        LocalTrackEntity track,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              INSERT INTO tracks (
                                  source_id, source_type, local_path, title, artist, artist_display, album_artist, album,
                                  year, genre, track_number, disc_number, disc_subtitle, is_compilation,
                                  duration_seconds, bitrate_kbps, sample_rate_hz, bit_depth, channels, codec, quality_tier,
                                  replay_gain_track_db, replay_gain_album_db, directory_path, cover_path, cover_hash,
                                  remote_url, file_size, last_write_time_utc, sort_title, sort_artist, sort_album,
                                  sort_bucket, pinyin_search, is_missing, missing_since_utc, created_at, updated_at
                              )
                              VALUES (
                                  $sourceId, $sourceType, $localPath, $title, $artist, $artistDisplay, $albumArtist, $album,
                                  $year, $genre, $trackNumber, $discNumber, $discSubtitle, $isCompilation,
                                  $durationSeconds, $bitrateKbps, $sampleRateHz, $bitDepth, $channels, $codec, $qualityTier,
                                  $rgTrack, $rgAlbum, $directoryPath, $coverPath, $coverHash,
                                  $remoteUrl, $fileSize, $lastWriteTimeUtc, $sortTitle, $sortArtist, $sortAlbum,
                                  $sortBucket, $pinyinSearch, $isMissing, $missingSinceUtc, $createdAt, $updatedAt
                              )
                              ON CONFLICT(local_path) DO UPDATE SET
                                  source_id = excluded.source_id,
                                  source_type = excluded.source_type,
                                  title = excluded.title,
                                  artist = excluded.artist,
                                  artist_display = excluded.artist_display,
                                  album_artist = excluded.album_artist,
                                  album = excluded.album,
                                  year = excluded.year,
                                  genre = excluded.genre,
                                  track_number = excluded.track_number,
                                  disc_number = excluded.disc_number,
                                  disc_subtitle = excluded.disc_subtitle,
                                  is_compilation = excluded.is_compilation,
                                  duration_seconds = excluded.duration_seconds,
                                  bitrate_kbps = excluded.bitrate_kbps,
                                  sample_rate_hz = excluded.sample_rate_hz,
                                  bit_depth = excluded.bit_depth,
                                  channels = excluded.channels,
                                  codec = excluded.codec,
                                  quality_tier = excluded.quality_tier,
                                  replay_gain_track_db = excluded.replay_gain_track_db,
                                  replay_gain_album_db = excluded.replay_gain_album_db,
                                  directory_path = excluded.directory_path,
                                  cover_path = excluded.cover_path,
                                  cover_hash = excluded.cover_hash,
                                  remote_url = excluded.remote_url,
                                  file_size = excluded.file_size,
                                  last_write_time_utc = excluded.last_write_time_utc,
                                  sort_title = excluded.sort_title,
                                  sort_artist = excluded.sort_artist,
                                  sort_album = excluded.sort_album,
                                  sort_bucket = excluded.sort_bucket,
                                  pinyin_search = excluded.pinyin_search,
                                  is_missing = excluded.is_missing,
                                  missing_since_utc = excluded.missing_since_utc,
                                  updated_at = excluded.updated_at;
                              """;
        AddTrackParameters(command, track);
        await command.ExecuteNonQueryAsync(cancellationToken);

        if (track.Id == 0)
            track.Id = await GetTrackIdByLocalPathAsync(connection, transaction, track.LocalPath, cancellationToken);
    }

    private static async Task UpdateTrackAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        LocalTrackEntity track,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              UPDATE tracks
                              SET source_id = $sourceId,
                                  source_type = $sourceType,
                                  local_path = $localPath,
                                  title = $title,
                                  artist = $artist,
                                  artist_display = $artistDisplay,
                                  album_artist = $albumArtist,
                                  album = $album,
                                  year = $year,
                                  genre = $genre,
                                  track_number = $trackNumber,
                                  disc_number = $discNumber,
                                  disc_subtitle = $discSubtitle,
                                  is_compilation = $isCompilation,
                                  duration_seconds = $durationSeconds,
                                  bitrate_kbps = $bitrateKbps,
                                  sample_rate_hz = $sampleRateHz,
                                  bit_depth = $bitDepth,
                                  channels = $channels,
                                  codec = $codec,
                                  quality_tier = $qualityTier,
                                  replay_gain_track_db = $rgTrack,
                                  replay_gain_album_db = $rgAlbum,
                                  directory_path = $directoryPath,
                                  cover_path = $coverPath,
                                  cover_hash = $coverHash,
                                  remote_url = $remoteUrl,
                                  file_size = $fileSize,
                                  last_write_time_utc = $lastWriteTimeUtc,
                                  sort_title = $sortTitle,
                                  sort_artist = $sortArtist,
                                  sort_album = $sortAlbum,
                                  sort_bucket = $sortBucket,
                                  pinyin_search = $pinyinSearch,
                                  is_missing = $isMissing,
                                  missing_since_utc = $missingSinceUtc,
                                  created_at = $createdAt,
                                  updated_at = $updatedAt
                              WHERE id = $id;
                              """;
        command.Parameters.AddWithValue("$id", track.Id);
        AddTrackParameters(command, track);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> GetTrackIdByLocalPathAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string localPath,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM tracks WHERE local_path = $localPath LIMIT 1;";
        command.Parameters.AddWithValue("$localPath", localPath);
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    private static async Task<long> GetLastInsertRowIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT last_insert_rowid();";
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    private static async Task<LocalTrackEntity?> ReadSingleTrackAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTrackEntity(reader) : null;
    }

    private static LocalLibrarySourceSummary ReadSourceSummary(SqliteDataReader reader)
    {
        return new LocalLibrarySourceSummary(
            Id: reader.GetInt64(reader.GetOrdinal("id")),
            Kind: reader.GetString(reader.GetOrdinal("kind")),
            Name: reader.GetString(reader.GetOrdinal("name")),
            RootRef: reader.GetString(reader.GetOrdinal("root_ref")),
            ServerFingerprint: GetNullableString(reader, "server_fingerprint"),
            IsEnabled: reader.GetInt64(reader.GetOrdinal("is_enabled")) != 0,
            IsOffline: reader.GetInt64(reader.GetOrdinal("is_offline")) != 0,
            ExcludedSubpaths: DeserializeExcludedSubpaths(reader.GetString(reader.GetOrdinal("excluded_subpaths_json"))),
            TrackCount: reader.IsDBNull(reader.GetOrdinal("track_count")) ? 0 : Convert.ToInt32(reader.GetInt64(reader.GetOrdinal("track_count")), CultureInfo.InvariantCulture),
            MissingTrackCount: reader.IsDBNull(reader.GetOrdinal("missing_count")) ? 0 : Convert.ToInt32(reader.GetInt64(reader.GetOrdinal("missing_count")), CultureInfo.InvariantCulture),
            LastScanUtc: CoreStorageContext.ReadNullableDateTime(reader, "last_scan_utc"),
            UpdatedAtUtc: CoreStorageContext.ReadDateTime(reader, "updated_at"));
    }

    private static LocalLibrarySourceEntity ReadSourceEntity(SqliteDataReader reader)
    {
        return new LocalLibrarySourceEntity
        {
            Id = reader.GetInt64(reader.GetOrdinal("id")),
            Kind = reader.GetString(reader.GetOrdinal("kind")),
            Name = reader.GetString(reader.GetOrdinal("name")),
            RootRef = reader.GetString(reader.GetOrdinal("root_ref")),
            ServerFingerprint = GetNullableString(reader, "server_fingerprint"),
            IsEnabled = reader.GetInt64(reader.GetOrdinal("is_enabled")) != 0,
            IsOffline = reader.GetInt64(reader.GetOrdinal("is_offline")) != 0,
            ExcludedSubpathsJson = reader.GetString(reader.GetOrdinal("excluded_subpaths_json")),
            LastScanUtc = CoreStorageContext.ReadNullableDateTime(reader, "last_scan_utc"),
            CreatedAtUtc = CoreStorageContext.ReadDateTime(reader, "created_at"),
            UpdatedAtUtc = CoreStorageContext.ReadDateTime(reader, "updated_at")
        };
    }

    private static LocalPlaylistSummary ReadPlaylistSummary(SqliteDataReader reader)
    {
        return new LocalPlaylistSummary(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("name")),
            GetNullableString(reader, "cover_path"),
            Convert.ToInt32(reader.GetInt64(reader.GetOrdinal("track_count")), CultureInfo.InvariantCulture),
            CoreStorageContext.ReadDateTime(reader, "updated_at"),
            GetNullableString(reader, "kind") ?? PlaylistKindManual,
            GetNullableString(reader, "source_ref"));
    }

    private static LocalTrackItem ReadTrackItem(SqliteDataReader reader)
    {
        var artistDisplay = reader.GetString(reader.GetOrdinal("artist_display"));
        var artist = string.IsNullOrWhiteSpace(artistDisplay)
            ? reader.GetString(reader.GetOrdinal("artist"))
            : artistDisplay;

        var sourceIdOrd = reader.GetOrdinal("source_id");
        var rgTrackOrd = reader.GetOrdinal("replay_gain_track_db");
        var rgAlbumOrd = reader.GetOrdinal("replay_gain_album_db");

        return new LocalTrackItem(
            Id: reader.GetInt64(reader.GetOrdinal("id")),
            Title: reader.GetString(reader.GetOrdinal("title")),
            Artist: artist,
            Album: reader.GetString(reader.GetOrdinal("album")),
            DurationSeconds: reader.GetDouble(reader.GetOrdinal("duration_seconds")),
            SourceType: reader.GetString(reader.GetOrdinal("source_type")),
            LocalPath: reader.GetString(reader.GetOrdinal("local_path")),
            CoverPath: GetNullableString(reader, "cover_path"),
            RemoteUrl: GetNullableString(reader, "remote_url"),
            AlbumArtist: reader.GetString(reader.GetOrdinal("album_artist")),
            Year: reader.GetInt32(reader.GetOrdinal("year")),
            Genre: reader.GetString(reader.GetOrdinal("genre")),
            TrackNumber: reader.GetInt32(reader.GetOrdinal("track_number")),
            DiscNumber: reader.GetInt32(reader.GetOrdinal("disc_number")),
            DiscSubtitle: reader.GetString(reader.GetOrdinal("disc_subtitle")),
            BitrateKbps: reader.GetInt32(reader.GetOrdinal("bitrate_kbps")),
            SampleRateHz: reader.GetInt32(reader.GetOrdinal("sample_rate_hz")),
            BitDepth: reader.GetInt32(reader.GetOrdinal("bit_depth")),
            Channels: reader.GetInt32(reader.GetOrdinal("channels")),
            Codec: reader.GetString(reader.GetOrdinal("codec")),
            QualityTier: (LocalAudioQualityTier)reader.GetInt32(reader.GetOrdinal("quality_tier")),
            FileSize: reader.GetInt64(reader.GetOrdinal("file_size")),
            DirectoryPath: reader.GetString(reader.GetOrdinal("directory_path")),
            SortKey: reader.GetString(reader.GetOrdinal("sort_title")),
            SortBucket: reader.GetString(reader.GetOrdinal("sort_bucket")),
            ReplayGainTrackDb: reader.IsDBNull(rgTrackOrd) ? null : reader.GetDouble(rgTrackOrd),
            ReplayGainAlbumDb: reader.IsDBNull(rgAlbumOrd) ? null : reader.GetDouble(rgAlbumOrd),
            CreatedAtUtc: CoreStorageContext.ReadDateTime(reader, "created_at"),
            IsMissing: reader.GetInt64(reader.GetOrdinal("is_missing")) != 0,
            SourceId: reader.IsDBNull(sourceIdOrd) ? null : reader.GetInt64(sourceIdOrd));
    }

    private static LocalTrackEntity ReadTrackEntity(SqliteDataReader reader)
    {
        var sourceIdOrd = reader.GetOrdinal("source_id");
        var rgTrackOrd = reader.GetOrdinal("replay_gain_track_db");
        var rgAlbumOrd = reader.GetOrdinal("replay_gain_album_db");

        return new LocalTrackEntity
        {
            Id = reader.GetInt64(reader.GetOrdinal("id")),
            SourceId = reader.IsDBNull(sourceIdOrd) ? null : reader.GetInt64(sourceIdOrd),
            SourceType = reader.GetString(reader.GetOrdinal("source_type")),
            LocalPath = reader.GetString(reader.GetOrdinal("local_path")),
            Title = reader.GetString(reader.GetOrdinal("title")),
            Artist = reader.GetString(reader.GetOrdinal("artist")),
            ArtistDisplay = reader.GetString(reader.GetOrdinal("artist_display")),
            AlbumArtist = reader.GetString(reader.GetOrdinal("album_artist")),
            Album = reader.GetString(reader.GetOrdinal("album")),
            Year = reader.GetInt32(reader.GetOrdinal("year")),
            Genre = reader.GetString(reader.GetOrdinal("genre")),
            TrackNumber = reader.GetInt32(reader.GetOrdinal("track_number")),
            DiscNumber = reader.GetInt32(reader.GetOrdinal("disc_number")),
            DiscSubtitle = reader.GetString(reader.GetOrdinal("disc_subtitle")),
            IsCompilation = reader.GetInt64(reader.GetOrdinal("is_compilation")) != 0,
            DurationSeconds = reader.GetDouble(reader.GetOrdinal("duration_seconds")),
            BitrateKbps = reader.GetInt32(reader.GetOrdinal("bitrate_kbps")),
            SampleRateHz = reader.GetInt32(reader.GetOrdinal("sample_rate_hz")),
            BitDepth = reader.GetInt32(reader.GetOrdinal("bit_depth")),
            Channels = reader.GetInt32(reader.GetOrdinal("channels")),
            Codec = reader.GetString(reader.GetOrdinal("codec")),
            QualityTier = (LocalAudioQualityTier)reader.GetInt32(reader.GetOrdinal("quality_tier")),
            ReplayGainTrackDb = reader.IsDBNull(rgTrackOrd) ? null : reader.GetDouble(rgTrackOrd),
            ReplayGainAlbumDb = reader.IsDBNull(rgAlbumOrd) ? null : reader.GetDouble(rgAlbumOrd),
            DirectoryPath = reader.GetString(reader.GetOrdinal("directory_path")),
            CoverPath = GetNullableString(reader, "cover_path"),
            CoverHash = GetNullableString(reader, "cover_hash"),
            RemoteUrl = GetNullableString(reader, "remote_url"),
            FileSize = reader.GetInt64(reader.GetOrdinal("file_size")),
            LastWriteTimeUtc = CoreStorageContext.ReadDateTime(reader, "last_write_time_utc"),
            SortTitle = reader.GetString(reader.GetOrdinal("sort_title")),
            SortArtist = reader.GetString(reader.GetOrdinal("sort_artist")),
            SortAlbum = reader.GetString(reader.GetOrdinal("sort_album")),
            SortBucket = reader.GetString(reader.GetOrdinal("sort_bucket")),
            PinyinSearch = reader.GetString(reader.GetOrdinal("pinyin_search")),
            IsMissing = reader.GetInt64(reader.GetOrdinal("is_missing")) != 0,
            MissingSinceUtc = CoreStorageContext.ReadNullableDateTime(reader, "missing_since_utc"),
            CreatedAtUtc = CoreStorageContext.ReadDateTime(reader, "created_at"),
            UpdatedAtUtc = CoreStorageContext.ReadDateTime(reader, "updated_at")
        };
    }

    private static LocalPlaylistEntity ReadPlaylist(SqliteDataReader reader)
    {
        return new LocalPlaylistEntity
        {
            Id = reader.GetInt64(reader.GetOrdinal("id")),
            Name = reader.GetString(reader.GetOrdinal("name")),
            CoverPath = GetNullableString(reader, "cover_path"),
            Kind = reader.GetString(reader.GetOrdinal("kind")),
            SourceRef = GetNullableString(reader, "source_ref"),
            CreatedAtUtc = CoreStorageContext.ReadDateTime(reader, "created_at"),
            UpdatedAtUtc = CoreStorageContext.ReadDateTime(reader, "updated_at")
        };
    }

    private static void AddSourceParameters(SqliteCommand command, LocalLibrarySourceEntity source)
    {
        command.Parameters.AddWithValue("$kind", source.Kind);
        command.Parameters.AddWithValue("$name", source.Name);
        command.Parameters.AddWithValue("$rootRef", source.RootRef);
        command.Parameters.AddWithValue("$serverFingerprint", DbValue(source.ServerFingerprint));
        command.Parameters.AddWithValue("$isEnabled", source.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$isOffline", source.IsOffline ? 1 : 0);
        command.Parameters.AddWithValue("$excludedJson", string.IsNullOrWhiteSpace(source.ExcludedSubpathsJson) ? "[]" : source.ExcludedSubpathsJson);
        command.Parameters.AddWithValue("$lastScanUtc", source.LastScanUtc.HasValue ? CoreStorageContext.FormatDateTime(source.LastScanUtc.Value) : DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", CoreStorageContext.FormatDateTime(source.CreatedAtUtc));
        command.Parameters.AddWithValue("$updatedAt", CoreStorageContext.FormatDateTime(source.UpdatedAtUtc));
    }

    private static void AddPlaylistParameters(SqliteCommand command, LocalPlaylistEntity playlist)
    {
        command.Parameters.AddWithValue("$name", playlist.Name);
        command.Parameters.AddWithValue("$coverPath", DbValue(playlist.CoverPath));
        command.Parameters.AddWithValue("$kind", playlist.Kind);
        command.Parameters.AddWithValue("$sourceRef", DbValue(playlist.SourceRef));
        command.Parameters.AddWithValue("$createdAt", CoreStorageContext.FormatDateTime(playlist.CreatedAtUtc));
        command.Parameters.AddWithValue("$updatedAt", CoreStorageContext.FormatDateTime(playlist.UpdatedAtUtc));
    }

    private static void AddTrackParameters(SqliteCommand command, LocalTrackEntity track)
    {
        command.Parameters.AddWithValue("$sourceId", track.SourceId.HasValue ? track.SourceId.Value : DBNull.Value);
        command.Parameters.AddWithValue("$sourceType", track.SourceType);
        command.Parameters.AddWithValue("$localPath", track.LocalPath);
        command.Parameters.AddWithValue("$title", track.Title);
        command.Parameters.AddWithValue("$artist", track.Artist);
        command.Parameters.AddWithValue("$artistDisplay", track.ArtistDisplay);
        command.Parameters.AddWithValue("$albumArtist", track.AlbumArtist);
        command.Parameters.AddWithValue("$album", track.Album);
        command.Parameters.AddWithValue("$year", track.Year);
        command.Parameters.AddWithValue("$genre", track.Genre);
        command.Parameters.AddWithValue("$trackNumber", track.TrackNumber);
        command.Parameters.AddWithValue("$discNumber", track.DiscNumber <= 0 ? 1 : track.DiscNumber);
        command.Parameters.AddWithValue("$discSubtitle", track.DiscSubtitle);
        command.Parameters.AddWithValue("$isCompilation", track.IsCompilation ? 1 : 0);
        command.Parameters.AddWithValue("$durationSeconds", track.DurationSeconds);
        command.Parameters.AddWithValue("$bitrateKbps", track.BitrateKbps);
        command.Parameters.AddWithValue("$sampleRateHz", track.SampleRateHz);
        command.Parameters.AddWithValue("$bitDepth", track.BitDepth);
        command.Parameters.AddWithValue("$channels", track.Channels);
        command.Parameters.AddWithValue("$codec", track.Codec);
        command.Parameters.AddWithValue("$qualityTier", (int)track.QualityTier);
        command.Parameters.AddWithValue("$rgTrack", track.ReplayGainTrackDb.HasValue ? track.ReplayGainTrackDb.Value : DBNull.Value);
        command.Parameters.AddWithValue("$rgAlbum", track.ReplayGainAlbumDb.HasValue ? track.ReplayGainAlbumDb.Value : DBNull.Value);
        command.Parameters.AddWithValue("$directoryPath", track.DirectoryPath);
        command.Parameters.AddWithValue("$coverPath", DbValue(track.CoverPath));
        command.Parameters.AddWithValue("$coverHash", DbValue(track.CoverHash));
        command.Parameters.AddWithValue("$remoteUrl", DbValue(track.RemoteUrl));
        command.Parameters.AddWithValue("$fileSize", track.FileSize);
        command.Parameters.AddWithValue("$lastWriteTimeUtc", CoreStorageContext.FormatDateTime(track.LastWriteTimeUtc));
        command.Parameters.AddWithValue("$sortTitle", track.SortTitle);
        command.Parameters.AddWithValue("$sortArtist", track.SortArtist);
        command.Parameters.AddWithValue("$sortAlbum", track.SortAlbum);
        command.Parameters.AddWithValue("$sortBucket", string.IsNullOrWhiteSpace(track.SortBucket) ? "#" : track.SortBucket);
        command.Parameters.AddWithValue("$pinyinSearch", track.PinyinSearch);
        command.Parameters.AddWithValue("$isMissing", track.IsMissing ? 1 : 0);
        command.Parameters.AddWithValue("$missingSinceUtc", track.MissingSinceUtc.HasValue ? CoreStorageContext.FormatDateTime(track.MissingSinceUtc.Value) : DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", CoreStorageContext.FormatDateTime(track.CreatedAtUtc));
        command.Parameters.AddWithValue("$updatedAt", CoreStorageContext.FormatDateTime(track.UpdatedAtUtc));
    }

    private static string SerializeExcludedSubpaths(List<string> paths)
    {
        return JsonSerializer.Serialize(paths, LocalLibraryJsonContext.Default.ListString);
    }

    private static IReadOnlyList<string> DeserializeExcludedSubpaths(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize(json, LocalLibraryJsonContext.Default.ListString) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string? GetNullableString(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static object DbValue(string? value) => string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;

    private static string EscapeLikePattern(string value)
    {
        return value.Replace(@"\", @"\\", StringComparison.Ordinal)
                    .Replace("%", @"\%", StringComparison.Ordinal)
                    .Replace("_", @"\_", StringComparison.Ordinal);
    }
}
