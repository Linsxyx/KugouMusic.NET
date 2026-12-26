using KugouPlayer.ListeningHistory;
using Microsoft.Data.Sqlite;

// 云端播放历史上传门控与听歌等级同步状态机单元测试。

namespace ListeningHistory.Tests;

public sealed class CloudSyncPoliciesTests
{
    [Fact]
    public void UploadGate_ImmediateUploadAcquiresOncePerOccurrenceAndResetsOnTrackChange()
    {
        var gate = new CloudPlayHistoryUploadGate();
        gate.Reset(1001);

        Assert.False(gate.TryAcquireImmediateUpload(0));
        Assert.False(gate.TryAcquireImmediateUpload(9999));
        Assert.True(gate.TryAcquireImmediateUpload(1001));
        Assert.False(gate.TryAcquireImmediateUpload(1001));

        // 重新点播同一首歌或切歌后重置，开启新的上传 occurrence
        gate.Reset(1001);
        Assert.True(gate.TryAcquireImmediateUpload(1001));

        gate.Reset(1002);
        Assert.True(gate.TryAcquireImmediateUpload(1002));
        Assert.False(gate.TryAcquireImmediateUpload(1002));
    }

    [Fact]
    public async Task CsccCoordinator_SerializesStartEndWithMinGapAndAccumulatedMs()
    {
        var now = 100.0;
        var delays = new List<double>();
        var events = new List<(string Event, long MixSongId, long DurationMs, string State)>();

        var coordinator = new CsccListeningSessionCoordinator(
            accountKeyProvider: () => "u1:tok1:0",
            sendStartAsync: mixSongId =>
            {
                events.Add(("start", mixSongId, 0, ""));
                return Task.FromResult(true);
            },
            sendEndAsync: (mixSongId, durationMs, state) =>
            {
                events.Add(("end", mixSongId, durationMs, state));
                return Task.FromResult(true);
            },
            clock: () => now,
            delayAsync: (delay, _) =>
            {
                delays.Add(delay.TotalSeconds);
                now += delay.TotalSeconds;
                return Task.CompletedTask;
            });

        await coordinator.BeginTrack(5001);
        now += 12.5;
        coordinator.RecordCreditedMs(5001, 12_500);
        now += 7.8;
        coordinator.RecordCreditedMs(5001, 7_800);

        await coordinator.Flush(CsccListeningSessionCoordinator.StateCompleted);

        // 切到下一首歌：紧接着 BeginTrack 必须补足 3s 间隔，随后再听 1s 后提前结算，end 也必须补足剩余 2s 间隔
        await coordinator.BeginTrack(5002);
        now += 1.0;
        coordinator.RecordCreditedMs(5002, 1_000);
        await coordinator.Flush(CsccListeningSessionCoordinator.StateInterrupted);

        Assert.Equal(4, events.Count);
        Assert.Equal(("start", 5001L, 0L, ""), events[0]);
        Assert.Equal(("end", 5001L, 20_300L, CsccListeningSessionCoordinator.StateCompleted), events[1]);
        Assert.Equal(("start", 5002L, 0L, ""), events[2]);
        Assert.Equal(("end", 5002L, 1_000L, CsccListeningSessionCoordinator.StateInterrupted), events[3]);

        Assert.Equal(2, delays.Count);
        Assert.Equal(3.0, delays[0], precision: 3);
        Assert.Equal(2.0, delays[1], precision: 3);
    }

    [Fact]
    public async Task CsccCoordinator_ClampsDurationToElapsedSinceStartSent()
    {
        var now = 100.0;
        var events = new List<(string Event, long MixSongId, long DurationMs, string State)>();

        var coordinator = new CsccListeningSessionCoordinator(
            accountKeyProvider: () => "u1:tok1:0",
            sendStartAsync: mixSongId =>
            {
                events.Add(("start", mixSongId, 0, ""));
                // 模拟 start 网络请求耗时 0.2s
                now += 0.2;
                return Task.FromResult(true);
            },
            sendEndAsync: (mixSongId, durationMs, state) =>
            {
                events.Add(("end", mixSongId, durationMs, state));
                return Task.FromResult(true);
            },
            clock: () => now,
            delayAsync: (delay, _) =>
            {
                now += delay.TotalSeconds;
                return Task.CompletedTask;
            });

        // 曲目 1：正常播完后结束，此时 lastEventAt = 200.2
        await coordinator.BeginTrack(6001);
        now += 100.0;
        coordinator.RecordCreditedMs(6001, 100_000);
        await coordinator.Flush(CsccListeningSessionCoordinator.StateCompleted);

        // 曲目 2：紧接着切歌，start 被 3s 节流 + 0.2s RTT 推迟到 now = 203.4 完成；
        // 但本地从切歌 T=0 开始累积了 165s（到 now = 365.2 播完），物理窗口只有 365.2 - 203.4 = 161.8s。
        await coordinator.BeginTrack(6002);
        now += 161.8;
        coordinator.RecordCreditedMs(6002, 165_000);
        await coordinator.Flush(CsccListeningSessionCoordinator.StateCompleted);

        Assert.Equal(4, events.Count);
        Assert.Equal(("end", 6001L, 100_000L, CsccListeningSessionCoordinator.StateCompleted), events[1]);
        Assert.Equal(("end", 6002L, 161_800L, CsccListeningSessionCoordinator.StateCompleted), events[3]);
    }

    [Fact]
    public async Task CsccCoordinator_RechecksLoginAfterThrottleDelayAndStillSendsEndWhenStartFailed()
    {
        var now = 10.0;
        var account = "u1:tok1:0";
        var events = new List<(string Event, long MixSongId, long DurationMs, string State)>();
        var gateDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitForDelayHook = false;

        var coordinator = new CsccListeningSessionCoordinator(
            accountKeyProvider: () => account,
            sendStartAsync: mixSongId =>
            {
                events.Add(("start", mixSongId, 0, ""));
                // 模拟 start 失败：不应丢弃已累计的 end 播放时长
                return Task.FromResult(false);
            },
            sendEndAsync: (mixSongId, durationMs, state) =>
            {
                events.Add(("end", mixSongId, durationMs, state));
                return Task.FromResult(true);
            },
            clock: () => now,
            delayAsync: async (delay, _) =>
            {
                if (waitForDelayHook)
                    await gateDelay.Task;
                now += delay.TotalSeconds;
            });

        await coordinator.BeginTrack(7001);
        now += 5.0;
        coordinator.RecordCreditedMs(7001, 5_000);
        await coordinator.Flush(CsccListeningSessionCoordinator.StateCompleted);

        Assert.Equal(2, events.Count);
        Assert.Equal(("end", 7001L, 5_000L, CsccListeningSessionCoordinator.StateCompleted), events[1]);

        // 在节流等待期间退出登录：等待结束后必须放弃发送，不泄露旧凭证事件
        waitForDelayHook = true;
        var delayedStart = coordinator.BeginTrack(7002);
        account = "";
        gateDelay.TrySetResult();
        await delayedStart;

        Assert.Equal(2, events.Count);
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
    public async Task GradeCoordinator_MonotonicLedger_StaysMonotonicAcrossLongBatchSettlementWindow()
    {
        var now = 0.0;
        var serverTotal = 1000L;
        var reported = new List<(long Baseline, int Diff)>();
        var warnings = new List<string>();
        var coordinator = new CloudGradeSyncCoordinator(
            accountKeyProvider: () => "u1:tok1",
            fetchServerTotalSecondsAsync: () => Task.FromResult<long?>(serverTotal),
            reportProgressAsync: (baseline, diff) =>
            {
                reported.Add((baseline, diff));
                return Task.FromResult(true);
            },
            onWarning: (msg, _) => warnings.Add(msg),
            clock: () => now);

        // 模拟服务端 15 分钟批次结算延迟：连续 15 轮回读均停滞在 1000，本地上报基线必须严格单调递增、绝不回退
        for (var minute = 1; minute <= 15; minute++)
        {
            now = minute * 60.0;
            Assert.True(await coordinator.RecordCreditedMs(60_000)!);
            Assert.Equal((1000L + (minute - 1) * 60L, 60), reported[minute - 1]);
        }

        Assert.Equal(1900L, coordinator.GradeLedgerSeconds);
        Assert.Empty(warnings);

        // 第 16 轮服务端批次落账跳升至 2500（高于本地账本），对齐到 2500 并继续推进
        serverTotal = 2500L;
        now = 16 * 60.0;
        Assert.True(await coordinator.RecordCreditedMs(60_000)!);
        Assert.Equal((2500L, 60), reported[15]);
        Assert.Equal(2560L, coordinator.GradeLedgerSeconds);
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
