using System.Numerics;
using ManagedBass;
using ManagedBass.DirectX8;
using ManagedBass.Fx;

namespace SimpleAudio;

public partial class SimpleAudioPlayer
{
    private const int RealtimeSpectrumBandCount = 28;
    private const float OutputLimiterSlope = 64f;
    // BASS 按 priority 降序执行 FX/DSP（数值越小越晚执行），固定最低优先级确保限幅器始终处于链路末端，无需反复拆装。
    private const int OutputLimiterDspPriority = -1000;

    /// <summary>
    ///     原子应用完整音频处理配置：避免连续调用多个 setter 反复拆装 BASS DSP 与重复重算音量。
    /// </summary>
    public void ApplyProcessingProfile(
        AudioProcessingProfile profile,
        float normalizationGain = 1.0f,
        bool resetTransition = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var normalized = profile.Normalize();
        var clampedNorm = Math.Clamp(
            normalizationGain,
            TrackVolumeNormalizer.MinNormalizationGain,
            TrackVolumeNormalizer.MaxNormalizationGain);

        var channelModeChanged = _state.ChannelMode != normalized.ChannelMode;
        lock (_state.EffectsGate)
        {
            CurrentEq = normalized.CopyEqGains();
            SurroundEnabled = normalized.SurroundEnabled;
            StereoWidth = normalized.StereoWidth;
            ReverbAmount = normalized.ReverbAmount;
            ReverbTimeMs = normalized.ReverbTimeMs;
            ChorusMix = normalized.ChorusMix;
            EchoMix = normalized.EchoMix;
            PlaybackSpeed = normalized.PlaybackSpeed;
            UserVolume = normalized.Volume;
            VolumeNormalizationGain = clampedNorm;
            _state.ChannelMode = normalized.ChannelMode;

            if (resetTransition)
            {
                TransitionGain = 1f;
                TransitionToneDepth = 0f;
            }
        }

        if (channelModeChanged && TryReloadCurrentSourceForChannelAdaptation())
        {
            return;
        }

        ApplyEQ();
        ApplySpatialEffects();
        if (resetTransition)
        {
            ApplyTransitionTone();
        }

        ApplyPlaybackSpeed();
        UpdateActualVolume();
    }

    public void SetEQ(float[]? gains)
    {
        if (gains == null || gains.Length != 10)
        {
            return;
        }

        CurrentEq = gains.ToArray();
        ApplyEQ();
        UpdateActualVolume();
    }

    public void SetSurround(bool enable)
    {
        SurroundEnabled = enable;
        if (enable)
        {
            StereoWidth = LiveHouseStereoWidth;
            ReverbAmount = LiveHouseReverbAmount;
            ReverbTimeMs = LiveHouseReverbTimeMs;
            ChorusMix = LiveHouseChorusMix;
            EchoMix = LiveHouseEchoMix;
        }
        else
        {
            StereoWidth = 0f;
            ReverbAmount = 0f;
            ChorusMix = 0f;
            EchoMix = 0f;
        }

        ApplySpatialEffects();
        UpdateActualVolume();
    }

    public void SetStereoWidth(float width)
    {
        StereoWidth = Math.Clamp(width, 0f, 1f);
        SurroundEnabled = HasAnySpatialEffectEnabled();
        ApplySpatialEffects();
        UpdateActualVolume();
    }

    public void SetReverbAmount(float amount)
    {
        ReverbAmount = Math.Clamp(amount, 0f, 1f);
        SurroundEnabled = HasAnySpatialEffectEnabled();
        ApplySpatialEffects();
        UpdateActualVolume();
    }

    public void SetReverbTime(float milliseconds)
    {
        ReverbTimeMs = Math.Clamp(milliseconds, 100f, 3000f);
        SurroundEnabled = HasAnySpatialEffectEnabled();
        ApplySpatialEffects();
    }

    public void SetChorusMix(float mix)
    {
        ChorusMix = Math.Clamp(mix, 0f, 1f);
        SurroundEnabled = HasAnySpatialEffectEnabled();
        ApplySpatialEffects();
        UpdateActualVolume();
    }

    public void SetEchoMix(float mix)
    {
        EchoMix = Math.Clamp(mix, 0f, 1f);
        SurroundEnabled = HasAnySpatialEffectEnabled();
        ApplySpatialEffects();
        UpdateActualVolume();
    }

    public void SetTransitionGain(float gain)
    {
        TransitionGain = Math.Clamp(gain, 0f, 1.25f);
        UpdateActualVolume();
    }

    public void SetTransitionTone(float depth)
    {
        TransitionToneDepth = Math.Clamp(depth, 0f, 1f);
        ApplyTransitionTone();
        UpdateActualVolume();
    }

    public AudioAnalysisSnapshot GetRealtimeAnalysisSnapshot()
    {
        var playback = _state.Playback;
        if (playback == null)
        {
            return AudioAnalysisSnapshot.Empty;
        }

        var stream = playback.Channel;
        var fft = _state.RealtimeFftBuffer;
        const int fftFlags = (int)(DataFlags.FFT2048 | DataFlags.FFTNoWindow | DataFlags.FFTRemoveDC);
        var fftRead = playback.AsioOutput != null && OperatingSystem.IsWindows()
            ? AsioOutput.GetData(stream, fft, fftFlags)
            : Bass.ChannelGetData(stream, fft, fftFlags);
        if (fftRead < 0)
        {
            return AudioAnalysisSnapshot.Empty with
            {
                PositionSeconds = GetPosition().TotalSeconds,
                DurationSeconds = GetDuration().TotalSeconds
            };
        }

        var channelInfo = Bass.ChannelGetInfo(stream);
        var sampleRate = channelInfo.Frequency > 0 ? channelInfo.Frequency : 44100;
        var totalEnergy = 0d;
        var highEnergy = 0d;
        var weightedFrequency = 0d;
        const int dcOffset = 1;
        for (var i = dcOffset; i < fft.Length; i++)
        {
            var value = Math.Max(0f, fft[i]);
            var energy = (double)value * value;
            totalEnergy += energy;
            var freq = i * sampleRate / 2048.0;
            weightedFrequency += freq * energy;
            if (freq >= 3200)
            {
                highEnergy += energy;
            }
        }

        var rms = totalEnergy > 0 ? Math.Sqrt(totalEnergy / Math.Max(1, fft.Length - dcOffset)) : 0d;
        var brightness = totalEnergy > 0 ? highEnergy / totalEnergy : 0d;
        var spectralCentroid = totalEnergy > 0 ? weightedFrequency / totalEnergy : 0d;
        var spectrumBands = _state.RealtimeSpectrumBands;
        _state.SpectrumAnalyzer.Update(fft, sampleRate, spectrumBands);
        return new AudioAnalysisSnapshot
        {
            PositionSeconds = GetPosition().TotalSeconds,
            DurationSeconds = GetDuration().TotalSeconds,
            Rms = rms,
            Brightness = brightness,
            SpectralCentroid = spectralCentroid,
            SpectrumBands = spectrumBands
        };
    }

    internal sealed class SpectrumBandAnalyzer
    {
        private readonly (int Start, int End)[] _ranges = new (int, int)[RealtimeSpectrumBandCount];
        private int _sampleRate;
        private int _fftLength;

        private void PrepareRanges(int sampleRate, int fftLength)
        {
            const double minFreq = 42;
            var freqScale = Math.Min(16000d, sampleRate / 2d) / minFreq;
            var startFreq = minFreq;
            for (var i = 0; i < _ranges.Length; i++)
            {
                var endFreq = minFreq * Math.Pow(freqScale, (i + 1d) / _ranges.Length);
                // Skip DC. Adjacent bands can share a bin due to floor/ceiling.
                var start = Math.Clamp((int)Math.Floor(startFreq * 2048d / sampleRate), 1, fftLength - 1);
                var end = Math.Clamp((int)Math.Ceiling(endFreq * 2048d / sampleRate), start + 1, fftLength);
                _ranges[i] = (start, end);
                startFreq = endFreq;
            }

            _sampleRate = sampleRate;
            _fftLength = fftLength;
        }

        public void Update(float[] fft, int sampleRate, float[] bands)
        {
            if (fft.Length <= 2 || sampleRate <= 84)
            {
                Array.Clear(bands);
                return;
            }

            if (_sampleRate != sampleRate || _fftLength != fft.Length)
                PrepareRanges(sampleRate, fft.Length);

            for (var bandIndex = 0; bandIndex < bands.Length; bandIndex++)
            {
                var (startIndex, endIndex) = _ranges[bandIndex];
                var peak = 0f;
                var sum = 0f;
                var count = 0;
                for (var i = startIndex; i < endIndex; i++)
                {
                    var value = Math.Max(0f, fft[i]);
                    peak = Math.Max(peak, value);
                    sum += value;
                    count++;
                }

                var average = count > 0 ? sum / count : 0f;
                var magnitude = Math.Max(peak * 0.72f, average);
                var normalized = (float)(Math.Log10(1 + magnitude * 220f) / 2.08d);
                bands[bandIndex] = Math.Clamp(normalized, 0f, 1f);
            }
        }
    }

    private void ApplyEQ()
    {
        lock (_state.EffectsGate)
        {
            var stream = Stream;
            if (stream == 0)
            {
                return;
            }

            if (PeakEqHandle == 0)
            {
                PeakEqHandle = Bass.ChannelSetFX(stream, EffectType.PeakEQ, 0);
            }

            if (PeakEqHandle != 0)
            {
                for (var i = 0; i < 10; i++)
                {
                    var eq = new PeakEQParameters
                    {
                        lBand = i,
                        fCenter = EQFreqs[i],
                        fGain = CurrentEq[i],
                        fBandwidth = 1f,
                        fQ = 0f
                    };
                    Bass.FXSetParameters(PeakEqHandle, eq);
                }
            }

            EnsureOutputLimiterAttachedLocked(stream);
        }
    }

    private void ApplySpatialEffects()
    {
        lock (_state.EffectsGate)
        {
            var stream = Stream;
            if (stream == 0)
            {
                return;
            }

            Bass.ChannelGetInfo(stream, out var info);
            var hasStereoWidth = StereoWidth > 0.001f && info.Channels == 2;
            var hasReverb = ReverbAmount > 0.001f && info.Channels <= 2;
            var hasChorus = ChorusMix > 0.001f && info.Channels == 2;
            var hasEcho = EchoMix > 0.001f;

            if (hasStereoWidth)
            {
                if (StereoDspHandle == 0)
                {
                    StereoDspHandle = Bass.ChannelSetDSP(stream, _stereoDspProc, IntPtr.Zero);
                }
            }
            else if (StereoDspHandle != 0)
            {
                Bass.ChannelRemoveDSP(stream, StereoDspHandle);
                StereoDspHandle = 0;
            }

            if (hasReverb)
            {
                if (ReverbHandle == 0)
                {
                    ReverbHandle = Bass.ChannelSetFX(stream, EffectType.DXReverb, 1);
                }
            }
            else if (ReverbHandle != 0)
            {
                Bass.ChannelRemoveFX(stream, ReverbHandle);
                ReverbHandle = 0;
            }

            if (ReverbHandle != 0)
            {
                var reverb = new DXReverbParameters
                {
                    // Let the room be obvious: the direct PA stays present under a long, lively tail.
                    fInGain = -0.8f,
                    fReverbMix = Math.Clamp(-22f + ReverbAmount * 34f, -22f, -2f),
                    fReverbTime = ReverbTimeMs,
                    fHighFreqRTRatio = 0.38f + ReverbAmount * 0.42f
                };
                Bass.FXSetParameters(ReverbHandle, reverb);
            }

            if (hasChorus)
            {
                if (ChorusHandle == 0)
                {
                    ChorusHandle = Bass.ChannelSetFX(stream, EffectType.DXChorus, 2);
                }
            }
            else if (ChorusHandle != 0)
            {
                Bass.ChannelRemoveFX(stream, ChorusHandle);
                ChorusHandle = 0;
            }

            if (ChorusHandle != 0)
            {
                var chorus = new DXChorusParameters
                {
                    // Very light decorrelation: enough to open the room without a synthetic swirl.
                    fDelay = 12f + ChorusMix * 5f,
                    fDepth = 2f + ChorusMix * 8f,
                    fFeedback = -2f + ChorusMix * 4f,
                    fFrequency = 0.12f + ChorusMix * 0.18f,
                    lWaveform = DXWaveform.Sine,
                    fWetDryMix = ChorusMix * 18f,
                    lPhase = DXPhase.Positive180
                };
                Bass.FXSetParameters(ChorusHandle, chorus);
            }

            if (hasEcho)
            {
                if (EchoHandle == 0)
                {
                    EchoHandle = Bass.ChannelSetFX(stream, EffectType.Echo, 3);
                }
            }
            else if (EchoHandle != 0)
            {
                Bass.ChannelRemoveFX(stream, EchoHandle);
                EchoHandle = 0;
            }

            if (EchoHandle != 0)
            {
                Bass.FXSetParameters(EchoHandle, new EchoParameters
                {
                    // An audible, cross-channel delayed reflection recreates the rear-wall bounce.
                    fDryMix = Math.Clamp(1f - EchoMix * 0.12f, 0.82f, 1f),
                    fWetMix = EchoMix * 0.36f,
                    fFeedback = 0.12f + EchoMix * 0.55f,
                    fDelay = 0.10f + EchoMix * 0.30f,
                    bStereo = info.Channels == 2 ? 1 : 0
                });
            }

            EnsureOutputLimiterAttachedLocked(stream);
        }
    }

    private void ApplyTransitionTone()
    {
        lock (_state.EffectsGate)
        {
            var stream = Stream;
            if (stream == 0)
            {
                return;
            }

            if (TransitionToneDepth <= 0.001f)
            {
                if (HighShelfHandle != 0)
                {
                    Bass.ChannelRemoveFX(stream, HighShelfHandle);
                    HighShelfHandle = 0;
                }

                if (LowPassHandle != 0)
                {
                    Bass.ChannelRemoveFX(stream, LowPassHandle);
                    LowPassHandle = 0;
                }

                return;
            }

            if (HighShelfHandle == 0)
            {
                HighShelfHandle = Bass.ChannelSetFX(stream, EffectType.BQF, 10);
            }

            if (HighShelfHandle != 0)
            {
                Bass.FXSetParameters(HighShelfHandle, new BQFParameters
                {
                    lFilter = BQFType.HighShelf,
                    fCenter = DefaultHighShelfCenterHz,
                    fGain = -24f * TransitionToneDepth,
                    fS = 0.82f
                });
            }

            if (LowPassHandle == 0)
            {
                LowPassHandle = Bass.ChannelSetFX(stream, EffectType.BQF, 11);
            }

            if (LowPassHandle != 0)
            {
                Bass.FXSetParameters(LowPassHandle, new BQFParameters
                {
                    lFilter = BQFType.LowPass,
                    fCenter = Math.Clamp(DefaultLowPassCutoffHz - TransitionToneDepth * 17200f, 800f, DefaultLowPassCutoffHz),
                    fQ = 0.65f + TransitionToneDepth * 1.35f
                });
            }
        }
    }

    private bool HasAnySpatialEffectEnabled()
    {
        return StereoWidth > 0.001f || ReverbAmount > 0.001f || ChorusMix > 0.001f || EchoMix > 0.001f;
    }

    private unsafe void StereoEnhancerDSP(int handle, int channel, IntPtr buffer, int length, IntPtr user)
    {
        if (length <= 0 || buffer == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var floatCount = length / sizeof(float);
            if (floatCount < 2)
            {
                return;
            }

            ProcessStereoEnhancerSamples(new Span<float>((void*)buffer, floatCount), StereoWidth);
        }
        catch
        {
            // 禁止托管异常逃逸至原生 BASS 音频线程。
        }
    }

    internal static void ProcessStereoEnhancerSamples(Span<float> samples, float stereoWidth)
    {
        var sideGain = 1f + stereoWidth * 0.65f;
        var normalization = 1f / MathF.Sqrt((1f + sideGain * sideGain) * 0.5f);
        for (var i = 0; i < samples.Length - 1; i += 2)
        {
            var l = samples[i];
            var r = samples[i + 1];
            var mid = (l + r) * 0.5f;
            var side = (l - r) * 0.5f * sideGain;
            var widenedLeft = (mid + side) * normalization;
            var widenedRight = (mid - side) * normalization;
            samples[i] = ApplyLiveHouseSaturation(widenedLeft);
            samples[i + 1] = ApplyLiveHouseSaturation(widenedRight);
        }
    }

    private static float ApplyLiveHouseSaturation(float sample)
    {
        return sample * (1f + LiveHouseSaturation) /
               (1f + LiveHouseSaturation * MathF.Abs(sample));
    }

    private void EnsureOutputLimiterAttachedLocked(int stream)
    {
        if (stream == 0 || LimiterDspHandle != 0)
        {
            return;
        }

        LimiterDspHandle = Bass.ChannelSetDSP(stream, _outputLimiterProc, IntPtr.Zero, OutputLimiterDspPriority);
        if (LimiterDspHandle == 0)
        {
            Console.WriteLine($"[BASS ChannelSetDSP Error] output limiter attach failed, error={Bass.LastError}");
        }
    }

    private unsafe void OutputLimiterDSP(int handle, int channel, IntPtr buffer, int length, IntPtr user)
    {
        if (length <= 0 || buffer == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var floatCount = length / sizeof(float);
            if (floatCount <= 0)
            {
                return;
            }

            ProcessOutputLimiterSamples(new Span<float>((void*)buffer, floatCount));
        }
        catch
        {
            // 禁止托管异常逃逸至原生 BASS 音频线程。
        }
    }

    internal static void ProcessOutputLimiterSamples(Span<float> samples)
    {
        // Most blocks are already within full scale. Avoid writing those samples back.
        var i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            for (; i <= samples.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                var block = new Vector<float>(samples.Slice(i, Vector<float>.Count));
                if (Vector.LessThanOrEqualAll(Vector.Abs(block), Vector<float>.One))
                    continue;

                for (var j = i; j < i + Vector<float>.Count; j++)
                    samples[j] = ApplyOutputLimiter(samples[j]);
            }
        }

        for (; i < samples.Length; i++)
            samples[i] = ApplyOutputLimiter(samples[i]);
    }

    private static float ApplyOutputLimiter(float sample)
    {
        // Softly pull samples past full scale (EQ/spatial stacking) back to ~1.0 (asymptote ~1.016);
        // below full scale it passes through untouched, the small overshoot is absorbed by the DAC clamp.
        if (MathF.Abs(sample) <= 1f)
        {
            return sample;
        }

        return sample * (1f + OutputLimiterSlope) /
               (1f + OutputLimiterSlope * MathF.Abs(sample));
    }
}
