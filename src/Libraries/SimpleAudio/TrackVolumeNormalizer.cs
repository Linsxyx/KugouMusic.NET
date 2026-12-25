using System.Buffers;
using System.Collections.Concurrent;
using ManagedBass;
using ManagedBass.Loud;
using SimpleAudio.Codecs;

namespace SimpleAudio;

public static class TrackVolumeNormalizer
{
    private const float TargetIntegratedLufs = -16.0f;
    private const float TargetTruePeakDbtp = -1.0f;
    internal const float MinNormalizationGain = 0f;
    internal const float MaxNormalizationGain = 4.0f;
    private const int MeasurementReadBufferLength = 16 * 1024;
    private const int MaxGainCacheEntries = 128;
    private static readonly float MaxTruePeakLinear = MathF.Pow(10f, TargetTruePeakDbtp / 20f);
    private static readonly ConcurrentDictionary<string, float> CompletedGains = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, InflightEstimate> InflightEstimates = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetCachedGain(string source, bool isLocal, out float gain)
    {
        gain = 1.0f;
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        if (!isLocal && RemoteAudioCache.IsKnownLiveStream(source))
        {
            return true;
        }

        var cacheKey = PersistentAudioAnalysisCache.GetNormalizationGainMemoryKey(source, isLocal)
                       ?? source;
        if (CompletedGains.TryGetValue(cacheKey, out var cached))
        {
            gain = cached;
            return true;
        }

        if (PersistentAudioAnalysisCache.TryLoadNormalizationGain(source, isLocal, out gain))
        {
            CacheCompletedGain(cacheKey, gain);
            return true;
        }

        return false;
    }

    public static async Task<(bool Found, float Gain)> TryGetCachedGainAsync(
        string source,
        bool isLocal,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return (false, 1.0f);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!isLocal && RemoteAudioCache.IsKnownLiveStream(source))
        {
            return (true, 1.0f);
        }

        var cacheKey = PersistentAudioAnalysisCache.GetNormalizationGainMemoryKey(source, isLocal)
                       ?? source;
        if (CompletedGains.TryGetValue(cacheKey, out var cached))
        {
            return (true, cached);
        }

        var (found, diskCached) = await PersistentAudioAnalysisCache
            .TryLoadNormalizationGainAsync(source, isLocal, cancellationToken)
            .ConfigureAwait(false);
        if (found)
        {
            CacheCompletedGain(cacheKey, diskCached);
            return (true, diskCached);
        }

        return (false, 1.0f);
    }

    public static Task<float> EstimateGainAsync(
        string source,
        bool isLocal,
        double durationSeconds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return Task.FromResult(1.0f);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<float>(cancellationToken);
        }

        if (!isLocal && RemoteAudioCache.IsKnownLiveStream(source))
        {
            return Task.FromResult(1.0f);
        }

        var cacheKey = PersistentAudioAnalysisCache.GetNormalizationGainMemoryKey(source, isLocal)
                       ?? source;
        if (CompletedGains.TryGetValue(cacheKey, out var cached))
        {
            return Task.FromResult(cached);
        }

        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<float>(cancellationToken);
            }

            if (CompletedGains.TryGetValue(cacheKey, out cached))
            {
                return Task.FromResult(cached);
            }

            var candidate = new InflightEstimate();
            var estimate = InflightEstimates.GetOrAdd(cacheKey, candidate);
            if (!estimate.TryJoin(
                    workToken => RunEstimateAndCleanupAsync(cacheKey, estimate, source, isLocal, durationSeconds, workToken),
                    out var task))
            {
                InflightEstimates.TryRemove(new KeyValuePair<string, InflightEstimate>(cacheKey, estimate));
                continue;
            }

            return WaitForEstimateAsync(cacheKey, estimate, task, cancellationToken);
        }
    }

    private static async Task<float> WaitForEstimateAsync(
        string cacheKey,
        InflightEstimate estimate,
        Task<float?> task,
        CancellationToken cancellationToken)
    {
        var callerCanceled = false;
        try
        {
            var measured = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return measured ?? 1.0f;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            callerCanceled = true;
            throw;
        }
        catch
        {
            return 1.0f;
        }
        finally
        {
            if (estimate.Leave(callerCanceled))
            {
                InflightEstimates.TryRemove(new KeyValuePair<string, InflightEstimate>(cacheKey, estimate));
            }
        }
    }

    private static async Task<float?> RunEstimateAndCleanupAsync(
        string cacheKey,
        InflightEstimate estimate,
        string source,
        bool isLocal,
        double durationSeconds,
        CancellationToken workToken)
    {
        try
        {
            var measured = await EstimateGainInternalAsync(source, isLocal, durationSeconds, workToken)
                .ConfigureAwait(false);
            if (measured is { } gain)
            {
                CacheCompletedGain(cacheKey, gain);
            }

            return measured;
        }
        finally
        {
            InflightEstimates.TryRemove(new KeyValuePair<string, InflightEstimate>(cacheKey, estimate));
        }
    }

    private static void CacheCompletedGain(string cacheKey, float gain)
    {
        if (CompletedGains.Count >= MaxGainCacheEntries && !CompletedGains.ContainsKey(cacheKey))
        {
            CompletedGains.Clear();
        }

        CompletedGains[cacheKey] = gain;
    }

    private static async Task<float?> EstimateGainInternalAsync(
        string source,
        bool isLocal,
        double durationSeconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!isLocal && RemoteAudioCache.IsKnownLiveStream(source))
        {
            return null;
        }

        var (foundDisk, cachedGain) = await PersistentAudioAnalysisCache
            .TryLoadNormalizationGainAsync(source, isLocal, cancellationToken)
            .ConfigureAwait(false);
        if (foundDisk)
        {
            return cachedGain;
        }

        var effectiveSource = source;
        var effectiveIsLocal = isLocal;
        if (!effectiveIsLocal && RemoteAudioCache.IsHttpUrl(effectiveSource))
        {
            var resolved = await RemoteAudioCache
                .ResolveCompletedFileAsync(effectiveSource, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
            {
                return null;
            }

            effectiveSource = resolved;
            effectiveIsLocal = true;
        }

        return await Task.Run<float?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var opened = BassStreamOpener.OpenForAnalysis(
                effectiveSource,
                effectiveIsLocal,
                BassFlags.Decode | BassFlags.Float | BassFlags.Prescan);
            if (!opened.IsSuccess)
            {
                return null;
            }

            var handle = opened.Handle;
            var loudHandle = 0;
            try
            {
                var effectiveDuration = GetDurationSeconds(handle);
                if (effectiveDuration <= 0)
                {
                    effectiveDuration = durationSeconds;
                }

                loudHandle = BassLoud.Start(
                    handle,
                    BassFlags.BassLoudnessIntegrated | BassFlags.BassLoudnessTruePeak | BassFlags.BassLoudnessAutofree,
                    0);

                if (loudHandle == 0)
                {
                    return null;
                }

                if (DrainDecodeStream(handle, cancellationToken) <= 0)
                {
                    return null;
                }

                var integratedLufs = 0f;
                if (!BassLoud.GetLevel(loudHandle, BassFlags.BassLoudnessIntegrated, ref integratedLufs))
                {
                    return null;
                }

                var gain = CalculateGainFromLufs(integratedLufs);
                var truePeakLinear = 0f;
                if (BassLoud.GetLevel(loudHandle, BassFlags.BassLoudnessTruePeak, ref truePeakLinear))
                {
                    gain = ApplyTruePeakLimit(gain, truePeakLinear);
                }

                PersistentAudioAnalysisCache.SaveNormalizationGain(source, isLocal, gain);
                return gain;
            }
            finally
            {
                if (loudHandle != 0)
                {
                    BassLoud.Stop(loudHandle);
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static float CalculateGainFromLufs(float integratedLufs)
    {
        if (float.IsNaN(integratedLufs) || float.IsInfinity(integratedLufs) || integratedLufs >= 0f || integratedLufs <= -120f)
        {
            return 1.0f;
        }

        var deltaDb = TargetIntegratedLufs - integratedLufs;
        var linear = MathF.Pow(10f, deltaDb / 20f);
        return Math.Clamp(linear, MinNormalizationGain, MaxNormalizationGain);
    }

    private static float ApplyTruePeakLimit(float gain, float truePeakLinear)
    {
        if (truePeakLinear <= 0f || float.IsNaN(truePeakLinear) || float.IsInfinity(truePeakLinear))
        {
            return gain;
        }

        var maxSafeGain = MaxTruePeakLinear / truePeakLinear;
        return Math.Clamp(Math.Min(gain, maxSafeGain), 0f, MaxNormalizationGain);
    }

    private static long DrainDecodeStream(int handle, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<float>.Shared.Rent(MeasurementReadBufferLength);
        long totalBytesRead = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytesRead = Bass.ChannelGetData(handle, buffer, MeasurementReadBufferLength * sizeof(float) | (int)DataFlags.Float);
                if (bytesRead <= 0)
                {
                    break;
                }

                totalBytesRead += bytesRead;
            }

            return totalBytesRead;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private static double GetDurationSeconds(int handle)
    {
        var length = Bass.ChannelGetLength(handle);
        return length <= 0 ? 0 : Bass.ChannelBytes2Seconds(handle, length);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1001:Types that own disposable fields should be disposable",
        Justification = "Ref-counted in-flight coordinator disposes _cts under _gate once RunAsync completes and cancellation finishes.")]
    private sealed class InflightEstimate
    {
        private readonly Lock _gate = new();
        private CancellationTokenSource? _cts;
        private Task<float?>? _task;
        private int _waiters;
        private bool _cancelRequested;
        private bool _cancelling;
        private bool _completed;

        public bool TryJoin(Func<CancellationToken, Task<float?>> factory, out Task<float?> task)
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

        private async Task<float?> RunAsync(Func<CancellationToken, Task<float?>> factory, CancellationTokenSource cts)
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
}
