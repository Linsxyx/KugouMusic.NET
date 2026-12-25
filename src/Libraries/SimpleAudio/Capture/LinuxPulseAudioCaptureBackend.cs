using System.ComponentModel;
using System.Diagnostics;

namespace SimpleAudio.Capture;

/// <summary>
/// 使用 parec 采集 PulseAudio 或 PipeWire Pulse 服务的默认输出 Monitor。
/// 不改变系统默认输入，也不依赖 BASS/ALSA 能否枚举 Monitor。
/// </summary>
public sealed class LinuxPulseAudioCaptureBackend : IAudioCaptureBackend
{
    public const string BackendIdentifier = "PulseAudio-Monitor";
    public const int SystemMonitorDeviceId = -200;
    private const int SourceSampleRate = 48000;
    private const int SourceChannels = 2;
    private const int SourceFrameBytes = SourceChannels * sizeof(short);
    private readonly string? _recorderPath;

    public LinuxPulseAudioCaptureBackend() : this(FindRecorder()) { }

    internal LinuxPulseAudioCaptureBackend(string? recorderPath) => _recorderPath = recorderPath;

    public string Name => BackendIdentifier;
    public bool IsSupported => OperatingSystem.IsLinux() && _recorderPath is not null;

    public IReadOnlyList<AudioCaptureDevice> GetDevices() => IsSupported
        ? [new(SystemMonitorDeviceId, "系统默认输出 Monitor (PulseAudio / PipeWire)",
            "@DEFAULT_MONITOR@", true, true, true, BackendIdentifier)]
        : [];

    public async Task<AudioCaptureResult> CaptureAsync(
        TimeSpan duration,
        AudioCaptureOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration), "采集时长必须大于 0。");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.TargetSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.TargetChannels);
        if (!IsSupported)
            throw new PlatformNotSupportedException("Linux 系统内录需要 parec（Arch Linux：安装 libpulse）。");
        if (options.PreferredDeviceId is int id && id != SystemMonitorDeviceId)
            throw new ArgumentException("该后端仅支持默认输出 Monitor。", nameof(options));
        cancellationToken.ThrowIfCancellationRequested();

        var targetFrameBytes = checked(options.TargetChannels * sizeof(short));
        var targetFrames = Math.Max(1, checked((int)Math.Ceiling(duration.TotalSeconds * options.TargetSampleRate)));
        var targetBytes = checked(targetFrames * targetFrameBytes);
        var resampler = new PcmResampler(SourceSampleRate, SourceChannels,
            options.TargetSampleRate, options.TargetChannels);
        var startInfo = new ProcessStartInfo(_recorderPath!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "--device=@DEFAULT_MONITOR@", "--raw", "--format=s16le",
                     "--rate=48000", "--channels=2", "--latency-msec=50",
                     "--client-name=SimpleAudio", "--stream-name=AudioMatch" })
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("无法启动 parec，请检查 libpulse 是否已安装。", ex);
        }

        // 同时排空 stderr，防止子进程因错误管道写满而阻塞；退出清理阶段仍需读完，不随 cancellationToken 取消。
        var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(duration + TimeSpan.FromSeconds(3));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var buffer = new byte[4096 + SourceFrameBytes];
            var remaining = 0;
            try
            {
                while (resampler.OutputByteCount < targetBytes)
                {
                    var read = await process.StandardOutput.BaseStream.ReadAsync(
                        buffer.AsMemory(remaining, 4096), linked.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                        var error = await errorTask.ConfigureAwait(false);
                        throw new InvalidOperationException(
                            $"PulseAudio / PipeWire 内录提前结束（退出码 {process.ExitCode}）：{error.Trim()}");
                    }

                    // 管道读取可以在任意字节边界结束，保留不足一帧的数据供下次拼接。
                    var available = remaining + read;
                    var aligned = available - available % SourceFrameBytes;
                    resampler.WriteInterleavedInt16Bytes(buffer.AsSpan(0, aligned));
                    remaining = available - aligned;
                    buffer.AsSpan(aligned, remaining).CopyTo(buffer);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                if (resampler.OutputByteCount == 0)
                    throw new TimeoutException("PulseAudio / PipeWire Monitor 未返回音频，请检查音频服务及默认输出设备。");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (options.FillSilenceWhenIdle)
                resampler.PadSilenceToByteCount(targetBytes);
            var pcm = resampler.ToArray(targetBytes);
            return new AudioCaptureResult(pcm, options.TargetSampleRate, options.TargetChannels,
                AudioMatchPcmFormat.BitsPerSample,
                TimeSpan.FromSeconds((double)pcm.Length / (options.TargetSampleRate * targetFrameBytes)),
                resampler.PeakAmplitude, resampler.RmsAmplitude, SourceSampleRate, SourceChannels,
                BackendIdentifier, "系统默认输出 Monitor");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { } // 进程可能恰好自行退出。
            }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await errorTask.ConfigureAwait(false);
        }
    }

    private static string? FindRecorder()
    {
        if (!OperatingSystem.IsLinux())
            return null;
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, "parec"))
            .FirstOrDefault(File.Exists);
    }
}
