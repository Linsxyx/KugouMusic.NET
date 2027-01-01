using System.Globalization;
using KaMusic.Core.Library;
using Microsoft.Data.Sqlite;
using SimpleAudio;

namespace KaMusic.Core.Storage;

/// <summary>
///     实例化应用存储与 SQLite 数据库上下文，彻底替代全局静态路径与连接，支持多实例隔离与并发单测。
/// </summary>
public sealed class CoreStorageContext
{
    public const string DefaultDatabaseFileName = "kugou-player.db";
    public const int CurrentSchemaVersion = 2;

    private readonly object _schemaGate = new();
    private readonly string _databaseFileName;
    private string _dataDirectory;
    private string _cacheDirectory;
    private string? _initializedDatabasePath;
    private bool _supportsFts5;

    /// <summary>
    ///     进程默认共享存储上下文（供桌面/移动端现有入口兼容使用；测试与 CLI 可直接构造独立实例）。
    /// </summary>
    public static CoreStorageContext Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "kugou"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "kugou"),
        configureAudioCache: false);

    public CoreStorageContext(
        string dataDirectory,
        string cacheDirectory,
        bool configureAudioCache = false,
        string? databaseFileName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);

        _dataDirectory = Path.GetFullPath(dataDirectory);
        _cacheDirectory = Path.GetFullPath(cacheDirectory);
        _databaseFileName = string.IsNullOrWhiteSpace(databaseFileName)
            ? DefaultDatabaseFileName
            : databaseFileName.Trim();
        if (configureAudioCache)
        {
            RemoteAudioCache.ConfigureCacheRoot(Path.Combine(_cacheDirectory, "simple-audio-cache"));
        }
    }

    public string DataDirectory
    {
        get
        {
            lock (_schemaGate)
                return _dataDirectory;
        }
    }

    public string CacheDirectory
    {
        get
        {
            lock (_schemaGate)
                return _cacheDirectory;
        }
    }

    public bool SupportsFts5
    {
        get
        {
            lock (_schemaGate)
                return _supportsFts5;
        }
    }

    public string DatabasePath => Path.Combine(DataDirectory, _databaseFileName);

    public string LyricParseCacheDirectory => Path.Combine(CacheDirectory, "lyric-parse-cache");

    public string ImageCacheDirectory => Path.Combine(CacheDirectory, "image-cache");

    public string LocalCoverCacheDirectory => Path.Combine(CacheDirectory, "local-cover-cache");

    /// <summary>
    ///     重新配置目录（主要用于宿主启动初始化或老测试切换目录）。
    /// </summary>
    public void Configure(string dataDirectory, string cacheDirectory, bool configureAudioCache = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);

        var data = Path.GetFullPath(dataDirectory);
        var cache = Path.GetFullPath(cacheDirectory);
        if (configureAudioCache)
        {
            RemoteAudioCache.ConfigureCacheRoot(Path.Combine(cache, "simple-audio-cache"));
        }

        lock (_schemaGate)
        {
            _dataDirectory = data;
            _cacheDirectory = cache;
        }
    }

    public SqliteConnection CreateConnection() => CreateConnection(DatabasePath);

    private static SqliteConnection CreateConnection(string path)
    {
        var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        ApplyConnectionPragmas(connection);
        return connection;
    }

    public async Task<SqliteConnection> CreateConnectionAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection($"Data Source={DatabasePath}");
        await connection.OpenAsync(cancellationToken);
        await ApplyConnectionPragmasAsync(connection, cancellationToken);
        return connection;
    }

    public void EnsureDatabaseCreated()
    {
        lock (_schemaGate)
        {
            var path = Path.Combine(_dataDirectory, _databaseFileName);
            if (_initializedDatabasePath == path && File.Exists(path))
                return;

            // Only cache successful setup. Switching storage roots must initialize the new database.
            _supportsFts5 = CreateOrMigrateSchema(path);
            RestrictFileAccess(path);
            _initializedDatabasePath = path;
        }
    }

    /// <summary>
    ///     主动释放 SQLite 连接池，避免退出或清理临时目录时被占用。
    /// </summary>
    public void CloseAllPools()
    {
        try
        {
            lock (_schemaGate)
            {
                _initializedDatabasePath = null;
                SqliteConnection.ClearAllPools();
            }
        }
        catch
        {
            // Best-effort cleanup during shutdown.
        }
    }

    public static string FormatDateTime(DateTime value)
    {
        return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }

    public static DateTime ReadDateTime(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        if (reader.IsDBNull(ordinal))
            return DateTime.MinValue;

        var value = reader.GetString(ordinal);
        return DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : DateTime.MinValue;
    }

    public static DateTime? ReadNullableDateTime(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        if (reader.IsDBNull(ordinal))
            return null;

        var value = reader.GetString(ordinal);
        return DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static bool CreateOrMigrateSchema(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);

        using var connection = CreateConnection(path);
        // WAL 为持久化至库文件的日志模式，仅在建库初始化时设置一次，避免并发连接反复切换触发锁竞争。
        using (var walCommand = connection.CreateCommand())
        {
            walCommand.CommandText = "PRAGMA journal_mode = WAL;";
            walCommand.ExecuteScalar();
        }

        // 1. 基础表与 v2 新增表（全部 IF NOT EXISTS，幂等安全）
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                CREATE TABLE IF NOT EXISTS kv_store (
                    scope TEXT NOT NULL,
                    key TEXT NOT NULL,
                    value TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    PRIMARY KEY (scope, key)
                );

                CREATE TABLE IF NOT EXISTS library_sources (
                    id INTEGER NOT NULL CONSTRAINT PK_library_sources PRIMARY KEY AUTOINCREMENT,
                    kind TEXT NOT NULL,
                    name TEXT NOT NULL,
                    root_ref TEXT NOT NULL,
                    server_fingerprint TEXT NULL,
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    is_offline INTEGER NOT NULL DEFAULT 0,
                    excluded_subpaths_json TEXT NOT NULL DEFAULT '[]',
                    last_scan_utc TEXT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS tracks (
                    id INTEGER NOT NULL CONSTRAINT PK_tracks PRIMARY KEY AUTOINCREMENT,
                    source_type TEXT NOT NULL,
                    local_path TEXT NOT NULL,
                    title TEXT NOT NULL,
                    artist TEXT NOT NULL,
                    album TEXT NOT NULL,
                    duration_seconds REAL NOT NULL,
                    cover_path TEXT NULL,
                    remote_url TEXT NULL,
                    file_size INTEGER NOT NULL,
                    last_write_time_utc TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS playlists (
                    id INTEGER NOT NULL CONSTRAINT PK_playlists PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL,
                    cover_path TEXT NULL,
                    kind TEXT NOT NULL,
                    source_ref TEXT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS playlist_tracks (
                    playlist_id INTEGER NOT NULL,
                    track_id INTEGER NOT NULL,
                    position INTEGER NOT NULL,
                    added_at TEXT NOT NULL,
                    CONSTRAINT PK_playlist_tracks PRIMARY KEY (playlist_id, track_id),
                    CONSTRAINT FK_playlist_tracks_playlists_playlist_id FOREIGN KEY (playlist_id) REFERENCES playlists (id) ON DELETE CASCADE,
                    CONSTRAINT FK_playlist_tracks_tracks_track_id FOREIGN KEY (track_id) REFERENCES tracks (id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS artists (
                    id INTEGER NOT NULL CONSTRAINT PK_artists PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL,
                    normalized_name TEXT NOT NULL,
                    sort_key TEXT NOT NULL,
                    sort_bucket TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS track_artists (
                    track_id INTEGER NOT NULL,
                    artist_id INTEGER NOT NULL,
                    role INTEGER NOT NULL,
                    ord INTEGER NOT NULL DEFAULT 0,
                    CONSTRAINT PK_track_artists PRIMARY KEY (track_id, artist_id, role),
                    CONSTRAINT FK_track_artists_tracks_track_id FOREIGN KEY (track_id) REFERENCES tracks (id) ON DELETE CASCADE,
                    CONSTRAINT FK_track_artists_artists_artist_id FOREIGN KEY (artist_id) REFERENCES artists (id) ON DELETE CASCADE
                );
                """;
            command.ExecuteNonQuery();
        }

        // 2. 幂等补齐 tracks v2 扩展列
        EnsureTrackV2Columns(connection);

        // 3. 索引
        using (var idxCommand = connection.CreateCommand())
        {
            idxCommand.CommandText =
                """
                CREATE UNIQUE INDEX IF NOT EXISTS IX_tracks_local_path ON tracks (local_path);
                CREATE UNIQUE INDEX IF NOT EXISTS IX_library_sources_root_ref ON library_sources (root_ref);
                CREATE UNIQUE INDEX IF NOT EXISTS IX_artists_normalized_name ON artists (normalized_name);
                CREATE INDEX IF NOT EXISTS IX_playlists_kind_source_ref ON playlists (kind, source_ref);
                CREATE INDEX IF NOT EXISTS IX_playlist_tracks_playlist_id_position ON playlist_tracks (playlist_id, position);
                CREATE INDEX IF NOT EXISTS IX_playlist_tracks_track_id ON playlist_tracks (track_id);
                CREATE INDEX IF NOT EXISTS IX_tracks_source_id ON tracks (source_id);
                CREATE INDEX IF NOT EXISTS IX_tracks_directory_path ON tracks (directory_path);
                CREATE INDEX IF NOT EXISTS IX_tracks_album_artist_album ON tracks (album_artist, album);
                CREATE INDEX IF NOT EXISTS IX_tracks_quality_tier ON tracks (quality_tier);
                CREATE INDEX IF NOT EXISTS IX_tracks_year ON tracks (year);
                CREATE INDEX IF NOT EXISTS IX_tracks_created_at ON tracks (created_at);
                CREATE INDEX IF NOT EXISTS IX_tracks_sort_bucket ON tracks (sort_bucket);
                CREATE INDEX IF NOT EXISTS IX_tracks_is_missing ON tracks (is_missing);
                CREATE INDEX IF NOT EXISTS IX_track_artists_artist_role ON track_artists (artist_id, role);
                """;
            idxCommand.ExecuteNonQuery();
        }

        // 4. 探测并建立 FTS5 索引（系统 libsqlite3 缺少 FTS5 时无缝降级，不建触发器以避免跨环境写失败）
        var supportsFts5 = TryEnsureFts5Table(connection);

        // 5. 检查 PRAGMA user_version 并执行 v1 -> v2 无损数据迁移
        var version = ReadUserVersion(connection);
        if (version < CurrentSchemaVersion)
        {
            MigrateV1ToV2(connection);
            SetUserVersion(connection, CurrentSchemaVersion);
        }

        return supportsFts5;
    }

    private static void EnsureTrackV2Columns(SqliteConnection connection)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(tracks);";
            using var reader = info.ExecuteReader();
            while (reader.Read())
                existing.Add(reader.GetString(1));
        }

        var requiredColumns = new (string Name, string Definition)[]
        {
            ("source_id", "INTEGER NULL REFERENCES library_sources(id) ON DELETE SET NULL"),
            ("album_artist", "TEXT NOT NULL DEFAULT ''"),
            ("artist_display", "TEXT NOT NULL DEFAULT ''"),
            ("year", "INTEGER NOT NULL DEFAULT 0"),
            ("genre", "TEXT NOT NULL DEFAULT ''"),
            ("track_number", "INTEGER NOT NULL DEFAULT 0"),
            ("disc_number", "INTEGER NOT NULL DEFAULT 1"),
            ("disc_subtitle", "TEXT NOT NULL DEFAULT ''"),
            ("is_compilation", "INTEGER NOT NULL DEFAULT 0"),
            ("bitrate_kbps", "INTEGER NOT NULL DEFAULT 0"),
            ("sample_rate_hz", "INTEGER NOT NULL DEFAULT 0"),
            ("bit_depth", "INTEGER NOT NULL DEFAULT 0"),
            ("channels", "INTEGER NOT NULL DEFAULT 0"),
            ("codec", "TEXT NOT NULL DEFAULT ''"),
            ("quality_tier", "INTEGER NOT NULL DEFAULT 0"),
            ("replay_gain_track_db", "REAL NULL"),
            ("replay_gain_album_db", "REAL NULL"),
            ("directory_path", "TEXT NOT NULL DEFAULT ''"),
            ("cover_hash", "TEXT NULL"),
            ("sort_title", "TEXT NOT NULL DEFAULT ''"),
            ("sort_artist", "TEXT NOT NULL DEFAULT ''"),
            ("sort_album", "TEXT NOT NULL DEFAULT ''"),
            ("sort_bucket", "TEXT NOT NULL DEFAULT '#'"),
            ("pinyin_search", "TEXT NOT NULL DEFAULT ''"),
            ("is_missing", "INTEGER NOT NULL DEFAULT 0"),
            ("missing_since_utc", "TEXT NULL")
        };

        foreach (var (name, definition) in requiredColumns)
        {
            if (existing.Contains(name))
                continue;

            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE tracks ADD COLUMN {name} {definition};";
            alter.ExecuteNonQuery();
        }
    }

    private static bool TryEnsureFts5Table(SqliteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                CREATE VIRTUAL TABLE IF NOT EXISTS tracks_fts USING fts5(
                    title,
                    artist_display,
                    album_artist,
                    album,
                    genre,
                    pinyin_search
                );
                """;
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static void MigrateV1ToV2(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();

        // 1. 迁移旧 ImportedFolder 歌单 -> library_sources(kind='LocalFolder')
        var legacyFolders = new List<(long PlaylistId, string Name, string RootRef, string CreatedAt, string UpdatedAt)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText =
                """
                SELECT id, name, source_ref, created_at, updated_at
                FROM playlists
                WHERE kind = 'ImportedFolder' AND source_ref IS NOT NULL AND source_ref <> '';
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                legacyFolders.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4)));
            }
        }

        foreach (var folder in legacyFolders)
        {
            var sourceId = UpsertMigratedSource(
                connection,
                transaction,
                LocalMusicLibraryService.SourceKindLocalFolder,
                folder.Name,
                folder.RootRef,
                serverFingerprint: null,
                folder.CreatedAt,
                folder.UpdatedAt);

            using var linkTracks = connection.CreateCommand();
            linkTracks.Transaction = transaction;
            linkTracks.CommandText =
                """
                UPDATE tracks
                SET source_id = $sourceId
                WHERE source_id IS NULL
                  AND id IN (SELECT track_id FROM playlist_tracks WHERE playlist_id = $playlistId);
                """;
            linkTracks.Parameters.AddWithValue("$sourceId", sourceId);
            linkTracks.Parameters.AddWithValue("$playlistId", folder.PlaylistId);
            linkTracks.ExecuteNonQuery();
        }

        // 2. 迁移旧 JellyfinLibrary 专辑歌单 -> 按 fingerprint:libraryId 归并为 library_sources(kind='JellyfinLibrary')
        var legacyJellyfinPlaylists = new List<(long PlaylistId, string SourceRef, string CreatedAt, string UpdatedAt)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText =
                """
                SELECT id, source_ref, created_at, updated_at
                FROM playlists
                WHERE kind = 'JellyfinLibrary' AND source_ref IS NOT NULL AND source_ref <> '';
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                legacyJellyfinPlaylists.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3)));
            }
        }

        var jellyfinSourceCache = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var jf in legacyJellyfinPlaylists)
        {
            var parts = jf.SourceRef.Split(':', 3);
            if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                continue;

            var rootRef = parts[0] + ":" + parts[1];
            if (!jellyfinSourceCache.TryGetValue(rootRef, out var sourceId))
            {
                sourceId = UpsertMigratedSource(
                    connection,
                    transaction,
                    LocalMusicLibraryService.SourceKindJellyfinLibrary,
                    "Jellyfin 音乐库",
                    rootRef,
                    serverFingerprint: parts[0],
                    jf.CreatedAt,
                    jf.UpdatedAt);
                jellyfinSourceCache[rootRef] = sourceId;
            }

            using var linkTracks = connection.CreateCommand();
            linkTracks.Transaction = transaction;
            linkTracks.CommandText =
                """
                UPDATE tracks
                SET source_id = $sourceId
                WHERE source_id IS NULL
                  AND id IN (SELECT track_id FROM playlist_tracks WHERE playlist_id = $playlistId);
                """;
            linkTracks.Parameters.AddWithValue("$sourceId", sourceId);
            linkTracks.Parameters.AddWithValue("$playlistId", jf.PlaylistId);
            linkTracks.ExecuteNonQuery();
        }

        // 3. 删除不再作为“歌单”存在的系统源占位行（ON DELETE CASCADE 自动清 playlist_tracks；tracks 与 Manual 歌单 100% 保留）
        using (var cleanup = connection.CreateCommand())
        {
            cleanup.Transaction = transaction;
            cleanup.CommandText = "DELETE FROM playlists WHERE kind IN ('ImportedFolder', 'JellyfinLibrary');";
            cleanup.ExecuteNonQuery();
        }

        // 4. 为已有老曲目回填 artist_display / album_artist 基础值（完整拼音/歌手关联表由 LocalMusicLibraryService 初始化补齐）
        using (var backfill = connection.CreateCommand())
        {
            backfill.Transaction = transaction;
            backfill.CommandText =
                """
                UPDATE tracks
                SET artist_display = CASE WHEN artist_display = '' THEN artist ELSE artist_display END,
                    album_artist = CASE WHEN album_artist = '' THEN artist ELSE album_artist END;
                """;
            backfill.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static long UpsertMigratedSource(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string kind,
        string name,
        string rootRef,
        string? serverFingerprint,
        string createdAt,
        string updatedAt)
    {
        using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText =
                """
                INSERT INTO library_sources (
                    kind, name, root_ref, server_fingerprint, is_enabled, is_offline,
                    excluded_subpaths_json, created_at, updated_at
                )
                VALUES (
                    $kind, $name, $rootRef, $serverFingerprint, 1, 0, '[]', $createdAt, $updatedAt
                )
                ON CONFLICT(root_ref) DO UPDATE SET
                    updated_at = excluded.updated_at;
                """;
            upsert.Parameters.AddWithValue("$kind", kind);
            upsert.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(name) ? rootRef : name);
            upsert.Parameters.AddWithValue("$rootRef", rootRef);
            upsert.Parameters.AddWithValue("$serverFingerprint", string.IsNullOrWhiteSpace(serverFingerprint) ? DBNull.Value : serverFingerprint);
            upsert.Parameters.AddWithValue("$createdAt", createdAt);
            upsert.Parameters.AddWithValue("$updatedAt", updatedAt);
            upsert.ExecuteNonQuery();
        }

        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT id FROM library_sources WHERE root_ref = $rootRef LIMIT 1;";
        select.Parameters.AddWithValue("$rootRef", rootRef);
        return (long)(select.ExecuteScalar() ?? 0L);
    }

    private static int ReadUserVersion(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
    }

    private static void SetUserVersion(SqliteConnection connection, int version)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA user_version = {version};";
        cmd.ExecuteNonQuery();
    }

    private static void RestrictFileAccess(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
            return;

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Best effort: older file systems may not support Unix file modes.
        }
    }

    private static void ApplyConnectionPragmas(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            PRAGMA synchronous = NORMAL;
            """;
        command.ExecuteNonQuery();
    }

    private static async Task ApplyConnectionPragmasAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            PRAGMA synchronous = NORMAL;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
