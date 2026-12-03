using ManagedBass;

namespace SimpleAudio.Capture;

/// <summary>
/// 统一的系统音频内录与 PCM 转换入口。
/// - Windows：基于 ManagedBass 进行 Loopback 内录；Linux 优先通过 parec 采集 PulseAudio / PipeWire Monitor；
/// - macOS 14.2+：系统内录优先走 CoreAudio Process Tap，常规输入或指定 BASS 设备走 ManagedBass。
/// </summary>
public sealed class SystemAudioCapture
{
    private readonly BassAudioCaptureBackend _bassBackend = new();
    private readonly LinuxPulseAudioCaptureBackend _linuxBackend = new();

    public IReadOnlyList<AudioCaptureDevice> GetCaptureDevices()
    {
        var list = new List<AudioCaptureDevice>();
        list.AddRange(_linuxBackend.GetDevices());
        if (OperatingSystem.IsMacOS() && MacOsCoreAudioTapCaptureBackend.IsSupported)
        {
            var tapBackend = new MacOsCoreAudioTapCaptureBackend();
            list.AddRange(tapBackend.GetDevices());
        }

        list.AddRange(_bassBackend.GetDevices());
        return list;
    }

    public Task<AudioCaptureResult> CaptureAsync(
        TimeSpan duration,
        AudioCaptureOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new AudioCaptureOptions();

        if (_linuxBackend.IsSupported && options.PreferLoopback &&
            (options.PreferredDeviceId is null ||
             options.PreferredDeviceId == LinuxPulseAudioCaptureBackend.SystemMonitorDeviceId))
        {
            return _linuxBackend.CaptureAsync(duration, options, cancellationToken);
        }

        if (OperatingSystem.IsMacOS() &&
            MacOsCoreAudioTapCaptureBackend.IsSupported &&
            options.PreferLoopback &&
            (options.PreferredDeviceId is null ||
             options.PreferredDeviceId == MacOsCoreAudioTapCaptureBackend.SystemTapDeviceId))
        {
            var tapBackend = new MacOsCoreAudioTapCaptureBackend();
            return tapBackend.CaptureAsync(duration, options, cancellationToken);
        }

        return _bassBackend.CaptureAsync(duration, options, cancellationToken);
    }

    /// <summary>
    /// 使用 BASS 解码器直接将音频文件（MP3/FLAC/WAV/OGG 等）解码并重采样为识曲所需的 8000 Hz / 单声道 / 16-bit PCM。
    /// </summary>
    public static AudioCaptureResult DecodeFileToPcm(
        string filePath,
        TimeSpan? startOffset = null,
        TimeSpan? maxDuration = null,
        int targetSampleRate = AudioMatchPcmFormat.SampleRate,
        int targetChannels = AudioMatchPcmFormat.Channels)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new FileNotFoundException("待解码音频文件不存在。", filePath);
        }

        // 确保 BASS 已在 NoSound 或默认输出设备上初始化以支持解码流
        if (!Bass.GetInfo(out _))
        {
            _ = Bass.Init(0);
        }

        var stream = Bass.CreateStream(filePath, 0, 0, BassFlags.Decode | BassFlags.Float);
        if (stream == 0)
        {
            throw new InvalidOperationException($"BASS 无法解码文件 {filePath}，错误码：{Bass.LastError}");
        }

        try
        {
            if (!Bass.ChannelGetInfo(stream, out var info))
            {
                throw new InvalidOperationException($"无法读取解码流信息，错误码：{Bass.LastError}");
            }

            if (startOffset is TimeSpan offset && offset > TimeSpan.Zero)
            {
                var offsetBytes = Bass.ChannelSeconds2Bytes(stream, offset.TotalSeconds);
                if (offsetBytes > 0)
                {
                    _ = Bass.ChannelSetPosition(stream, offsetBytes);
                }
            }

            var resampler = new PcmResampler(
                info.Frequency,
                info.Channels,
                targetSampleRate,
                targetChannels);

            var maxOutputBytes = maxDuration is TimeSpan limit && limit > TimeSpan.Zero
                ? (int)Math.Ceiling(limit.TotalSeconds * targetSampleRate * targetChannels * sizeof(short))
                : (int?)null;

            var floatBuffer = new float[4096 * Math.Max(info.Channels, 1)];
            var byteBufferSize = floatBuffer.Length * sizeof(float);

            while (true)
            {
                var readBytes = Bass.ChannelGetData(stream, floatBuffer, byteBufferSize);
                if (readBytes <= 0)
                {
                    break;
                }

                var floatCount = readBytes / sizeof(float);
                resampler.WriteInterleavedFloat(floatBuffer.AsSpan(0, floatCount));

                if (maxOutputBytes is int cap && resampler.OutputByteCount >= cap)
                {
                    break;
                }
            }

            var pcmBytes = resampler.ToArray(maxOutputBytes);
            var actualDuration = TimeSpan.FromSeconds(
                (double)pcmBytes.Length / (targetSampleRate * targetChannels * sizeof(short)));

            return new AudioCaptureResult(
                pcmBytes,
                targetSampleRate,
                targetChannels,
                AudioMatchPcmFormat.BitsPerSample,
                actualDuration,
                resampler.PeakAmplitude,
                resampler.RmsAmplitude,
                info.Frequency,
                info.Channels,
                "BASS-Decode",
                Path.GetFileName(filePath));
        }
        finally
        {
            Bass.StreamFree(stream);
        }
    }
}
