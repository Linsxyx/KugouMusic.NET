using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ATL;
using ATL.AudioData;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZLinq;
using Track = ATL.Track;

namespace KaMusic.Core.Library;

public sealed partial class LocalMusicLibraryService
{
    private static readonly string[] CoverFileBaseNames =
    [
        "cover", "folder", "front", "album", "artwork", "thumb"
    ];

    private static readonly string[] CoverFileExtensions =
    [
        ".jpg", ".jpeg", ".png", ".webp"
    ];

    [GeneratedRegex(@"^(?:cd|disc|disk)[\s._-]*\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiscSubfolderRegex();

    public async Task<LocalScanResult> ImportFolderSourceAsync(
        string folderPath,
        IProgress<LocalScanProgress>? progress = null,
        bool forceFullRescan = false,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (!scanner.FolderExists(folderPath))
            throw new DirectoryNotFoundException(folderPath);

        folderPath = scanner.NormalizeFolderPath(folderPath);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);

        var source = await FindSourceByRootRefAsync(connection, null, folderPath, cancellationToken);
        if (source == null)
        {
            var now = DateTime.UtcNow;
            source = new LocalLibrarySourceEntity
            {
                Kind = SourceKindLocalFolder,
                Name = GetFolderName(folderPath),
                RootRef = folderPath,
                IsEnabled = true,
                IsOffline = false,
                ExcludedSubpathsJson = "[]",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            source.Id = await InsertSourceAsync(connection, null, source, cancellationToken);
        }

        return await ScanLocalSourceInternalAsync(
            source,
            legacySongCovers: null,
            progress,
            forceFullRescan,
            cancellationToken);
    }

    public async Task<LocalLibrarySourceSummary> ImportJellyfinSourceAsync(
        JellyfinConnectionOptions options,
        JellyfinLibrary library,
        IProgress<JellyfinImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var serverFingerprint = jellyfinClient.GetServerFingerprint(options.ServerUrl);
        var rootRef = serverFingerprint + ":" + library.Id;
        var audioItems = await jellyfinClient.GetAudioItemsAsync(options, library.Id, progress, cancellationToken);

        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();

        var now = DateTime.UtcNow;
        var source = await FindSourceByRootRefAsync(connection, transaction, rootRef, cancellationToken);
        if (source == null)
        {
            source = new LocalLibrarySourceEntity
            {
                Kind = SourceKindJellyfinLibrary,
                Name = string.IsNullOrWhiteSpace(library.Name) ? "Jellyfin 音乐库" : library.Name.Trim(),
                RootRef = rootRef,
                ServerFingerprint = serverFingerprint,
                IsEnabled = true,
                IsOffline = false,
                ExcludedSubpathsJson = "[]",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            source.Id = await InsertSourceAsync(connection, transaction, source, cancellationToken);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(library.Name) && !string.Equals(library.Name, "Jellyfin 音乐库", StringComparison.Ordinal))
                source.Name = library.Name.Trim();
            source.IsOffline = false;
            source.LastScanUtc = now;
            source.UpdatedAtUtc = now;
            await UpdateSourceAsync(connection, transaction, source, cancellationToken);
        }

        var existingSourceTrackPaths = await GetSourceTrackStateMapAsync(connection, transaction, source.Id, cancellationToken);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var processed = 0;

        foreach (var item in audioItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = await UpsertJellyfinTrackAsync(
                connection,
                transaction,
                source.Id,
                serverFingerprint,
                item,
                cancellationToken);
            seenPaths.Add(track.LocalPath);

            processed++;
            progress?.Report(new JellyfinImportProgress
            {
                Processed = processed,
                Total = audioItems.Count,
                Message = $"正在写入 Jellyfin 曲库 {processed}/{audioItems.Count}"
            });
        }

        // 服务器中已删除的曲目标记 missing（若不在任何自建歌单中则随后可清理或保持软缺失）
        foreach (var (path, existingState) in existingSourceTrackPaths)
        {
            if (seenPaths.Contains(path) || existingState.IsMissing)
                continue;

            await MarkTrackMissingAsync(connection, transaction, existingState.TrackId, now, cancellationToken);
        }

        source.LastScanUtc = now;
        source.UpdatedAtUtc = now;
        await UpdateSourceAsync(connection, transaction, source, cancellationToken);
        await PruneUnownedOrphansAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await GetSourceSummaryByIdAsync(connection, null, source.Id, cancellationToken);
    }

    public async Task<LocalScanResult?> RefreshSourceAsync(
        long sourceId,
        IProgress<LocalScanProgress>? localProgress = null,
        IProgress<JellyfinImportProgress>? jellyfinProgress = null,
        bool forceFullRescan = false,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var source = await GetSourceByIdAsync(connection, null, sourceId, cancellationToken);
        if (source == null)
            return null;

        if (string.Equals(source.Kind, SourceKindLocalFolder, StringComparison.Ordinal))
        {
            return await ScanLocalSourceInternalAsync(
                source,
                legacySongCovers: null,
                localProgress,
                forceFullRescan,
                cancellationToken);
        }

        if (string.Equals(source.Kind, SourceKindJellyfinLibrary, StringComparison.Ordinal))
        {
            var parts = source.RootRef.Split(':', 2);
            if (parts.Length < 2)
                return null;

            var options = _preferences.TryGetJellyfinServer(parts[0]);
            if (options is null)
            {
                _logger.LogWarning("刷新 Jellyfin 源时找不到服务器凭据。 fingerprint={Fingerprint} rootRef={RootRef}", parts[0], source.RootRef);
                return null;
            }

            var updated = await ImportJellyfinSourceAsync(
                options,
                new JellyfinLibrary(parts[1], source.Name),
                jellyfinProgress,
                cancellationToken);

            return new LocalScanResult(updated, updated.TrackCount, 0, updated.TrackCount, 0, updated.MissingTrackCount, false);
        }

        return null;
    }

    public async Task<IReadOnlyList<LocalScanResult>> RefreshAllSourcesAsync(
        IProgress<LocalScanProgress>? localProgress = null,
        IProgress<JellyfinImportProgress>? jellyfinProgress = null,
        bool forceFullRescan = false,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var sources = await GetSourcesAsync(cancellationToken);
        var results = new List<LocalScanResult>(sources.Count);

        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!source.IsEnabled)
                continue;

            try
            {
                var result = await RefreshSourceAsync(
                    source.Id,
                    localProgress,
                    jellyfinProgress,
                    forceFullRescan,
                    cancellationToken);
                if (result != null)
                    results.Add(result);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "刷新音乐库源失败，继续处理其他源。 sourceId={SourceId} name={Name}", source.Id, source.Name);
            }
        }

        return results;
    }

    public async Task RemoveSourceAsync(long sourceId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();

        // 1. 删除源本身（tracks.source_id 通过 ON DELETE SET NULL 自动置空，保留任何被自建歌单引用的曲目）
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "DELETE FROM library_sources WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", sourceId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        // 2. 清理不再属于任何源且未被任何自建歌单引用的孤立曲目
        await PruneUnownedOrphansAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpdateSourceExclusionsAsync(
        long sourceId,
        IReadOnlyList<string> excludedSubpaths,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        var source = await GetSourceByIdAsync(connection, null, sourceId, cancellationToken);
        if (source == null)
            return;

        var normalized = excludedSubpaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizeDirectoryForComparison)
            .Distinct(PathComparer)
            .OrderBy(p => p, PathComparer)
            .ToList();

        source.ExcludedSubpathsJson = SerializeExcludedSubpaths(normalized);
        source.UpdatedAtUtc = DateTime.UtcNow;
        await UpdateSourceAsync(connection, null, source, cancellationToken);

        // 立即重新增量扫描该源，使黑名单变更即时反映到全库视图
        if (string.Equals(source.Kind, SourceKindLocalFolder, StringComparison.Ordinal))
        {
            await ScanLocalSourceInternalAsync(source, null, null, forceFullRescan: false, cancellationToken);
        }
    }

    public async Task<int> CleanMissingTracksAsync(
        bool includePlaylistReferences = false,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();

        var idsToDelete = new List<long>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = includePlaylistReferences
                ? "SELECT id FROM tracks WHERE is_missing = 1;"
                : """
                  SELECT id FROM tracks
                  WHERE is_missing = 1
                    AND NOT EXISTS (SELECT 1 FROM playlist_tracks pt WHERE pt.track_id = tracks.id);
                  """;
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                idsToDelete.Add(reader.GetInt64(0));
        }

        if (idsToDelete.Count > 0)
        {
            await DeleteTracksByIdsAsync(connection, transaction, idsToDelete, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return idsToDelete.Count;
    }

    private async Task<LocalScanResult> ScanLocalSourceInternalAsync(
        LocalLibrarySourceEntity source,
        IReadOnlyDictionary<string, string>? legacySongCovers,
        IProgress<LocalScanProgress>? progress,
        bool forceFullRescan,
        CancellationToken cancellationToken)
    {
        // Phase 0：外接盘/NAS 根目录离线守卫——根目录不可访问时只置 is_offline=1，绝对不删除或软缺失任何既有曲目！
        if (!scanner.FolderExists(source.RootRef))
        {
            _logger.LogWarning("本地目录源根目录当前不可访问，已标记离线并保护既有曲目。 source={Name} path={Path}", source.Name, source.RootRef);
            await using var offlineConn = await _storage.CreateConnectionAsync(cancellationToken);
            source.IsOffline = true;
            source.UpdatedAtUtc = DateTime.UtcNow;
            await UpdateSourceAsync(offlineConn, null, source, cancellationToken);
            var offlineSummary = await GetSourceSummaryByIdAsync(offlineConn, null, source.Id, cancellationToken);
            return new LocalScanResult(offlineSummary, 0, 0, 0, 0, 0, SkippedOffline: true);
        }

        var excludedPaths = DeserializeExcludedSubpaths(source.ExcludedSubpathsJson);

        // 读取该源已存在的曲目快照 (local_path -> size/mtime/isMissing/needsMetadataBackfill)
        Dictionary<string, SourceTrackSnapshot> existingMap;
        await using (var readConn = await _storage.CreateConnectionAsync(cancellationToken))
        {
            existingMap = await GetSourceTrackStateMapAsync(readConn, null, source.Id, cancellationToken);
        }

        // Phase 1：无 SQLite 写锁的纯文件系统快速遍历，按 (file_size, last_write_time_utc) 判定增量跳过
        var phase1 = await Task.Run(() =>
        {
            var foundPaths = new HashSet<string>(PathComparer);
            var toScan = new List<string>();
            var unchangedActiveIds = new List<long>();
            var unchangedReliveIds = new List<long>();
            var skippedUnchanged = 0;

            foreach (var filePath in scanner.EnumerateFiles(source.RootRef, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!LocalMediaAccess.IsContentUri(filePath) && !IsSupportedAudioFile(filePath, null))
                    continue;

                if (excludedPaths.Count > 0 && IsPathExcluded(filePath, source.RootRef, excludedPaths))
                    continue;

                foundPaths.Add(filePath);

                if (!forceFullRescan && existingMap.TryGetValue(filePath, out var snapshot))
                {
                    if (LocalMediaAccess.Exists(filePath))
                    {
                        var info = LocalMediaAccess.GetInfo(filePath);
                        if (!IsSupportedAudioFile(info.DisplayName, info.MimeType))
                        {
                            foundPaths.Remove(filePath);
                            continue;
                        }

                        var sameSize = info.Size == snapshot.FileSize;
                        var sameTime = Math.Abs((info.LastWriteTimeUtc - snapshot.LastWriteTimeUtc).TotalSeconds) < 1.0;
                        var hasV2Metadata = !string.IsNullOrWhiteSpace(snapshot.SortTitle) && !string.IsNullOrWhiteSpace(snapshot.Codec);
                        if (sameSize && sameTime && hasV2Metadata)
                        {
                            skippedUnchanged++;
                            if (snapshot.IsMissing)
                                unchangedReliveIds.Add(snapshot.TrackId);
                            else
                                unchangedActiveIds.Add(snapshot.TrackId);
                            continue;
                        }
                    }
                }

                toScan.Add(filePath);
            }

            return (foundPaths, toScan, unchangedActiveIds, unchangedReliveIds, skippedUnchanged);
        }, cancellationToken);

        var totalFiles = phase1.foundPaths.Count;
        var scannedCount = phase1.skippedUnchanged;
        progress?.Report(new LocalScanProgress
        {
            SourceName = source.Name,
            ScannedFiles = scannedCount,
            TotalFiles = totalFiles,
            SkippedUnchanged = phase1.skippedUnchanged,
            UpdatedFiles = 0,
            Message = totalFiles == 0
                ? $"目录「{source.Name}」未发现音频文件"
                : $"已跳过 {phase1.skippedUnchanged} 首未变更曲目，待扫描 {phase1.toScan.Count} 首"
        });

        // Phase 2：仅对新增/变更文件执行 ATL 8.2.0 扫描
        var coverCache = new Dictionary<string, string?>(PathComparer);
        var scannedTracks = new List<LocalTrackImportData>(phase1.toScan.Count);
        for (var offset = 0; offset < phase1.toScan.Count; offset += LocalImportBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = phase1.toScan.GetRange(offset, Math.Min(LocalImportBatchSize, phase1.toScan.Count - offset));
            var prepared = await PrepareLocalTrackBatchAsync(slice, source.RootRef, legacySongCovers, coverCache, cancellationToken);
            scannedTracks.AddRange(prepared);
            scannedCount += slice.Count;

            progress?.Report(new LocalScanProgress
            {
                SourceName = source.Name,
                ScannedFiles = scannedCount,
                TotalFiles = totalFiles,
                SkippedUnchanged = phase1.skippedUnchanged,
                UpdatedFiles = scannedTracks.Count,
                Message = $"正在扫描「{source.Name}」{scannedCount}/{totalFiles}"
            });
        }

        // Phase 3：短事务写入数据库（软缺失标记 + 已移动文件重连 + 新曲目入库 + 歌手图谱与 FTS5 同步）
        var now = DateTime.UtcNow;
        var relinkedCount = 0;
        var markedMissingCount = 0;

        await using var writeConn = await _storage.CreateConnectionAsync(cancellationToken);
        await using var transaction = writeConn.BeginTransaction();

        // 复活之前标记 missing 但现已回归的未变更文件
        foreach (var trackId in phase1.unchangedReliveIds)
            await ClearTrackMissingAsync(writeConn, transaction, trackId, source.Id, now, cancellationToken);

        // 找出本轮从该源消失（或被黑名单排除）的曲目
        var disappearedIds = new List<long>();
        var excludedDisappearedIds = new List<long>();
        foreach (var (existingPath, snapshot) in existingMap)
        {
            if (phase1.foundPaths.Contains(existingPath))
                continue;

            if (excludedPaths.Count > 0 && IsPathExcluded(existingPath, source.RootRef, excludedPaths))
                excludedDisappearedIds.Add(snapshot.TrackId);
            else if (!snapshot.IsMissing)
                disappearedIds.Add(snapshot.TrackId);
        }

        // 黑名单排除的曲目直接解绑 source_id（若未在自建歌单中则被孤立清理；解除排除时重新扫描回来）
        foreach (var excludedTrackId in excludedDisappearedIds)
            await DetachTrackFromSourceAsync(writeConn, transaction, excludedTrackId, now, cancellationToken);

        // 消失的文件先标记软缺失，供同批及后续扫描自动重连
        foreach (var disappearedId in disappearedIds)
        {
            await MarkTrackMissingAsync(writeConn, transaction, disappearedId, now, cancellationToken);
            markedMissingCount++;
        }

        // 尝试自动重连移动过路径的软缺失曲目（按 file_size + duration + title + album 匹配）
        foreach (var importedTrack in scannedTracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existingAtPath = await GetTrackByLocalPathAsync(writeConn, transaction, importedTrack.FilePath, cancellationToken);
            if (existingAtPath == null)
            {
                var relinkCandidate = await FindMissingTrackForRelinkAsync(
                    writeConn,
                    transaction,
                    importedTrack,
                    cancellationToken);

                if (relinkCandidate != null)
                {
                    await RelinkMovedTrackAsync(writeConn, transaction, relinkCandidate, importedTrack, source.Id, now, cancellationToken);
                    relinkedCount++;
                    continue;
                }
            }

            await UpsertLocalTrackAsync(
                writeConn,
                transaction,
                importedTrack,
                source.Id,
                preserveExistingSourceId: false,
                cancellationToken);
        }

        source.IsOffline = false;
        source.LastScanUtc = now;
        source.UpdatedAtUtc = now;
        await UpdateSourceAsync(writeConn, transaction, source, cancellationToken);

        await PruneUnownedOrphansAsync(writeConn, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var finalSummary = await GetSourceSummaryByIdAsync(writeConn, null, source.Id, cancellationToken);
        progress?.Report(new LocalScanProgress
        {
            SourceName = source.Name,
            ScannedFiles = totalFiles,
            TotalFiles = totalFiles,
            SkippedUnchanged = phase1.skippedUnchanged,
            UpdatedFiles = scannedTracks.Count,
            Message = $"「{source.Name}」扫描完成（{finalSummary.TrackCount} 首）"
        });

        return new LocalScanResult(
            finalSummary,
            totalFiles,
            phase1.skippedUnchanged,
            scannedTracks.Count,
            relinkedCount,
            markedMissingCount,
            SkippedOffline: false);
    }

    private async Task ImportLegacyJsonAsync(CancellationToken cancellationToken)
    {
        var folders = _preferences.GetLegacyLocalFolders();
        if (folders.Count == 0)
            return;

        var migrated = false;
        foreach (var entry in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!scanner.FolderExists(entry.FolderPath))
                continue;

            try
            {
                var normalized = scanner.NormalizeFolderPath(entry.FolderPath);
                await using var connection = await _storage.CreateConnectionAsync(cancellationToken);
                var source = await FindSourceByRootRefAsync(connection, null, normalized, cancellationToken);
                if (source == null)
                {
                    var now = DateTime.UtcNow;
                    source = new LocalLibrarySourceEntity
                    {
                        Kind = SourceKindLocalFolder,
                        Name = string.IsNullOrWhiteSpace(entry.DisplayName) ? GetFolderName(normalized) : entry.DisplayName!,
                        RootRef = normalized,
                        IsEnabled = true,
                        IsOffline = false,
                        ExcludedSubpathsJson = "[]",
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now
                    };
                    source.Id = await InsertSourceAsync(connection, null, source, cancellationToken);
                }

                await ScanLocalSourceInternalAsync(source, entry.SongCoverPaths, null, forceFullRescan: false, cancellationToken);
                _preferences.RemoveLegacyLocalFolder(entry.FolderPath);
                migrated = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.LogWarning(ex, "迁移旧本地歌单失败，保留旧 JSON 条目。 folder={Folder}", entry.FolderPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "迁移旧本地歌单发生异常，保留旧 JSON 条目。 folder={Folder}", entry.FolderPath);
            }
        }

        if (migrated)
            _preferences.Save();
    }

    private async Task<IReadOnlyList<LocalTrackImportData>> PrepareLocalTrackBatchAsync(
        IReadOnlyList<string> filePaths,
        string? sourceRootPath,
        IReadOnlyDictionary<string, string>? legacySongCovers,
        Dictionary<string, string?> folderCoverCache,
        CancellationToken cancellationToken)
    {
        var tasks = new Task<LocalTrackImportData?>[filePaths.Count];
        for (var i = 0; i < filePaths.Count; i++)
        {
            var path = filePaths[i];
            tasks[i] = ReadTrackImportDataAsync(
                path,
                sourceRootPath,
                GetLegacyCover(path, legacySongCovers),
                folderCoverCache,
                cancellationToken);
        }

        return (await Task.WhenAll(tasks)).AsValueEnumerable().OfType<LocalTrackImportData>().ToArray();
    }

    private async Task<LocalTrackImportData?> ReadTrackImportDataAsync(
        string filePath,
        string? sourceRootPath,
        string? explicitCoverPath,
        Dictionary<string, string?> folderCoverCache,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            if (!LocalMediaAccess.Exists(filePath))
                return null;

            var info = LocalMediaAccess.GetInfo(filePath);
            if (!IsSupportedAudioFile(info.DisplayName, info.MimeType))
                return null;

            var metadata = ReadMetadata(filePath, sourceRootPath, info, explicitCoverPath, folderCoverCache);
            return new LocalTrackImportData(filePath, info.Size, info.LastWriteTimeUtc, metadata);
        }, cancellationToken);
    }

    private LocalTrackMetadata ReadMetadata(
        string filePath,
        string? sourceRootPath,
        LocalMediaInfo info,
        string? explicitCoverPath,
        Dictionary<string, string?> folderCoverCache)
    {
        var fallbackTitle = Path.GetFileNameWithoutExtension(info.DisplayName);
        var fallbackCodec = LocalMetadataNormalizer.NormalizeCodec(null, info.DisplayName);
        var externalCover = IsUsableFile(explicitCoverPath)
            ? explicitCoverPath
            : ResolveExternalFolderCover(filePath, sourceRootPath, folderCoverCache);
        var directoryPath = LocalMetadataNormalizer.ExtractDirectoryPath(filePath);

        try
        {
            return LocalMediaAccess.ReadTrack(filePath, track =>
            {
                var title = string.IsNullOrWhiteSpace(track.Title) ? fallbackTitle : track.Title.Trim();
                var rawArtist = track.Artist;
                var rawAlbumArtist = track.AlbumArtist;
                var isCompilation = LocalMetadataNormalizer.IsCompilationFlag(track.AdditionalFields);
                var artistDisplay = LocalMetadataNormalizer.NormalizeArtistDisplay(rawArtist);
                var albumArtist = LocalMetadataNormalizer.ResolveAlbumArtist(rawAlbumArtist, rawArtist, isCompilation);
                var album = track.Album?.Trim() ?? string.Empty;
                var year = track.Year is > 0 and <= 2100
                    ? track.Year.Value
                    : (track.Date?.Year is > 0 and <= 2100 ? track.Date.Value.Year : 0);
                var genre = LocalMetadataNormalizer.ExtractPrimaryGenre(track.Genre);
                var trackNumber = track.TrackNumber is > 0 ? track.TrackNumber.Value : 0;
                var discNumber = track.DiscNumber is > 0 ? track.DiscNumber.Value : 1;
                var discSubtitle = LocalMetadataNormalizer.ExtractDiscSubtitle(track.AdditionalFields);
                var duration = track.DurationMs > 0 ? track.DurationMs / 1000d : track.Duration;

                var codec = LocalMetadataNormalizer.NormalizeCodec(
                    track.AudioFormat?.ShortName ?? track.AudioFormat?.Name,
                    info.DisplayName);
                var isLossless = track.CodecFamily == AudioDataIOFactory.CF_LOSSLESS;
                var bitDepth = track.BitDepth > 0 ? track.BitDepth : 0;
                var sampleRateHz = track.SampleRate > 0 ? (int)Math.Round(track.SampleRate) : 0;
                var bitrateKbps = track.Bitrate > 0 ? track.Bitrate : 0;
                var channels = track.ChannelsArrangement?.NbChannels ?? 0;
                var qualityTier = LocalMetadataNormalizer.ClassifyQualityTier(codec, isLossless, bitDepth, sampleRateHz);

                var rgTrack = LocalMetadataNormalizer.TryParseReplayGainDb(track.AdditionalFields, isAlbum: false);
                var rgAlbum = LocalMetadataNormalizer.TryParseReplayGainDb(track.AdditionalFields, isAlbum: true);

                // 目录封面优先：已有外部封面时绝不触碰 track.EmbeddedPictures，跳过 ATL 二次磁盘读取！
                string? coverPath = externalCover;
                string? coverHash = externalCover is not null ? ComputeStringHash(externalCover) : null;
                if (coverPath is null)
                {
                    var (embeddedUri, embeddedHash) = GetEmbeddedSongCoverSourceAndHash(filePath, track, info.LastWriteTimeUtc.Ticks);
                    coverPath = embeddedUri;
                    coverHash = embeddedHash;
                }

                var contributions = LocalMetadataNormalizer.ExtractArtistContributions(
                    rawAlbumArtist,
                    rawArtist,
                    title,
                    isCompilation);

                return new LocalTrackMetadata(
                    Title: title,
                    Artist: artistDisplay,
                    ArtistDisplay: artistDisplay,
                    AlbumArtist: albumArtist,
                    Album: album,
                    Year: year,
                    Genre: genre,
                    TrackNumber: trackNumber,
                    DiscNumber: discNumber,
                    DiscSubtitle: discSubtitle,
                    IsCompilation: isCompilation,
                    DurationSeconds: duration,
                    BitrateKbps: bitrateKbps,
                    SampleRateHz: sampleRateHz,
                    BitDepth: bitDepth,
                    Channels: channels,
                    Codec: codec,
                    QualityTier: qualityTier,
                    ReplayGainTrackDb: rgTrack,
                    ReplayGainAlbumDb: rgAlbum,
                    DirectoryPath: directoryPath,
                    CoverPath: coverPath,
                    CoverHash: coverHash,
                    ExplicitSortTitle: track.SortTitle,
                    ExplicitSortArtist: string.IsNullOrWhiteSpace(track.SortAlbumArtist) ? track.SortArtist : track.SortAlbumArtist,
                    ExplicitSortAlbum: track.SortAlbum,
                    ArtistContributions: contributions);
            }, info, ScanReadWriteOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取标签失败，已降级为文件名加载。 file={File}", filePath);
        }

        var fallbackQuality = LocalMetadataNormalizer.ClassifyQualityTier(fallbackCodec, null, 0, 0);
        return new LocalTrackMetadata(
            Title: fallbackTitle,
            Artist: LocalMetadataNormalizer.UnknownArtist,
            ArtistDisplay: LocalMetadataNormalizer.UnknownArtist,
            AlbumArtist: LocalMetadataNormalizer.UnknownArtist,
            Album: string.Empty,
            Year: 0,
            Genre: string.Empty,
            TrackNumber: 0,
            DiscNumber: 1,
            DiscSubtitle: string.Empty,
            IsCompilation: false,
            DurationSeconds: 0,
            BitrateKbps: 0,
            SampleRateHz: 0,
            BitDepth: 0,
            Channels: 0,
            Codec: fallbackCodec,
            QualityTier: fallbackQuality,
            ReplayGainTrackDb: null,
            ReplayGainAlbumDb: null,
            DirectoryPath: directoryPath,
            CoverPath: externalCover,
            CoverHash: externalCover is not null ? ComputeStringHash(externalCover) : null,
            ExplicitSortTitle: null,
            ExplicitSortArtist: null,
            ExplicitSortAlbum: null,
            ArtistContributions: [new ParsedArtistContribution(LocalMetadataNormalizer.UnknownArtist, LocalArtistRole.AlbumArtist)]);
    }

    private static string? ResolveExternalFolderCover(
        string filePath,
        string? sourceRootPath,
        Dictionary<string, string?> cache)
    {
        if (LocalMediaAccess.IsContentUri(filePath))
            return null;

        var dir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(dir))
            return null;

        lock (cache)
        {
            if (cache.TryGetValue(dir, out var cached))
                return cached;
        }

        var found = FindCoverInDirectory(dir);
        if (found is null && !string.IsNullOrWhiteSpace(sourceRootPath))
        {
            // 若当前目录为 CD1 / Disc 2 等分碟子目录，向上一层查找专辑封面（但不越出源根目录）
            var dirName = Path.GetFileName(dir);
            var parentDir = Path.GetDirectoryName(dir);
            if (!string.IsNullOrWhiteSpace(dirName) &&
                DiscSubfolderRegex().IsMatch(dirName) &&
                !string.IsNullOrWhiteSpace(parentDir) &&
                IsSameOrSubPath(parentDir, sourceRootPath))
            {
                found = FindCoverInDirectory(parentDir);
            }
        }

        lock (cache)
            cache[dir] = found;

        return found;
    }

    private static string? FindCoverInDirectory(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
                return null;

            string[] files = Directory.GetFiles(directory);
            if (files.Length == 0)
                return null;

            foreach (var baseName in CoverFileBaseNames)
            {
                foreach (var file in files)
                {
                    var ext = Path.GetExtension(file);
                    if (!CoverFileExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var nameWithoutExt = Path.GetFileNameWithoutExtension(file);
                    if (nameWithoutExt.Equals(baseName, StringComparison.OrdinalIgnoreCase))
                        return file;
                }
            }
        }
        catch
        {
            // 忽略无权限目录
        }

        return null;
    }

    private static (string? CoverPath, string? CoverHash) GetEmbeddedSongCoverSourceAndHash(string songPath, Track track, long ticks)
    {
        var picture =
            track.EmbeddedPictures?.AsValueEnumerable()
                 .FirstOrDefault(x => x.PicType == PictureInfo.PIC_TYPE.Front && x.PictureData.Length > 0) ??
            track.EmbeddedPictures?.AsValueEnumerable().FirstOrDefault(x => x.PictureData.Length > 0);

        if (picture == null)
            return (null, null);

        var hashBytes = SHA256.HashData(picture.PictureData);
        var hash = Convert.ToHexString(hashBytes)[..24].ToLowerInvariant();
        return (EmbeddedCoverUri.Build(songPath, ticks), hash);
    }

    private static async Task<string> WriteEmbeddedCoverAsync(
        string audioFilePath,
        string imagePath,
        CancellationToken cancellationToken)
    {
        var imageBytes = await File.ReadAllBytesAsync(imagePath, cancellationToken);
        var hash = Convert.ToHexString(SHA256.HashData(imageBytes))[..24].ToLowerInvariant();
        await Task.Run(() =>
        {
            var track = new Track(audioFilePath);
            var pictures = track.EmbeddedPictures;
            for (var i = pictures.Count - 1; i >= 0; i--)
            {
                if (pictures[i].PicType == PictureInfo.PIC_TYPE.Front)
                    pictures.RemoveAt(i);
            }

            pictures.Insert(0, PictureInfo.fromBinaryData(imageBytes, PictureInfo.PIC_TYPE.Front));
            if (!track.Save())
                throw new IOException($"写入嵌入封面失败: {audioFilePath}");
        }, cancellationToken);

        return hash;
    }

    private static string GetFolderName(string path)
    {
        if (LocalMediaAccess.IsContentUri(path))
        {
            var name = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            var leaf = name[(Math.Max(name.LastIndexOf('/'), name.LastIndexOf(':')) + 1)..];
            return name == "media" || string.IsNullOrWhiteSpace(leaf) ? "设备音乐" : leaf;
        }

        var folder = new DirectoryInfo(path);
        return string.IsNullOrWhiteSpace(folder.Name) ? path : folder.Name;
    }

    private static string? GetLegacyCover(string filePath, IReadOnlyDictionary<string, string>? legacySongCovers)
    {
        if (legacySongCovers == null)
            return null;

        return legacySongCovers.TryGetValue(Path.GetFileName(filePath), out var coverPath) && IsUsableFile(coverPath)
            ? coverPath
            : null;
    }

    private static bool IsUsableFile(string? filePath)
    {
        return !string.IsNullOrWhiteSpace(filePath) && LocalMediaAccess.Exists(filePath);
    }

    private static string ComputeStringHash(string input)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    internal static string NormalizeDirectoryForComparison(string path)
    {
        var trimmed = path.Trim();
        if (LocalMediaAccess.IsContentUri(trimmed))
            return trimmed.TrimEnd('/');

        return trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    internal static bool IsSameOrSubPath(string candidatePath, string basePath)
    {
        var candidate = NormalizeDirectoryForComparison(candidatePath);
        var root = NormalizeDirectoryForComparison(basePath);
        if (candidate.Equals(root, PathComparison))
            return true;

        if (!candidate.StartsWith(root, PathComparison) || candidate.Length <= root.Length)
            return false;

        var sep = candidate[root.Length];
        return sep == Path.DirectorySeparatorChar || sep == Path.AltDirectorySeparatorChar || sep == '/';
    }

    private static bool IsPathExcluded(string filePath, string sourceRoot, IReadOnlyList<string> excludedSubpaths)
    {
        var dir = LocalMetadataNormalizer.ExtractDirectoryPath(filePath);
        if (string.IsNullOrWhiteSpace(dir))
            return false;

        foreach (var rawExcluded in excludedSubpaths)
        {
            if (string.IsNullOrWhiteSpace(rawExcluded))
                continue;

            var excludedFull = Path.IsPathRooted(rawExcluded) || LocalMediaAccess.IsContentUri(rawExcluded)
                ? rawExcluded
                : Path.Combine(sourceRoot, rawExcluded);

            if (IsSameOrSubPath(dir, excludedFull))
                return true;
        }

        return false;
    }

    private sealed record SourceTrackSnapshot(
        long TrackId,
        long FileSize,
        DateTime LastWriteTimeUtc,
        bool IsMissing,
        string SortTitle,
        string Codec);

    private sealed record LocalTrackMetadata(
        string Title,
        string Artist,
        string ArtistDisplay,
        string AlbumArtist,
        string Album,
        int Year,
        string Genre,
        int TrackNumber,
        int DiscNumber,
        string DiscSubtitle,
        bool IsCompilation,
        double DurationSeconds,
        int BitrateKbps,
        int SampleRateHz,
        int BitDepth,
        int Channels,
        string Codec,
        LocalAudioQualityTier QualityTier,
        double? ReplayGainTrackDb,
        double? ReplayGainAlbumDb,
        string DirectoryPath,
        string? CoverPath,
        string? CoverHash,
        string? ExplicitSortTitle,
        string? ExplicitSortArtist,
        string? ExplicitSortAlbum,
        IReadOnlyList<ParsedArtistContribution> ArtistContributions);

    private sealed record LocalTrackImportData(
        string FilePath,
        long FileSize,
        DateTime LastWriteTimeUtc,
        LocalTrackMetadata Metadata);
}
