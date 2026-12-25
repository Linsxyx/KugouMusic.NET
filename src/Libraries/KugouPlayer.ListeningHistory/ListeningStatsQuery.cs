using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

// 听歌统计查询：所有统计都按范围从 play_events 实时聚合；时间线按 (local_day, song_key) 分组并用 keyset 分页。

namespace KugouPlayer.ListeningHistory;

public sealed class ListeningStatsQuery
{
    private readonly ListeningHistoryStore _store;

    public ListeningStatsQuery(ListeningHistoryStore store)
    {
        _store = store;
    }

    /// <summary>
    ///     查询仪表盘全部数据。
    /// </summary>
    /// <param name="userId">用户 ID。</param>
    /// <param name="kind">时间范围。</param>
    /// <param name="today">本地「今天」。</param>
    /// <param name="heatmapFrom">热力图起始日（含），到 today 为止。</param>
    /// <param name="topLimit">歌手 / 歌曲排行条数。</param>
    /// <param name="topAlbumLimit">专辑排行条数。</param>
    public ListeningDashboard GetDashboard(
        string userId,
        ListeningRangeKind kind,
        DateOnly today,
        DateOnly heatmapFrom,
        int topLimit = 10,
        int topAlbumLimit = 1)
    {
        var range = ListeningRange.Create(kind, today);
        var previousRange = ListeningRange.CreatePrevious(kind, today);

        using var connection = _store.Open();
        var summary = QuerySummary(connection, userId, range);
        ListeningSummary? previous = previousRange is { } prev ? QuerySummary(connection, userId, prev) : null;
        var daily = QueryDaily(connection, userId, new ListeningRange(heatmapFrom, today));
        var hourly = QueryHourly(connection, userId, range);
        var artists = QueryTopArtists(connection, userId, range, topLimit);
        var songs = QueryTopSongs(connection, userId, range, topLimit);
        var albums = QueryTopAlbums(connection, userId, range, topAlbumLimit);
        return new ListeningDashboard(summary, previous, daily, hourly, artists, songs, albums);
    }

    public ListeningSummary GetSummary(string userId, ListeningRange range)
    {
        using var connection = _store.Open();
        return QuerySummary(connection, userId, range);
    }

    /// <summary>按天分组的时间线分页，同一天同一首歌合并为一行。</summary>
    public TimelinePage GetTimelinePage(string userId, ListeningRange range, TimelineCursor? cursor, int pageSize = 60)
    {
        pageSize = Math.Clamp(pageSize, 1, 500);
        using var connection = _store.Open();
        using var command = connection.CreateCommand();
        var having = cursor is null
            ? ""
            : """
              HAVING (e.local_day < $cDay)
                  OR (e.local_day = $cDay AND (MAX(e.started_at) < $cLast
                      OR (MAX(e.started_at) = $cLast AND e.song_key < $cSong)))
              """;
        command.CommandText =
            $"""
             SELECT e.local_day, e.song_key, COUNT(*) AS plays, SUM(e.listened_ms) AS listened, MAX(e.started_at) AS last_at
             FROM play_events e
             WHERE e.user_id = $user AND {range.SqlFilter("e.local_day")}
             GROUP BY e.local_day, e.song_key
             {having}
             ORDER BY e.local_day DESC, last_at DESC, e.song_key DESC
             LIMIT $limit;
             """;
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$limit", pageSize + 1);
        range.AddParameters(command);
        if (cursor is { } c)
        {
            command.Parameters.AddWithValue("$cDay", ListeningRange.FormatDay(c.Day));
            command.Parameters.AddWithValue("$cLast", c.LastStartedAt);
            command.Parameters.AddWithValue("$cSong", c.SongKey);
        }

        var rows = new List<(string Day, string SongKey, int Plays, long Listened, long LastAt)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3),
                    reader.GetInt64(4)));
        }

        var hasMore = rows.Count > pageSize;
        if (hasMore)
            rows.RemoveAt(rows.Count - 1);

        var songs = LoadSongs(connection, userId, rows.Select(static r => r.SongKey));
        var items = new List<TimelineEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (!songs.TryGetValue(row.SongKey, out var song))
                continue;
            items.Add(new TimelineEntry(ListeningRange.ParseDay(row.Day), song, row.Plays, row.Listened,
                DateTimeOffset.FromUnixTimeMilliseconds(row.LastAt)));
        }

        TimelineCursor? next = null;
        if (hasMore && rows.Count > 0)
        {
            var last = rows[^1];
            next = new TimelineCursor(ListeningRange.ParseDay(last.Day), last.LastAt, last.SongKey);
        }

        return new TimelinePage(items, next);
    }

    private static ListeningSummary QuerySummary(SqliteConnection connection, string userId, ListeningRange range)
    {
        long listened;
        int plays;
        int songs;
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                 SELECT COALESCE(SUM(listened_ms), 0), COUNT(*), COUNT(DISTINCT song_key)
                 FROM play_events
                 WHERE user_id = $user AND {range.SqlFilter("local_day")};
                 """;
            command.Parameters.AddWithValue("$user", userId);
            range.AddParameters(command);
            using var reader = command.ExecuteReader();
            reader.Read();
            listened = reader.GetInt64(0);
            plays = reader.GetInt32(1);
            songs = reader.GetInt32(2);
        }

        int artists;
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                 SELECT COUNT(DISTINCT a.artist_key)
                 FROM play_events e
                 JOIN listening_song_artists a ON a.user_id = e.user_id AND a.song_key = e.song_key
                 WHERE e.user_id = $user AND {range.SqlFilter("e.local_day")};
                 """;
            command.Parameters.AddWithValue("$user", userId);
            range.AddParameters(command);
            artists = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new ListeningSummary(listened, plays, songs, artists);
    }

    private static IReadOnlyList<DailyListening> QueryDaily(SqliteConnection connection, string userId, ListeningRange range)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            $"""
             SELECT local_day, COUNT(*), COALESCE(SUM(listened_ms), 0)
             FROM play_events
             WHERE user_id = $user AND {range.SqlFilter("local_day")}
             GROUP BY local_day
             ORDER BY local_day;
             """;
        command.Parameters.AddWithValue("$user", userId);
        range.AddParameters(command);
        var result = new List<DailyListening>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new DailyListening(ListeningRange.ParseDay(reader.GetString(0)), reader.GetInt32(1),
                reader.GetInt64(2)));
        return result;
    }

    private static IReadOnlyList<HourlyListening> QueryHourly(SqliteConnection connection, string userId, ListeningRange range)
    {
        var plays = new int[24];
        var listened = new long[24];
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                 SELECT local_hour, COUNT(*), COALESCE(SUM(listened_ms), 0)
                 FROM play_events
                 WHERE user_id = $user AND {range.SqlFilter("local_day")}
                 GROUP BY local_hour;
                 """;
            command.Parameters.AddWithValue("$user", userId);
            range.AddParameters(command);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var hour = reader.GetInt32(0);
                if (hour is < 0 or > 23)
                    continue;
                plays[hour] = reader.GetInt32(1);
                listened[hour] = reader.GetInt64(2);
            }
        }

        var result = new HourlyListening[24];
        for (var hour = 0; hour < 24; hour++)
            result[hour] = new HourlyListening(hour, plays[hour], listened[hour]);
        return result;
    }

    private static IReadOnlyList<ArtistRank> QueryTopArtists(
        SqliteConnection connection,
        string userId,
        ListeningRange range,
        int limit)
    {
        var rows = new List<(string Key, string Name, long SingerId, string? Avatar, int Plays, long Listened, int Songs)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                 SELECT a.artist_key, MAX(a.artist_name), MAX(a.singer_id), MAX(a.avatar),
                        COUNT(*) AS plays, COALESCE(SUM(e.listened_ms), 0) AS listened, COUNT(DISTINCT e.song_key)
                 FROM play_events e
                 JOIN listening_song_artists a ON a.user_id = e.user_id AND a.song_key = e.song_key
                 WHERE e.user_id = $user AND {range.SqlFilter("e.local_day")}
                 GROUP BY a.artist_key
                 ORDER BY plays DESC, listened DESC, a.artist_key
                 LIMIT $limit;
                 """;
            command.Parameters.AddWithValue("$user", userId);
            command.Parameters.AddWithValue("$limit", limit);
            range.AddParameters(command);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4), reader.GetInt64(5),
                    reader.GetInt32(6)));
        }

        if (rows.Count == 0)
            return [];

        var fallbackCovers = LoadTopArtistCovers(connection, userId, range, rows.Select(static r => r.Key));
        var result = new List<ArtistRank>(rows.Count);
        foreach (var row in rows)
        {
            fallbackCovers.TryGetValue(row.Key, out var fallbackCover);
            result.Add(new ArtistRank(row.Key, row.Name, row.SingerId, row.Avatar, fallbackCover, row.Plays,
                row.Listened, row.Songs));
        }

        return result;
    }

    private static Dictionary<string, string?> LoadTopArtistCovers(
        SqliteConnection connection,
        string userId,
        ListeningRange range,
        IEnumerable<string> artistKeys)
    {
        var keys = artistKeys.Distinct(StringComparer.Ordinal).ToList();
        var covers = new Dictionary<string, string?>(keys.Count, StringComparer.Ordinal);
        if (keys.Count == 0)
            return covers;

        foreach (var chunk in keys.Chunk(400))
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                $"""
                 WITH artist_song_covers AS (
                     SELECT a.artist_key,
                            s.cover,
                            ROW_NUMBER() OVER (
                                PARTITION BY a.artist_key
                                ORDER BY COUNT(*) DESC, MAX(e.started_at) DESC, e.song_key ASC
                            ) AS rn
                     FROM play_events e
                     JOIN listening_song_artists a ON a.user_id = e.user_id AND a.song_key = e.song_key
                     JOIN listening_songs s ON s.user_id = e.user_id AND s.song_key = e.song_key
                     WHERE e.user_id = $user
                       AND a.artist_key IN ({BuildInList(command, chunk)})
                       AND s.cover IS NOT NULL
                       AND {range.SqlFilter("e.local_day")}
                     GROUP BY a.artist_key, e.song_key
                 )
                 SELECT artist_key, cover
                 FROM artist_song_covers
                 WHERE rn = 1;
                 """;
            command.Parameters.AddWithValue("$user", userId);
            range.AddParameters(command);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                covers[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        return covers;
    }

    private static IReadOnlyList<SongRank> QueryTopSongs(
        SqliteConnection connection,
        string userId,
        ListeningRange range,
        int limit)
    {
        var rows = new List<(string SongKey, int Plays, long Listened, long LastAt)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                 SELECT song_key, COUNT(*) AS plays, COALESCE(SUM(listened_ms), 0) AS listened, MAX(started_at) AS last_at
                 FROM play_events
                 WHERE user_id = $user AND {range.SqlFilter("local_day")}
                 GROUP BY song_key
                 ORDER BY plays DESC, listened DESC, last_at DESC
                 LIMIT $limit;
                 """;
            command.Parameters.AddWithValue("$user", userId);
            command.Parameters.AddWithValue("$limit", limit);
            range.AddParameters(command);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3)));
        }

        var songs = LoadSongs(connection, userId, rows.Select(static r => r.SongKey));
        return rows
            .Where(row => songs.ContainsKey(row.SongKey))
            .Select(row => new SongRank(songs[row.SongKey], row.Plays, row.Listened,
                DateTimeOffset.FromUnixTimeMilliseconds(row.LastAt)))
            .ToList();
    }

    private static IReadOnlyList<AlbumRank> QueryTopAlbums(
        SqliteConnection connection,
        string userId,
        ListeningRange range,
        int limit)
    {
        var rows = new List<(string Key, string AlbumId, string Name, int Plays, long Listened, int Songs)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                 SELECT s.album_key, MAX(s.album_id), MAX(s.album_name),
                        COUNT(*) AS plays, COALESCE(SUM(e.listened_ms), 0) AS listened, COUNT(DISTINCT e.song_key)
                 FROM play_events e
                 JOIN listening_songs s ON s.user_id = e.user_id AND s.song_key = e.song_key
                 WHERE e.user_id = $user AND s.album_key IS NOT NULL AND s.album_name <> ''
                   AND {range.SqlFilter("e.local_day")}
                 GROUP BY s.album_key
                 ORDER BY plays DESC, listened DESC, s.album_key
                 LIMIT $limit;
                 """;
            command.Parameters.AddWithValue("$user", userId);
            command.Parameters.AddWithValue("$limit", limit);
            range.AddParameters(command);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                    reader.GetInt64(4), reader.GetInt32(5)));
        }

        if (rows.Count == 0)
            return [];

        var details = LoadTopAlbumDetails(connection, userId, range, rows.Select(static r => r.Key));
        var result = new List<AlbumRank>(rows.Count);
        foreach (var row in rows)
        {
            details.TryGetValue(row.Key, out var detail);
            result.Add(new AlbumRank(row.Key, row.AlbumId, row.Name, detail.ArtistText ?? "", detail.Cover, row.Plays,
                row.Listened, row.Songs));
        }

        return result;
    }

    private static Dictionary<string, (string? Cover, string ArtistText)> LoadTopAlbumDetails(
        SqliteConnection connection,
        string userId,
        ListeningRange range,
        IEnumerable<string> albumKeys)
    {
        var keys = albumKeys.Distinct(StringComparer.Ordinal).ToList();
        var details = new Dictionary<string, (string? Cover, string ArtistText)>(keys.Count, StringComparer.Ordinal);
        if (keys.Count == 0)
            return details;

        foreach (var chunk in keys.Chunk(400))
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                $"""
                 WITH album_song_details AS (
                     SELECT s.album_key,
                            s.cover,
                            s.singer_text,
                            ROW_NUMBER() OVER (
                                PARTITION BY s.album_key
                                ORDER BY (s.cover IS NULL), COUNT(*) DESC, MAX(e.started_at) DESC, e.song_key ASC
                            ) AS rn
                     FROM play_events e
                     JOIN listening_songs s ON s.user_id = e.user_id AND s.song_key = e.song_key
                     WHERE e.user_id = $user
                       AND s.album_key IN ({BuildInList(command, chunk)})
                       AND {range.SqlFilter("e.local_day")}
                     GROUP BY s.album_key, e.song_key
                 )
                 SELECT album_key, cover, singer_text
                 FROM album_song_details
                 WHERE rn = 1;
                 """;
            command.Parameters.AddWithValue("$user", userId);
            range.AddParameters(command);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                var cover = reader.IsDBNull(1) ? null : reader.GetString(1);
                var artistText = reader.GetString(2);
                details[key] = (cover, artistText);
            }
        }

        return details;
    }

    /// <summary>批量读取歌曲快照（含歌手列表）。</summary>
    private static Dictionary<string, ListeningSong> LoadSongs(
        SqliteConnection connection,
        string userId,
        IEnumerable<string> songKeys)
    {
        var keys = songKeys.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, ListeningSong>(StringComparer.Ordinal);
        if (keys.Count == 0)
            return result;

        // SQLite 默认参数上限 32766，这里按 400 一批足够安全。
        foreach (var chunk in keys.Chunk(400))
        {
            var artists = LoadArtists(connection, userId, chunk);
            using var command = connection.CreateCommand();
            command.CommandText =
                $"""
                 SELECT song_key, source, name, singer_text, album_id, album_name, cover, duration_ms, hash, mix_song_id,
                        audio_id, file_id, local_path, remote_url, local_source_type, local_track_id
                 FROM listening_songs
                 WHERE user_id = $user AND song_key IN ({BuildInList(command, chunk)});
                 """;
            command.Parameters.AddWithValue("$user", userId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                result[key] = new ListeningSong
                {
                    SongKey = key,
                    Source = ListeningSourceNames.FromStorage(reader.GetString(1)),
                    Name = reader.GetString(2),
                    SingerText = reader.GetString(3),
                    AlbumId = reader.GetString(4),
                    AlbumName = reader.GetString(5),
                    Cover = reader.IsDBNull(6) ? null : reader.GetString(6),
                    DurationMs = reader.GetInt64(7),
                    Hash = reader.GetString(8),
                    MixSongId = reader.GetInt64(9),
                    AudioId = reader.GetInt64(10),
                    FileId = reader.GetInt64(11),
                    LocalPath = reader.IsDBNull(12) ? null : reader.GetString(12),
                    RemoteUrl = reader.IsDBNull(13) ? null : reader.GetString(13),
                    LocalSourceType = reader.IsDBNull(14) ? null : reader.GetString(14),
                    LocalTrackId = reader.GetInt64(15),
                    Artists = artists.TryGetValue(key, out var list) ? list : []
                };
            }
        }

        return result;
    }

    private static Dictionary<string, List<ListeningArtist>> LoadArtists(
        SqliteConnection connection,
        string userId,
        IReadOnlyList<string> songKeys)
    {
        var result = new Dictionary<string, List<ListeningArtist>>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.CommandText =
            $"""
             SELECT song_key, artist_key, artist_name, singer_id, avatar
             FROM listening_song_artists
             WHERE user_id = $user AND song_key IN ({BuildInList(command, songKeys)})
             ORDER BY song_key, ord;
             """;
        command.Parameters.AddWithValue("$user", userId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var songKey = reader.GetString(0);
            if (!result.TryGetValue(songKey, out var list))
                result[songKey] = list = [];
            list.Add(new ListeningArtist(reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return result;
    }

    /// <summary>查询当前用户可补传到酷狗云端的在线曲目（含需按 Hash 反查 mix_song_id 的历史曲目）及需跳过的曲目数。</summary>
    public CloudUploadSnapshot GetCloudUploadSnapshot(string userId)
    {
        var normalizedUser = ListeningRecorder.NormalizeUserId(userId);
        using var connection = _store.Open();

        var uploadable = new List<CloudUploadCandidate>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT s.mix_song_id, MAX(e.started_at) AS last_played_ms, COUNT(*) AS plays
                FROM listening_songs s
                INNER JOIN play_events e ON e.user_id = s.user_id AND e.song_key = s.song_key
                WHERE s.user_id = $user AND s.source = 'online' AND s.mix_song_id > 0
                GROUP BY s.mix_song_id
                ORDER BY last_played_ms DESC;
                """;
            command.Parameters.AddWithValue("$user", normalizedUser);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var mixSongId = reader.GetInt64(0);
                var lastPlayedMs = reader.GetInt64(1);
                var plays = Math.Max(1, reader.GetInt32(2));
                var lastPlayedSeconds = lastPlayedMs > 0 ? lastPlayedMs / 1000L : 0L;
                uploadable.Add(new CloudUploadCandidate(mixSongId, lastPlayedSeconds, plays));
            }
        }

        var resolvable = new List<CloudUploadHashCandidate>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT s.song_key, s.hash, s.album_id, MAX(e.started_at) AS last_played_ms, COUNT(*) AS plays
                FROM listening_songs s
                INNER JOIN play_events e ON e.user_id = s.user_id AND e.song_key = s.song_key
                WHERE s.user_id = $user AND s.source = 'online' AND s.mix_song_id <= 0 AND s.hash <> ''
                GROUP BY s.song_key, s.hash, s.album_id
                ORDER BY last_played_ms DESC;
                """;
            command.Parameters.AddWithValue("$user", normalizedUser);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var songKey = reader.GetString(0);
                var hash = reader.GetString(1);
                var albumId = reader.GetString(2);
                var lastPlayedMs = reader.GetInt64(3);
                var plays = Math.Max(1, reader.GetInt32(4));
                var lastPlayedSeconds = lastPlayedMs > 0 ? lastPlayedMs / 1000L : 0L;
                resolvable.Add(new CloudUploadHashCandidate(songKey, hash, albumId, lastPlayedSeconds, plays));
            }
        }

        int skipped;
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT COUNT(DISTINCT s.song_key)
                FROM listening_songs s
                INNER JOIN play_events e ON e.user_id = s.user_id AND e.song_key = s.song_key
                WHERE s.user_id = $user AND (s.source <> 'online' OR (s.mix_song_id <= 0 AND s.hash = ''));
                """;
            command.Parameters.AddWithValue("$user", normalizedUser);
            skipped = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new CloudUploadSnapshot(uploadable, resolvable, skipped);
    }

    private static string BuildInList(SqliteCommand command, IReadOnlyList<string> values)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
                builder.Append(", ");
            var name = "$k" + i.ToString(CultureInfo.InvariantCulture);
            builder.Append(name);
            command.Parameters.AddWithValue(name, values[i]);
        }

        return builder.ToString();
    }
}
