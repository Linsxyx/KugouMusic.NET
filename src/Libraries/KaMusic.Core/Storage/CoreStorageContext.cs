using System.Globalization;
using Microsoft.Data.Sqlite;
using SimpleAudio;

namespace KaMusic.Core.Storage;

/// <summary>
///     实例化应用存储与 SQLite 数据库上下文，彻底替代全局静态路径与连接，支持多实例隔离与并发单测。
/// </summary>
public sealed class CoreStorageContext
{
    public const string DefaultDatabaseFileName = "kugou-player.db";

    private readonly object _schemaGate = new();
    private readonly string _databaseFileName;
    private string _dataDirectory;
    private string _cacheDirectory;
    private string? _initializedDatabasePath;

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

    public string DatabasePath => Path.Combine(DataDirectory, _databaseFileName);

    public string LyricParseCacheDirectory => Path.Combine(CacheDirectory, "lyric-parse-cache");

    public string ImageCacheDirectory => Path.Combine(CacheDirectory, "image-cache");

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
            CreateSchema(path);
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
        var value = reader.GetString(reader.GetOrdinal(name));
        return DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : DateTime.MinValue;
    }

    private static void CreateSchema(string path)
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

        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS kv_store (
                scope TEXT NOT NULL,
                key TEXT NOT NULL,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (scope, key)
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

            CREATE UNIQUE INDEX IF NOT EXISTS IX_tracks_local_path ON tracks (local_path);
            CREATE INDEX IF NOT EXISTS IX_playlists_kind_source_ref ON playlists (kind, source_ref);
            CREATE INDEX IF NOT EXISTS IX_playlist_tracks_playlist_id_position ON playlist_tracks (playlist_id, position);
            CREATE INDEX IF NOT EXISTS IX_playlist_tracks_track_id ON playlist_tracks (track_id);
            """;
        command.ExecuteNonQuery();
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
