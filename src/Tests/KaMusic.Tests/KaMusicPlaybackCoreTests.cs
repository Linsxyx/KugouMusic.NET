using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using KaMusic.Core;
using KaMusic.Core.Auth;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KaMusic.Core.Playback;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using SimpleAudio;

namespace KaMusic.Tests;

/// <summary>
///     播放引擎与队列/看门狗/Seek/过渡策略单测。
/// </summary>
public sealed class KaMusicPlaybackCoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"kamusic-playback-{Guid.NewGuid():N}");

    public KaMusicPlaybackCoreTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void PlaybackQueueHandlesWindowShuffleRepeatAndReorder()
    {
        var tracks = Enumerable.Range(1, 20)
            .Select(i => new Track { Hash = $"H{i:D2}", Name = $"Song {i}", Singer = "Artist" })
            .ToList();

        var queue = new PlaybackQueue(new Random(42), maxQueueSize: 5);
        var current = tracks[10]; // H11
        queue.Setup(current, tracks);

        Assert.Equal(5, queue.Count);
        Assert.Contains(queue.Items, t => t.Hash == "H11");
        Assert.Equal("H12", queue.GetNext(current)?.Hash);
        Assert.Equal("H10", queue.GetPrevious(current)?.Hash);

        Assert.True(queue.ToggleShuffle(current));
        Assert.Equal("H11", queue.Items[0].Hash);
        Assert.False(queue.IsRepeatOneMode);

        Assert.True(queue.ToggleRepeatOne(current));
        Assert.False(queue.IsShuffleMode);
        Assert.Equal("H09", queue.Items[0].Hash);

        var inserted = new Track { Hash = "NEXT", Name = "Inserted" };
        queue.AddToNext(inserted, current);
        Assert.Equal("NEXT", queue.GetNext(current)?.Hash);

        Assert.True(queue.Move(0, 2));
        Assert.True(queue.Remove(inserted));
        Assert.DoesNotContain(queue.Items, t => t.Hash == "NEXT");
    }

    [Fact]
    public void PlaybackQueueEntriesPreserveDuplicateTrackInstancesAcrossShuffleInsertAndRestore()
    {
        var queue = new PlaybackQueue(new Random(7), maxQueueSize: int.MaxValue);
        var e0 = PlaybackQueueEntry.Create(new Track { Hash = "SAME", Name = "First" });
        var e1 = PlaybackQueueEntry.Create(new Track { Hash = "MID", Name = "Middle" });
        var e2 = PlaybackQueueEntry.Create(new Track { Hash = "SAME", Name = "Second" });
        var e3 = PlaybackQueueEntry.Create(new Track { Hash = "TAIL", Name = "Tail" });

        queue.SetupEntries(e2, [e0, e1, e2, e3]);
        Assert.Equal(e2.Id, queue.CurrentEntry?.Id);

        Assert.True(queue.ToggleShuffle());
        Assert.Equal(e2.Id, queue.Entries[0].Id);
        Assert.Equal(4, queue.Count);

        // 精准把第一条重复曲目移到下一首，不能误动当前播放的 Second
        queue.AddEntryToNext(e0);
        Assert.Equal(4, queue.Count);
        Assert.Equal(e0.Id, queue.Entries[1].Id);
        Assert.Equal(e2.Id, queue.CurrentEntry?.Id);

        // 关闭随机恢复原序：First 已移到 Second 之后，且当前指针依然停在 Second
        Assert.False(queue.ToggleShuffle());
        Assert.Equal(["Middle", "Second", "First", "Tail"], queue.Entries.Select(e => e.Track.Name));
        Assert.Equal(e2.Id, queue.CurrentEntry?.Id);
        Assert.Equal(e0.Id, queue.GetNextEntry()?.Id);
    }

    [Fact]
    public void PlaybackQueue_LegacyTrackOverloadsRespectCurrentIndexOnDuplicates()
    {
        var queue = new PlaybackQueue(new Random(7), maxQueueSize: int.MaxValue);
        var e0 = PlaybackQueueEntry.Create(new Track { Hash = "SAME", Name = "First" });
        var e1 = PlaybackQueueEntry.Create(new Track { Hash = "MID", Name = "Middle" });
        var e2 = PlaybackQueueEntry.Create(new Track { Hash = "SAME", Name = "Second" });

        queue.SetupEntries(e2, [e0, e1, e2]);

        Assert.Equal("First", queue.GetNext(e2.Track)?.Name);
        Assert.Equal("Middle", queue.GetPrevious(e2.Track)?.Name);

        // AddToNext 命中同 Hash 曲目时不能误删当前正在播放的条目
        queue.AddToNext(e0.Track, e2.Track);
        Assert.Equal(e2.Id, queue.CurrentEntry?.Id);
        Assert.Equal(3, queue.Count);
        Assert.Equal(["Middle", "Second", "First"], queue.Entries.Select(e => e.Track.Name));
    }

    [Fact]
    public void PlaybackQueueManager_DuplicateHashAtTail_AdvancesPastLastSongAndPreservesOperations()
    {
        var manager = new PlaybackQueueManager(new Random(7));
        var s0 = new SongItem { Hash = "H0", Name = "Zero" };
        var a1 = new SongItem { Hash = "SAME", Name = "DupFirst" };
        var b = new SongItem { Hash = "HB", Name = "BeforeLast" };
        var a2 = new SongItem { Hash = "SAME", Name = "DupLast" };

        manager.SetupQueue(s0, [s0, a1, b, a2]);
        Assert.Equal(0, manager.CurrentIndex);

        // 模拟依次播放到队尾（[..., A, B, A']），放完最后一首必须回到第 0 首，不能在最后两首死循环
        var step1 = manager.GetNext(s0);
        Assert.Same(a1, step1);
        manager.SetupQueue(step1!, null);

        var step2 = manager.GetNext(a1);
        Assert.Same(b, step2);
        manager.SetupQueue(step2!, null);

        var step3 = manager.GetNext(b);
        Assert.Same(a2, step3);
        manager.SetupQueue(step3!, null);
        Assert.Equal(3, manager.CurrentIndex);

        var wrapped = manager.GetNext(a2);
        Assert.Same(s0, wrapped);
        Assert.Same(b, manager.GetPrevious(a2));

        // 开关随机不能把同 Hash 的另一份副本丢掉，也不能破坏 OriginalQueue 顺序
        Assert.True(manager.ToggleShuffle(a2));
        Assert.Equal(4, manager.PlaybackQueue.Count);
        Assert.Same(a2, manager.PlaybackQueue[0]);
        Assert.Contains(manager.PlaybackQueue, x => ReferenceEquals(x, a1));

        // 把另一条同 Hash 副本插到下一首，不能影响当前播放的 a2
        manager.AddToNext(a1, a2);
        Assert.Equal(4, manager.PlaybackQueue.Count);
        Assert.Same(a2, manager.CurrentSong);
        Assert.Same(a1, manager.GetNext(a2));

        Assert.False(manager.ToggleShuffle(a2));
        Assert.Equal(["Zero", "BeforeLast", "DupLast", "DupFirst"], manager.PlaybackQueue.Select(s => s.Name));
        Assert.Same(a2, manager.CurrentSong);

        // 删除第一条副本不能误删当前播放的 a2
        var removedIdx = manager.Remove(a1);
        Assert.Equal(3, removedIdx);
        Assert.Equal(3, manager.PlaybackQueue.Count);
        Assert.Equal(3, manager.OriginalQueue.Count);
        Assert.Same(a2, manager.CurrentSong);

        // 追加相同引用时自动克隆独立槽位，避免引用重复导致状态串扰
        manager.AddToEnd([s0, a2]);
        Assert.Equal(5, manager.PlaybackQueue.Count);
        Assert.False(ReferenceEquals(manager.PlaybackQueue[0], manager.PlaybackQueue[3]));
        Assert.False(ReferenceEquals(manager.PlaybackQueue[2], manager.PlaybackQueue[4]));
    }

    [Fact]
    public void PlaybackQueueCacheStore_PreservesAndRestoresDuplicateCurrentIndex()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "q-dup", "data"), Path.Combine(_root, "q-dup", "cache"));
        try
        {
            var store = new PlaybackQueueCacheStore(new SqliteKvStore(storage));
            var t0 = new Track { Hash = "SAME", Name = "First" };
            var t1 = new Track { Hash = "MID", Name = "Middle" };
            var t2 = new Track { Hash = "SAME", Name = "Second" };

            store.Save([t0, t1, t2], t2, currentIndex: 2);
            var restored = store.Load();

            Assert.NotNull(restored);
            Assert.Equal(2, restored!.CurrentIndex);
            Assert.Equal(2, PlaybackQueueCacheStore.ResolveCurrentIndex(
                restored.Tracks,
                restored.CurrentTrackKey,
                restored.CurrentIndex));

            // 兼容旧版缓存（无 CurrentIndex 字段）仍可按 CurrentTrackKey 回退
            Assert.Equal(0, PlaybackQueueCacheStore.ResolveCurrentIndex(
                restored.Tracks,
                restored.CurrentTrackKey,
                cachedCurrentIndex: -1));
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public void PlaybackQueueCacheStoreIsolatesInstancesAndPreservesTrackKeys()
    {
        var storageA = new CoreStorageContext(Path.Combine(_root, "q-a", "data"), Path.Combine(_root, "q-a", "cache"));
        var storageB = new CoreStorageContext(Path.Combine(_root, "q-b", "data"), Path.Combine(_root, "q-b", "cache"));
        try
        {
            var storeA = new PlaybackQueueCacheStore(new SqliteKvStore(storageA));
            var storeB = new PlaybackQueueCacheStore(new SqliteKvStore(storageB));

            var t1 = new Track { Hash = "AAA", Name = "Track A", Singer = "Singer A", PlaybackSource = TrackPlaybackSource.UserCloud };
            var t2 = new Track { LocalFilePath = "jellyfin://fp/item-1", Name = "JF Track", LocalSourceType = LocalMusicLibraryService.SourceTypeJellyfin };
            storeA.Save([t1, t2], t2);

            Assert.Null(storeB.Load());
            var restored = storeA.Load();
            Assert.NotNull(restored);
            Assert.Equal("local:jellyfin://fp/item-1", restored!.CurrentTrackKey);
            Assert.Equal(2, restored.Tracks.Count);
            Assert.Equal(TrackPlaybackSource.UserCloud, restored.Tracks[0].PlaybackSource);

            storeA.Save([], null);
            Assert.Null(storeA.Load());
        }
        finally
        {
            storageA.CloseAllPools();
            storageB.CloseAllPools();
        }
    }

    [Fact]
    public async Task TrackSourceResolverDowngradesQualityAndRecoveryRespectsCooldown()
    {
        var transport = new StubPlaybackTransport();
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "42";
        session.Session.Token = "valid-token";

        var resolver = new TrackSourceResolver(
            new SongClient(transport, session),
            new UserClient(transport, session),
            session,
            new JellyfinClient(new StubHttpClientFactory(), NullCorePreferences.Instance));

        var track = new Track { Hash = "HASH_Q", Name = "HiRes Song", AlbumId = "ALB1" };
        var resolved = await resolver.ResolveAsync(track, AudioQuality.Lossless, CancellationToken.None);

        Assert.True(resolved.Success);
        Assert.Equal("https://cdn.example.com/320.mp3", resolved.Source);
        Assert.Equal(PlaybackSourceOrigin.KugouCatalog, resolved.Origin);
        Assert.Equal(778899L, resolved.ResolvedAlbumAudioId);
        // 确认解析器不会原地修改入参
        Assert.Equal(0L, track.AlbumAudioId);
        Assert.Equal(AudioQuality.High, transport.LastRequestedQuality);

        // 测试带冷却期时钟的恢复服务
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var fakeResolver = new FlakyTrackSourceResolver();
        var fakeVip = new StubVipEntitlementService();
        var recovery = new TrackSourceRecoveryService(
            fakeResolver,
            session,
            new LoginClient(transport, session),
            fakeVip,
            utcNow: () => now);

        var firstRecovered = await recovery.ResolveWithRecoveryAsync(track, AudioQuality.High, CancellationToken.None);
        Assert.True(firstRecovered.Success);
        Assert.Equal(1, transport.RefreshCount);
        Assert.Equal(1, fakeVip.CallCount);

        // 冷却期内（+30s）再次失败：复用上次恢复结果不再重复刷 Token
        now = now.AddSeconds(30);
        fakeResolver.FailNextOnce = true;
        var secondRecovered = await recovery.ResolveWithRecoveryAsync(track, AudioQuality.High, CancellationToken.None);
        Assert.True(secondRecovered.Success);
        Assert.Equal(1, transport.RefreshCount);

        // 超过冷却期（+61s）：重新执行一次刷新
        now = now.AddSeconds(61);
        fakeResolver.FailNextOnce = true;
        var thirdRecovered = await recovery.ResolveWithRecoveryAsync(track, AudioQuality.High, CancellationToken.None);
        Assert.True(thirdRecovered.Success);
        Assert.Equal(2, transport.RefreshCount);
    }

    [Fact]
    public void PlaybackWatchdogTriggersRecoveryAndPauseDeterministically()
    {
        long tick = 10_000;
        var watchdog = new PlaybackWatchdog(
            tickCount64: () => tick,
            stallThresholdMs: 6000,
            stoppedThresholdMs: 1500,
            maxRecoveryAttempts: 2);

        // 1. 进度停滞检测
        Assert.Equal(WatchdogDecision.None, watchdog.EvaluateProgressStall(12.0, true, false, false));
        Assert.Equal(WatchdogDecision.None, watchdog.EvaluateProgressStall(12.0, true, false, false));
        tick += 5999;
        Assert.Equal(WatchdogDecision.None, watchdog.EvaluateProgressStall(12.0, true, false, false));
        tick += 1;
        Assert.Equal(WatchdogDecision.TriggerRecovery, watchdog.EvaluateProgressStall(12.0, true, false, false));
        Assert.Equal(1, watchdog.RecoveryAttempts);

        // 进度前进后立即清空停滞与重试计数
        Assert.Equal(WatchdogDecision.None, watchdog.EvaluateProgressStall(12.5, true, false, false));
        Assert.Equal(0, watchdog.RecoveryAttempts);

        // 2. 意外停止达到上限后要求暂停
        Assert.Equal(WatchdogDecision.None, watchdog.EvaluateStoppedWhilePlaying(true, false));
        tick += 1500;
        Assert.Equal(WatchdogDecision.TriggerRecovery, watchdog.EvaluateStoppedWhilePlaying(true, false));
        tick += 1500;
        Assert.Equal(WatchdogDecision.TriggerRecovery, watchdog.EvaluateStoppedWhilePlaying(true, false));
        tick += 1500;
        Assert.Equal(WatchdogDecision.PauseStopped, watchdog.EvaluateStoppedWhilePlaying(true, false));

        // 3. Reset 递增版本并清零所有标记
        var versionBefore = watchdog.Version;
        watchdog.Reset();
        Assert.Equal(versionBefore + 1, watchdog.Version);
        Assert.Equal(0, watchdog.RecoveryAttempts);
        Assert.Equal(-1, watchdog.LastPositionSeconds);
    }

    [Fact]
    public async Task SeekSchedulerCoalescesBurstRequestsAndDropsStaleVersions()
    {
        var applied = new ConcurrentQueue<TimeSpan>();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playVersion = 1;
        var callIndex = 0;

        var scheduler = new SeekScheduler(
            target =>
            {
                if (Interlocked.Increment(ref callIndex) == 1)
                {
                    firstEntered.TrySetResult();
                    releaseFirst.Task.GetAwaiter().GetResult();
                }

                applied.Enqueue(target);
            },
            () => Volatile.Read(ref playVersion));

        scheduler.Schedule(TimeSpan.FromSeconds(10));
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 连续突发 Seek：中间值 20s / 30s 应被合并，最终只执行最新目标 45s
        scheduler.Schedule(TimeSpan.FromSeconds(20));
        scheduler.Schedule(TimeSpan.FromSeconds(30));
        scheduler.Schedule(TimeSpan.FromSeconds(45));
        Assert.True(scheduler.TryGetPendingTarget(playVersion, out var pendingTarget));
        Assert.Equal(TimeSpan.FromSeconds(45), pendingTarget);
        Assert.False(scheduler.TryGetPendingTarget(playVersion + 1, out _));
        releaseFirst.SetResult();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (scheduler.HasPending && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(45)], applied.ToArray());

        // 切歌版本号推进后，新旧版本不匹配的挂起 Seek 会被安全丢弃
        var blockEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var versionedApplied = new ConcurrentQueue<TimeSpan>();
        var versionedCallIndex = 0;
        var versionedScheduler = new SeekScheduler(
            target =>
            {
                if (Interlocked.Increment(ref versionedCallIndex) == 1)
                {
                    blockEntered.TrySetResult();
                    releaseBlock.Task.GetAwaiter().GetResult();
                }

                versionedApplied.Enqueue(target);
            },
            () => Volatile.Read(ref playVersion));

        versionedScheduler.Schedule(TimeSpan.FromSeconds(5));
        await blockEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // 排队一个旧版本的后续 Seek，随即切歌推进 playVersion
        versionedScheduler.Schedule(TimeSpan.FromSeconds(99));
        Interlocked.Increment(ref playVersion);
        releaseBlock.SetResult();

        var versionDeadline = DateTime.UtcNow.AddSeconds(5);
        while (versionedScheduler.HasPending && DateTime.UtcNow < versionDeadline)
            await Task.Delay(10);

        Assert.False(versionedScheduler.HasPending);
        Assert.Equal([TimeSpan.FromSeconds(5)], versionedApplied.ToArray());
        versionedScheduler.Dispose();
    }

    [Theory]
    [InlineData(1.01, 1.02, 300, false)]
    [InlineData(1.09, 1.11, 300, true)]
    [InlineData(1.02, 1.01, 300, true)]
    [InlineData(1.01, 1.02, 10, true)]
    [InlineData(1.01, 1.02, 0, true)]
    [InlineData(295.11, 295.12, 295.12, true)]
    public void CompactProgressTracksShortClipsRewindsAndEnd(double before, double after, double duration, bool refresh)
    {
        Assert.Equal(refresh, PlayerViewModel.ShouldRefreshCompactProgress(before, after, duration));
    }

    [Fact]
    public void QueueTrackViewsStayLiveAcrossShuffleUpdatesAndClear()
    {
        var queue = new PlaybackQueue(new Random(42));
        var items = queue.Items;
        var original = queue.OriginalItems;
        queue.AddToEnd([new Track { Hash = "A" }, new Track { Hash = "B" }, new Track { Hash = "A" }]);
        var id = queue.Entries[2].Id;
        queue.SetShuffleMode(true);
        var updated = new Track { Hash = "A", Name = "Updated" };
        queue.UpdateEntryTrack(id, updated);
        Assert.Same(updated, original[2]);
        Assert.Same(updated, items[queue.IndexOfEntry(id)]);
        queue.RemoveEntry(id);
        Assert.Equal(queue.Entries.Select(e => e.Track), items);
        Assert.Equal(queue.OriginalEntries.Select(e => e.Track), original);
        queue.Clear();
        Assert.Empty(items);
        Assert.Empty(original);
    }

    [Fact]
    public void PlaybackQueueResolveCollectionStartIndexRespectsModeAndAvoidsCurrentTrack()
    {
        var queue = new PlaybackQueue(new Random(42));
        var tracks = Enumerable.Range(0, 5)
            .Select(i => new Track { Hash = $"H{i}", Name = $"Song {i}" })
            .ToArray();

        Assert.Equal(-1, queue.ResolveCollectionStartIndex(Array.Empty<Track>()));
        Assert.Equal(0, queue.ResolveCollectionStartIndex(tracks, t => t.Hash == "H0"));

        queue.SetRepeatOneMode(true);
        Assert.Equal(0, queue.ResolveCollectionStartIndex(tracks, t => t.Hash == "H0"));

        queue.SetShuffleMode(true);
        Assert.Equal(0, queue.ResolveCollectionStartIndex([tracks[0]], t => t.Hash == "H0"));

        // 无当前曲时应覆盖全部索引（含非首曲）
        var seenAll = new HashSet<int>();
        for (var i = 0; i < 60; i++)
            seenAll.Add(queue.ResolveCollectionStartIndex(tracks));
        Assert.Equal(5, seenAll.Count);
        Assert.Contains(seenAll, idx => idx > 0);

        // 存在当前曲且有其他不同候选时，绝不抽中当前曲
        var seenExcludingFirst = new HashSet<int>();
        for (var i = 0; i < 60; i++)
        {
            var picked = queue.ResolveCollectionStartIndex(tracks, t => t.Hash == "H0");
            Assert.NotEqual(0, picked);
            seenExcludingFirst.Add(picked);
        }

        Assert.Equal(new[] { 1, 2, 3, 4 }, seenExcludingFirst.OrderBy(i => i).ToArray());

        // 全部候选均为同一当前曲目时安全回退
        Track[] duplicates = [new() { Hash = "SAME" }, new() { Hash = "SAME" }];
        for (var i = 0; i < 10; i++)
        {
            var picked = queue.ResolveCollectionStartIndex(duplicates, t => t.Hash == "SAME");
            Assert.InRange(picked, 0, 1);
        }
    }

    [Fact]
    public void TailTelemetryRetainsNewestSamplesAndIncludesEightSecondBoundary()
    {
        var buffer = new TailTelemetryBuffer(3);
        foreach (var second in new[] { 1, 2, 3, 10 })
            buffer.Capture(new AudioAnalysisSnapshot
            {
                PositionSeconds = second, DurationSeconds = 60, Rms = second == 10 ? 0 : second,
                Brightness = second
            });

        Assert.Equal(3, buffer.Count);
        var metrics = buffer.BuildMetrics()!.Value;
        Assert.Equal(5d / 3, metrics.TailRms, 6);
        Assert.Equal(5, metrics.TailBrightness);
        Assert.Equal(7, metrics.TailSilenceSec);
        buffer.Capture(new AudioAnalysisSnapshot { PositionSeconds = 26, DurationSeconds = 60 });
        Assert.Equal(1, buffer.Count);
        buffer.Clear();
        Assert.Null(buffer.BuildMetrics());
    }

    [Fact]
    public void TailTelemetryAndTransitionPlannerComputeExpectedProfiles()
    {
        var buffer = new TailTelemetryBuffer();
        buffer.Capture(new AudioAnalysisSnapshot { PositionSeconds = 170, DurationSeconds = 180, Rms = 0.25f, Brightness = 0.5f });
        buffer.Capture(new AudioAnalysisSnapshot { PositionSeconds = 173, DurationSeconds = 180, Rms = 0.20f, Brightness = 0.4f });
        buffer.Capture(new AudioAnalysisSnapshot { PositionSeconds = 176, DurationSeconds = 180, Rms = 0.001f, Brightness = 0.1f });

        var metrics = buffer.BuildMetrics();
        Assert.NotNull(metrics);
        Assert.InRange(metrics.Value.TailSilenceSec, 2.9, 3.1);

        // 回退（Seek 回前面）自动清掉旧尾部采样
        buffer.Capture(new AudioAnalysisSnapshot { PositionSeconds = 100, DurationSeconds = 180, Rms = 0.3f, Brightness = 0.6f });
        Assert.Equal(1, buffer.Count);

        var fallback = SeamlessTransitionPlanner.BuildFallbackProfile(availableOverlapSec: 3.0);
        Assert.Equal(3.0, fallback.OverlapSec, precision: 3);
        Assert.Equal(SeamlessTransitionPlanner.FallbackMixEntrySec, fallback.MixEntrySec);

        var handoff = SeamlessTransitionPlanner.BuildPreserveOutroHandoffProfile(fallback);
        Assert.True(handoff.IsSilentHandoff);
        Assert.Equal(0.35, handoff.OverlapSec);
    }

    [Fact]
    public void RemoteSourceRecoveryStateTracksCandidatesLimitAndProgressReset()
    {
        var state = new RemoteSourceRecoveryState(maxAttempts: 2);
        state.SetActiveTrack(isLocal: false, "https://cdn.example.com/a.flac", AudioQuality.Lossless);

        Assert.Equal([AudioQuality.Lossless, AudioQuality.High], state.BuildQualityCandidates(AudioQuality.Standard));

        state.SetActiveTrack(isLocal: false, "https://cdn.example.com/a.mp3", AudioQuality.Standard);
        Assert.Equal([AudioQuality.Standard], state.BuildQualityCandidates(AudioQuality.High));

        Assert.True(state.TryBeginRecovery());
        Assert.False(state.TryBeginRecovery());
        Assert.True(state.IsRecovering);
        state.EndRecovery();
        Assert.False(state.IsRecovering);

        state.RecordAttempt();
        state.MarkRecoveryPosition(10.0);
        Assert.False(state.HasReachedAttemptLimit);
        state.ResetAttemptsIfProgressed(11.5);
        Assert.Equal(1, state.Attempts);
        state.ResetAttemptsIfProgressed(12.5);
        Assert.Equal(0, state.Attempts);

        state.RecordAttempt();
        state.RecordAttempt();
        Assert.True(state.HasReachedAttemptLimit);

        var sameExpired = PlaybackSourceResult.Remote("https://cdn.example.com/old", PlaybackSourceOrigin.KugouCatalog);
        Assert.True(RemoteSourceRecoveryState.ShouldRejectCandidate(sameExpired, expired: true, "https://cdn.example.com/old"));
        Assert.False(RemoteSourceRecoveryState.ShouldRejectCandidate(sameExpired, expired: false, "https://cdn.example.com/old"));
        Assert.False(RemoteSourceRecoveryState.ShouldRejectCandidate(sameExpired, expired: true, "https://cdn.example.com/other"));
    }

    [Fact]
    public async Task PlaybackEngineOrchestratesQueueQualityAndLifecycle()
    {
        SimpleAudioPlayer.Initialize(0);
        var storage = new CoreStorageContext(
            Path.Combine(_root, "engine", "data"),
            Path.Combine(_root, "engine", "cache"));
        var transport = new StubPlaybackTransport();
        using var audioCoordinator = new InMemoryWavePlaybackCoordinator();
        using var runtime = new KaMusicRuntime(new KaMusicRuntimeOptions
        {
            Storage = storage,
            Transport = transport,
            PlaybackCoordinator = audioCoordinator,
            ClientName = "PlaybackEngineTest"
        });
        try
        {
            runtime.SessionManager.Session.UserId = "42";
            runtime.SessionManager.Session.Token = "valid-token";

            var engine = runtime.PlaybackEngine;
            engine.SetQualityPreference(AudioQuality.High);
            engine.SetSeamlessTransitionEnabled(false);

            var t1 = new Track { Hash = "HASH_Q", Name = "Track One", Singer = "Artist", AlbumId = "ALB1", DurationSeconds = 12 };
            var t2 = new Track { Hash = "HASH_2", Name = "Track Two", Singer = "Artist", AlbumId = "ALB2", DurationSeconds = 12 };

            var trackEvents = new List<string?>();
            engine.TrackChanged += t => trackEvents.Add(t?.Hash);

            Assert.True(await engine.PlayAsync(t1, [t1, t2]));
            Assert.True(engine.IsPlaying);
            Assert.Equal("HASH_Q", engine.CurrentTrack?.Hash);
            Assert.Equal(778899L, engine.CurrentTrack?.AlbumAudioId);
            Assert.Equal(0L, t1.AlbumAudioId);
            Assert.Equal(2, engine.DisplayQueue.Count);
            Assert.Single(audioCoordinator.Loads);

            // 音质切换应重载流并更新当前偏好
            Assert.True(await engine.SwitchQualityAsync(AudioQuality.Standard));
            Assert.Equal(AudioQuality.Standard, engine.MusicQuality);
            Assert.Equal(2, audioCoordinator.Loads.Count);

            // 队列持久化与恢复
            engine.SaveQueueCache();
            Assert.True(await engine.PlayNextAsync());
            Assert.Equal("HASH_2", engine.CurrentTrack?.Hash);

            engine.Pause();
            Assert.False(engine.IsPlaying);

            engine.Stop();
            Assert.False(engine.IsPlaying);
            Assert.Equal(["HASH_Q", "HASH_2"], trackEvents);

            // 确认新 PlaybackEngine 可从 SQLite 恢复缓存队列
            using var restoreCoordinator = new InMemoryWavePlaybackCoordinator();
            using var engine2 = new PlaybackEngine(
                restoreCoordinator,
                runtime.TrackSourceRecovery,
                runtime.QueueCacheStore,
                runtime.PlaybackHistory,
                runtime.PersonalFm);
            Assert.True(engine2.RestoreCachedQueue());
            Assert.Equal("HASH_Q", engine2.CurrentTrack?.Hash);
            Assert.Equal(2, engine2.Queue.Count);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task PlaybackEngine_RemoveOnFailureAfterSelect_DoesNotSkipNextTrack()
    {
        SimpleAudioPlayer.Initialize(0);
        var storage = new CoreStorageContext(
            Path.Combine(_root, "engine-fail", "data"),
            Path.Combine(_root, "engine-fail", "cache"));
        var transport = new StubPlaybackTransport();
        using var audioCoordinator = new InMemoryWavePlaybackCoordinator
        {
            ShouldFailLoad = static (_, name) => name == "Broken"
        };
        using var runtime = new KaMusicRuntime(new KaMusicRuntimeOptions
        {
            Storage = storage,
            Transport = transport,
            PlaybackCoordinator = audioCoordinator,
            ClientName = "PlaybackEngineFailTest"
        });

        try
        {
            runtime.SessionManager.Session.UserId = "42";
            runtime.SessionManager.Session.Token = "valid-token";

            using var engine = new PlaybackEngine(
                audioCoordinator,
                runtime.TrackSourceRecovery,
                runtime.QueueCacheStore,
                runtime.PlaybackHistory,
                runtime.PersonalFm,
                options: new PlaybackEngineOptions
                {
                    RemoveOnFailure = true,
                    AutoAdvanceOnFailure = true
                });
            engine.SetQualityPreference(AudioQuality.High);
            engine.SetSeamlessTransitionEnabled(false);

            var t0 = new Track { Hash = "H0", Name = "First", Singer = "Artist", DurationSeconds = 12 };
            var t1 = new Track { Hash = "H1", Name = "Broken", Singer = "Artist", DurationSeconds = 12 };
            var t2 = new Track { Hash = "H2", Name = "Third", Singer = "Artist", DurationSeconds = 12 };

            var advancedToThird = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.TrackChanged += track =>
            {
                if (track?.Hash == "H2")
                    advancedToThird.TrySetResult();
            };

            Assert.False(await engine.PlayAsync(t1, [t0, t1, t2]));
            await advancedToThird.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("H2", engine.CurrentTrack?.Hash);
            Assert.Equal(["H0", "H2"], engine.Queue.Items.Select(t => t.Hash));
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task PlaybackAudioEffectsController_ToggleNormalization_AppliesCachedGainSynchronously()
    {
        SimpleAudioPlayer.Initialize(0);
        var path = Path.Combine(_root, $"norm-toggle-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, CreateLoudWave(durationSeconds: 2, amplitude: 0.8f));

        var expectedGain = await TrackVolumeNormalizer.EstimateGainAsync(path, isLocal: true, durationSeconds: 2);
        Assert.InRange(expectedGain, 0.1f, 0.7f);

        using var coordinator = new InMemoryWavePlaybackCoordinator();
        var effects = new PlaybackAudioEffectsController(coordinator);
        coordinator.Player.SetVolume(0.8f);
        Assert.True(coordinator.Player.Load(path), coordinator.Player.LastErrorDetail);

        var track = new Track { Hash = "LOCAL_NORM", Name = "Loud", LocalFilePath = path, DurationSeconds = 2 };

        var enableTask = effects.EnableVolumeNormalizationAsync(track);
        Assert.True(enableTask.IsCompletedSuccessfully);
        Assert.Equal(expectedGain, coordinator.Player.ActiveNormalizationGain, precision: 3);
        Assert.Equal(0.8f * 0.8f * expectedGain, coordinator.Player.GetVolume(), precision: 3);

        effects.DisableVolumeNormalization();
        Assert.Equal(0.8f * 0.8f, coordinator.Player.GetVolume(), precision: 3);

        var reEnableTask = effects.EnableVolumeNormalizationAsync(track);
        Assert.True(reEnableTask.IsCompletedSuccessfully);
        Assert.Equal(expectedGain, coordinator.Player.ActiveNormalizationGain, precision: 3);
        Assert.Equal(0.8f * 0.8f * expectedGain, coordinator.Player.GetVolume(), precision: 3);
    }

    [Fact]
    public async Task PlaybackEngine_AutoCrossfadeBeforePreparedNormalizationCompletes_StillAppliesGain()
    {
        SimpleAudioPlayer.Initialize(0);
        var storage = new CoreStorageContext(
            Path.Combine(_root, "engine-norm", "data"),
            Path.Combine(_root, "engine-norm", "cache"));
        var loudWave = CreateLoudWave(durationSeconds: 2, amplitude: 0.8f);
        var nextUri = $"test-engine-norm://next-{Guid.NewGuid():N}.wav";
        var enteredAnalysis = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowAnalysis = new ManualResetEventSlim(false);
        SimpleAudioPlayer.CustomSourceOpener = source =>
            string.Equals(source, nextUri, StringComparison.Ordinal)
                ? new GatedWaveStream(loudWave, enteredAnalysis, allowAnalysis)
                : null;

        using var audioCoordinator = new InMemoryWavePlaybackCoordinator();
        var resolver = new StubLocalRecoveryService(new Dictionary<string, string>
        {
            ["H1"] = "test-engine-norm://first.wav",
            ["H2"] = nextUri
        });

        try
        {
            using var engine = new PlaybackEngine(
                audioCoordinator,
                resolver,
                queueCacheStore: null,
                historyService: null,
                personalFm: null,
                transitionAnalysisService: new StaticTransitionAnalysisService());
            engine.SetVolume(0.8f);
            engine.AudioEffects.Initialize(true);
            engine.SetSeamlessTransitionEnabled(true);
            engine.SetPreserveOutro(false);

            var t1 = new Track { Hash = "H1", Name = "First", Singer = "Artist", DurationSeconds = 12 };
            var t2 = new Track { Hash = "H2", Name = "Second", Singer = "Artist", DurationSeconds = 12 };

            Assert.True(await engine.PlayAsync(t1, [t1, t2]));

            // Seek into the preload window so Tick prepares Track 2 and starts background loudness analysis.
            engine.Player.SetPosition(TimeSpan.FromSeconds(5));
            engine.Tick(runWatchdog: false);
            await enteredAnalysis.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(engine.Player.HasPreparedTrack);

            // Trigger auto-crossfade BEFORE Track 2's loudness measurement finishes.
            engine.Player.SetPosition(TimeSpan.FromSeconds(9.5));
            engine.Tick(runWatchdog: false);
            Assert.Equal("H2", engine.CurrentTrack?.Hash);
            Assert.Equal(1.0f, engine.Player.ActiveNormalizationGain, precision: 3);

            // Now let Track 2's loudness analysis complete; the newly active track must receive its measured gain.
            allowAnalysis.Set();
            Assert.True(
                SpinWait.SpinUntil(() => engine.Player.ActiveNormalizationGain < 0.7f, TimeSpan.FromSeconds(5)),
                $"Expected active normalization gain < 0.7f, actual={engine.Player.ActiveNormalizationGain}");
        }
        finally
        {
            allowAnalysis.Set();
            SimpleAudioPlayer.CustomSourceOpener = null;
            storage.CloseAllPools();
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class InMemoryWavePlaybackCoordinator : IPlaybackCoordinator
    {
        private static readonly byte[] SilentWave = CreateSilentWave();

        public DualTrackAudioPlayer Player { get; } = new();
        public List<string> Loads { get; } = [];
        public List<string> Prepared { get; } = [];
        public Func<string, string, bool>? ShouldFailLoad { get; set; }

        public Task<bool> LoadAsync(
            string source,
            string songName,
            float normalizationGain,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Loads.Add(source);
            if (ShouldFailLoad?.Invoke(source, songName) == true)
                return Task.FromResult(false);
            var stream = new MemoryStream(SilentWave, writable: false);
            return Task.FromResult(Player.Load(stream, stream.Length, source, useUnbuffered: true));
        }

        public Task<bool> PrepareNextAsync(
            string source,
            string songName,
            float normalizationGain,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Prepared.Add(songName);
            var stream = new MemoryStream(SilentWave, writable: false);
            return Task.FromResult(Player.PrepareNext(stream, stream.Length, source, useUnbuffered: true));
        }

        public void InvalidatePendingLoads()
        {
        }

        public void Dispose() => Player.Dispose();

        private static byte[] CreateSilentWave()
        {
            const int bytes = 8000 * 2 * 12;
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("RIFF"u8);
            writer.Write(36 + bytes);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(bytes);
            stream.SetLength(44 + bytes);
            return stream.ToArray();
        }
    }

    private static byte[] CreateLoudWave(int durationSeconds, float amplitude)
    {
        const int sampleRate = 22050;
        const short channels = 2;
        var frames = sampleRate * durationSeconds;
        var bytes = frames * channels * sizeof(short);
        using var stream = new MemoryStream(44 + bytes);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * sizeof(short));
        writer.Write((short)(channels * sizeof(short)));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        for (var i = 0; i < frames; i++)
        {
            var sample = (short)(short.MaxValue * amplitude * Math.Sin(2 * Math.PI * 440.0 * i / sampleRate));
            writer.Write(sample);
            writer.Write(sample);
        }

        return stream.ToArray();
    }

    private sealed class GatedWaveStream(
        byte[] data,
        TaskCompletionSource enteredAnalysis,
        ManualResetEventSlim allowAnalysis) : MemoryStream(data, writable: false)
    {
        private int _gated;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position >= 4096 && Interlocked.Exchange(ref _gated, 1) == 0)
            {
                enteredAnalysis.TrySetResult();
                allowAnalysis.Wait(TimeSpan.FromSeconds(10));
            }

            return base.Read(buffer, offset, count);
        }
    }

    private sealed class StubLocalRecoveryService(IReadOnlyDictionary<string, string> sources) : ITrackSourceRecoveryService
    {
        public Task<PlaybackSourceResult> ResolveWithRecoveryAsync(
            Track track,
            string quality,
            CancellationToken cancellationToken) =>
            Task.FromResult(sources.TryGetValue(track.Hash, out var source)
                ? PlaybackSourceResult.Local(source)
                : PlaybackSourceResult.Failed(PlaybackSourceFailureReason.Unavailable, PlaybackSourceOrigin.LocalFile));
    }

    private sealed class StaticTransitionAnalysisService : ITransitionAnalysisService
    {
        public Task<TransitionProfile> AnalyzeAsync(
            PreparedTrack current,
            PreparedTrack next,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(TransitionProfile.Default);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubVipEntitlementService : IVipEntitlementService
    {
        public int CallCount { get; private set; }

        public Task<VipEntitlementResult> TryEnsureDailyVipAsync(CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(VipEntitlementResult.SuccessResult);
        }
    }

    private sealed class FlakyTrackSourceResolver : ITrackSourceResolver
    {
        public bool FailNextOnce { get; set; } = true;

        public Task<PlaybackSourceResult> ResolveAsync(Track track, string quality, CancellationToken cancellationToken)
        {
            if (FailNextOnce)
            {
                FailNextOnce = false;
                return Task.FromResult(PlaybackSourceResult.Failed(
                    PlaybackSourceFailureReason.EmptyUrl,
                    PlaybackSourceOrigin.KugouCatalog));
            }

            return Task.FromResult(PlaybackSourceResult.Remote(
                "https://cdn.example.com/recovered.mp3",
                PlaybackSourceOrigin.KugouCatalog));
        }
    }

    private sealed class StubPlaybackTransport : IKgTransport
    {
        public string? LastRequestedQuality { get; private set; }
        public int RefreshCount { get; private set; }

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            switch (request.Path)
            {
                case "/v2/get_res_privilege/lite":
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new[]
                        {
                            new
                            {
                                hash = "HASH_Q",
                                album_audio_id = 778899L,
                                quality = "320",
                                relate_goods = new[]
                                {
                                    new { hash = "HASH_Q_128", album_audio_id = 778899L, quality = "128" },
                                    new { hash = "HASH_Q_320", album_audio_id = 778899L, quality = "320" }
                                }
                            }
                        }
                    }));

                case "/v5/url":
                    if (request.Params.TryGetValue("quality", out var quality))
                        LastRequestedQuality = quality;
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        url = new[] { "https://cdn.example.com/320.mp3" }
                    }));

                case "/v5/login_by_token":
                    RefreshCount++;
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new { userid = 42L, token = "refreshed-token" }
                    }));

                default:
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { status = 1 }));
            }
        }
    }
}
