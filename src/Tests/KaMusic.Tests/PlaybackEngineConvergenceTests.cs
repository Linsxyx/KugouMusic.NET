using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Threading;
using KaMusic.Core;
using KaMusic.Core.Contracts;
using KaMusic.Core.Playback;
using KaMusic.Core.Radio;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;

namespace KaMusic.Tests;

/// <summary>
///     Wave 1B-2 播放“双脑合拢”专项回归测试：验证 <see cref="PlayerViewModel" /> 已彻底收敛为
///     <see cref="PlaybackEngine" /> 的薄 UI 投影层，覆盖播放/队列/看门狗/远程恢复/FM/音质/快照撤回、
///     重复 Hash 槽位独立性以及频谱 FFT 消费者门控。
/// </summary>
public sealed class PlaybackEngineConvergenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"kamusic-convergence-{Guid.NewGuid():N}");

    public PlaybackEngineConvergenceTests()
    {
        Directory.CreateDirectory(_root);
        SimpleAudioPlayer.Initialize(0);
    }

    [Fact]
    public async Task PlayerViewModel_DelegatesPlaybackQueueQualityAndDiagnosticsThroughPlaybackEngine()
    {
        using var harness = CreateHarness();
        var s1 = Song("H1", "First");
        var s2 = Song("H2", "Second");
        var s3 = Song("H3", "Third");

        await harness.Player.PlaySongAsync(s1, [s1, s2, s3]);

        Assert.Same(harness.Engine, harness.Player.Engine);
        Assert.Same(harness.Engine.Watchdog, harness.Player.Watchdog);
        Assert.Same(harness.Engine.RemoteRecovery, harness.Player.RemoteRecovery);
        Assert.Same(harness.Engine.Guard, harness.Player.Guard);

        Assert.True(harness.Engine.IsPlaying);
        Assert.True(harness.Player.IsPlayingAudio);
        Assert.Equal("H1", harness.Engine.CurrentTrack?.Hash);
        Assert.Same(s1, harness.Player.CurrentPlayingSong);
        Assert.Same(s1, harness.Player.DisplayedPlayingSong);
        Assert.Equal(3, harness.Engine.Queue.Count);
        Assert.Equal([s1, s2, s3], harness.Player.PlaybackQueue);
        Assert.Equal([s1, s2, s3], harness.Player.DisplayPlaybackQueue);

        // 切下一首仅改变当前指针，UI AvaloniaList 不能整表重建。
        var actions = new List<NotifyCollectionChangedAction>();
        harness.Player.PlaybackQueue.CollectionChanged += (_, e) => actions.Add(e.Action);

        await harness.Player.PlayNextCommand.ExecuteAsync(null);
        Assert.Equal("H2", harness.Engine.CurrentTrack?.Hash);
        Assert.Same(s2, harness.Player.CurrentPlayingSong);
        Assert.Empty(actions);

        // 拖拽排序通过 PlaybackEngine 增量 Move 同步至 UI 队列，不触发 Reset。
        Assert.True(harness.Player.MoveQueueItem(2, 0));
        Assert.Equal(["H3", "H1", "H2"], harness.Engine.Queue.Items.Select(t => t.Hash));
        Assert.Equal([s3, s1, s2], harness.Player.PlaybackQueue);
        Assert.Equal([NotifyCollectionChangedAction.Move], actions);

        // 音质切换经由 PlaybackEngine 执行并回传 QualityChanged。
        Assert.True(await harness.Player.SwitchQualityAsync(AudioQuality.Lossless));
        Assert.Equal(AudioQuality.Lossless, harness.Engine.MusicQuality);
        Assert.Equal(AudioQuality.Lossless, harness.Player.MusicQuality);
        Assert.Equal(3, harness.Coordinator.Loads.Count);

        // 音质切换失败经由 PlaybackEngine.Diagnostic 映射为 Toast 提示。
        harness.Recovery.Resolve = static (_, _) =>
            PlaybackSourceResult.Failed(PlaybackSourceFailureReason.Unavailable, PlaybackSourceOrigin.KugouCatalog);
        Assert.False(await harness.Player.SwitchQualityAsync(AudioQuality.Standard));
        Assert.Equal(AudioQuality.Lossless, harness.Engine.MusicQuality);
        Assert.Contains(harness.Toasts.Queued, t => t.Title == "切换音质失败");

        // 需登录错误经由 PlaybackEngine.Diagnostic 映射为“请先登录”提示。
        harness.Recovery.Resolve = static (_, _) =>
            PlaybackSourceResult.Failed(PlaybackSourceFailureReason.LoginRequired, PlaybackSourceOrigin.KugouCatalog);
        await harness.Player.PlaySongAsync(Song("H4", "Locked"));
        Assert.Contains(harness.Toasts.Queued, t => t.Title == "请先登录");
    }

    [Fact]
    public async Task PlayerViewModel_WatchdogAndRemoteRecoveryDelegateToPlaybackEngine()
    {
        long fakeTick = 50_000;
        var watchdog = new PlaybackWatchdog(
            tickCount64: () => fakeTick,
            stallThresholdMs: 5000,
            stoppedThresholdMs: 1000,
            maxRecoveryAttempts: 1);

        using var harness = CreateHarness(watchdog: watchdog);
        var s1 = Song("H1", "Streaming");
        await harness.Player.PlaySongAsync(s1, [s1]);
        Assert.True(harness.Player.IsPlayingAudio);

        // 远程恢复直接由 PlaybackEngine 驱动，更新 RemoteRecovery 计数并保持播放态与恢复位置。
        harness.Recovery.Resolve = static (_, q) =>
            PlaybackSourceResult.Remote($"https://cdn.example.invalid/recovered-{q}.wav", PlaybackSourceOrigin.KugouCatalog);
        await harness.Engine.TryRecoverRemoteSourceAsync(
            harness.Engine.CurrentEntry!,
            harness.Engine.PlayRequestVersion,
            resumePositionSeconds: 6.5);

        Assert.Equal(1, harness.Engine.RemoteRecovery.Attempts);
        Assert.Equal(1, harness.Player.RemoteRecovery.Attempts);
        Assert.True(harness.Player.IsPlayingAudio);
        Assert.InRange(harness.Player.CurrentPositionSeconds, 6.4, 6.6);
        Assert.Equal(2, harness.Coordinator.Loads.Count);

        // 模拟底层音频意外停止超过看门狗上限：PlaybackEngine 决定 PauseStopped，
        // 并在 PlaybackStateChanged(false) 之前发出 PauseReasonChanged(SystemStop)。
        harness.Engine.Player.Stop();
        Assert.True(harness.Engine.Player.IsStopped);

        InvokeTimerTick(harness.Player); // 记录首次停止时间戳
        fakeTick += 1100;
        InvokeTimerTick(harness.Player); // 第 1 次恢复尝试
        Assert.Equal(1, harness.Engine.Watchdog.RecoveryAttempts);

        // 等待后台恢复尝试退出并仍保持停止态后，再次超时触发 PauseStopped。
        Assert.True(SpinWait.SpinUntil(() => harness.Engine.Player.IsStopped, TimeSpan.FromSeconds(2)));
        fakeTick += 1100;
        InvokeTimerTick(harness.Player);

        Assert.False(harness.Engine.IsPlaying);
        Assert.False(harness.Player.IsPlayingAudio);
        Assert.Equal(PlaybackPauseReason.SystemStop, harness.MediaSession.PauseReasonAtStop);
    }

    [Fact]
    public async Task PlayerViewModel_PersonalFmDelegatesThroughPlaybackEngine()
    {
        using var harness = CreateHarness();
        var fm1 = Song("FM1", "FM Track 1");
        var fm2 = Song("FM2", "FM Track 2");

        await harness.Player.StartPersonalFmAsync([fm1, fm2], PersonalFmMode.Normal, default);
        Assert.True(harness.Engine.IsPersonalFmActive);
        Assert.True(harness.Player.IsPersonalFmSessionActive);
        Assert.Equal("FM1", harness.Engine.CurrentTrack?.Hash);
        Assert.Same(fm1, harness.Player.CurrentPlayingSong);

        await harness.Player.PlayNextPersonalFmAsync();
        Assert.Equal("FM2", harness.Engine.CurrentTrack?.Hash);
        Assert.Equal("FM2", harness.Player.CurrentPlayingSong?.Hash);

        await harness.Player.PlayPreviousPersonalFmAsync();
        Assert.Equal("FM1", harness.Engine.CurrentTrack?.Hash);

        harness.Player.ClearPersonalFmSession();
        Assert.False(harness.Engine.IsPersonalFmActive);
        Assert.False(harness.Player.IsPersonalFmSessionActive);
    }

    [Fact]
    public async Task OfflineQueueRestore_DefersOnlineLyricsUntilConnectedAndOnlyLoadsCurrentSong()
    {
        var transport = new OfflineStubTransport();
        using var harness = CreateHarness(transport: transport);
        var player = harness.Player;
        player.SetOnlineLyricsEnabled(false);
        var first = Song("FIRST", "First");
        var second = Song("SECOND", "Second");
        await player.PlaySongAsync(first, [first, second]);
        await player.PlaySongAsync(second, [first, second]);
        var snapshot = player.CaptureClearQueueUndoSnapshot();
        Assert.NotNull(snapshot);
        player.ClearQueue();
        Assert.True(await player.RestoreQueueSnapshotAsync(snapshot, resumePlayback: false));
        Assert.Empty(transport.LyricSearches);

        player.SetOnlineLyricsEnabled(true);
        player.SetOnlineLyricsEnabled(true);
        Assert.Equal("SECOND", Assert.Single(transport.LyricSearches));
    }

    [Fact]
    public async Task PlayerViewModel_ClearQueueAndRestoreSnapshot_PreservesDuplicateHashSlotsAndPosition()
    {
        using var harness = CreateHarness();
        var dup1 = Song("SAME", "Duplicate One");
        var mid = Song("MID", "Middle");
        var dup2 = Song("SAME", "Duplicate Two");

        await harness.Player.PlaySongAsync(dup2, [dup1, mid, dup2]);
        Assert.Equal(3, harness.Engine.Queue.Count);
        Assert.Equal(2, harness.Engine.Queue.CurrentIndex);
        Assert.Same(dup2, harness.Player.CurrentPlayingSong);
        Assert.NotEqual(harness.Engine.Queue.Entries[0].Id, harness.Engine.Queue.Entries[2].Id);

        harness.Engine.SetCurrentPositionForHost(7.5);
        var snapshot = harness.Player.CaptureClearQueueUndoSnapshot();
        Assert.NotNull(snapshot);
        Assert.False(snapshot!.IsEmpty);
        Assert.Equal(3, snapshot.ItemCount);

        harness.Player.ClearQueue();
        Assert.Empty(harness.Engine.Queue.Entries);
        Assert.Empty(harness.Player.PlaybackQueue);
        Assert.Empty(harness.Player.DisplayPlaybackQueue);
        Assert.False(harness.Player.IsPlayingAudio);

        // 不自动续播恢复：精准还原全部槽位引用、当前索引与进度。
        Assert.True(await harness.Player.RestoreQueueSnapshotAsync(snapshot, resumePlayback: false));
        Assert.Equal(3, harness.Engine.Queue.Count);
        Assert.Equal(2, harness.Engine.Queue.CurrentIndex);
        Assert.Same(dup1, harness.Player.PlaybackQueue[0]);
        Assert.Same(mid, harness.Player.PlaybackQueue[1]);
        Assert.Same(dup2, harness.Player.PlaybackQueue[2]);
        Assert.Same(dup2, harness.Player.CurrentPlayingSong);
        Assert.Same(dup2, harness.Player.DisplayedPlayingSong);
        Assert.InRange(harness.Player.CurrentPositionSeconds, 7.4, 7.6);
        Assert.False(harness.Player.IsPlayingAudio);

        // 带自动续播恢复：通过 PlaybackEngine 重新起播并回到保存进度。
        harness.Player.ClearQueue();
        Assert.True(await harness.Player.RestoreQueueSnapshotAsync(snapshot, resumePlayback: true));
        Assert.True(harness.Engine.IsPlaying);
        Assert.True(harness.Player.IsPlayingAudio);
        Assert.Same(dup2, harness.Player.CurrentPlayingSong);
        Assert.InRange(harness.Player.CurrentPositionSeconds, 7.0, 8.0);
    }

    [Fact]
    public async Task PlayerViewModel_DuplicateHashSlots_StayDistinctAcrossShuffleAddNextAndRemove()
    {
        using var harness = CreateHarness(queueRandom: new Random(7));
        var dup1 = Song("SAME", "Dup First");
        var mid = Song("MID", "Middle");
        var dup2 = Song("SAME", "Dup Second");
        var tail = Song("TAIL", "Tail");

        await harness.Player.PlaySongAsync(dup2, [dup1, mid, dup2, tail]);
        Assert.Same(dup2, harness.Player.CurrentPlayingSong);

        harness.Player.ApplyPlayMode(PlayMode.Shuffle, saveSettings: false);
        Assert.Same(dup2, harness.Player.PlaybackQueue[0]);
        Assert.Equal(4, harness.Player.PlaybackQueue.Count);
        Assert.Contains(harness.Player.PlaybackQueue, item => ReferenceEquals(item, dup1));

        // 把第一条重复槽位插到下一首，不能影响正在播放的第二条重复槽位。
        ((IPlaybackCommands)harness.Player).AddToNext(dup1);
        Assert.Same(dup2, harness.Player.CurrentPlayingSong);
        Assert.Same(dup1, harness.Player.PlaybackQueue[1]);

        harness.Player.ApplyPlayMode(PlayMode.Normal, saveSettings: false);
        Assert.Equal(["Middle", "Dup Second", "Dup First", "Tail"], harness.Player.PlaybackQueue.Select(s => s.Name));
        Assert.Same(dup2, harness.Player.CurrentPlayingSong);

        // 移除第一条重复槽位后，第二条重复槽位保持播放不受影响。
        await harness.Player.RemoveFromQueueCommand.ExecuteAsync(dup1);
        Assert.Same(dup2, harness.Player.CurrentPlayingSong);
        Assert.Equal(3, harness.Engine.Queue.Count);
        Assert.Equal([mid, dup2, tail], harness.Player.PlaybackQueue);
        Assert.True(harness.Player.IsPlayingAudio);
    }

    [Fact]
    public async Task PlayerViewModel_PlayCollectionAndReplaceQueue_RespectShuffleModeAndAvoidCurrentTrack()
    {
        using var harness = CreateHarness(queueRandom: new Random(42));
        var songs = Enumerable.Range(0, 5)
            .Select(i => Song($"H{i}", $"Track {i}"))
            .ToArray();

        // 1. 顺序与单曲循环模式：整表播放与替换队列始终从第 1 首开始
        await harness.Player.PlayCollectionAsync(songs);
        Assert.Same(songs[0], harness.Player.CurrentPlayingSong);
        Assert.Equal(songs, harness.Player.PlaybackQueue);

        harness.Player.ApplyPlayMode(PlayMode.RepeatOne, saveSettings: false);
        await harness.Player.PlayCollectionAsync(songs);
        Assert.Same(songs[0], harness.Player.CurrentPlayingSong);

        // 2. 随机模式：当前正播 songs[0]，再次 PlayCollectionAsync 应避开 songs[0] 且保留原序
        harness.Player.ApplyPlayMode(PlayMode.Shuffle, saveSettings: false);
        await harness.Player.PlayCollectionAsync(songs);
        var firstRandom = harness.Player.CurrentPlayingSong;
        Assert.NotNull(firstRandom);
        Assert.NotSame(songs[0], firstRandom);
        Assert.Same(firstRandom, harness.Player.PlaybackQueue[0]);
        Assert.Equal(songs.Select(s => s.Hash), harness.Engine.Queue.OriginalItems.Select(t => t.Hash));

        // 3. 随机模式下 ReplacePlaybackQueueAsync 避开当前曲、立即按洗牌顺序建队且不二次洗牌
        List<string>? orderOnQueueReset = null;
        var resetCount = 0;
        harness.Engine.Queue.Changed += change =>
        {
            if (change.Kind == PlaybackQueueChangeKind.Reset)
            {
                resetCount++;
                orderOnQueueReset = harness.Engine.Queue.Entries.Select(e => e.Track.Hash).ToList();
            }
        };

        await harness.Player.ReplacePlaybackQueueAsync(songs);
        var secondRandom = harness.Player.CurrentPlayingSong;
        Assert.NotNull(secondRandom);
        Assert.NotSame(firstRandom, secondRandom);
        Assert.Same(secondRandom, harness.Player.PlaybackQueue[0]);
        Assert.Equal(1, resetCount);
        Assert.Equal(orderOnQueueReset, harness.Player.PlaybackQueue.Select(s => s.Hash).ToList());
        Assert.Equal(songs.Select(s => s.Hash), harness.Engine.Queue.OriginalItems.Select(t => t.Hash));

        // 4. 切回顺序播放应无损还原歌单原序，同时保持当前曲目不变
        harness.Player.ApplyPlayMode(PlayMode.Normal, saveSettings: false);
        Assert.Equal(songs.Select(s => s.Hash), harness.Player.PlaybackQueue.Select(s => s.Hash));
        Assert.Same(secondRandom, harness.Player.CurrentPlayingSong);

        // 5. 随机模式下显式指定单曲播放或显式指定 startSong，仍严格以指定歌曲为第一首
        harness.Player.ApplyPlayMode(PlayMode.Shuffle, saveSettings: false);
        await harness.Player.PlaySongAsync(songs[2], songs);
        Assert.Same(songs[2], harness.Player.CurrentPlayingSong);
        Assert.Same(songs[2], harness.Player.PlaybackQueue[0]);

        await harness.Player.ReplacePlaybackQueueAsync(songs, songs[3]);
        Assert.Same(songs[3], harness.Player.CurrentPlayingSong);
        Assert.Same(songs[3], harness.Player.PlaybackQueue[0]);

        // 6. 全为同身份重复曲时安全回退不抛异常
        var dup1 = Song("DUP", "Dup 1");
        var dup2 = Song("DUP", "Dup 2");
        await harness.Player.PlaySongAsync(dup1, [dup1, dup2]);
        await harness.Player.ReplacePlaybackQueueAsync([dup1, dup2]);
        Assert.Equal("DUP", harness.Player.CurrentPlayingSong?.Hash);
    }

    [Fact]
    public async Task TrayPlaybackPanel_ResyncsOnOpenAndUpdatesOnlyWhileVisibleInBackground()
    {
        using var harness = CreateHarness();
        var player = harness.Player;
        var song = Song("H1", "Tray progress");
        await player.PlaySongAsync(song, [song]);
        player.SetBackgroundExecutionState(isInBackground: true);

        harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(3));
        player.SetTrayPlaybackPanelActive(true);
        Assert.InRange(player.CurrentPositionSeconds, 2.9, 3.5);
        Assert.True(player.IsBackgroundSuspended);
        Assert.False(harness.Engine.HasPendingSeek);

        harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(5));
        InvokeTimerTick(player);
        Assert.InRange(player.CurrentPositionSeconds, 4.9, 5.5);

        player.BeginProgressDrag();
        player.CurrentPositionSeconds = 11;
        InvokeTimerTick(player);
        Assert.Equal(11, player.CurrentPositionSeconds);
        Assert.False(harness.Engine.HasPendingSeek);
        player.CancelProgressDrag();
        InvokeTimerTick(player);

        player.SetTrayPlaybackPanelActive(false);
        var frozen = player.CurrentPositionSeconds;
        harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(8));
        InvokeTimerTick(player);
        Assert.Equal(frozen, player.CurrentPositionSeconds);
        Assert.InRange(player.CurrentPlaybackPositionSeconds, 7.9, 8.5);

        player.SetTrayPlaybackPanelActive(true);
        Assert.InRange(player.CurrentPositionSeconds, 7.9, 8.5);
        player.SetTrayPlaybackPanelActive(false);
    }

    [Fact]
    public void TrayProgress_RespectsScreenStateAndFasterWordLyricsWithoutEnablingVisualizer()
    {
        var tray = PlaybackBackgroundPolicy.Resolve(true, true, false, false, false, false,
            hasVisiblePlaybackProgress: true);
        Assert.Equal(PlaybackBackgroundPolicy.BackgroundProgressInterval, tray.Interval);
        Assert.False(tray.SuppressUiPositionUpdates);
        Assert.True(tray.SuppressVisualizer);
        Assert.False(tray.SyncLyrics);

        var withLyrics = PlaybackBackgroundPolicy.Resolve(true, true, true, true, false, false,
            hasVisiblePlaybackProgress: true);
        Assert.Equal(PlaybackBackgroundPolicy.BackgroundWordLyricInterval, withLyrics.Interval);
        Assert.True(withLyrics.SyncLyrics);

        var screenOff = PlaybackBackgroundPolicy.Resolve(true, false, true, true, false, false,
            hasVisiblePlaybackProgress: true);
        Assert.Equal(PlaybackBackgroundPolicy.BackgroundIdleInterval, screenOff.Interval);
        Assert.True(screenOff.SuppressUiPositionUpdates);
    }

    [Fact]
    public async Task FloatingLyricPosition_AdvancesWhileMainWindowIsHiddenWithoutRefreshingItsProgress()
    {
        using var harness = CreateHarness();
        var player = harness.Player;
        var song = Song("H1", "Floating lyrics");
        await player.PlaySongAsync(song, [song]);

        var positions = new List<TimeSpan>();
        player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.FloatingLyricPosition))
                positions.Add(player.FloatingLyricPosition);
        };

        player.SetBackgroundExecutionState(isInBackground: true, hasActiveFloatingLyrics: true);
        var frozenPosition = player.CurrentPosition;
        foreach (var second in new[] { 2, 4 })
        {
            positions.Clear();
            harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(second));
            InvokeTimerTick(player);
            var position = Assert.Single(positions);
            Assert.InRange(position.TotalSeconds, second - 0.1, second + 0.5);
            Assert.Equal(frozenPosition, player.CurrentPosition);
        }

        positions.Clear();
        player.SetBackgroundExecutionState(isInBackground: true, hasBackgroundLineLyricConsumer: true);
        harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(6));
        InvokeTimerTick(player);
        Assert.Empty(positions);

        player.SetBackgroundExecutionState(isInBackground: true, hasActiveFloatingLyrics: true);
        Assert.InRange(player.FloatingLyricPosition.TotalSeconds, 5.9, 6.5);
        player.SetBackgroundExecutionState(isInBackground: true, isScreenInteractive: false, hasActiveFloatingLyrics: true);
        positions.Clear();
        harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(7));
        InvokeTimerTick(player);
        Assert.Empty(positions);

        player.SetBackgroundExecutionState(isInBackground: false, hasActiveFloatingLyrics: true);
        positions.Clear();
        harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(8));
        InvokeTimerTick(player);
        Assert.InRange(Assert.Single(positions).TotalSeconds, 7.9, 8.5);
        Assert.Equal(player.CurrentPosition, player.FloatingLyricPosition);
    }

    [Fact]
    public async Task InterpolatedBackgroundLyricConsumer_SyncsClockAtLineCadenceWhileKeepingMainUiSuspended()
    {
        var active = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: true,
            isScreenInteractive: true,
            hasFloatingLyricOverlay: false,
            isCurrentLyricWordLevel: true,
            needsTransitionPreload: false,
            needsTransitionSampling: false,
            hasBackgroundInterpolatedLyricConsumer: true);
        Assert.Equal(PlaybackBackgroundPolicy.BackgroundLineLyricInterval, active.Interval);
        Assert.True(active.SuppressUiPositionUpdates);
        Assert.True(active.SuppressVisualizer);
        Assert.True(active.SyncLyrics);

        var screenOff = PlaybackBackgroundPolicy.Resolve(
            isAppInBackground: true,
            isScreenInteractive: false,
            hasFloatingLyricOverlay: false,
            isCurrentLyricWordLevel: true,
            needsTransitionPreload: false,
            needsTransitionSampling: false,
            hasBackgroundInterpolatedLyricConsumer: true);
        Assert.Equal(PlaybackBackgroundPolicy.BackgroundIdleInterval, screenOff.Interval);
        Assert.True(screenOff.SuppressUiPositionUpdates);
        Assert.False(screenOff.SyncLyrics);

        using var harness = CreateHarness();
        var player = harness.Player;
        var song = Song("T1", "Taskbar interpolated lyrics");
        await player.PlaySongAsync(song, [song]);

        var positions = new List<TimeSpan>();
        player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.FloatingLyricPosition))
                positions.Add(player.FloatingLyricPosition);
        };

        player.SetBackgroundExecutionState(
            isInBackground: true,
            hasBackgroundInterpolatedLyricConsumer: true);
        var frozenUiPosition = player.CurrentPosition;

        positions.Clear();
        harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(3));
        InvokeTimerTick(player);
        var updated = Assert.Single(positions);
        Assert.InRange(updated.TotalSeconds, 2.9, 3.5);
        Assert.Equal(frozenUiPosition, player.CurrentPosition);

        // Switching from line-only to interpolated consumer while already backgrounded immediately re-anchors.
        player.SetBackgroundExecutionState(isInBackground: true, hasBackgroundLineLyricConsumer: true);
        positions.Clear();
        harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(5));
        InvokeTimerTick(player);
        Assert.Empty(positions);

        player.SetBackgroundExecutionState(isInBackground: true, hasBackgroundInterpolatedLyricConsumer: true);
        var reanchored = Assert.Single(positions);
        Assert.InRange(reanchored.TotalSeconds, 4.9, 5.5);

        player.SetBackgroundExecutionState(
            isInBackground: true,
            isScreenInteractive: false,
            hasBackgroundInterpolatedLyricConsumer: true);
        positions.Clear();
        harness.Coordinator.Player.SetPosition(TimeSpan.FromSeconds(7));
        InvokeTimerTick(player);
        Assert.Empty(positions);
    }

    [Fact]
    public async Task PlayerViewModel_VisualizerFftIsGatedWhenNoConsumerIsActive()
    {
        using var harness = CreateHarness();
        harness.Player.SetNowPlayingVisualizerEnabled(true);
        var s1 = Song("H1", "Spectrum Song");
        await harness.Player.PlaySongAsync(s1, [s1]);

        // 默认无消费者：HasVisualizerConsumer 为 false，Tick 不应触发频谱更新。
        Assert.False(harness.Player.HasVisualizerConsumer);
        var serviceUpdateCount = 0;
        harness.Visualizer.Updated += () => serviceUpdateCount++;

        InvokeTimerTick(harness.Player);
        Assert.Equal(0, serviceUpdateCount);

        // 挂载可视化订阅者（兼容移动端 MobileLandscapeView 等现有视图）：自动激活消费者。
        var subscriberUpdateCount = 0;
        void OnVisualUpdate() => subscriberUpdateCount++;
        harness.Player.VisualizerUpdated += OnVisualUpdate;
        Assert.True(harness.Player.HasVisualizerConsumer);

        InvokeTimerTick(harness.Player);
        Assert.True(subscriberUpdateCount > 0);
        Assert.True(serviceUpdateCount > 0);

        // 显式置为非活跃（如 Wave 1D 桌面最小化/关闭播放页）：即便仍有订阅者也必须完全门控 FFT 计算。
        harness.Player.SetVisualizerConsumerActive(false);
        Assert.False(harness.Player.HasVisualizerConsumer);
        var countAfterDisable = serviceUpdateCount;
        var subCountAfterDisable = subscriberUpdateCount;

        InvokeTimerTick(harness.Player);
        InvokeTimerTick(harness.Player);
        Assert.Equal(countAfterDisable, serviceUpdateCount);
        Assert.Equal(subCountAfterDisable, subscriberUpdateCount);

        // 显式恢复活跃：允许 FFT 与频谱刷新。
        harness.Player.SetVisualizerConsumerActive(true);
        Assert.True(harness.Player.HasVisualizerConsumer);
        InvokeTimerTick(harness.Player);
        Assert.True(serviceUpdateCount > countAfterDisable);

        // 进入后台挂起态：PlaybackBackgroundPolicy.SuppressVisualizer 仍能门控频谱。
        harness.Player.SetBackgroundExecutionState(isInBackground: true);
        var countInBackground = serviceUpdateCount;
        InvokeTimerTick(harness.Player);
        Assert.Equal(countInBackground, serviceUpdateCount);

        harness.Player.VisualizerUpdated -= OnVisualUpdate;
    }

    [Fact]
    public void PlayerViewModel_VolumeChange_DelegatesToEngineAndSchedulesDebouncedSave()
    {
        var previousData = AppStoragePaths.DataDirectory;
        var previousCache = AppStoragePaths.CacheDirectory;
        AppStoragePaths.Configure(Path.Combine(_root, "vol-data"), Path.Combine(_root, "vol-cache"));
        try
        {
            using var harness = CreateHarness();
            harness.Player.MusicVolume = 0.37f;

            Assert.Equal(0.37f, harness.Engine.Volume, precision: 3);
            Assert.Equal(0.37f, SettingsManager.Settings.MusicVolume, precision: 3);

            SettingsManager.FlushPendingSave();
            SettingsManager.Load();
            Assert.Equal(0.37f, SettingsManager.Settings.MusicVolume, precision: 3);
        }
        finally
        {
            SettingsManager.FlushPendingSave();
            AppStoragePaths.Configure(previousData, previousCache);
        }
    }

    [Fact]
    public void PlaybackQueue_EmitsFineGrainedChangeEventsAndRoundTripsSnapshots()
    {
        var queue = new PlaybackQueue(new Random(11));
        var events = new List<PlaybackQueueChange>();
        queue.Changed += e => events.Add(e);

        var e1 = PlaybackQueueEntry.Create(new Track { Hash = "A", Name = "A" });
        var e2 = PlaybackQueueEntry.Create(new Track { Hash = "B", Name = "B" });
        var e3 = PlaybackQueueEntry.Create(new Track { Hash = "C", Name = "C" });

        queue.SetupEntries(e1, [e1, e2]);
        Assert.Equal(PlaybackQueueChangeKind.Reset, events[^1].Kind);

        events.Clear();
        queue.SetupEntries(e2, null);
        Assert.Single(events);
        Assert.Equal(PlaybackQueueChangeKind.CurrentChanged, events[0].Kind);
        Assert.Equal(0, events[0].OldIndex);
        Assert.Equal(1, events[0].NewIndex);

        events.Clear();
        queue.AddEntriesToEnd([e3]);
        Assert.Single(events);
        Assert.Equal(PlaybackQueueChangeKind.Add, events[0].Kind);
        Assert.Equal(2, events[0].NewIndex);

        events.Clear();
        Assert.True(queue.Move(2, 0));
        Assert.Single(events);
        Assert.Equal(PlaybackQueueChangeKind.Move, events[0].Kind);
        Assert.Equal((2, 0), (events[0].OldIndex, events[0].NewIndex));

        events.Clear();
        queue.SetRepeatOneMode(true);
        Assert.Single(events);
        Assert.Equal(PlaybackQueueChangeKind.ModeChanged, events[0].Kind);

        var snapshot = queue.CaptureSnapshot();
        queue.Clear();
        Assert.Equal(0, queue.Count);

        Assert.True(queue.RestoreSnapshot(snapshot));
        Assert.Equal(["C", "A", "B"], queue.Items.Select(t => t.Hash));
        Assert.Equal(e2.Id, queue.CurrentEntry?.Id);
        Assert.True(queue.IsRepeatOneMode);
    }

    [Fact]
    public async Task PlayNext_OffloadsActiveStreamTeardownOffUiSynchronizationContext()
    {
        await RunOnSingleThreadUiContextAsync(async uiThreadId =>
        {
            using var harness = CreateHarness();
            using var disposeEntered = new ManualResetEventSlim(false);
            using var allowDispose = new ManualResetEventSlim(false);
            var disposeThreadId = -1;
            var playbackStoppedOnUiThread = false;
            var stoppedBeforeDisposeFinished = false;

            harness.Coordinator.OwnerFactory = source => source.Contains("/H1/", StringComparison.Ordinal)
                ? new BlockingDisposableOwner(() =>
                {
                    disposeThreadId = Environment.CurrentManagedThreadId;
                    disposeEntered.Set();
                    Assert.True(allowDispose.Wait(TimeSpan.FromSeconds(5)));
                })
                : null;

            harness.Engine.PlaybackStopped += switching =>
            {
                if (!switching)
                    return;

                playbackStoppedOnUiThread = Environment.CurrentManagedThreadId == uiThreadId;
                stoppedBeforeDisposeFinished = !allowDispose.IsSet;
            };

            var s1 = Song("H1", "Track 1");
            var s2 = Song("H2", "Track 2");
            Assert.True(await harness.Engine.PlayAsync(s1.ToTrack(), [s1.ToTrack(), s2.ToTrack()]));
            Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);

            // 切歌旧流销毁必须让出 UI 线程；若同步卡在 UI 线程上，下方的 allowDispose.Set() 永远不会执行。
            var nextTask = harness.Engine.PlayNextAsync();
            Assert.True(disposeEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(playbackStoppedOnUiThread);
            Assert.True(stoppedBeforeDisposeFinished);
            Assert.NotEqual(uiThreadId, disposeThreadId);
            Assert.Contains("DisposeOwner", harness.Engine.Player.ActiveStopStage, StringComparison.Ordinal);

            allowDispose.Set();
            Assert.True(await nextTask);
            Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);
            Assert.Equal("H2", harness.Engine.CurrentTrack?.Hash);
            Assert.True(harness.Engine.IsPlaying);
            Assert.Equal("Idle", harness.Engine.Player.ActiveStopStage);

            // 确认旧流停流完成后 _playLock 正常释放，后续从其他歌单/推荐列表点播任意曲目不受影响。
            var s3 = Song("H3", "Track 3").ToTrack();
            Assert.True(await harness.Engine.PlayAsync(s3, [s3]));
            Assert.Equal("H3", harness.Engine.CurrentTrack?.Hash);
            Assert.True(harness.Engine.IsPlaying);
        });
    }

    [Fact]
    public async Task SwitchQuality_OffloadsActiveStreamTeardownOffUiSynchronizationContext()
    {
        await RunOnSingleThreadUiContextAsync(async uiThreadId =>
        {
            using var harness = CreateHarness();
            using var disposeEntered = new ManualResetEventSlim(false);
            using var allowDispose = new ManualResetEventSlim(false);
            var disposeThreadId = -1;

            harness.Coordinator.OwnerFactory = source => source.Contains($"/{AudioQuality.High}.wav", StringComparison.Ordinal)
                ? new BlockingDisposableOwner(() =>
                {
                    disposeThreadId = Environment.CurrentManagedThreadId;
                    disposeEntered.Set();
                    Assert.True(allowDispose.Wait(TimeSpan.FromSeconds(5)));
                })
                : null;

            var s1 = Song("H1", "Track 1");
            harness.Engine.SetQualityPreference(AudioQuality.High);
            Assert.True(await harness.Engine.PlayAsync(s1.ToTrack(), [s1.ToTrack()]));
            Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);

            var switchTask = harness.Engine.SwitchQualityAsync(AudioQuality.Lossless);
            Assert.True(disposeEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.NotEqual(uiThreadId, disposeThreadId);

            allowDispose.Set();
            Assert.True(await switchTask);
            Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);
            Assert.Equal(AudioQuality.Lossless, harness.Engine.MusicQuality);
            Assert.True(harness.Engine.IsPlaying);
        });
    }

    [Fact]
    public async Task RapidDoubleNext_DuringBackgroundTeardown_CancelsStaleSwitchAndLandsOnLatestTrack()
    {
        await RunOnSingleThreadUiContextAsync(async uiThreadId =>
        {
            using var harness = CreateHarness();
            using var disposeEntered = new ManualResetEventSlim(false);
            using var allowDispose = new ManualResetEventSlim(false);

            harness.Coordinator.OwnerFactory = source => source.Contains("/H1/", StringComparison.Ordinal)
                ? new BlockingDisposableOwner(() =>
                {
                    disposeEntered.Set();
                    Assert.True(allowDispose.Wait(TimeSpan.FromSeconds(5)));
                })
                : null;

            var t1 = Song("H1", "Track 1").ToTrack();
            var t2 = Song("H2", "Track 2").ToTrack();
            var t3 = Song("H3", "Track 3").ToTrack();
            Assert.True(await harness.Engine.PlayAsync(t1, [t1, t2, t3]));

            var firstNext = harness.Engine.PlayNextAsync();
            Assert.True(disposeEntered.Wait(TimeSpan.FromSeconds(5)));

            // 旧流仍在后台卸载时 UI 线程再次连点下一首，应作废第一跳并最终落到第 3 首。
            var secondNext = harness.Engine.PlayNextAsync();
            allowDispose.Set();

            Assert.False(await firstNext);
            Assert.True(await secondNext);
            Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);
            Assert.Equal("H3", harness.Engine.CurrentTrack?.Hash);
            Assert.True(harness.Engine.IsPlaying);
            Assert.DoesNotContain(harness.Coordinator.Loads, s => s.Contains("/H2/", StringComparison.Ordinal));
            Assert.Contains(harness.Coordinator.Loads, s => s.Contains("/H3/", StringComparison.Ordinal));
        });
    }

    private static Task RunOnSingleThreadUiContextAsync(Func<int, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var context = new SingleThreadSynchronizationContext();
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                var task = body(Environment.CurrentManagedThreadId);
                task.ContinueWith(
                    _ => context.Complete(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                context.RunOnCurrentThread();
                task.GetAwaiter().GetResult();
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        })
        {
            IsBackground = true,
            Name = "PlaybackEngineUiSyncContextTest"
        };

        thread.Start();
        return completion.Task;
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
        }
    }

    private ConvergenceHarness CreateHarness(PlaybackWatchdog? watchdog = null, Random? queueRandom = null,
        IKgTransport? transport = null)
    {
        var storage = new CoreStorageContext(
            Path.Combine(_root, $"data-{Guid.NewGuid():N}"),
            Path.Combine(_root, $"cache-{Guid.NewGuid():N}"));
        var coordinator = new StubWaveCoordinator();
        var recovery = new StubTrackSourceRecovery();
        var runtime = new KaMusicRuntime(new KaMusicRuntimeOptions
        {
            Storage = storage,
            Transport = transport ?? new OfflineStubTransport(),
            PlaybackCoordinator = coordinator,
            ClientName = "ConvergenceTest"
        });

        var options = PlaybackEngineOptions.CreateGuiDefault() with
        {
            CaptureSynchronizationContext = false
        };
        var engine = new PlaybackEngine(
            coordinator,
            recovery,
            runtime.QueueCacheStore,
            runtime.PlaybackHistory,
            runtime.PersonalFm,
            watchdog: watchdog,
            queue: new PlaybackQueue(queueRandom),
            options: options,
            logger: NullLogger<PlaybackEngine>.Instance);

        var toasts = new RecordingToastManager();
        var queueManager = new PlaybackQueueManager(engine.Queue);
        var lyricsService = LyricsService.CreateWithRepository(runtime.Lyrics, NullLogger<LyricsService>.Instance);
        var favoriteService = new FavoritePlaylistService(
            runtime.Favorites,
            toasts,
            new NullDialogManager(),
            new InlineUiDispatcher());
        var personalFmService = new PersonalFmService(runtime.PersonalFm);
        var visualizer = new PlaybackVisualizerService();
        var mediaSession = new RecordingMediaSession();

        var player = new PlayerViewModel(
            engine,
            toasts,
            NullLogger<PlayerViewModel>.Instance,
            queueManager,
            lyricsService,
            favoriteService,
            personalFmService,
            visualizer,
            mediaSession);
        player.SetSeamlessTransitionEnabled(false);
        player.SetVolumeNormalizationEnabled(false);

        return new ConvergenceHarness(storage, runtime, coordinator, recovery, engine, queueManager, personalFmService, visualizer, toasts, mediaSession, player);
    }

    private static SongItem Song(string hash, string name) => new()
    {
        Hash = hash,
        Name = name,
        Singer = "Tester",
        DurationSeconds = 20
    };

    private static void InvokeTimerTick(PlayerViewModel player) =>
        OnPlaybackTimerTick(player, null, EventArgs.Empty);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnPlaybackTimerTick")]
    private static extern void OnPlaybackTimerTick(PlayerViewModel player, object? sender, EventArgs args);

    private sealed class ConvergenceHarness(
        CoreStorageContext storage,
        KaMusicRuntime runtime,
        StubWaveCoordinator coordinator,
        StubTrackSourceRecovery recovery,
        PlaybackEngine engine,
        PlaybackQueueManager queueManager,
        PersonalFmService personalFmService,
        PlaybackVisualizerService visualizer,
        RecordingToastManager toasts,
        RecordingMediaSession mediaSession,
        PlayerViewModel player) : IDisposable
    {
        public StubWaveCoordinator Coordinator { get; } = coordinator;
        public StubTrackSourceRecovery Recovery { get; } = recovery;
        public PlaybackEngine Engine { get; } = engine;
        public PlaybackVisualizerService Visualizer { get; } = visualizer;
        public RecordingToastManager Toasts { get; } = toasts;
        public RecordingMediaSession MediaSession { get; } = mediaSession;
        public PlayerViewModel Player { get; } = player;

        public void Dispose()
        {
            Player.Dispose();
            queueManager.Dispose();
            personalFmService.Dispose();
            runtime.Dispose();
            Coordinator.Dispose();
            storage.CloseAllPools();
        }
    }

    private sealed class OfflineStubTransport : IKgTransport
    {
        public ConcurrentQueue<string> LyricSearches { get; } = new();

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            if (request.BaseUrl == "https://lyrics.kugou.com" && request.Path == "/v1/search")
                LyricSearches.Enqueue(request.Params["hash"]);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { status = 1, data = new { } }));
        }
    }

    private sealed class StubTrackSourceRecovery : ITrackSourceRecoveryService
    {
        public Func<Track, string, PlaybackSourceResult> Resolve { get; set; } =
            static (track, quality) => PlaybackSourceResult.Remote(
                $"https://cdn.example.invalid/{track.Hash}/{quality}.wav",
                PlaybackSourceOrigin.KugouCatalog);

        public Task<PlaybackSourceResult> ResolveWithRecoveryAsync(
            Track track,
            string quality,
            CancellationToken cancellationToken) =>
            Task.FromResult(Resolve(track, quality));
    }

    private sealed class StubWaveCoordinator : IPlaybackCoordinator
    {
        private static readonly byte[] Wave = CreateWave();

        public DualTrackAudioPlayer Player { get; } = new();
        public List<string> Loads { get; } = [];
        public Func<string, IDisposable?>? OwnerFactory { get; set; }

        public Task<bool> LoadAsync(
            string source,
            string songName,
            float normalizationGain,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Loads.Add(source);
            var stream = new MemoryStream(Wave, writable: false);
            var owner = OwnerFactory?.Invoke(source);
            return Task.FromResult(Player.Load(stream, stream.Length, source, owner: owner, useUnbuffered: true));
        }

        public Task<bool> PrepareNextAsync(
            string source,
            string songName,
            float normalizationGain,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var stream = new MemoryStream(Wave, writable: false);
            return Task.FromResult(Player.PrepareNext(stream, stream.Length, source, useUnbuffered: true));
        }

        public void InvalidatePendingLoads() { }
        public void Dispose() => Player.Dispose();

        private static byte[] CreateWave()
        {
            const int bytes = 8000 * 2 * 20;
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

    private sealed class RecordingToastManager : IKugouToastManager
    {
        public List<KugouToastBuilder> Queued { get; } = [];

        public KugouToastBuilder CreateToast() => new(builder =>
        {
            Queued.Add(builder);
            return new DummyToast();
        });

        public void Dismiss(IKugouToast? toast) { }

        private sealed class DummyToast : IKugouToast
        {
            public void Dismiss() { }
        }
    }

    private sealed class NullDialogManager : IKugouDialogManager
    {
        public event EventHandler<KugouDialogManagerEventArgs>? OnDialogShown { add { } remove { } }
        public event EventHandler<KugouDialogManagerEventArgs>? OnDialogDismissed { add { } remove { } }
        public KugouDialogBuilder CreateDialog() => new(this, _ => false);
        public void DismissDialog() { }
        public bool TryDismissDialog(IKugouDialog? dialog) => false;
    }

    private sealed class InlineUiDispatcher : IUiDispatcherService
    {
        public Dispatcher Dispatcher => Dispatcher.UIThread;
        public bool CheckAccess() => true;
        public void RunOrPost(Action action) => action();
        public void RunOrPost(Action action, DispatcherPriority priority) => action();
    }

    private sealed class BlockingDisposableOwner(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                onDispose();
        }
    }

    private sealed class SingleThreadSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
            }
        }

        public void Complete() => _queue.CompleteAdding();

        public void RunOnCurrentThread()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                callback(state);
        }

        public void Dispose() => _queue.Dispose();
    }

    private sealed class RecordingMediaSession : ISystemMediaSessionService
    {
        public bool IsSupported => true;
        public PlaybackPauseReason LastPauseReason { get; private set; }
        public PlaybackPauseReason PauseReasonAtStop { get; private set; }
        public void Initialize(object? platformHost, PlayerViewModel playerViewModel) { }
        public void SetPauseReason(PlaybackPauseReason reason) => LastPauseReason = reason;
        public Task UpdateSongAsync(SongItem? song) => Task.CompletedTask;
        public void UpdatePlaybackState(bool isPlaying)
        {
            if (!isPlaying)
                PauseReasonAtStop = LastPauseReason;
        }
        public void UpdateTimeline(double positionSeconds, double durationSeconds) { }
        public void Shutdown() { }
        public void Dispose() { }
    }
}
