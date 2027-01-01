using System.Collections.Concurrent;
using System.Buffers;
using System.Runtime.InteropServices;
using ManagedBass;
using ManagedBass.Fx;
using SimpleAudio.Codecs;

namespace SimpleAudio;

public sealed class ManagedBassTransitionAnalysisService : ITransitionAnalysisService
{
    private const double BpmScanWindowSec = 18.0;
    private const double IntroWindowSec = 10.0;
    private const double OutroWindowSec = 12.0;
    private const double TailScanWindowSec = 40.0;
    private const int MaxPooledSampleBufferLength = 16 * 1024;
    private const int MaxAnalysisCacheEntries = 64;
    private readonly ConcurrentDictionary<string, CachedAnalysisEntry> _completedCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, InflightAnalysis> _inflightAnalyses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _evictionGate = new();
    private readonly Func<PreparedTrack, CancellationToken, Task<TrackAnalysisSnapshot>>? _analyzerOverride;
    private readonly int _maxCacheEntries;
    private long _accessSequence;

    public ManagedBassTransitionAnalysisService()
        : this(analyzerOverride: null, maxCacheEntries: MaxAnalysisCacheEntries)
    {
    }

    internal ManagedBassTransitionAnalysisService(
        Func<PreparedTrack, CancellationToken, Task<TrackAnalysisSnapshot>>? analyzerOverride,
        int maxCacheEntries = MaxAnalysisCacheEntries)
    {
        _analyzerOverride = analyzerOverride;
        _maxCacheEntries = Math.Max(4, maxCacheEntries);
    }

    internal int CachedEntryCount => _completedCache.Count;

    internal bool HasCachedEntry(string key) => _completedCache.ContainsKey(key);

    public async Task<TransitionProfile> AnalyzeAsync(PreparedTrack current, PreparedTrack next, CancellationToken ct = default)
    {
        var currentAnalysisTask = GetTrackAnalysisAsync(current, ct);
        var nextAnalysisTask = GetTrackAnalysisAsync(next, ct);
        await Task.WhenAll(currentAnalysisTask, nextAnalysisTask);

        var currentAnalysis = MergeCurrentTrackMetrics(await currentAnalysisTask, current.TailMetrics);
        var nextAnalysis = await nextAnalysisTask;

        var currentTailRms = Math.Max(0.0001, currentAnalysis.EndDynamicRms > 0 ? currentAnalysis.EndDynamicRms : currentAnalysis.EndRms);
        var nextIntroRms = Math.Max(0.0001, nextAnalysis.StartDynamicRms > 0 ? nextAnalysis.StartDynamicRms : nextAnalysis.StartRms);
        var loudnessRatio = nextIntroRms / currentTailRms;
        var loudnessDiffDb = 20.0 * Math.Log10(loudnessRatio);
        var loudnessDifficulty = Math.Clamp(Math.Abs(loudnessDiffDb) / 9.0, 0.0, 1.0);

        var tailSilenceSec = Math.Max(0, currentAnalysis.TailSilenceSec);
        var invalidTailSec = Math.Max(0, currentAnalysis.InvalidTailSec);
        var tailWeakness = Math.Clamp((0.035 - currentTailRms) / 0.035, 0.0, 1.0);
        var introStrength = Math.Clamp(nextIntroRms / 0.09, 0.0, 1.0);
        var introBrightness = Math.Clamp(nextAnalysis.StartBrightness / 0.45, 0.0, 1.0);
        var introSilenceSec = Math.Max(0, nextAnalysis.IntroSilenceSec);
        var introBlankness = Math.Clamp(introSilenceSec / 4.5, 0.0, 1.0);
        var introActivityProtect = Math.Clamp(nextAnalysis.IntroActivityRatio, 0.0, 1.0);
        var tailActivity = Math.Clamp(currentAnalysis.TailActivityRatio, 0.0, 1.0);
        tailWeakness = Math.Max(tailWeakness, Math.Clamp((0.58 - tailActivity) / 0.58, 0.0, 1.0));

        var bpmDifficulty = EstimateBpmDifficulty(currentAnalysis.Bpm, nextAnalysis.Bpm);

        var mixSpanSeed = Clamp(
            8.15
            + bpmDifficulty * 1.20
            + loudnessDifficulty * 0.85
            + tailWeakness * 0.70
            + introBlankness * 0.65
            - introStrength * 0.75
            - introActivityProtect * 0.45,
            6.8,
            12.8);
        var mixEntrySec = Clamp(4.0 + invalidTailSec * 0.92 + tailSilenceSec * 0.35 + introSilenceSec * 0.92 + tailWeakness * 1.1 + bpmDifficulty * 0.35 - introStrength * 0.95 - introBrightness * 0.45 - introActivityProtect * 0.35, 2.9, 14.0);
        var overlapSec = Clamp(
            3.25
            + bpmDifficulty * 0.35
            + loudnessDifficulty * 0.35
            + tailWeakness * 0.55
            + introBlankness * 0.40
            - introStrength * 0.55
            - introActivityProtect * 0.20,
            2.4,
            Math.Max(2.4, Math.Min(mixEntrySec, 7.2)));
        var releaseSec = Clamp(
            mixSpanSeed - overlapSec,
            1.45,
            3.8);
        var mixDurationSec = overlapSec + releaseSec;
        var mixBreathSec = Clamp(
            1.25
            + introStrength * 0.42
            + introBrightness * 0.22
            + loudnessDifficulty * 0.16
            + introBlankness * 0.22,
            0.95,
            Math.Max(1.05, overlapSec * 0.72));
        var settleFloor = Math.Max(mixBreathSec + 0.9, overlapSec + releaseSec * 0.25);
        var settleCeiling = Math.Max(settleFloor + 0.45, mixDurationSec - 0.2);
        var incomingSettleSec = Clamp(
            mixDurationSec * (
                0.66
                + introBlankness * 0.16
                + loudnessDifficulty * 0.06
                - introStrength * 0.15
                - introActivityProtect * 0.10
                - introBrightness * 0.08),
            settleFloor,
            settleCeiling);

        var outgoingDuck = (float)Clamp(0.44 + loudnessDifficulty * 0.38 + introStrength * 0.10, 0.40, 0.92);
        var incomingGainCap = (float)Clamp(0.99 - introStrength * 0.08 - introBrightness * 0.06 - introBlankness * 0.07 - Math.Max(0, loudnessDiffDb) / 28.0, 0.74, 0.98);
        var outgoingToneDepth = (float)Clamp(0.42 + tailWeakness * 0.25 + loudnessDifficulty * 0.18, 0.30, 0.88);
        var incomingToneDepth = (float)Clamp(0.22 + introBrightness * 0.16 + introBlankness * 0.10 + Math.Max(0, loudnessDiffDb) / 20.0, 0.14, 0.52);
        var outgoingReverb = (float)Clamp(0.14 + loudnessDifficulty * 0.10 + tailWeakness * 0.08, 0.08, 0.32);
        var incomingReverb = (float)Clamp(0.08 + introBrightness * 0.05 + introBlankness * 0.04 + loudnessDifficulty * 0.03, 0.04, 0.22);
        var stereoWidth = (float)Clamp(0.10 + bpmDifficulty * 0.05 + introBrightness * 0.05, 0.07, 0.22);

        var confidence = 0.2f;
        if (currentAnalysis.IsReliable) confidence += 0.28f;
        if (nextAnalysis.IsReliable) confidence += 0.28f;
        if (current.TailMetrics is { } metrics && (metrics.TailRms > 0 || metrics.TailSilenceSec > 0)) confidence += 0.18f;
        confidence = Math.Clamp(confidence, 0.15f, 0.95f);

        var profile = new TransitionProfile
        {
            MixEntrySec = mixEntrySec,
            MixDurationSec = mixDurationSec,
            OverlapSec = overlapSec,
            ReleaseSec = releaseSec,
            MixBreathSec = mixBreathSec,
            IncomingSettleSec = incomingSettleSec,
            OutgoingDuckStrength = outgoingDuck,
            IncomingGainCap = incomingGainCap,
            OutgoingToneDepth = outgoingToneDepth,
            IncomingToneDepth = incomingToneDepth,
            OutgoingReverbAmount = outgoingReverb,
            IncomingReverbAmount = incomingReverb,
            StereoWidth = stereoWidth,
            Confidence = confidence
        };

        // Apply the safety boundary AFTER confidence blending. A weak analysis
        // must never pull it back towards the default 4.6 second early start.
        var shaped = ShapeProfileForConfidence(profile);
        return shaped with
        {
            ProtectedEntryPositionSec = GetProtectedEntry(currentAnalysis, shaped.MixEntrySec),
            SustainedIntroRms = nextAnalysis.IsReliable ? nextAnalysis.SustainedIntroRms : null
        };
    }

    internal static double? GetProtectedEntry(TrackAnalysisSnapshot analysis, double mixEntrySec)
    {
        const double minimumSilence = 0.8;
        const double decayGuard = 0.2;
        var silence = analysis.ConfirmedTailSilenceSec;
        var duration = analysis.DurationSeconds;
        if (!double.IsFinite(duration) || !double.IsFinite(silence) || !double.IsFinite(mixEntrySec) ||
            silence < minimumSilence || silence >= duration || mixEntrySec <= 0)
            return null;

        // Keep the last note and its decay. The next intro can delay, but
        // cannot advance the transition into the audible part of this track.
        return duration - Math.Min(mixEntrySec, silence - decayGuard);
    }

    private static double EstimateBpmDifficulty(double currentBpm, double nextBpm)
    {
        if (currentBpm <= 0 || nextBpm <= 0)
        {
            return 0;
        }

        var bestDiff = Math.Abs(currentBpm - nextBpm);
        var candidates = new[] { nextBpm * 0.5, nextBpm, nextBpm * 2.0 };
        foreach (var candidate in candidates)
        {
            if (candidate > 0)
            {
                bestDiff = Math.Min(bestDiff, Math.Abs(currentBpm - candidate));
            }
        }

        return Math.Clamp(bestDiff / 42.0, 0.0, 1.0);
    }

    private static TransitionProfile ShapeProfileForConfidence(TransitionProfile profile)
    {
        var trust = Math.Clamp((profile.Confidence - 0.22f) / 0.68f, 0f, 1f);
        var conservative = TransitionProfile.Default with
        {
            OutgoingDuckStrength = 0.48f,
            IncomingGainCap = 0.95f,
            OutgoingToneDepth = 0.38f,
            IncomingToneDepth = 0.16f,
            OutgoingReverbAmount = 0.06f,
            IncomingReverbAmount = 0.03f,
            StereoWidth = 0.05f,
            Confidence = profile.Confidence
        };

        return profile with
        {
            MixEntrySec = Lerp(conservative.MixEntrySec, profile.MixEntrySec, trust),
            MixDurationSec = Lerp(conservative.MixDurationSec, profile.MixDurationSec, trust),
            OverlapSec = Lerp(conservative.OverlapSec, profile.OverlapSec, trust),
            ReleaseSec = Lerp(conservative.ReleaseSec, profile.ReleaseSec, trust),
            MixBreathSec = Lerp(conservative.MixBreathSec, profile.MixBreathSec, trust),
            IncomingSettleSec = Lerp(conservative.IncomingSettleSec, profile.IncomingSettleSec, trust),
            OutgoingDuckStrength = Lerp(conservative.OutgoingDuckStrength, profile.OutgoingDuckStrength, trust),
            IncomingGainCap = Lerp(conservative.IncomingGainCap, profile.IncomingGainCap, trust),
            OutgoingToneDepth = Lerp(conservative.OutgoingToneDepth, profile.OutgoingToneDepth, trust),
            IncomingToneDepth = Lerp(conservative.IncomingToneDepth, profile.IncomingToneDepth, trust),
            OutgoingReverbAmount = Lerp(conservative.OutgoingReverbAmount, profile.OutgoingReverbAmount, trust),
            IncomingReverbAmount = Lerp(conservative.IncomingReverbAmount, profile.IncomingReverbAmount, trust),
            StereoWidth = Lerp(conservative.StereoWidth, profile.StereoWidth, trust)
        };
    }

    private Task<TrackAnalysisSnapshot> GetTrackAnalysisAsync(PreparedTrack track, CancellationToken ct)
    {
        if (track.CachedAnalysis != null && track.CachedAnalysis.IsReliable)
        {
            return Task.FromResult(track.CachedAnalysis);
        }

        if (string.IsNullOrWhiteSpace(track.Source))
        {
            return Task.FromResult(TrackAnalysisSnapshot.Empty);
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<TrackAnalysisSnapshot>(ct);
        }

        var cacheKey = PersistentAudioAnalysisCache.GetTrackAnalysisMemoryKey(track.Source, track.IsLocal)
                       ?? track.Source;
        if (_completedCache.TryGetValue(cacheKey, out var cachedEntry))
        {
            cachedEntry.Touch(Interlocked.Increment(ref _accessSequence));
            return Task.FromResult(cachedEntry.Snapshot);
        }

        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                return Task.FromCanceled<TrackAnalysisSnapshot>(ct);
            }

            if (_completedCache.TryGetValue(cacheKey, out cachedEntry))
            {
                cachedEntry.Touch(Interlocked.Increment(ref _accessSequence));
                return Task.FromResult(cachedEntry.Snapshot);
            }

            var candidate = new InflightAnalysis();
            var inflight = _inflightAnalyses.GetOrAdd(cacheKey, candidate);
            if (!inflight.TryJoin(
                    workToken => RunAnalysisAndCleanupAsync(cacheKey, inflight, track, workToken),
                    out var task))
            {
                _inflightAnalyses.TryRemove(new KeyValuePair<string, InflightAnalysis>(cacheKey, inflight));
                continue;
            }

            return WaitForAnalysisAsync(cacheKey, inflight, task, ct);
        }
    }

    private async Task<TrackAnalysisSnapshot> WaitForAnalysisAsync(
        string cacheKey,
        InflightAnalysis inflight,
        Task<TrackAnalysisSnapshot> task,
        CancellationToken ct)
    {
        var callerCanceled = false;
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            callerCanceled = true;
            throw;
        }
        catch
        {
            return TrackAnalysisSnapshot.Empty;
        }
        finally
        {
            if (inflight.Leave(callerCanceled))
            {
                _inflightAnalyses.TryRemove(new KeyValuePair<string, InflightAnalysis>(cacheKey, inflight));
            }
        }
    }

    private async Task<TrackAnalysisSnapshot> RunAnalysisAndCleanupAsync(
        string cacheKey,
        InflightAnalysis inflight,
        PreparedTrack track,
        CancellationToken workToken)
    {
        try
        {
            var result = _analyzerOverride != null
                ? await _analyzerOverride(track, workToken).ConfigureAwait(false)
                : await AnalyzeTrackInternalAsync(track, workToken).ConfigureAwait(false);

            // 失败或不可靠的 Empty 快照绝不进入内存缓存，确保后续重试可恢复。
            if (result.IsReliable)
            {
                CacheCompletedAnalysis(cacheKey, result);
            }
            else
            {
                _completedCache.TryRemove(cacheKey, out _);
            }

            return result;
        }
        finally
        {
            _inflightAnalyses.TryRemove(new KeyValuePair<string, InflightAnalysis>(cacheKey, inflight));
        }
    }

    private void CacheCompletedAnalysis(string cacheKey, TrackAnalysisSnapshot snapshot)
    {
        var seq = Interlocked.Increment(ref _accessSequence);
        if (_completedCache.Count >= _maxCacheEntries && !_completedCache.ContainsKey(cacheKey))
        {
            EvictOldestQuarter();
        }

        _completedCache[cacheKey] = new CachedAnalysisEntry(snapshot, seq);
    }

    private void EvictOldestQuarter()
    {
        lock (_evictionGate)
        {
            if (_completedCache.Count < _maxCacheEntries)
            {
                return;
            }

            var entries = _completedCache.ToArray();
            if (entries.Length < _maxCacheEntries)
            {
                return;
            }

            Array.Sort(entries, static (a, b) => a.Value.LastAccessedSeq.CompareTo(b.Value.LastAccessedSeq));
            var quarter = Math.Max(1, _maxCacheEntries / 4);
            var overflow = entries.Length - _maxCacheEntries + 1;
            var toEvict = Math.Min(entries.Length, Math.Max(quarter, overflow));
            for (var i = 0; i < toEvict; i++)
            {
                _completedCache.TryRemove(new KeyValuePair<string, CachedAnalysisEntry>(entries[i].Key, entries[i].Value));
            }
        }
    }

    private sealed class CachedAnalysisEntry(TrackAnalysisSnapshot snapshot, long lastAccessedSeq)
    {
        private long _lastAccessedSeq = lastAccessedSeq;

        public TrackAnalysisSnapshot Snapshot { get; } = snapshot;

        public long LastAccessedSeq => Volatile.Read(ref _lastAccessedSeq);

        public void Touch(long sequence) => Volatile.Write(ref _lastAccessedSeq, sequence);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1001:Types that own disposable fields should be disposable",
        Justification = "Ref-counted in-flight coordinator disposes _cts under _gate once RunAsync completes and cancellation finishes.")]
    private sealed class InflightAnalysis
    {
        private readonly Lock _gate = new();
        private CancellationTokenSource? _cts;
        private Task<TrackAnalysisSnapshot>? _task;
        private int _waiters;
        private bool _cancelRequested;
        private bool _cancelling;
        private bool _completed;

        public bool TryJoin(Func<CancellationToken, Task<TrackAnalysisSnapshot>> factory, out Task<TrackAnalysisSnapshot> task)
        {
            lock (_gate)
            {
                if (_cancelRequested || _completed)
                {
                    task = null!;
                    return false;
                }

                _waiters++;
                if (_task == null)
                {
                    _cts = new CancellationTokenSource();
                    _task = RunAsync(factory, _cts);
                }

                task = _task;
                return true;
            }
        }

        public bool Leave(bool callerCanceled)
        {
            CancellationTokenSource? ctsToCancel = null;
            lock (_gate)
            {
                if (_waiters > 0)
                {
                    _waiters--;
                }

                if (callerCanceled && _waiters == 0 && !_completed && !_cancelRequested)
                {
                    _cancelRequested = true;
                    if (_cts != null)
                    {
                        _cancelling = true;
                        ctsToCancel = _cts;
                    }
                }
            }

            if (ctsToCancel == null)
            {
                return false;
            }

            try
            {
                ctsToCancel.Cancel();
            }
            finally
            {
                var disposeNow = false;
                lock (_gate)
                {
                    _cancelling = false;
                    if (_completed && ReferenceEquals(_cts, ctsToCancel))
                    {
                        _cts = null;
                        disposeNow = true;
                    }
                }

                if (disposeNow)
                {
                    ctsToCancel.Dispose();
                }
            }

            return true;
        }

        private async Task<TrackAnalysisSnapshot> RunAsync(
            Func<CancellationToken, Task<TrackAnalysisSnapshot>> factory,
            CancellationTokenSource cts)
        {
            try
            {
                return await factory(cts.Token).ConfigureAwait(false);
            }
            finally
            {
                var disposeNow = false;
                lock (_gate)
                {
                    _completed = true;
                    if (!_cancelling && ReferenceEquals(_cts, cts))
                    {
                        _cts = null;
                        disposeNow = true;
                    }
                }

                if (disposeNow)
                {
                    cts.Dispose();
                }
            }
        }
    }

    private async Task<TrackAnalysisSnapshot> AnalyzeTrackInternalAsync(PreparedTrack track, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!track.IsLocal && RemoteAudioCache.IsKnownLiveStream(track.Source))
        {
            return TrackAnalysisSnapshot.Empty;
        }

        if (PersistentAudioAnalysisCache.TryLoadTrackAnalysis(track.Source, track.IsLocal, out var cached))
        {
            return cached;
        }

        var effectiveSource = track.Source;
        var effectiveIsLocal = track.IsLocal;
        if (!effectiveIsLocal && RemoteAudioCache.IsHttpUrl(effectiveSource))
        {
            var resolved = await RemoteAudioCache
                .ResolveCompletedFileAsync(effectiveSource, cancellationToken: ct)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
            {
                return TrackAnalysisSnapshot.Empty;
            }

            effectiveSource = resolved;
            effectiveIsLocal = true;
        }

        var analysis = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var flags = BassFlags.Decode | BassFlags.Float | BassFlags.Prescan;
            using var opened = BassStreamOpener.OpenForAnalysis(effectiveSource, effectiveIsLocal, flags);
            if (!opened.IsSuccess)
            {
                return TrackAnalysisSnapshot.Empty;
            }

            var handle = opened.Handle;
            Bass.ChannelGetInfo(handle, out var info);
            var sampleRate = info.Frequency > 0 ? info.Frequency : 44100;
            var channels = Math.Max(1, info.Channels);
            var duration = GetDurationSeconds(handle);
            var effectiveDuration = duration > 0 ? duration : track.DurationSeconds;

            var bpm = EstimateBpm(handle, effectiveDuration);
            var introWindowSec = Math.Min(IntroWindowSec, effectiveDuration);
            var introSilence = EstimateEdgeSilence(handle, 0, introWindowSec, sampleRate, channels,
                scanFromTail: false, out var introAvailable, out var introActivityRatio, out var startRms);
            var fft = new float[1024];
            var startBrightness = ReadWindowBrightness(handle, 0, introWindowSec, sampleRate, fft);

            var tailStart = Math.Max(0, effectiveDuration - OutroWindowSec);
            var tailWindowSec = Math.Min(OutroWindowSec, effectiveDuration);
            var tailSilence = EstimateEdgeSilence(handle, tailStart, tailWindowSec, sampleRate, channels,
                scanFromTail: true, out var tailAvailable, out var tailActivityRatio, out var endRms);
            var endBrightness = ReadWindowBrightness(handle, tailStart, tailWindowSec, sampleRate, fft);
            var tailScanStart = Math.Max(0, effectiveDuration - TailScanWindowSec);
            var tailScanSec = Math.Min(TailScanWindowSec, effectiveDuration);
            var invalidTailSec = EstimateInvalidTail(handle, tailScanStart, tailScanSec, sampleRate, channels,
                out var confirmedSilence);
            var dynamicWindowSec = Clamp(10.0 + invalidTailSec * 0.55, 8.0, 24.0);
            var startDynamicWindowSec = Math.Min(dynamicWindowSec, effectiveDuration);
            var startDynamicRms = introAvailable && startDynamicWindowSec == introWindowSec
                ? startRms
                : ReadWindowRms(handle, 0, startDynamicWindowSec, sampleRate, channels);
            var endDynamicSourceSec = Math.Max(0, tailScanSec - invalidTailSec);
            var endDynamicWindowSec = Math.Min(dynamicWindowSec, Math.Max(endDynamicSourceSec, Math.Min(OutroWindowSec, effectiveDuration)));
            var endDynamicStart = Math.Max(0, effectiveDuration - invalidTailSec - endDynamicWindowSec);
            var endDynamicRms = tailAvailable && endDynamicStart == tailStart && endDynamicWindowSec == tailWindowSec
                ? endRms
                : ReadWindowRms(handle, endDynamicStart, endDynamicWindowSec, sampleRate, channels);

            return new TrackAnalysisSnapshot
            {
                DurationSeconds = effectiveDuration,
                Bpm = bpm,
                StartRms = startRms,
                EndRms = endRms,
                StartBrightness = startBrightness,
                EndBrightness = endBrightness,
                StartDynamicRms = startDynamicRms,
                EndDynamicRms = endDynamicRms,
                DynamicWindowSec = dynamicWindowSec,
                IntroSilenceSec = introSilence.SilenceSec,
                SustainedIntroRms = introSilence.SustainedRms,
                IntroActivityRatio = introActivityRatio,
                TailSilenceSec = tailSilence.SilenceSec,
                ConfirmedTailSilenceSec = duration > 0 ? confirmedSilence : 0,
                InvalidTailSec = invalidTailSec,
                TailActivityRatio = tailActivityRatio,
                TailWindowAvailable = tailAvailable,
                IsReliable = startRms > 0 || bpm > 0 || tailAvailable || introAvailable
            };
        }, ct).ConfigureAwait(false);

        PersistentAudioAnalysisCache.SaveTrackAnalysis(track.Source, track.IsLocal, analysis);
        return analysis;
    }

    private static double GetDurationSeconds(int handle)
    {
        var length = Bass.ChannelGetLength(handle);
        return length <= 0 ? 0 : Bass.ChannelBytes2Seconds(handle, length);
    }

    private static double EstimateBpm(int handle, double durationSec)
    {
        var endSec = durationSec > 0 ? Math.Min(durationSec, BpmScanWindowSec) : BpmScanWindowSec;
        var bpm = BassFx.BPMDecodeGet(handle, 0, endSec, 0, BassFlags.Default, null, IntPtr.Zero);
        return bpm > 0 ? bpm : 0;
    }

    private static double ReadWindowRms(int handle, double startSec, double windowSec, int sampleRate, int channels)
    {
        if (windowSec <= 0)
        {
            return 0;
        }

        if (!TrySeekSeconds(handle, startSec))
        {
            return 0;
        }

        double sumSquares = 0;
        var (sampleCount, _) = ReadWindowSamples(handle, windowSec, sampleRate, channels, samples =>
        {
            foreach (var value in samples)
            {
                sumSquares += value * value;
            }
        });

        if (sampleCount <= 0)
        {
            return 0;
        }

        return Math.Sqrt(sumSquares / sampleCount);
    }

    private static double ReadWindowBrightness(int handle, double startSec, double windowSec, int sampleRate, float[] fft)
    {
        if (windowSec <= 0)
        {
            return 0;
        }

        var probeCount = windowSec >= 4.0 ? 5 : windowSec >= 1.5 ? 3 : 1;
        Span<double> values = stackalloc double[probeCount];
        var valueCount = 0;
        var maxOffset = Math.Max(0, windowSec - 0.08);
        for (var i = 0; i < probeCount; i++)
        {
            var offset = probeCount == 1 ? 0 : maxOffset * i / (probeCount - 1);
            var brightness = ReadPointBrightness(handle, startSec + offset, sampleRate, fft);
            if (brightness > 0)
            {
                values[valueCount++] = brightness;
            }
        }

        return PercentileInPlace(values[..valueCount], 0.5);
    }

    private static double ReadPointBrightness(int handle, double startSec, int sampleRate, float[] fft)
    {
        if (!TrySeekSeconds(handle, startSec))
        {
            return 0;
        }

        Array.Clear(fft);
        var bytesRead = Bass.ChannelGetData(handle, fft, (int)(DataFlags.FFT2048 | DataFlags.FFTNoWindow | DataFlags.FFTRemoveDC));
        if (bytesRead <= 0)
        {
            return 0;
        }

        double totalEnergy = 0;
        double highEnergy = 0;
        for (var i = 1; i < fft.Length; i++)
        {
            var value = Math.Max(0f, fft[i]);
            var energy = (double)value * value;
            totalEnergy += energy;
            var freq = i * sampleRate / 2048.0;
            if (freq >= 3200)
            {
                highEnergy += energy;
            }
        }

        return totalEnergy > 0 ? highEnergy / totalEnergy : 0;
    }

    private static (double SilenceSec, double? SustainedRms) EstimateEdgeSilence(
        int handle,
        double startSec,
        double windowSec,
        int sampleRate,
        int channels,
        bool scanFromTail,
        out bool edgeAvailable,
        out double activityRatio,
        out double windowRms)
    {
        edgeAvailable = false;
        activityRatio = 1.0;
        windowRms = 0;
        if (windowSec <= 0 || !TrySeekSeconds(handle, startSec))
        {
            return (0, null);
        }

        var frameSize = Math.Max(256, channels * 512);
        var frameRms = new List<double>();
        var peak = 0d;
        var frameSampleCount = 0;
        double frameSumSquares = 0;
        double windowSumSquares = 0;

        var (sampleCount, _) = ReadWindowSamples(handle, windowSec, sampleRate, channels, samples =>
        {
            foreach (var sample in samples)
            {
                // Match ReadWindowRms, including the partial final frame.
                var square = sample * sample;
                windowSumSquares += square;
                frameSumSquares += square;
                frameSampleCount++;

                if (frameSampleCount < frameSize)
                {
                    continue;
                }

                AddFrameRms(frameRms, frameSumSquares, frameSampleCount, ref peak);
                frameSampleCount = 0;
                frameSumSquares = 0;
            }
        });

        if (frameSampleCount > 0)
        {
            AddFrameRms(frameRms, frameSumSquares, frameSampleCount, ref peak);
        }

        if (sampleCount <= 0 || frameRms.Count == 0)
        {
            return (0, null);
        }

        windowRms = Math.Sqrt(windowSumSquares / sampleCount);
        edgeAvailable = true;
        var sustainedRms = scanFromTail ? null : MeasureSustainedIntro(frameRms, sampleRate, sampleCount / channels);
        if (peak <= 0)
        {
            activityRatio = 0;
            return (windowSec, sustainedRms);
        }

        var threshold = Math.Max(peak * 0.18, 0.0025);
        var activeFrames = 0;
        var firstActiveFrame = -1;
        var lastActiveFrame = -1;
        for (var i = 0; i < frameRms.Count; i++)
        {
            if (frameRms[i] >= threshold)
            {
                activeFrames++;
                if (firstActiveFrame < 0)
                {
                    firstActiveFrame = i;
                }
                lastActiveFrame = i;
            }
        }

        activityRatio = Math.Clamp((double)activeFrames / frameRms.Count, 0.0, 1.0);

        var edgeFrameIndex = scanFromTail ? lastActiveFrame : firstActiveFrame;
        if (edgeFrameIndex < 0)
        {
            activityRatio = 0;
            return (windowSec, sustainedRms);
        }

        var frameDuration = windowSec / frameRms.Count;
        var silence = scanFromTail
            ? Math.Max(0, windowSec - (edgeFrameIndex + 1) * frameDuration)
            : Math.Max(0, edgeFrameIndex * frameDuration);
        return (silence, sustainedRms);
    }

    // Reuse the existing 512-frame RMS blocks. A loud transient in just one
    // window must not soften a drum hit or a piano attack.
    internal static double? MeasureSustainedIntro(IReadOnlyList<double> frames, int sampleRate, int samplesPerChannel)
    {
        var blocks = Math.Max(1, (int)Math.Round(0.15 * sampleRate / 512));
        if (frames.Count < 3 * blocks || samplesPerChannel < 3 * blocks * 512)
            return null;

        var lowest = double.PositiveInfinity;
        for (var window = 0; window < 3; window++)
        {
            double energy = 0;
            for (var i = 0; i < blocks; i++)
            {
                var rms = frames[window * blocks + i];
                energy += rms * rms;
            }
            lowest = Math.Min(lowest, Math.Sqrt(energy / blocks));
        }
        return double.IsFinite(lowest) ? lowest : null;
    }

    internal static double EstimateInvalidTail(int handle, double startSec, double windowSec, int sampleRate,
        int channels, out double confirmedSilence)
    {
        confirmedSilence = 0;
        if (windowSec <= 0 || !TrySeekSeconds(handle, startSec))
        {
            return 0;
        }

        // A time-based seek can land just before or after the target frame.
        // Read through the decoder's EOF, bounded by one extra codec block.
        const int toleranceFrames = 2048;
        var startPosition = Bass.ChannelGetPosition(handle);
        var frameSize = Math.Max(256, channels * 512);
        var rms = new List<double>();
        var peak = 0d;
        var frameSampleCount = 0;
        double frameSumSquares = 0;
        var framePeak = 0f;
        var trailingSamples = 0;

        void FinishFrame()
        {
            AddFrameRms(rms, frameSumSquares, frameSampleCount, ref peak);
            // Absolute limits, independent of loud passages. A peak on even one
            // channel (e.g. a last plucked note) restarts the silence count.
            trailingSamples = rms[^1] < 0.0001 && framePeak < 0.0005f
                ? trailingSamples + frameSampleCount
                : 0;
            frameSampleCount = 0;
            frameSumSquares = 0;
            framePeak = 0;
        }

        var (sampleCount, reachedEnd) = ReadWindowSamples(handle, windowSec, sampleRate, channels, samples =>
        {
            foreach (var sample in samples)
            {
                frameSumSquares += sample * sample;
                framePeak = Math.Max(framePeak, Math.Abs(sample));
                if (++frameSampleCount == frameSize)
                    FinishFrame();
            }
        }, extraFrames: toleranceFrames + 1);

        if (frameSampleCount > 0)
            FinishFrame();

        if (sampleCount <= 0 || rms.Count == 0)
            return 0;

        // Allow small length/position discrepancies only after a real EOF.
        // An interrupted read must never authorize an early transition.
        var length = Bass.ChannelGetLength(handle);
        var position = Bass.ChannelGetPosition(handle);
        var toleranceBytes = (long)toleranceFrames * channels * sizeof(float);
        if (reachedEnd && length > 0 && startPosition >= 0 && position > startPosition &&
            Math.Abs(position - length) <= toleranceBytes &&
            Math.Abs(position - startPosition - (long)sampleCount * sizeof(float)) <= toleranceBytes &&
            !(startPosition == 0 && trailingSamples == sampleCount))
            confirmedSilence = trailingSamples / ((double)sampleRate * channels);

        if (peak <= 1e-7)
        {
            return windowSec;
        }

        var smoothed = SmoothMovingAverage(CollectionsMarshal.AsSpan(rms), 5);
        // The original RMS samples are no longer needed. Keep smoothed in time order.
        var scratch = CollectionsMarshal.AsSpan(rms);
        smoothed.CopyTo(scratch);
        var floor = PercentileInPlace(scratch, 0.40);
        var threshold = Math.Max(Math.Max(peak * 0.065, floor * 0.62), 4e-5);
        var lastActiveFrame = -1;
        for (var i = 0; i < smoothed.Length; i++)
        {
            if (smoothed[i] >= threshold)
            {
                lastActiveFrame = i;
            }
        }

        var invalidTail = lastActiveFrame < 0
            ? windowSec
            : Math.Max(0, windowSec - (lastActiveFrame + 1) * (windowSec / smoothed.Length));

        if (invalidTail < 0.4)
        {
            return 0;
        }

        return Math.Min(TailScanWindowSec, invalidTail);
    }

    private static (int SampleCount, bool ReachedEnd) ReadWindowSamples(
        int handle,
        double windowSec,
        int sampleRate,
        int channels,
        Action<ReadOnlySpan<float>> processSamples,
        int extraFrames = 0)
    {
        var requestedSamples = Math.Max(1024, ((int)Math.Ceiling(windowSec * sampleRate) + extraFrames) * channels);
        var bufferLength = Math.Min(MaxPooledSampleBufferLength, requestedSamples);
        var buffer = ArrayPool<float>.Shared.Rent(bufferLength);
        var totalSamples = 0;

        try
        {
            while (totalSamples < requestedSamples)
            {
                var samplesToRead = Math.Min(bufferLength, requestedSamples - totalSamples);
                var bytesRead = Bass.ChannelGetData(
                    handle,
                    buffer,
                    samplesToRead * sizeof(float) | (int)DataFlags.Float);

                if (bytesRead <= 0)
                    return (totalSamples, Bass.LastError == Errors.Ended);

                var samplesRead = Math.Min(samplesToRead, bytesRead / sizeof(float));
                if (samplesRead <= 0)
                {
                    break;
                }

                processSamples(buffer.AsSpan(0, samplesRead));
                totalSamples += samplesRead;

                if (extraFrames == 0 && samplesRead < samplesToRead)
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }

        return (totalSamples, false);
    }

    private static void AddFrameRms(List<double> frameRms, double sumSquares, int sampleCount, ref double peak)
    {
        var value = Math.Sqrt(sumSquares / Math.Max(1, sampleCount));
        frameRms.Add(value);
        if (value > peak)
        {
            peak = value;
        }
    }

    private static double[] SmoothMovingAverage(ReadOnlySpan<double> values, int windowSize)
    {
        if (values.Length == 0 || windowSize <= 1)
        {
            return values.ToArray();
        }

        var radius = Math.Max(1, windowSize / 2);
        var smoothed = new double[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            var start = Math.Max(0, i - radius);
            var end = Math.Min(values.Length - 1, i + radius);
            double sum = 0;
            var count = 0;
            for (var j = start; j <= end; j++)
            {
                sum += values[j];
                count++;
            }

            smoothed[i] = count > 0 ? sum / count : values[i];
        }

        return smoothed;
    }

    private static double PercentileInPlace(Span<double> values, double percentile)
    {
        if (values.Length == 0)
        {
            return 0;
        }

        values.Sort();
        var index = (int)Math.Clamp(Math.Round((values.Length - 1) * percentile), 0, values.Length - 1);
        return values[index];
    }

    private static bool TrySeekSeconds(int handle, double seconds)
    {
        if (seconds <= 0)
        {
            return Bass.ChannelSetPosition(handle, 0);
        }

        var position = Bass.ChannelSeconds2Bytes(handle, seconds);
        return position >= 0 && Bass.ChannelSetPosition(handle, position);
    }

    private static TrackAnalysisSnapshot MergeCurrentTrackMetrics(TrackAnalysisSnapshot baseAnalysis, TailPlaybackMetrics? tailMetrics)
    {
        if (tailMetrics == null)
        {
            return baseAnalysis;
        }

        return baseAnalysis with
        {
            EndRms = tailMetrics.Value.TailRms > 0 ? tailMetrics.Value.TailRms : baseAnalysis.EndRms,
            EndDynamicRms = tailMetrics.Value.TailRms > 0 ? tailMetrics.Value.TailRms : baseAnalysis.EndDynamicRms,
            EndBrightness = tailMetrics.Value.TailBrightness > 0 ? tailMetrics.Value.TailBrightness : baseAnalysis.EndBrightness,
            TailSilenceSec = Math.Max(baseAnalysis.TailSilenceSec, tailMetrics.Value.TailSilenceSec),
            InvalidTailSec = Math.Max(baseAnalysis.InvalidTailSec, tailMetrics.Value.TailSilenceSec),
            TailActivityRatio = baseAnalysis.TailActivityRatio > 0
                ? Math.Min(baseAnalysis.TailActivityRatio, Math.Clamp(1.0 - tailMetrics.Value.TailSilenceSec / 8.0, 0.0, 1.0))
                : Math.Clamp(1.0 - tailMetrics.Value.TailSilenceSec / 8.0, 0.0, 1.0),
            TailWindowAvailable = true,
            IsReliable = true
        };
    }

    private static double Clamp(double value, double min, double max)
    {
        return Math.Min(max, Math.Max(min, value));
    }

    private static double Lerp(double from, double to, double amount)
    {
        var safe = Math.Clamp(amount, 0.0, 1.0);
        return from + (to - from) * safe;
    }

    private static float Lerp(float from, float to, double amount)
    {
        var safe = (float)Math.Clamp(amount, 0.0, 1.0);
        return from + (to - from) * safe;
    }
}
