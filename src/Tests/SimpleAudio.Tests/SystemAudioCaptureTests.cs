using System.Buffers.Binary;
using System.Net;
using KuGou.Net.Infrastructure;
using KuGou.Net.Protocol.Session;
using Microsoft.Extensions.Logging;
using SimpleAudio.Capture;
using Xunit;
using Xunit.Abstractions;

namespace SimpleAudio.Tests;

public sealed class SystemAudioCaptureTests(ITestOutputHelper output)
{
    [Fact]
    public void PcmResampler_Downsamples48kStereoFloat_To8kMonoS16Le_PreservingPassbandAndAttenuatingAliasing()
    {
        const int sourceRate = 48000;
        const int sourceChannels = 2;
        const double durationSeconds = 1.0;
        const int totalFrames = (int)(sourceRate * durationSeconds);

        // 1) 1000 Hz 通带正弦波：降采样到 8000 Hz 后应保留能量
        var passbandInput = GenerateStereoSine(sourceRate, totalFrames, 1000.0, 0.8f);
        var passbandResampler = new PcmResampler(sourceRate, sourceChannels);

        // 分块写入以验证流式状态在块边界无异常
        const int chunkFloats = 960 * sourceChannels;
        for (var offset = 0; offset < passbandInput.Length; offset += chunkFloats)
        {
            var count = Math.Min(chunkFloats, passbandInput.Length - offset);
            passbandResampler.WriteInterleavedFloat(passbandInput.AsSpan(offset, count));
        }

        var passbandPcm = passbandResampler.ToArray();
        Assert.InRange(passbandPcm.Length, AudioMatchPcmFormat.BytesPerSecond - 64, AudioMatchPcmFormat.BytesPerSecond + 64);
        Assert.True(passbandResampler.RmsAmplitude > 0.45f, $"期望 1kHz 通带信号 RMS > 0.45，实际为 {passbandResampler.RmsAmplitude:F4}");

        // 2) 10000 Hz 阻带正弦波（高于 8kHz 奈奎斯特频率 4kHz）：抗混叠滤波后应大幅衰减
        var stopbandInput = GenerateStereoSine(sourceRate, totalFrames, 10000.0, 0.8f);
        var stopbandResampler = new PcmResampler(sourceRate, sourceChannels);
        stopbandResampler.WriteInterleavedFloat(stopbandInput);

        Assert.True(
            stopbandResampler.RmsAmplitude < passbandResampler.RmsAmplitude * 0.1f,
            $"期望 10kHz 阻带信号大幅衰减（<10%），实际 stopband RMS={stopbandResampler.RmsAmplitude:F4}, passband RMS={passbandResampler.RmsAmplitude:F4}");
    }

    [Fact]
    public void PcmResampler_Converts44100StereoInt16Bytes_To8kMonoS16Le()
    {
        const int sourceRate = 44100;
        const int sourceChannels = 2;
        const int totalFrames = sourceRate / 2; // 0.5 秒

        var bytes = new byte[totalFrames * sourceChannels * sizeof(short)];
        for (var i = 0; i < totalFrames; i++)
        {
            var sample = (short)(Math.Sin(2.0 * Math.PI * 500.0 * i / sourceRate) * 20000);
            var offset = i * sourceChannels * sizeof(short);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(offset, 2), sample);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(offset + 2, 2), sample);
        }

        var resampler = new PcmResampler(sourceRate, sourceChannels);
        resampler.WriteInterleavedInt16Bytes(bytes);

        var expectedBytes = AudioMatchPcmFormat.BytesPerSecond / 2;
        var pcm = resampler.ToArray();
        Assert.InRange(pcm.Length, expectedBytes - 64, expectedBytes + 64);
        Assert.True(resampler.PeakAmplitude > 0.5f);
    }

    [Fact]
    public void SystemAudioCapture_DecodeFileToPcm_DecodesWavViaBassTo8kMonoS16Le()
    {
        var tempWav = Path.Combine(Path.GetTempPath(), $"simpleaudio-capture-test-{Guid.NewGuid():N}.wav");
        try
        {
            const int sampleRate = 44100;
            const int channels = 2;
            const int frames = sampleRate; // 1 秒
            var pcm16 = new byte[frames * channels * sizeof(short)];
            for (var i = 0; i < frames; i++)
            {
                var sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 16000);
                var offset = i * channels * sizeof(short);
                BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(offset, 2), sample);
                BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(offset + 2, 2), sample);
            }

            var header = BuildPcm16WavHeader(sampleRate, channels, pcm16.Length);
            using (var fs = File.Create(tempWav))
            {
                fs.Write(header);
                fs.Write(pcm16);
            }

            var result = SystemAudioCapture.DecodeFileToPcm(tempWav, maxDuration: TimeSpan.FromSeconds(1));

            Assert.Equal(AudioMatchPcmFormat.SampleRate, result.SampleRate);
            Assert.Equal(AudioMatchPcmFormat.Channels, result.Channels);
            Assert.Equal(AudioMatchPcmFormat.BitsPerSample, result.BitsPerSample);
            Assert.True(result.HasAudibleSignal);
            Assert.InRange(result.PcmData.Length, AudioMatchPcmFormat.BytesPerSecond - 64, AudioMatchPcmFormat.BytesPerSecond + 64);
        }
        finally
        {
            if (File.Exists(tempWav))
            {
                File.Delete(tempWav);
            }
        }
    }

    [Fact]
    public void SystemAudioCapture_GetCaptureDevices_EnumeratesAvailableDevices()
    {
        var capture = new SystemAudioCapture();
        var devices = capture.GetCaptureDevices();

        foreach (var device in devices)
        {
            output.WriteLine(
                $"[{device.BackendName}] id={device.DeviceId}, name={device.Name}, loopback={device.IsLoopback}, default={device.IsDefault}, enabled={device.IsEnabled}, driver={device.Driver}");
        }

        Assert.NotNull(devices);
    }

    /// <summary>
    /// 真实系统内录 + 转 8kHz 单声道 PCM + 酷狗听歌识曲端到端测试。
    /// 运行前请在系统内播放任意歌曲，然后执行：
    /// dotnet test src/Tests/SimpleAudio.Tests/SimpleAudio.Tests.csproj --filter "FullyQualifiedName~LiveSystemAudioLoopback_CaptureToPcm_AndMatchSong" --logger "console;verbosity=detailed"
    /// </summary>
    [Fact]
    [Trait("Category", "LiveAudioMatch")]
    public async Task LiveSystemAudioLoopback_CaptureToPcm_AndMatchSong()
    {
        // 默认在常规 `dotnet test` 中跳过，避免无外放/无网络时拖慢单测；显式设置环境变量或按名筛选时运行
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_LIVE_AUDIO_MATCH"), "1", StringComparison.Ordinal))
        {
            output.WriteLine("未设置 RUN_LIVE_AUDIO_MATCH=1，跳过实时系统内录识曲测试。");
            return;
        }

        var seconds = int.TryParse(Environment.GetEnvironmentVariable("KUGOU_CAPTURE_SECONDS"), out var parsed) && parsed > 0
            ? parsed
            : 8;

        var capture = new SystemAudioCapture();
        foreach (var dev in capture.GetCaptureDevices())
        {
            output.WriteLine($"发现采集设备: [{dev.BackendName}] id={dev.DeviceId} {dev.Name} (loopback={dev.IsLoopback}, enabled={dev.IsEnabled})");
        }

        output.WriteLine($"开始采集系统内录音频，时长 {seconds} 秒...");
        var captureResult = await capture.CaptureAsync(TimeSpan.FromSeconds(seconds));

        output.WriteLine(
            $"采集完成: backend={captureResult.BackendName}, device={captureResult.DeviceName}, " +
            $"source={captureResult.SourceSampleRate}Hz/{captureResult.SourceChannels}ch, " +
            $"target={captureResult.SampleRate}Hz/{captureResult.Channels}ch/{captureResult.BitsPerSample}bit, " +
            $"bytes={captureResult.PcmData.Length}, peak={captureResult.PeakAmplitude:F4}, rms={captureResult.RmsAmplitude:F4}");

        Assert.Equal(AudioMatchPcmFormat.SampleRate, captureResult.SampleRate);
        Assert.Equal(AudioMatchPcmFormat.Channels, captureResult.Channels);
        Assert.Equal(AudioMatchPcmFormat.BitsPerSample, captureResult.BitsPerSample);
        Assert.True(captureResult.PcmData.Length >= AudioMatchPcmFormat.BytesPerSecond * Math.Min(seconds, 3));

        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var composition = new KuGouComposition(
            new InMemorySessionPersistence(),
            new CookieContainer(),
            loggerFactory);

        var songClient = composition.Root.Song;
        var matchResponse = await songClient.GetAudioMatchAsync(captureResult.PcmData);

        Assert.NotNull(matchResponse);
        output.WriteLine($"识曲接口返回: status={matchResponse.Status}, errcode={matchResponse.ErrorCode}, pcm_second={matchResponse.PcmSecond}, count={matchResponse.Data.Count}");

        foreach (var item in matchResponse.Data.Take(5))
        {
            output.WriteLine(
                $"  命中候选: {item.SongName} - {item.SingerName} (songId={item.SongId}, hash128={item.Hash128}, offset={item.TimeOffset}ms, distance={item.Distance})");
        }

        if (captureResult.HasAudibleSignal)
        {
            Assert.Equal(1, matchResponse.Status);
        }
    }

    private static float[] GenerateStereoSine(int sampleRate, int frames, double frequencyHz, float amplitude)
    {
        var buffer = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var value = (float)(Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate) * amplitude);
            buffer[i * 2] = value;
            buffer[i * 2 + 1] = value;
        }

        return buffer;
    }

    private static byte[] BuildPcm16WavHeader(int sampleRate, int channels, int dataBytes)
    {
        var blockAlign = (ushort)(channels * sizeof(short));
        var byteRate = (uint)(sampleRate * blockAlign);
        var header = new byte[44];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)(dataBytes + 36));
        "WAVEfmt "u8.CopyTo(header.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32), blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34), 16);
        "data"u8.CopyTo(header.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), (uint)dataBytes);
        return header;
    }
}
