using System.Buffers;
using System.Buffers.Binary;

namespace SimpleAudio.Capture;

/// <summary>
/// 流式 PCM 混音与重采样器：将任意采样率/声道数的 Float32 或 Int16 音频
/// 转换为目标采样率、目标声道（默认 8000 Hz / 单声道）的 16-bit 小端 PCM（pcm_s16le）。
/// 下采样前会自动启用 4 阶 Butterworth 低通抗混叠滤波器，避免高频折叠影响识曲准确率。
/// </summary>
public sealed class PcmResampler
{
    private readonly int _sourceSampleRate;
    private readonly int _sourceChannels;
    private readonly int _targetSampleRate;
    private readonly int _targetChannels;
    private readonly double _step;

    private readonly bool _useLowPass;
    private readonly BiquadLowPass[] _filterStage1;
    private readonly BiquadLowPass[] _filterStage2;

    private readonly float[] _previousFrame;
    private bool _hasPreviousFrame;
    private double _sourcePosition;

    private readonly ArrayBufferWriter<byte> _output = new();
    private double _sumSquares;
    private long _outputSampleCount;
    private float _peakAmplitude;

    public PcmResampler(
        int sourceSampleRate,
        int sourceChannels,
        int targetSampleRate = AudioMatchPcmFormat.SampleRate,
        int targetChannels = AudioMatchPcmFormat.Channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceChannels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetChannels);

        _sourceSampleRate = sourceSampleRate;
        _sourceChannels = sourceChannels;
        _targetSampleRate = targetSampleRate;
        _targetChannels = targetChannels;
        _step = (double)sourceSampleRate / targetSampleRate;
        _previousFrame = new float[targetChannels];

        // 下采样时施加截止频率为 0.45 * targetSampleRate 的 4 阶低通滤波，抑制奈奎斯特频率以上混叠
        _useLowPass = targetSampleRate < sourceSampleRate;
        _filterStage1 = new BiquadLowPass[targetChannels];
        _filterStage2 = new BiquadLowPass[targetChannels];
        if (_useLowPass)
        {
            var cutoffHz = Math.Min(targetSampleRate * 0.45, sourceSampleRate * 0.45);
            for (var ch = 0; ch < targetChannels; ch++)
            {
                _filterStage1[ch] = BiquadLowPass.Create(sourceSampleRate, cutoffHz, 0.54119610);
                _filterStage2[ch] = BiquadLowPass.Create(sourceSampleRate, cutoffHz, 1.30656296);
            }
        }
    }

    public int TargetSampleRate => _targetSampleRate;
    public int TargetChannels => _targetChannels;
    public long OutputByteCount => _output.WrittenCount;
    public float PeakAmplitude => _peakAmplitude;
    public float RmsAmplitude => _outputSampleCount > 0
        ? (float)Math.Sqrt(_sumSquares / _outputSampleCount)
        : 0f;

    /// <summary>
    /// 写入交错排列（interleaved）的 32-bit 浮点样本。
    /// </summary>
    public void WriteInterleavedFloat(ReadOnlySpan<float> samples)
    {
        var frameCount = samples.Length / _sourceChannels;
        if (frameCount <= 0)
        {
            return;
        }

        Span<float> frame = stackalloc float[_targetChannels];
        for (var i = 0; i < frameCount; i++)
        {
            var baseOffset = i * _sourceChannels;
            MixToTargetChannels(samples.Slice(baseOffset, _sourceChannels), frame);
            PushSourceFrame(frame);
        }
    }

    /// <summary>
    /// 写入交错排列（interleaved）的 16-bit 有符号小端整数字节流。
    /// </summary>
    public void WriteInterleavedInt16Bytes(ReadOnlySpan<byte> bytes)
    {
        var sampleCount = bytes.Length / sizeof(short);
        var frameCount = sampleCount / _sourceChannels;
        if (frameCount <= 0)
        {
            return;
        }

        Span<float> sourceFrame = stackalloc float[_sourceChannels];
        Span<float> targetFrame = stackalloc float[_targetChannels];
        for (var i = 0; i < frameCount; i++)
        {
            var byteOffset = i * _sourceChannels * sizeof(short);
            for (var ch = 0; ch < _sourceChannels; ch++)
            {
                var value = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(byteOffset + ch * sizeof(short), sizeof(short)));
                sourceFrame[ch] = value / 32768f;
            }

            MixToTargetChannels(sourceFrame, targetFrame);
            PushSourceFrame(targetFrame);
        }
    }

    /// <summary>
    /// 写入按声道分平面（non-interleaved / planar）排列的 32-bit 浮点样本。
    /// </summary>
    public unsafe void WritePlanarFloat(float** channelPointers, int channelCount, int frameCount)
    {
        if (channelPointers == null || channelCount <= 0 || frameCount <= 0)
        {
            return;
        }

        var effectiveChannels = Math.Min(channelCount, _sourceChannels);
        Span<float> sourceFrame = stackalloc float[effectiveChannels];
        Span<float> targetFrame = stackalloc float[_targetChannels];

        for (var i = 0; i < frameCount; i++)
        {
            for (var ch = 0; ch < effectiveChannels; ch++)
            {
                sourceFrame[ch] = channelPointers[ch] != null ? channelPointers[ch][i] : 0f;
            }

            MixToTargetChannels(sourceFrame, targetFrame);
            PushSourceFrame(targetFrame);
        }
    }

    /// <summary>
    /// 追加指定字节数的静音（0 填充），确保输出达到目标时长。
    /// </summary>
    public void PadSilenceToByteCount(int targetByteCount)
    {
        var alignedTarget = targetByteCount - (targetByteCount % (_targetChannels * sizeof(short)));
        var missing = alignedTarget - _output.WrittenCount;
        if (missing <= 0)
        {
            return;
        }

        var span = _output.GetSpan(missing);
        span[..missing].Clear();
        _output.Advance(missing);
        _outputSampleCount += missing / sizeof(short);
    }

    /// <summary>
    /// 导出累积的 16-bit 小端 PCM 字节数组，可选截断到最大字节数。
    /// </summary>
    public byte[] ToArray(int? maxBytes = null)
    {
        var written = _output.WrittenSpan;
        if (maxBytes is int limit && limit > 0 && written.Length > limit)
        {
            var aligned = limit - (limit % (_targetChannels * sizeof(short)));
            return written[..aligned].ToArray();
        }

        return written.ToArray();
    }

    private void MixToTargetChannels(ReadOnlySpan<float> sourceFrame, Span<float> targetFrame)
    {
        if (_targetChannels == 1)
        {
            var sum = 0f;
            for (var ch = 0; ch < sourceFrame.Length; ch++)
            {
                sum += sourceFrame[ch];
            }

            targetFrame[0] = sum / sourceFrame.Length;
            return;
        }

        for (var ch = 0; ch < _targetChannels; ch++)
        {
            targetFrame[ch] = ch < sourceFrame.Length ? sourceFrame[ch] : sourceFrame[0];
        }
    }

    private void PushSourceFrame(Span<float> frame)
    {
        if (_useLowPass)
        {
            for (var ch = 0; ch < _targetChannels; ch++)
            {
                var filtered = _filterStage1[ch].Process(frame[ch]);
                frame[ch] = _filterStage2[ch].Process(filtered);
            }
        }

        if (!_hasPreviousFrame)
        {
            frame.CopyTo(_previousFrame);
            _hasPreviousFrame = true;
            WriteOutputFrame(frame);
            _sourcePosition = _step;
            return;
        }

        // _previousFrame 对应位置 0，当前 frame 对应位置 1
        Span<float> interpolated = stackalloc float[_targetChannels];
        while (_sourcePosition <= 1.0)
        {
            var frac = (float)_sourcePosition;
            for (var ch = 0; ch < _targetChannels; ch++)
            {
                interpolated[ch] = _previousFrame[ch] + (frame[ch] - _previousFrame[ch]) * frac;
            }

            WriteOutputFrame(interpolated);
            _sourcePosition += _step;
        }

        _sourcePosition -= 1.0;
        frame.CopyTo(_previousFrame);
    }

    private void WriteOutputFrame(ReadOnlySpan<float> frame)
    {
        var dest = _output.GetSpan(frame.Length * sizeof(short));
        for (var ch = 0; ch < frame.Length; ch++)
        {
            var clamped = Math.Clamp(frame[ch], -1f, 1f);
            var abs = MathF.Abs(clamped);
            if (abs > _peakAmplitude)
            {
                _peakAmplitude = abs;
            }

            _sumSquares += (double)clamped * clamped;
            _outputSampleCount++;

            var pcm16 = clamped >= 1f
                ? short.MaxValue
                : clamped <= -1f
                    ? short.MinValue
                    : (short)MathF.Round(clamped * 32767f);

            BinaryPrimitives.WriteInt16LittleEndian(dest.Slice(ch * sizeof(short), sizeof(short)), pcm16);
        }

        _output.Advance(frame.Length * sizeof(short));
    }

    private struct BiquadLowPass
    {
        private double _b0, _b1, _b2, _a1, _a2;
        private double _z1, _z2;

        public static BiquadLowPass Create(double sampleRate, double cutoffHz, double q)
        {
            var w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
            var cosW0 = Math.Cos(w0);
            var sinW0 = Math.Sin(w0);
            var alpha = sinW0 / (2.0 * q);

            var b0 = (1.0 - cosW0) * 0.5;
            var b1 = 1.0 - cosW0;
            var b2 = (1.0 - cosW0) * 0.5;
            var a0 = 1.0 + alpha;
            var a1 = -2.0 * cosW0;
            var a2 = 1.0 - alpha;

            return new BiquadLowPass
            {
                _b0 = b0 / a0,
                _b1 = b1 / a0,
                _b2 = b2 / a0,
                _a1 = a1 / a0,
                _a2 = a2 / a0
            };
        }

        public float Process(float input)
        {
            var output = _b0 * input + _z1;
            _z1 = _b1 * input - _a1 * output + _z2;
            _z2 = _b2 * input - _a2 * output;
            return (float)output;
        }
    }
}
