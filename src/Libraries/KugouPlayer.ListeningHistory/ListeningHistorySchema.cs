using Microsoft.Data.Sqlite;

// 听歌记录表结构与版本迁移：追加到共享的 kugou-player.db，版本号存在独立 meta 表，避免占用全库 user_version。

namespace KugouPlayer.ListeningHistory;

public static class ListeningHistorySchema
{
    public const int CurrentVersion = 2;

    /// <summary>为连接设置并发相关参数：桌面端与 CLI 可能同时写同一个库。</summary>
    public static void ApplyConnectionPragmas(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA busy_timeout = 5000;
            PRAGMA synchronous = NORMAL;
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>建表并迁移到最新版本；可重复调用。</summary>
    public static void EnsureCreated(SqliteConnection connection)
    {
        ApplyConnectionPragmas(connection);

        using (var wal = connection.CreateCommand())
        {
            // WAL 是持久化到库文件的设置，开启后两个进程可以一读一写互不阻塞。
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            wal.ExecuteScalar();
        }

        using var transaction = connection.BeginTransaction();
        using (var meta = connection.CreateCommand())
        {
            meta.Transaction = transaction;
            meta.CommandText =
                """
                CREATE TABLE IF NOT EXISTS listening_meta (
                    key   TEXT NOT NULL PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """;
            meta.ExecuteNonQuery();
        }

        var version = ReadVersion(connection, transaction);
        if (version < 1)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                CREATE TABLE IF NOT EXISTS listening_songs (
                    user_id           TEXT    NOT NULL,
                    song_key          TEXT    NOT NULL,
                    source            TEXT    NOT NULL,
                    name              TEXT    NOT NULL,
                    singer_text       TEXT    NOT NULL DEFAULT '',
                    album_key         TEXT    NULL,
                    album_id          TEXT    NOT NULL DEFAULT '',
                    album_name        TEXT    NOT NULL DEFAULT '',
                    cover             TEXT    NULL,
                    duration_ms       INTEGER NOT NULL DEFAULT 0,
                    hash              TEXT    NOT NULL DEFAULT '',
                    mix_song_id       INTEGER NOT NULL DEFAULT 0,
                    audio_id          INTEGER NOT NULL DEFAULT 0,
                    file_id           INTEGER NOT NULL DEFAULT 0,
                    local_path        TEXT    NULL,
                    remote_url        TEXT    NULL,
                    local_source_type TEXT    NULL,
                    local_track_id    INTEGER NOT NULL DEFAULT 0,
                    updated_at        INTEGER NOT NULL,
                    PRIMARY KEY (user_id, song_key)
                );

                CREATE TABLE IF NOT EXISTS listening_song_artists (
                    user_id     TEXT    NOT NULL,
                    song_key    TEXT    NOT NULL,
                    artist_key  TEXT    NOT NULL,
                    artist_name TEXT    NOT NULL,
                    singer_id   INTEGER NOT NULL DEFAULT 0,
                    avatar      TEXT    NULL,
                    ord         INTEGER NOT NULL,
                    PRIMARY KEY (user_id, song_key, artist_key)
                );

                CREATE TABLE IF NOT EXISTS play_events (
                    id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id     TEXT    NOT NULL,
                    song_key    TEXT    NOT NULL,
                    started_at  INTEGER NOT NULL,
                    local_day   TEXT    NOT NULL,
                    local_hour  INTEGER NOT NULL,
                    listened_ms INTEGER NOT NULL DEFAULT 0,
                    completed   INTEGER NOT NULL DEFAULT 0,
                    client      TEXT    NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_play_events_user_time ON play_events (user_id, started_at DESC);
                CREATE INDEX IF NOT EXISTS ix_play_events_user_day ON play_events (user_id, local_day);
                CREATE INDEX IF NOT EXISTS ix_play_events_user_song ON play_events (user_id, song_key);
                CREATE INDEX IF NOT EXISTS ix_listening_song_artists_artist ON listening_song_artists (user_id, artist_key);
                """;
            command.ExecuteNonQuery();
            WriteVersion(connection, transaction, 1);
        }

        if (version < 2)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                CREATE INDEX IF NOT EXISTS ix_listening_songs_user_album ON listening_songs (user_id, album_key);
                CREATE INDEX IF NOT EXISTS ix_listening_songs_user_mix_song ON listening_songs (user_id, mix_song_id);
                CREATE INDEX IF NOT EXISTS ix_listening_songs_user_lower_hash ON listening_songs (user_id, lower(hash));
                """;
            command.ExecuteNonQuery();
            WriteVersion(connection, transaction, 2);
        }

        transaction.Commit();
    }

    private static int ReadVersion(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM listening_meta WHERE key = 'schema_version';";
        return command.ExecuteScalar() is string text && int.TryParse(text, out var version) ? version : 0;
    }

    private static void WriteVersion(SqliteConnection connection, SqliteTransaction transaction, int version)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO listening_meta (key, value) VALUES ('schema_version', $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$value", version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }
}
