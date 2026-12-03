namespace SimpleAudio.Capture;

/// <summary>
/// 音频采集后端抽象。Windows / Linux 默认走 BASS，macOS 系统内录优先走 CoreAudio Process Tap。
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
