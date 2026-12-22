using System.Globalization;
using Microsoft.Data.Sqlite;

// 听歌记录写入层：播放开始插入事件行、结算时累加实听时长、删除 / 清空 / 旧数据迁移。所有方法同步执行，由调用方放到后台线程。

namespace KugouPlayer.ListeningHistory;

public sealed class ListeningHistoryStore
{
    private readonly Func<SqliteConnection> _openConnection;
    private readonly TimeZoneInfo _timeZone;
    private readonly Lock _schemaLock = new();
    private volatile bool _schemaReady;

    /// <param name="openConnection">返回已打开连接的工厂（SQLite 提供程序初始化由宿主负责）。</param>
    /// <param name="timeZone">计算 local_day / local_hour 用的时区，默认本机时区。</param>
    public ListeningHistoryStore(Func<SqliteConnection> openConnection, TimeZoneInfo? timeZone = null)
    {
        _openConnection = openConnection;
        _timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    internal TimeZoneInfo TimeZone => _timeZone;

    /// <summary>打开连接并确保表结构就绪。</summary>
    internal SqliteConnection Open()
    {
        var connection = _openConnection();
        if (_schemaReady)
        {
            ListeningHistorySchema.ApplyConnectionPragmas(connection);
            return connection;
        }

        lock (_schemaLock)
        {
            if (!_schemaReady)
            {
                ListeningHistorySchema.EnsureCreated(connection);
                _schemaReady = true;
            }
            else
            {
                ListeningHistorySchema.ApplyConnectionPragmas(connection);
            }
        }

        return connection;
    }

    /// <summary>记录一次播放开始：写入 / 更新歌曲快照并插入事件行，返回事件 ID。</summary>
    public long BeginPlay(string userId, ListeningTrack track, DateTimeOffset startedAt, string client)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        UpsertSong(connection, transaction, userId, track, startedAt);
        var id = InsertEvent(connection, transaction, userId, track.SongKey, startedAt, 0, false, client);
        transaction.Commit();
        return id;
    }

    /// <summary>为事件累加实听毫秒数。</summary>
    public void AddListenTime(long eventId, long listenedMs)
    {
        if (eventId <= 0 || listenedMs <= 0)
            return;

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE play_events SET listened_ms = listened_ms + $delta WHERE id = $id;";
        command.Parameters.AddWithValue("$delta", listenedMs);
        command.Parameters.AddWithValue("$id", eventId);
        command.ExecuteNonQuery();
    }

    /// <summary>标记事件为完整播完（自然结束或自动过渡到下一首）。</summary>
    public void MarkCompleted(long eventId)
    {
        if (eventId <= 0)
            return;

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE play_events SET completed = 1 WHERE id = $id;";
        command.Parameters.AddWithValue("$id", eventId);
        command.ExecuteNonQuery();
    }

    /// <summary>从历史中删除一首歌的全部事件，返回删除的事件数。</summary>
    public int DeleteSong(string userId, string songKey)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        int deleted;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM play_events WHERE user_id = $user AND song_key = $song;";
            command.Parameters.AddWithValue("$user", userId);
            command.Parameters.AddWithValue("$song", songKey);
            deleted = command.ExecuteNonQuery();
        }

        PruneOrphans(connection, transaction, userId);
        transaction.Commit();
        return deleted;
    }

    /// <summary>
    ///     按曲目身份删除本机历史（除精确匹配 <paramref name="songKey" /> 外，还会清掉同一 <paramref name="mixSongId" />
    ///     或同 <paramref name="hash" /> 的在线历史旧键，避免历史迁移/回填后残留重复条目）。
    /// </summary>
    public int DeleteSongByIdentity(string userId, string? songKey, long mixSongId, string? hash)
    {
        var normalizedKey = string.IsNullOrWhiteSpace(songKey) ? null : songKey.Trim();
        var normalizedHash = string.IsNullOrWhiteSpace(hash) ? null : hash.Trim().ToLowerInvariant();
        if (normalizedKey is null && mixSongId <= 0 && normalizedHash is null)
            return 0;

        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        var keysToDelete = new HashSet<string>(StringComparer.Ordinal);
        if (normalizedKey is not null)
            keysToDelete.Add(normalizedKey);

        if (mixSongId > 0)
            keysToDelete.Add("kg:" + mixSongId.ToString(CultureInfo.InvariantCulture));

        if (mixSongId > 0 || normalizedHash is not null)
        {
            using var find = connection.CreateCommand();
            find.Transaction = transaction;
            var conditions = new List<string>(2);
            if (mixSongId > 0)
            {
                conditions.Add("mix_song_id = $mixSongId");
                find.Parameters.AddWithValue("$mixSongId", mixSongId);
            }

            if (normalizedHash is not null)
            {
                conditions.Add("(source = 'online' AND lower(hash) = $hash)");
                find.Parameters.AddWithValue("$hash", normalizedHash);
            }

            find.CommandText =
                $"SELECT song_key FROM listening_songs WHERE user_id = $user AND ({string.Join(" OR ", conditions)});";
            find.Parameters.AddWithValue("$user", userId);
            using var reader = find.ExecuteReader();
            while (reader.Read())
            {
                var found = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(found))
                    keysToDelete.Add(found);
            }
        }

        if (keysToDelete.Count == 0)
        {
            transaction.Commit();
            return 0;
        }

        var deleted = 0;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM play_events WHERE user_id = $user AND song_key = $song;";
            var userParam = command.Parameters.Add("$user", SqliteType.Text);
            var songParam = command.Parameters.Add("$song", SqliteType.Text);
            userParam.Value = userId;

            foreach (var key in keysToDelete)
            {
                songParam.Value = key;
                deleted += command.ExecuteNonQuery();
            }
        }

        PruneOrphans(connection, transaction, userId);
        transaction.Commit();
        return deleted;
    }

    /// <summary>删除时间范围内的事件；<paramref name="range" /> 为 null 时删除该用户全部记录。</summary>
    public int DeleteRange(string userId, ListeningRange? range)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        int deleted;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = range is null
                ? "DELETE FROM play_events WHERE user_id = $user;"
                : $"DELETE FROM play_events WHERE user_id = $user AND {range.Value.SqlFilter("local_day")};";
            command.Parameters.AddWithValue("$user", userId);
            range?.AddParameters(command);
            deleted = command.ExecuteNonQuery();
        }

        PruneOrphans(connection, transaction, userId);
        transaction.Commit();
        return deleted;
    }

    /// <summary>导入旧版播放历史（实听时长为 0），在单个事务内完成，返回导入条数。</summary>
    public int ImportLegacy(string userId, IEnumerable<(ListeningTrack Track, DateTimeOffset PlayedAt)> items)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var count = 0;
        foreach (var (track, playedAt) in items)
        {
            UpsertSong(connection, transaction, userId, track, playedAt);
            InsertEvent(connection, transaction, userId, track.SongKey, playedAt, 0, false, ListeningClients.Migrated);
            count++;
        }

        transaction.Commit();
        return count;
    }

    private long InsertEvent(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string userId,
        string songKey,
        DateTimeOffset startedAt,
        long listenedMs,
        bool completed,
        string client)
    {
        var local = TimeZoneInfo.ConvertTime(startedAt, _timeZone);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO play_events (user_id, song_key, started_at, local_day, local_hour, listened_ms, completed, client)
            VALUES ($user, $song, $startedAt, $day, $hour, $listened, $completed, $client);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$song", songKey);
        command.Parameters.AddWithValue("$startedAt", startedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$day", ListeningRange.FormatDay(DateOnly.FromDateTime(local.DateTime)));
        command.Parameters.AddWithValue("$hour", local.Hour);
        command.Parameters.AddWithValue("$listened", listenedMs);
        command.Parameters.AddWithValue("$completed", completed ? 1 : 0);
        command.Parameters.AddWithValue("$client", client);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void UpsertSong(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string userId,
        ListeningTrack track,
        DateTimeOffset updatedAt)
    {
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO listening_songs (
                    user_id, song_key, source, name, singer_text, album_key, album_id, album_name, cover, duration_ms,
                    hash, mix_song_id, audio_id, file_id, local_path, remote_url, local_source_type, local_track_id, updated_at)
                VALUES (
                    $user, $song, $source, $name, $singer, $albumKey, $albumId, $albumName, $cover, $duration,
                    $hash, $mix, $audio, $file, $localPath, $remoteUrl, $localSourceType, $localTrackId, $updatedAt)
                ON CONFLICT(user_id, song_key) DO UPDATE SET
                    source            = excluded.source,
                    name              = excluded.name,
                    singer_text       = CASE WHEN excluded.singer_text <> '' THEN excluded.singer_text ELSE listening_songs.singer_text END,
                    album_key         = COALESCE(excluded.album_key, listening_songs.album_key),
                    album_id          = CASE WHEN excluded.album_id <> '' THEN excluded.album_id ELSE listening_songs.album_id END,
                    album_name        = CASE WHEN excluded.album_name <> '' THEN excluded.album_name ELSE listening_songs.album_name END,
                    cover             = COALESCE(excluded.cover, listening_songs.cover),
                    duration_ms       = CASE WHEN excluded.duration_ms > 0 THEN excluded.duration_ms ELSE listening_songs.duration_ms END,
                    hash              = CASE WHEN excluded.hash <> '' THEN excluded.hash ELSE listening_songs.hash END,
                    mix_song_id       = CASE WHEN excluded.mix_song_id > 0 THEN excluded.mix_song_id ELSE listening_songs.mix_song_id END,
                    audio_id          = CASE WHEN excluded.audio_id > 0 THEN excluded.audio_id ELSE listening_songs.audio_id END,
                    file_id           = CASE WHEN excluded.file_id > 0 THEN excluded.file_id ELSE listening_songs.file_id END,
                    local_path        = COALESCE(excluded.local_path, listening_songs.local_path),
                    remote_url        = COALESCE(excluded.remote_url, listening_songs.remote_url),
                    local_source_type = COALESCE(excluded.local_source_type, listening_songs.local_source_type),
                    local_track_id    = CASE WHEN excluded.local_track_id > 0 THEN excluded.local_track_id ELSE listening_songs.local_track_id END,
                    updated_at        = MAX(excluded.updated_at, listening_songs.updated_at);
                """;
            command.Parameters.AddWithValue("$user", userId);
            command.Parameters.AddWithValue("$song", track.SongKey);
            command.Parameters.AddWithValue("$source", ListeningSourceNames.ToStorage(track.Source));
            command.Parameters.AddWithValue("$name", track.Name);
            command.Parameters.AddWithValue("$singer", track.SingerText);
            command.Parameters.AddWithValue("$albumKey", (object?)track.AlbumKey ?? DBNull.Value);
            command.Parameters.AddWithValue("$albumId", track.AlbumId);
            command.Parameters.AddWithValue("$albumName", track.AlbumName);
            command.Parameters.AddWithValue("$cover", (object?)track.Cover ?? DBNull.Value);
            command.Parameters.AddWithValue("$duration", track.DurationMs);
            command.Parameters.AddWithValue("$hash", track.Hash);
            command.Parameters.AddWithValue("$mix", track.MixSongId);
            command.Parameters.AddWithValue("$audio", track.AudioId);
            command.Parameters.AddWithValue("$file", track.FileId);
            command.Parameters.AddWithValue("$localPath", (object?)track.LocalPath ?? DBNull.Value);
            command.Parameters.AddWithValue("$remoteUrl", (object?)track.RemoteUrl ?? DBNull.Value);
            command.Parameters.AddWithValue("$localSourceType", (object?)track.LocalSourceType ?? DBNull.Value);
            command.Parameters.AddWithValue("$localTrackId", track.LocalTrackId);
            command.Parameters.AddWithValue("$updatedAt", updatedAt.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }

        if (track.Artists.Count == 0)
            return;

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM listening_song_artists WHERE user_id = $user AND song_key = $song;";
            delete.Parameters.AddWithValue("$user", userId);
            delete.Parameters.AddWithValue("$song", track.SongKey);
            delete.ExecuteNonQuery();
        }

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT OR IGNORE INTO listening_song_artists (user_id, song_key, artist_key, artist_name, singer_id, avatar, ord)
            VALUES ($user, $song, $key, $name, $singerId, $avatar, $ord);
            """;
        var pUser = insert.Parameters.Add("$user", SqliteType.Text);
        var pSong = insert.Parameters.Add("$song", SqliteType.Text);
        var pKey = insert.Parameters.Add("$key", SqliteType.Text);
        var pName = insert.Parameters.Add("$name", SqliteType.Text);
        var pSingerId = insert.Parameters.Add("$singerId", SqliteType.Integer);
        var pAvatar = insert.Parameters.Add("$avatar", SqliteType.Text);
        var pOrd = insert.Parameters.Add("$ord", SqliteType.Integer);
        for (var i = 0; i < track.Artists.Count; i++)
        {
            var artist = track.Artists[i];
            pUser.Value = userId;
            pSong.Value = track.SongKey;
            pKey.Value = artist.Key;
            pName.Value = artist.Name;
            pSingerId.Value = artist.SingerId;
            pAvatar.Value = (object?)artist.Avatar ?? DBNull.Value;
            pOrd.Value = i;
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>回填历史歌曲缺失的 mix_song_id，避免后续同步重复反查。</summary>
    public int UpdateMixSongIds(string userId, IReadOnlyList<(string SongKey, long MixSongId)> updates)
    {
        if (updates.Count == 0)
            return 0;

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "UPDATE listening_songs SET mix_song_id = $mxid WHERE user_id = $user AND song_key = $song AND mix_song_id <= 0;";
        var pMxid = command.Parameters.Add("$mxid", SqliteType.Integer);
        var pUser = command.Parameters.Add("$user", SqliteType.Text);
        var pSong = command.Parameters.Add("$song", SqliteType.Text);
        pUser.Value = userId;

        var updated = 0;
        foreach (var (songKey, mixSongId) in updates)
        {
            if (string.IsNullOrWhiteSpace(songKey) || mixSongId <= 0)
                continue;

            pMxid.Value = mixSongId;
            pSong.Value = songKey;
            updated += command.ExecuteNonQuery();
        }

        transaction.Commit();
        return updated;
    }

    private static void PruneOrphans(SqliteConnection connection, SqliteTransaction transaction, string userId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            DELETE FROM listening_songs
            WHERE user_id = $user
              AND NOT EXISTS (SELECT 1 FROM play_events e WHERE e.user_id = listening_songs.user_id AND e.song_key = listening_songs.song_key);
            DELETE FROM listening_song_artists
            WHERE user_id = $user
              AND NOT EXISTS (SELECT 1 FROM listening_songs s WHERE s.user_id = listening_song_artists.user_id AND s.song_key = listening_song_artists.song_key);
            """;
        command.Parameters.AddWithValue("$user", userId);
        command.ExecuteNonQuery();
    }
}

/// <summary>事件写入方标识。</summary>
public static class ListeningClients
{
    public const string Desktop = "desktop";
    public const string Mobile = "mobile";
    public const string Cli = "cli";
    public const string Migrated = "migrated";
}
