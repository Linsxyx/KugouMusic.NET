namespace SimpleAudio.Capture;

/// <summary>
/// 音频采集后端抽象。Windows 默认走 BASS，Linux 内录优先走 PulseAudio Monitor，macOS 内录优先走 CoreAudio Process Tap。
/// </summary>
public interface IAudioCaptureBackend
{
    string Name { get; }

    IReadOnlyList<AudioCaptureDevice> GetDevices();

    Task<AudioCaptureResult> CaptureAsync(
        TimeSpan duration,
        AudioCaptureOptions options,
        CancellationToken cancellationToken = default);
}
