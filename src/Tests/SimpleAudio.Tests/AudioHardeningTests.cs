using System.Buffers.Binary;
using ManagedBass;
using Xunit;

namespace SimpleAudio.Tests;

[Collection("BASS")]
public sealed class AudioHardeningTests : IDisposable
{
    public AudioHardeningTests() => SimpleAudioPlayer.Initialize(0);

    [Fact]
    public void LimiterMatchesScalarCurveForMixedBlocksAndRemainders()
    {
        var width = System.Numerics.Vector<float>.Count;
        var random = new Random(42);
        for (var length = 0; length <= width * 5; length++)
        {
            var samples = new float[length];
            for (var i = 0; i < length; i++)
                samples[i] = (random.NextSingle() * 2 - 1) * (i < width ? 1 : 3);
            var expected = samples.Select(x => MathF.Abs(x) <= 1 ? x : x * 65 / (1 + 64 * MathF.Abs(x))).ToArray();
            SimpleAudioPlayer.ProcessOutputLimiterSamples(samples);
            Assert.Equal(expected, samples);
        }
    }

    [Fact]
    public async Task ConcurrentLoadStopWithAggressiveGc_DoesNotCrashUnmanagedSyncCallbacks()
    {
        var waveBytes = VolumeNormalizationTests.CreateLoudSineWaveBytes(durationSeconds: 1, amplitude: 0.3f);
        using var player = new SimpleAudioPlayer();
        using var cts = new CancellationTokenSource();

        // 后台持续触发全代 GC，验证 EndSyncProc 与 DeviceFailSyncProc 在 Stop/StreamFree 期间不会断根。
        var gcTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false);
                GC.WaitForPendingFinalizers();
                await Task.Delay(5);
            }
        });

        try
        {
            var workers = Enumerable.Range(0, 4).Select(workerId => Task.Run(() =>
            {
                for (var i = 0; i < 20; i++)
                {
                    if ((i + workerId) % 2 == 0)
                    {
                        var stream = new MemoryStream(waveBytes, writable: false);
                        if (player.Load(stream, waveBytes.Length, $"stress-{workerId}-{i}.wav", useUnbuffered: true))
                        {
                            player.SetEQ([0f, 0f, 4f, 0f, 0f, 0f, 0f, 0f, 0f, 0f]);
                            player.SetVolume(0.5f);
                        }
                    }
                    else
                    {
                        player.Stop();
                    }
                }
            })).ToArray();

            await Task.WhenAll(workers);
            player.Stop();
            Assert.True(player.IsStopped);
        }
        finally
        {
            cts.Cancel();
            try { await gcTask; } catch { }
        }
    }

    [Fact]
    public void ZeroCopyDspHelpers_ProcessSamplesInPlaceAccurately()
    {
        // OutputLimiter: <= 1.0 untouched, > 1.0 softly compressed towards ~1.0
        Span<float> limiterSamples = [-2.5f, -1.0f, -0.4f, 0f, 0.5f, 1.0f, 3.0f];
        SimpleAudioPlayer.ProcessOutputLimiterSamples(limiterSamples);

        Assert.InRange(limiterSamples[0], -1.02f, -1.0f);
        Assert.Equal(-1.0f, limiterSamples[1]);
        Assert.Equal(-0.4f, limiterSamples[2]);
        Assert.Equal(0f, limiterSamples[3]);
        Assert.Equal(0.5f, limiterSamples[4]);
        Assert.Equal(1.0f, limiterSamples[5]);
        Assert.InRange(limiterSamples[6], 1.0f, 1.02f);

        // StereoEnhancer: preserves mono symmetry and widens L/R difference
        Span<float> mono = [0.5f, 0.5f];
        SimpleAudioPlayer.ProcessStereoEnhancerSamples(mono, stereoWidth: 0.5f);
        Assert.Equal(mono[0], mono[1], precision: 5);

        Span<float> stereo = [0.8f, 0.2f];
        SimpleAudioPlayer.ProcessStereoEnhancerSamples(stereo, stereoWidth: 0.8f);
        Assert.True(stereo[0] > stereo[1]);
        Assert.InRange(stereo[0], -1.2f, 1.2f);
        Assert.InRange(stereo[1], -1.2f, 1.2f);
    }

    [Fact]
    public async Task TransitionAnalysis_CancelingFirstCaller_DoesNotPoisonSecondCaller()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;

        var service = new ManagedBassTransitionAnalysisService(async (track, workCt) =>
        {
            Interlocked.Increment(ref invocations);
            entered.TrySetResult();
            await release.Task.WaitAsync(workCt);
            return ReliableSnapshot(bpm: 120);
        });

        var current = new PreparedTrack { Id = "c", Source = "virtual://shared-a", IsLocal = false };
        var next = new PreparedTrack { Id = "n", Source = "virtual://shared-a", IsLocal = false };

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        var caller1 = service.AnalyzeAsync(current, next, cts1.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var caller2 = service.AnalyzeAsync(current, next, cts2.Token);

        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller1);

        release.TrySetResult();
        var profile = await caller2.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(profile.Confidence > 0.5f);
        Assert.Equal(1, Volatile.Read(ref invocations));
        Assert.True(service.HasCachedEntry("virtual://shared-a"));
    }

    [Fact]
    public async Task TransitionAnalysis_CancelingOnlyCaller_CancelsWorkAndAllowsRetry()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;

        var service = new ManagedBassTransitionAnalysisService(async (_, workCt) =>
        {
            var attempt = Interlocked.Increment(ref invocations);
            if (attempt == 1)
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), workCt);
                }
                catch (OperationCanceledException)
                {
                    workCanceled.TrySetResult();
                    throw;
                }
            }

            return ReliableSnapshot(bpm: 128);
        });

        var track = new PreparedTrack { Id = "t", Source = "virtual://cancel-only", IsLocal = false };

        using var cts1 = new CancellationTokenSource();
        var caller1 = service.AnalyzeAsync(track, track, cts1.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller1);
        await workCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(service.HasCachedEntry("virtual://cancel-only"));

        var profile2 = await service.AnalyzeAsync(track, track);
        Assert.True(profile2.Confidence > 0.5f);
        Assert.Equal(2, Volatile.Read(ref invocations));
        Assert.True(service.HasCachedEntry("virtual://cancel-only"));
    }

    [Fact]
    public async Task TransitionAnalysis_UnreliableOrEmptyFailure_IsNeverPermanentlyCached()
    {
        var attempt = 0;
        var service = new ManagedBassTransitionAnalysisService((_, _) =>
        {
            var n = Interlocked.Increment(ref attempt);
            return Task.FromResult(n == 1 ? TrackAnalysisSnapshot.Empty : ReliableSnapshot(bpm: 110));
        });

        var current = new PreparedTrack
        {
            Id = "c",
            Source = "virtual://cached-current",
            IsLocal = false,
            CachedAnalysis = ReliableSnapshot(bpm: 120)
        };
        var flakyNext = new PreparedTrack { Id = "t", Source = "virtual://flaky-source", IsLocal = false };

        var first = await service.AnalyzeAsync(current, flakyNext);
        Assert.True(first.Confidence < 0.6f);
        Assert.False(service.HasCachedEntry("virtual://flaky-source"));
        Assert.Equal(1, Volatile.Read(ref attempt));

        var second = await service.AnalyzeAsync(current, flakyNext);
        Assert.True(second.Confidence > 0.7f);
        Assert.True(service.HasCachedEntry("virtual://flaky-source"));
        Assert.Equal(2, Volatile.Read(ref attempt));

        // 后续命中缓存不再重复调用分析器
        _ = await service.AnalyzeAsync(current, flakyNext);
        Assert.Equal(2, Volatile.Read(ref attempt));
    }

    [Fact]
    public async Task TransitionAnalysis_CacheFull_EvictsOldestQuarterNotAll()
    {
        var service = new ManagedBassTransitionAnalysisService(
            (_, _) => Task.FromResult(ReliableSnapshot(bpm: 124)),
            maxCacheEntries: 8);

        // 填充 8 条记录
        for (var i = 0; i < 8; i++)
        {
            var t = new PreparedTrack { Id = $"t{i}", Source = $"virtual://track-{i}", IsLocal = false };
            await service.AnalyzeAsync(t, t);
        }

        Assert.Equal(8, service.CachedEntryCount);

        // 访问 track-0 刷新其最近访问序号，使 track-1、track-2 成为最旧的 25%（2 条）
        var touch0 = new PreparedTrack { Id = "t0", Source = "virtual://track-0", IsLocal = false };
        await service.AnalyzeAsync(touch0, touch0);

        // 插入第 9 条，触发淘汰最旧 25%（2 条：track-1, track-2），保留其余 6 条 + 新条目 = 7 条
        var extra = new PreparedTrack { Id = "t8", Source = "virtual://track-8", IsLocal = false };
        await service.AnalyzeAsync(extra, extra);

        Assert.Equal(7, service.CachedEntryCount);
        Assert.True(service.HasCachedEntry("virtual://track-0"));
        Assert.False(service.HasCachedEntry("virtual://track-1"));
        Assert.False(service.HasCachedEntry("virtual://track-2"));
        Assert.True(service.HasCachedEntry("virtual://track-7"));
        Assert.True(service.HasCachedEntry("virtual://track-8"));
    }

    [Fact]
    public async Task DualTrackAudioPlayer_ConcurrentDeckSwapsAndCrossfadeAbort_NeverTearOrDeadlock()
    {
        var waveA = VolumeNormalizationTests.CreateLoudSineWaveBytes(durationSeconds: 2, amplitude: 0.25f);
        var waveB = VolumeNormalizationTests.CreateLoudSineWaveBytes(durationSeconds: 2, amplitude: 0.35f);
        using var player = new DualTrackAudioPlayer();

        var tasks = new[]
        {
            Task.Run(() =>
            {
                for (var i = 0; i < 15; i++)
                {
                    var s1 = new MemoryStream(waveA, writable: false);
                    player.Load(s1, waveA.Length, $"track-a-{i}.wav", normalizationGain: 0.9f, useUnbuffered: true);
                    player.Play();
                    var s2 = new MemoryStream(waveB, writable: false);
                    if (player.PrepareNext(s2, waveB.Length, $"track-b-{i}.wav", normalizationGain: 0.8f, useUnbuffered: true))
                    {
                        if (i % 2 == 0)
                            player.StartCrossfade(TransitionProfile.Default);
                        else
                            player.SwitchToPrepared();
                    }
                }
            }),
            Task.Run(() =>
            {
                for (var i = 0; i < 30; i++)
                {
                    player.AbortCrossfade();
                    player.CancelPrepared();
                    player.SetVolume(0.5f + (i % 5) * 0.1f);
                    if (i % 6 == 0)
                        player.Stop();
                    Thread.Sleep(2);
                }
            })
        };

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
        player.Stop();
        Assert.False(player.IsCrossfading);
        Assert.False(player.HasPreparedTrack);
        Assert.Null(player.ActiveSource);
        Assert.Null(player.PreparedSource);
        Assert.Equal("Idle", player.ActiveStopStage);
    }

    [Fact]
    public void ActivePlayingStop_WithDspAndUnbufferedStream_StopsCleanlyWithoutSpuriousEndCallback()
    {
        var waveBytes = VolumeNormalizationTests.CreateLoudSineWaveBytes(durationSeconds: 2, amplitude: 0.3f);
        using var player = new SimpleAudioPlayer();
        var endedCount = 0;
        player.PlaybackEnded += () => Interlocked.Increment(ref endedCount);

        player.SetEQ([2f, 1f, 0f, 0f, 4f, 0f, 0f, 1f, 2f, 0f]);
        player.SetSurround(true);

        for (var i = 0; i < 8; i++)
        {
            var stream = new MemoryStream(waveBytes, writable: false);
            Assert.True(player.Load(stream, waveBytes.Length, $"active-stop-{i}.wav", useUnbuffered: true));
            Assert.True(player.Play());
            Thread.Sleep(25);

            // 直接在活跃播放态停流（不先调 Pause），验证先静默再摘除 Sync/DSP 并释放句柄。
            player.Stop();

            Assert.True(player.IsStopped);
            Assert.Equal("Idle", player.ActiveStopStage);
        }

        Assert.Equal(0, Volatile.Read(ref endedCount));
    }

    [Fact]
    public async Task ActivePlayingStop_WhenBlockedInMidPlaybackRead_AbortsAndCompletesPromptly()
    {
        var waveBytes = VolumeNormalizationTests.CreateLoudSineWaveBytes(durationSeconds: 3, amplitude: 0.25f);
        using var blockingStream = new MidPlaybackBlockingStream(waveBytes);
        using var player = new SimpleAudioPlayer();
        player.SetSurround(true);

        Assert.True(player.Load(blockingStream, waveBytes.Length, "mid-playback-block.wav", blockingStream, useUnbuffered: true));
        Assert.True(player.Play());
        blockingStream.ArmBlockOnNextRead();

        // 等待 BASS 后台更新线程推进到阻塞读回调后再触发 Stop。
        Assert.True(blockingStream.WaitUntilBlocked(TimeSpan.FromSeconds(5)));
        try
        {
            var stopTask = Task.Run(player.Stop);
            var completed = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(5))) == stopTask;
            if (!completed)
            {
                var stuckStage = player.ActiveStopStage;
                blockingStream.Abort();
                await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Fail($"Active playback Stop() hung at stage '{stuckStage}'.");
            }

            await stopTask;
        }
        finally
        {
            blockingStream.Abort();
        }

        Assert.True(blockingStream.WasAborted);
        Assert.True(player.IsStopped);
        Assert.Equal("Idle", player.ActiveStopStage);
    }

    private sealed class MidPlaybackBlockingStream(byte[] data) : Stream, IAbortableStreamSource
    {
        private readonly ManualResetEventSlim _blocked = new(false);
        private readonly ManualResetEventSlim _aborted = new(false);
        private int _blockArmed;
        private long _position;

        public bool WasAborted => _aborted.IsSet;

        public void ArmBlockOnNextRead() => Volatile.Write(ref _blockArmed, 1);

        public bool WaitUntilBlocked(TimeSpan timeout) => _blocked.Wait(timeout);

        public void Abort() => _aborted.Set();

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, data.Length);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_aborted.IsSet || _position >= data.Length || count <= 0)
                return 0;

            if (Volatile.Read(ref _blockArmed) != 0)
            {
                _blocked.Set();
                _aborted.Wait();
                return 0;
            }

            var available = (int)Math.Min(count, data.Length - _position);
            Buffer.BlockCopy(data, (int)_position, buffer, offset, available);
            _position += available;
            return available;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => data.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            _position = Math.Clamp(next, 0, data.Length);
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _aborted.Set();
                _blocked.Dispose();
                _aborted.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task PersistentAudioAnalysisCache_TryLoadNormalizationGain_DoesNotMutateMtimeAndSupportsAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"analysis-cache-test-{Guid.NewGuid():N}");
        var audioFile = Path.Combine(tempRoot, "sample.wav");
        var previousCacheRoot = RemoteAudioCache.CacheRoot;
        Directory.CreateDirectory(tempRoot);
        try
        {
            RemoteAudioCache.ConfigureCacheRoot(Path.Combine(tempRoot, "cache"));
            File.WriteAllBytes(audioFile, VolumeNormalizationTests.CreateLoudSineWaveBytes(1, 0.5f));

            PersistentAudioAnalysisCache.SaveNormalizationGain(audioFile, isLocal: true, gain: 0.65f);

            var cacheDir = Path.Combine(tempRoot, "cache", "normalization-gain");
            var cacheFile = Assert.Single(Directory.GetFiles(cacheDir, "*.mpack"));
            var sentinelTime = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(cacheFile, sentinelTime);

            Assert.True(PersistentAudioAnalysisCache.TryLoadNormalizationGain(audioFile, isLocal: true, out var syncGain));
            Assert.Equal(0.65f, syncGain, precision: 4);
            Assert.Equal(sentinelTime, File.GetLastWriteTimeUtc(cacheFile));

            var (found, asyncGain) = await PersistentAudioAnalysisCache.TryLoadNormalizationGainAsync(audioFile, isLocal: true);
            Assert.True(found);
            Assert.Equal(0.65f, asyncGain, precision: 4);
            Assert.Equal(sentinelTime, File.GetLastWriteTimeUtc(cacheFile));
        }
        finally
        {
            RemoteAudioCache.ConfigureCacheRoot(previousCacheRoot);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static TrackAnalysisSnapshot ReliableSnapshot(double bpm) => new()
    {
        DurationSeconds = 180,
        Bpm = bpm,
        StartRms = 0.08,
        EndRms = 0.05,
        StartDynamicRms = 0.08,
        EndDynamicRms = 0.05,
        StartBrightness = 0.25,
        EndBrightness = 0.20,
        IntroActivityRatio = 0.8,
        TailActivityRatio = 0.7,
        TailWindowAvailable = true,
        IsReliable = true
    };

    public void Dispose()
    {
        SimpleAudioPlayer.Free();
        if (Bass.GetDeviceInfo(0, out var info) && info.IsInitialized)
        {
            Bass.CurrentDevice = 0;
            Bass.Free();
        }
    }
}
