using System.Buffers.Binary;
using ManagedBass;
using Xunit;

namespace SimpleAudio.Tests;

[Collection("BASS")]
public sealed class VolumeNormalizationTests : IDisposable
{
    public VolumeNormalizationTests() => SimpleAudioPlayer.Initialize(0);

    [Fact]
    public async Task TransientFailure_DoesNotPoisonCacheAndAllowsRetry()
    {
        var path = Path.Combine(Path.GetTempPath(), $"norm-retry-{Guid.NewGuid():N}.wav");
        try
        {
            // Missing file triggers an OpenForAnalysis failure; it must fall back to 1.0f without poisoning the cache.
            var failedGain = await TrackVolumeNormalizer.EstimateGainAsync(path, isLocal: true, durationSeconds: 2);
            Assert.Equal(1.0f, failedGain);
            Assert.False(TrackVolumeNormalizer.TryGetCachedGain(path, isLocal: true, out _));

            File.WriteAllBytes(path, CreateLoudSineWaveBytes(durationSeconds: 2, amplitude: 0.8f));

            var measuredGain = await TrackVolumeNormalizer.EstimateGainAsync(path, isLocal: true, durationSeconds: 2);
            Assert.InRange(measuredGain, 0.1f, 0.7f);
            Assert.True(TrackVolumeNormalizer.TryGetCachedGain(path, isLocal: true, out var cachedGain));
            Assert.Equal(measuredGain, cachedGain, precision: 4);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task CancelingFirstCaller_DoesNotCancelConcurrentSecondCaller()
    {
        var uri = $"test-norm://shared-{Guid.NewGuid():N}.wav";
        var wave = CreateLoudSineWaveBytes(durationSeconds: 2, amplitude: 0.8f);
        var enteredRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowRead = new ManualResetEventSlim(false);
        var opens = 0;

        SimpleAudioPlayer.CustomSourceOpener = source =>
        {
            if (!string.Equals(source, uri, StringComparison.Ordinal))
                return null;
            Interlocked.Increment(ref opens);
            return new GatedMemoryStream(wave, enteredRead, allowRead);
        };

        try
        {
            using var cts1 = new CancellationTokenSource();
            using var cts2 = new CancellationTokenSource();

            var caller1 = TrackVolumeNormalizer.EstimateGainAsync(uri, isLocal: true, durationSeconds: 2, cts1.Token);
            await enteredRead.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var caller2 = TrackVolumeNormalizer.EstimateGainAsync(uri, isLocal: true, durationSeconds: 2, cts2.Token);

            cts1.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller1);

            allowRead.Set();
            var gain2 = await caller2.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.InRange(gain2, 0.1f, 0.7f);
            Assert.Equal(1, Volatile.Read(ref opens));
            Assert.True(TrackVolumeNormalizer.TryGetCachedGain(uri, isLocal: true, out var cachedGain));
            Assert.Equal(gain2, cachedGain, precision: 4);
        }
        finally
        {
            allowRead.Set();
            SimpleAudioPlayer.CustomSourceOpener = null;
        }
    }

    [Fact]
    public async Task CancelingOnlyCaller_AllowsSubsequentFreshMeasurement()
    {
        var uri = $"test-norm://cancel-then-retry-{Guid.NewGuid():N}.wav";
        var wave = CreateLoudSineWaveBytes(durationSeconds: 2, amplitude: 0.8f);
        var enteredRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowRead = new ManualResetEventSlim(false);
        var opens = 0;

        SimpleAudioPlayer.CustomSourceOpener = source =>
        {
            if (!string.Equals(source, uri, StringComparison.Ordinal))
                return null;
            var attempt = Interlocked.Increment(ref opens);
            return attempt == 1
                ? new GatedMemoryStream(wave, enteredRead, allowRead, firstDisposed)
                : new MemoryStream(wave, writable: false);
        };

        try
        {
            using var cts1 = new CancellationTokenSource();
            var caller1 = TrackVolumeNormalizer.EstimateGainAsync(uri, isLocal: true, durationSeconds: 2, cts1.Token);
            await enteredRead.Task.WaitAsync(TimeSpan.FromSeconds(5));

            cts1.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller1);
            allowRead.Set();
            await firstDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(TrackVolumeNormalizer.TryGetCachedGain(uri, isLocal: true, out _));

            var gain2 = await TrackVolumeNormalizer.EstimateGainAsync(uri, isLocal: true, durationSeconds: 2);
            Assert.InRange(gain2, 0.1f, 0.7f);
            Assert.True(Volatile.Read(ref opens) >= 2);
            Assert.True(TrackVolumeNormalizer.TryGetCachedGain(uri, isLocal: true, out var cachedGain));
            Assert.Equal(gain2, cachedGain, precision: 4);
        }
        finally
        {
            allowRead.Set();
            SimpleAudioPlayer.CustomSourceOpener = null;
        }
    }

    [Fact]
    public void DualTrackAudioPlayer_ToggleNormalization_ImmediatelyUpdatesVolumeAndPreservesStoredGain()
    {
        using var player = new DualTrackAudioPlayer();
        var wave = new MemoryStream(CreateLoudSineWaveBytes(durationSeconds: 2, amplitude: 0.5f), writable: false);
        player.SetVolume(0.8f);
        player.SetVolumeNormalizationEnabled(true);

        Assert.True(player.Load(wave, wave.Length, "toggle.wav", normalizationGain: 0.5f), player.LastErrorDetail);
        Assert.Equal(0.5f, player.ActiveNormalizationGain, precision: 3);
        Assert.Equal(0.8f * 0.8f * 0.5f, player.GetVolume(), precision: 3);

        player.SetVolumeNormalizationEnabled(false);
        Assert.Equal(0.5f, player.ActiveNormalizationGain, precision: 3);
        Assert.Equal(0.8f * 0.8f, player.GetVolume(), precision: 3);

        player.SetVolumeNormalizationEnabled(true);
        Assert.Equal(0.8f * 0.8f * 0.5f, player.GetVolume(), precision: 3);
    }

    internal static byte[] CreateLoudSineWaveBytes(int durationSeconds, float amplitude)
    {
        const int sampleRate = 22050;
        const int channels = 2;
        var frames = sampleRate * durationSeconds;
        var dataBytes = frames * channels * sizeof(short);
        var wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + dataBytes);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), sampleRate * channels * sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), channels * sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), dataBytes);

        var offset = 44;
        for (var i = 0; i < frames; i++)
        {
            var sample = (short)(short.MaxValue * amplitude * Math.Sin(2 * Math.PI * 440.0 * i / sampleRate));
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(offset), sample);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(offset + 2), sample);
            offset += 4;
        }

        return wav;
    }

    private sealed class GatedMemoryStream(
        byte[] data,
        TaskCompletionSource enteredRead,
        ManualResetEventSlim allowRead,
        TaskCompletionSource? disposed = null) : MemoryStream(data, writable: false)
    {
        private int _gated;

        public override int Read(byte[] buffer, int offset, int count)
        {
            // Let BASS finish header probing (~4KB) and block during full loudness drain.
            if (Position >= 4096 && Interlocked.Exchange(ref _gated, 1) == 0)
            {
                enteredRead.TrySetResult();
                allowRead.Wait(TimeSpan.FromSeconds(10));
            }

            return base.Read(buffer, offset, count);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            disposed?.TrySetResult();
        }
    }

    public void Dispose()
    {
        SimpleAudioPlayer.CustomSourceOpener = null;
        SimpleAudioPlayer.Free();
        if (Bass.GetDeviceInfo(0, out var info) && info.IsInitialized)
        {
            Bass.CurrentDevice = 0;
            Bass.Free();
        }
    }
}
