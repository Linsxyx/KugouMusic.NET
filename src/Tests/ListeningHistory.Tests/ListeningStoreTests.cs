using KugouPlayer.ListeningHistory;
using Microsoft.Data.Sqlite;

// 存储层与统计查询测试：事件写入、范围聚合、排行、时间线分页、删除、旧数据导入、记录器与双连接并发写。

namespace ListeningHistory.Tests;

public sealed class ListeningStoreTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"listening-{Guid.NewGuid():N}.db");
    private readonly ListeningHistoryStore _store;
    private readonly ListeningStatsQuery _query;
    private static readonly DateOnly Today = new(2026, 12, 3);

    public ListeningStoreTests()
    {
        _store = new ListeningHistoryStore(Open, TimeZoneInfo.Utc);
        _query = new ListeningStatsQuery(_store);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); }
            catch (IOException) { }
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        return connection;
    }

    private static ListeningTrack Track(long mix, string name, string singer, string album = "专辑", string albumId = "", string? cover = null)
    {
        return ListeningTrack.From(new ListeningTrackInput
        {
            Source = ListeningSource.Online,
            MixSongId = mix,
            Hash = $"h{mix}",
            Name = name,
            SingerText = singer,
            AlbumName = album,
            AlbumId = albumId,
            Cover = cover,
            DurationSeconds = 200
        })!;
    }

    private static DateTimeOffset At(DateOnly day, int hour) =>
        new(day.ToDateTime(new TimeOnly(hour, 0)), TimeSpan.Zero);

    private long Play(ListeningTrack track, DateOnly day, int hour, long listenedMs, string user = "u1")
    {
        var id = _store.BeginPlay(user, track, At(day, hour), ListeningClients.Desktop);
        _store.AddListenTime(id, listenedMs);
        return id;
    }

    [Fact]
    public void Summary_AggregatesWithinRange_AndPreviousPeriod()
    {
        var a = Track(1, "A", "甲");
        var b = Track(2, "B", "甲、乙");
        Play(a, Today, 10, 60_000);
        Play(a, Today.AddDays(-1), 22, 30_000);
        Play(b, Today.AddDays(-6), 8, 10_000);
        Play(b, Today.AddDays(-7), 8, 99_000); // 落在上一周期
        Play(a, Today, 10, 5_000, user: "other");

        var dashboard = _query.GetDashboard("u1", ListeningRangeKind.Last7Days, Today, Today.AddDays(-90));

        Assert.Equal(new ListeningSummary(100_000, 3, 2, 2), dashboard.Summary);
        Assert.Equal(new ListeningSummary(99_000, 1, 1, 2), dashboard.PreviousSummary);
        Assert.Equal(4, dashboard.Daily.Count);
        Assert.Equal(60_000, dashboard.Hourly[10].ListenedMs);
        Assert.Equal(30_000, dashboard.Hourly[22].ListenedMs);
    }

    [Fact]
    public void AllRange_HasNoPreviousSummary()
    {
        Play(Track(1, "A", "甲"), Today, 1, 1);

        var dashboard = _query.GetDashboard("u1", ListeningRangeKind.All, Today, Today.AddDays(-30));

        Assert.Null(dashboard.PreviousSummary);
        Assert.Equal(1, dashboard.Summary.Plays);
    }

    [Fact]
    public void TopRanks_OrderByPlaysThenListened()
    {
        var a = Track(1, "A", "甲", album: "专辑一", albumId: "100", cover: "a.jpg");
        var b = Track(2, "B", "乙", album: "专辑二", cover: "b.jpg");
        var c = Track(3, "C", "甲", album: "专辑一", albumId: "100");
        Play(a, Today, 1, 1_000);
        Play(a, Today, 2, 1_000);
        Play(b, Today, 3, 50_000);
        Play(b, Today, 4, 50_000);
        Play(c, Today, 5, 1_000);

        var dashboard = _query.GetDashboard("u1", ListeningRangeKind.Last30Days, Today, Today);

        Assert.Equal(["B", "A", "C"], dashboard.TopSongs.Select(s => s.Song.Name));
        Assert.Equal("甲", dashboard.TopArtists[0].Name);
        Assert.Equal(3, dashboard.TopArtists[0].Plays);
        Assert.Equal(2, dashboard.TopArtists[0].Songs);
        Assert.Equal("a.jpg", dashboard.TopArtists[0].FallbackCover);
        var album = Assert.Single(dashboard.TopAlbums);
        Assert.Equal("专辑一", album.Name);
        Assert.Equal("100", album.AlbumId);
        Assert.Equal("a.jpg", album.Cover);

        var multiAlbumDashboard = _query.GetDashboard("u1", ListeningRangeKind.Last30Days, Today, Today, topAlbumLimit: 4);
        Assert.Equal(["专辑一", "专辑二"], multiAlbumDashboard.TopAlbums.Select(x => x.Name));
    }

    [Fact]
    public void Timeline_GroupsByDayAndSong_AndPagesWithoutGapsOrDuplicates()
    {
        for (var day = 0; day < 10; day++)
        for (var song = 1; song <= 7; song++)
        {
            var track = Track(song, $"S{song}", "甲");
            Play(track, Today.AddDays(-day), song, 1_000);
            if (song % 2 == 0)
                Play(track, Today.AddDays(-day), song + 10, 2_000);
        }

        var seen = new List<(DateOnly, string)>();
        TimelineCursor? cursor = null;
        var pages = 0;
        do
        {
            var page = _query.GetTimelinePage("u1", ListeningRange.All, cursor, pageSize: 9);
            seen.AddRange(page.Items.Select(i => (i.Day, i.Song.SongKey)));
            cursor = page.Next;
            pages++;
        } while (cursor is not null && pages < 100);

        Assert.Equal(70, seen.Count);
        Assert.Equal(70, seen.Distinct().Count());
        Assert.Equal(seen.OrderByDescending(x => x.Item1).Select(x => x.Item1), seen.Select(x => x.Item1));

        var first = _query.GetTimelinePage("u1", ListeningRange.SingleDay(Today), null, 50);
        var even = first.Items.First(i => i.Song.SongKey == "kg:2");
        Assert.Equal(2, even.Plays);
        Assert.Equal(3_000, even.ListenedMs);
        Assert.Equal("S2", even.Song.Name);
        Assert.Single(even.Song.Artists);
    }

    [Fact]
    public void DeleteSong_And_DeleteRange_PruneOrphans()
    {
        var a = Track(1, "A", "甲");
        var b = Track(2, "B", "乙");
        Play(a, Today, 1, 1);
        Play(b, Today.AddDays(-40), 1, 1);
        Play(b, Today, 2, 1);

        Assert.Equal(1, _store.DeleteSong("u1", "kg:1"));
        Assert.Equal(1, _store.DeleteRange("u1", ListeningRange.Create(ListeningRangeKind.Last7Days, Today)));

        var all = _query.GetSummary("u1", ListeningRange.All);
        Assert.Equal(new ListeningSummary(1, 1, 1, 1), all);

        Assert.Equal(1, _store.DeleteRange("u1", null));
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM listening_songs) + (SELECT COUNT(*) FROM listening_song_artists);";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void ImportLegacy_WritesZeroDurationEvents()
    {
        var imported = _store.ImportLegacy("u1",
        [
            (Track(1, "A", "甲"), At(Today, 9)),
            (Track(2, "B", "乙"), At(Today.AddDays(-2), 9))
        ]);

        Assert.Equal(2, imported);
        Assert.Equal(new ListeningSummary(0, 2, 2, 2), _query.GetSummary("u1", ListeningRange.All));
    }

    [Fact]
    public void Upsert_KeepsExistingFieldsWhenNewValuesMissing()
    {
        Play(Track(1, "A", "甲", cover: "old.jpg"), Today, 1, 1);
        Play(Track(1, "A", "", cover: null), Today, 2, 1);

        var page = _query.GetTimelinePage("u1", ListeningRange.All, null);
        var song = Assert.Single(page.Items).Song;
        Assert.Equal("old.jpg", song.Cover);
        Assert.Equal("甲", song.SingerText);
    }

    [Fact]
    public void LocalDayUsesConfiguredTimeZone()
    {
        var shanghai = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        var store = new ListeningHistoryStore(Open, shanghai);
        store.BeginPlay("tz", Track(1, "A", "甲"), new DateTimeOffset(2026, 12, 2, 20, 30, 0, TimeSpan.Zero), "t");

        var page = new ListeningStatsQuery(store).GetTimelinePage("tz", ListeningRange.All, null);
        var entry = Assert.Single(page.Items);
        Assert.Equal(new DateOnly(2026, 12, 3), entry.Day);
        var dashboard = new ListeningStatsQuery(store).GetDashboard("tz", ListeningRangeKind.All, Today, Today);
        Assert.Equal(1, dashboard.Hourly[4].Plays);
    }

    [Fact]
    public async Task Recorder_WritesStartTickFlushAndCompletion()
    {
        var clock = 0.0;
        var changes = 0;
        await using var recorder = new ListeningRecorder(_store, ListeningClients.Cli, () => "u1",
            flushInterval: TimeSpan.FromSeconds(30), clock: () => clock);
        recorder.HistoryChanged += (_, _) => Interlocked.Increment(ref changes);

        recorder.TrackStarted(Track(1, "A", "甲"), At(Today, 12));
        var position = 0.0;
        for (var i = 0; i < 6_250; i++) // 100 秒，跨越多个结算周期
        {
            clock += 0.016;
            position += 0.016;
            recorder.Tick(position, 1, true);
        }

        recorder.TrackCompleted();
        recorder.TrackStarted(Track(2, "B", "乙"), At(Today, 13));
        recorder.Stop();
        await recorder.DrainAsync();

        var summary = _query.GetSummary("u1", ListeningRange.All);
        Assert.Equal(2, summary.Plays);
        Assert.InRange(summary.ListenedMs, 99_000, 100_100);
        Assert.True(Volatile.Read(ref changes) >= 2);

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT completed, client FROM play_events WHERE song_key = 'kg:1';";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal("cli", reader.GetString(1));
    }

    [Fact]
    public async Task TwoStoresWritingConcurrently_DoNotLoseEvents()
    {
        var other = new ListeningHistoryStore(Open, TimeZoneInfo.Utc);
        var track = Track(1, "A", "甲");
        _store.BeginPlay("u1", track, At(Today, 0), "warmup");

        var t1 = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
                _store.AddListenTime(_store.BeginPlay("u1", track, At(Today, 1), "desktop"), 10);
        });
        var t2 = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
                other.AddListenTime(other.BeginPlay("u1", track, At(Today, 2), "cli"), 10);
        });
        await Task.WhenAll(t1, t2);

        var summary = _query.GetSummary("u1", ListeningRange.All);
        Assert.Equal(401, summary.Plays);
        Assert.Equal(4_000, summary.ListenedMs);
    }

    [Fact]
    public void SchemaV1UpgradesToV2_WithListeningSongsLookupIndexes()
    {
        var upgradeDbPath = Path.Combine(Path.GetTempPath(), $"listening-upgrade-{Guid.NewGuid():N}.db");
        try
        {
            // 构造模拟旧版 v1 数据库（无 v2 新增的 3 条索引）
            using (var seed = new SqliteConnection($"Data Source={upgradeDbPath}"))
            {
                seed.Open();
                using var cmd = seed.CreateCommand();
                cmd.CommandText =
                    """
                    CREATE TABLE listening_meta (key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO listening_meta (key, value) VALUES ('schema_version', '1');
                    CREATE TABLE listening_songs (
                        user_id TEXT NOT NULL, song_key TEXT NOT NULL, source TEXT NOT NULL, name TEXT NOT NULL,
                        singer_text TEXT NOT NULL DEFAULT '', album_key TEXT NULL, album_id TEXT NOT NULL DEFAULT '',
                        album_name TEXT NOT NULL DEFAULT '', cover TEXT NULL, duration_ms INTEGER NOT NULL DEFAULT 0,
                        hash TEXT NOT NULL DEFAULT '', mix_song_id INTEGER NOT NULL DEFAULT 0,
                        audio_id INTEGER NOT NULL DEFAULT 0, file_id INTEGER NOT NULL DEFAULT 0,
                        local_path TEXT NULL, remote_url TEXT NULL, local_source_type TEXT NULL,
                        local_track_id INTEGER NOT NULL DEFAULT 0, updated_at INTEGER NOT NULL,
                        PRIMARY KEY (user_id, song_key)
                    );
                    CREATE TABLE listening_song_artists (
                        user_id TEXT NOT NULL, song_key TEXT NOT NULL, artist_key TEXT NOT NULL,
                        artist_name TEXT NOT NULL, singer_id INTEGER NOT NULL DEFAULT 0,
                        avatar TEXT NULL, ord INTEGER NOT NULL, PRIMARY KEY (user_id, song_key, artist_key)
                    );
                    CREATE TABLE play_events (
                        id INTEGER PRIMARY KEY AUTOINCREMENT, user_id TEXT NOT NULL, song_key TEXT NOT NULL,
                        started_at INTEGER NOT NULL, local_day TEXT NOT NULL, local_hour INTEGER NOT NULL,
                        listened_ms INTEGER NOT NULL DEFAULT 0, completed INTEGER NOT NULL DEFAULT 0, client TEXT NOT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();
            }

            using var conn = new SqliteConnection($"Data Source={upgradeDbPath}");
            conn.Open();
            ListeningHistorySchema.EnsureCreated(conn);

            using (var verCmd = conn.CreateCommand())
            {
                verCmd.CommandText = "SELECT value FROM listening_meta WHERE key = 'schema_version';";
                Assert.Equal("2", verCmd.ExecuteScalar() as string);
            }

            var indexNames = new HashSet<string>(StringComparer.Ordinal);
            using (var idxCmd = conn.CreateCommand())
            {
                idxCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'listening_songs';";
                using var reader = idxCmd.ExecuteReader();
                while (reader.Read())
                    indexNames.Add(reader.GetString(0));
            }

            Assert.Contains("ix_listening_songs_user_album", indexNames);
            Assert.Contains("ix_listening_songs_user_mix_song", indexNames);
            Assert.Contains("ix_listening_songs_user_lower_hash", indexNames);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(upgradeDbPath + suffix); } catch (IOException) { }
            }
        }
    }

    [Fact]
    public void BatchedTopArtistsAndTopAlbums_ResolveCoversAndFallbackDetailsCorrectly()
    {
        // 歌手甲：无封面曲播 3 次，有封面曲播 2 次 -> FallbackCover 应回退到有封面曲
        Play(Track(10, "A_NoCover", "甲", album: "专辑一", albumId: "alb1", cover: null), Today, 1, 10_000);
        Play(Track(10, "A_NoCover", "甲", album: "专辑一", albumId: "alb1", cover: null), Today, 2, 10_000);
        Play(Track(10, "A_NoCover", "甲", album: "专辑一", albumId: "alb1", cover: null), Today, 3, 10_000);
        Play(Track(11, "A_WithCover", "甲", album: "专辑一", albumId: "alb1", cover: "alb1-cover.jpg"), Today, 4, 10_000);
        Play(Track(11, "A_WithCover", "甲", album: "专辑一", albumId: "alb1", cover: "alb1-cover.jpg"), Today, 5, 10_000);

        // 歌手乙：两首均有封面，按播放次数多优先（同次按最近 started_at）
        Play(Track(20, "B_Old", "乙", album: "专辑二", albumId: "alb2", cover: "b-old.jpg"), Today, 6, 5_000);
        Play(Track(21, "B_New", "乙", album: "专辑二", albumId: "alb2", cover: "b-new.jpg"), Today, 9, 5_000);

        // 歌手丙：全部无封面 -> FallbackCover 为 null，专辑三封面为 null 但保留 SingerText
        Play(Track(30, "C_Plain", "丙", album: "专辑三", albumId: "alb3", cover: null), Today, 10, 5_000);

        var dashboard = _query.GetDashboard("u1", ListeningRangeKind.Last30Days, Today, Today, topLimit: 10, topAlbumLimit: 10);

        Assert.Equal(3, dashboard.TopArtists.Count);
        var artistA = dashboard.TopArtists.Single(a => a.Name == "甲");
        var artistB = dashboard.TopArtists.Single(a => a.Name == "乙");
        var artistC = dashboard.TopArtists.Single(a => a.Name == "丙");
        Assert.Equal("alb1-cover.jpg", artistA.FallbackCover);
        Assert.Equal("b-new.jpg", artistB.FallbackCover);
        Assert.Null(artistC.FallbackCover);

        Assert.Equal(3, dashboard.TopAlbums.Count);
        var alb1 = dashboard.TopAlbums.Single(a => a.Name == "专辑一");
        var alb2 = dashboard.TopAlbums.Single(a => a.Name == "专辑二");
        var alb3 = dashboard.TopAlbums.Single(a => a.Name == "专辑三");
        Assert.Equal("alb1-cover.jpg", alb1.Cover);
        Assert.Equal("甲", alb1.ArtistText);
        Assert.Equal("b-new.jpg", alb2.Cover);
        Assert.Null(alb3.Cover);
        Assert.Equal("丙", alb3.ArtistText);
    }
}
