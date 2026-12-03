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
}
