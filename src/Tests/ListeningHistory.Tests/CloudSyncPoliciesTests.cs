using KugouPlayer.ListeningHistory;
using Microsoft.Data.Sqlite;

// 云端播放历史上传门控与听歌等级同步状态机单元测试。

namespace ListeningHistory.Tests;

public sealed class CloudSyncPoliciesTests
{
    [Theory]
    [InlineData(200, 100)]
    [InlineData(20, 15)]
    [InlineData(10, 10)]
    [InlineData(0, 15)]
    public void UploadGate_RequiredSeconds_MatchesThresholdRule(double duration, double expected)
    {
        Assert.Equal(expected, CloudPlayHistoryUploadGate.RequiredSeconds(duration), precision: 3);
    }

    [Fact]
    public void UploadGate_AcquiresOncePerTrackAndResetsOnTrackChange()
    {
        var gate = new CloudPlayHistoryUploadGate();
        gate.Reset(1001);

        Assert.False(gate.TryAcquireUpload(1001, 99.9, 200));
        Assert.True(gate.TryAcquireUpload(1001, 100.0, 200));
        Assert.False(gate.TryAcquireUpload(1001, 150.0, 200));
        Assert.False(gate.TryAcquireUpload(9999, 150.0, 200));

        gate.Reset(1002);
        Assert.True(gate.TryAcquireUpload(1002, 15.0, 20));
    }

    [Fact]
    public async Task GradeCoordinator_MonotonicLedger_NeverRollsBackOnStaleServerRead()
    {
        var now = 0.0;
        var serverReadQueue = new Queue<long>([1000, 1000, 2500]);
        var reported = new List<(long Baseline, int Diff)>();
        var ledgerUpdates = new List<long>();

        var coordinator = new CloudGradeSyncCoordinator(
            accountKeyProvider: () => "u1:tok1",
            fetchServerTotalSecondsAsync: () => Task.FromResult<long?>(serverReadQueue.Dequeue()),
            reportProgressAsync: (baseline, diff) =>
            {
                reported.Add((baseline, diff));
                return Task.FromResult(true);
            },
            onLedgerUpdated: ledgerUpdates.Add,
            clock: () => now);

        // 不满 60s 不上报
        now = 30;
        Assert.Null(coordinator.RecordCreditedMs(30_000));
        Assert.Empty(reported);

        // 满 60s，服务端基线 1000 -> 上报 (1000, 60)，本地账本推进到 1060
        now = 60;
        var firstTask = coordinator.RecordCreditedMs(30_000);
        Assert.NotNull(firstTask);
        Assert.True(await firstTask!);
        Assert.Equal((1000L, 60), reported[0]);
        Assert.Equal(1060L, coordinator.GradeLedgerSeconds);

        // 下一个 60s：服务端因结算延迟仍返回 1000，必须沿用本地账本 1060 而不是回退到 1000
        now = 120;
        var secondTask = coordinator.RecordCreditedMs(60_000);
        Assert.NotNull(secondTask);
        Assert.True(await secondTask!);
        Assert.Equal((1060L, 60), reported[1]);
        Assert.Equal(1120L, coordinator.GradeLedgerSeconds);

        // 下一个 60s：其他设备带来增长（服务端返回 2500 > 1120），基线对齐到 2500
        now = 180;
        var thirdTask = coordinator.RecordCreditedMs(60_000);
        Assert.NotNull(thirdTask);
        Assert.True(await thirdTask!);
        Assert.Equal((2500L, 60), reported[2]);
        Assert.Equal(2560L, coordinator.GradeLedgerSeconds);
        Assert.Equal([1060L, 1120L, 2560L], ledgerUpdates);
    }

    [Fact]
    public async Task GradeCoordinator_RejectedKeepsPending_NetworkErrorDropsWindow()
    {
        var now = 0.0;
        var mode = "reject";
        var callCount = 0;

        var coordinator = new CloudGradeSyncCoordinator(
            accountKeyProvider: () => "u1:tok1",
            fetchServerTotalSecondsAsync: () => Task.FromResult<long?>(500),
            reportProgressAsync: (_, _) =>
            {
                callCount++;
                if (mode == "reject")
                    return Task.FromResult(false);
                if (mode == "throw")
                    throw new HttpRequestException("timeout");
                return Task.FromResult(true);
            },
            clock: () => now);

        // 服务端明确拒绝：保留 60_000ms，下个窗口可重试
        now = 60;
        var rejectedTask = coordinator.RecordCreditedMs(60_000);
        Assert.NotNull(rejectedTask);
        Assert.False(await rejectedTask!);
        Assert.Equal(60_000, coordinator.PendingMilliseconds, precision: 3);

        // 网络超时异常：冲减 60_000ms 防重复记账
        mode = "throw";
        now = 120;
        var errorTask = coordinator.RecordCreditedMs(1_000);
        Assert.NotNull(errorTask);
        Assert.False(await errorTask!);
        Assert.Equal(1_000, coordinator.PendingMilliseconds, precision: 3);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task GradeCoordinator_AccountSwitchResetsPendingAndLedger()
    {
        var now = 0.0;
        var account = "u1:tok1";

        var coordinator = new CloudGradeSyncCoordinator(
            accountKeyProvider: () => account,
            fetchServerTotalSecondsAsync: () => Task.FromResult<long?>(800),
            reportProgressAsync: (_, _) => Task.FromResult(true),
            clock: () => now);

        now = 60;
        var task = coordinator.RecordCreditedMs(65_000);
        Assert.NotNull(task);
        Assert.True(await task!);
        Assert.Equal(860L, coordinator.GradeLedgerSeconds);
        Assert.Equal(5_000, coordinator.PendingMilliseconds, precision: 3);

        // 切换账号后，A 账号残留的 5 秒和 860 账本都必须清零
        account = "u2:tok2";
        now = 120;
        Assert.Null(coordinator.RecordCreditedMs(10_000));
        Assert.Equal(0L, coordinator.GradeLedgerSeconds);
        Assert.Equal(10_000, coordinator.PendingMilliseconds, precision: 3);
    }

    [Fact]
    public void CloudUploadSnapshot_AggregatesOnlineSongsInSecondsAndCountsSkipped()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"kg-cloud-upload-{Guid.NewGuid():N}.db");
        try
        {
            var store = new ListeningHistoryStore(() =>
            {
                var conn = new SqliteConnection($"Data Source={dbPath}");
                conn.Open();
                return conn;
            });

            var onlineWithId = ListeningTrack.From(new ListeningTrackInput
            {
                Source = ListeningSource.Online,
                Name = "在线歌",
                SingerText = "歌手A",
                Hash = "HASH1",
                MixSongId = 123456
            })!;
            var onlineWithoutId = ListeningTrack.From(new ListeningTrackInput
            {
                Source = ListeningSource.Online,
                Name = "无ID歌",
                SingerText = "歌手B",
                Hash = "HASH2",
                MixSongId = 0
            })!;
            var localTrack = ListeningTrack.From(new ListeningTrackInput
            {
                Source = ListeningSource.Local,
                Name = "本地歌",
                SingerText = "歌手C",
                LocalPath = "/music/local.flac"
            })!;

            var t1 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_100);
            var t2 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_500);
            store.BeginPlay("u1", onlineWithId, t1, ListeningClients.Desktop);
            store.BeginPlay("u1", onlineWithId, t2, ListeningClients.Desktop);
            store.BeginPlay("u1", onlineWithoutId, t1, ListeningClients.Desktop);
            store.BeginPlay("u1", localTrack, t2, ListeningClients.Desktop);

            var query = new ListeningStatsQuery(store);
            var snapshot = query.GetCloudUploadSnapshot("u1");

            Assert.Single(snapshot.Uploadable);
            Assert.Equal(123456L, snapshot.Uploadable[0].MixSongId);
            Assert.Equal(1_700_000_500L, snapshot.Uploadable[0].LastPlayedAtUnixSeconds);
            Assert.Equal(2, snapshot.Uploadable[0].PlayCount);

            Assert.Single(snapshot.ResolvableByHash);
            Assert.Equal("HASH2", snapshot.ResolvableByHash[0].Hash);
            Assert.Equal(1_700_000_100L, snapshot.ResolvableByHash[0].LastPlayedAtUnixSeconds);
            Assert.Equal(1, snapshot.ResolvableByHash[0].PlayCount);
            Assert.Equal(1, snapshot.SkippedSongCount);

            var updated = store.UpdateMixSongIds("u1", [(snapshot.ResolvableByHash[0].SongKey, 789012L)]);
            Assert.Equal(1, updated);

            var afterBackfill = query.GetCloudUploadSnapshot("u1");
            Assert.Equal(2, afterBackfill.Uploadable.Count);
            Assert.Empty(afterBackfill.ResolvableByHash);
            Assert.Equal(1, afterBackfill.SkippedSongCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
        }
    }
}
