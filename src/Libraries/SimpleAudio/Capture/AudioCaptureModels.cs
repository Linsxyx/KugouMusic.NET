namespace SimpleAudio.Capture;

/// <summary>
/// 听歌识曲所需的标准 PCM 格式常量（8000 Hz / 单声道 / 16-bit signed little-endian）。
/// </summary>
public static class AudioMatchPcmFormat
{
    public const int SampleRate = 8000;
    public const int Channels = 1;
    public const int BitsPerSample = 16;
    public const int BytesPerSample = BitsPerSample / 8;
    public const int BytesPerSecond = SampleRate * Channels * BytesPerSample;
}

/// <summary>
/// 描述一个可用于采集的音频输入/内录设备。
/// </summary>
public sealed record AudioCaptureDevice(
    int DeviceId,
    string Name,
    string? Driver,
    bool IsLoopback,
    bool IsDefault,
    bool IsEnabled,
    string BackendName);

/// <summary>
/// 音频采集配置。默认输出可直接用于酷狗听歌识曲的 8000 Hz / 单声道 / 16-bit PCM。
/// </summary>
public sealed record AudioCaptureOptions
{
    public int TargetSampleRate { get; init; } = AudioMatchPcmFormat.SampleRate;
    public int TargetChannels { get; init; } = AudioMatchPcmFormat.Channels;

    /// <summary>
    /// 指定采集设备 ID；为空时由后端自动选择系统内录设备（或默认输入设备）。
    /// </summary>
    public int? PreferredDeviceId { get; init; }

    /// <summary>
    /// true 表示优先采集系统内录（Loopback / Monitor / CoreAudio Tap）；false 表示常规输入设备（如麦克风）。
    /// </summary>
    public bool PreferLoopback { get; init; } = true;

    /// <summary>
    /// 系统静音导致底层未产生足够回调时，是否按目标时长补齐静音数据。
    /// </summary>
    public bool FillSilenceWhenIdle { get; init; } = true;
}

/// <summary>
/// 一次音频采集的 PCM 结果及统计信息。
/// </summary>
public sealed record AudioCaptureResult(
    byte[] PcmData,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    TimeSpan Duration,
    float PeakAmplitude,
    float RmsAmplitude,
    int SourceSampleRate,
    int SourceChannels,
    string BackendName,
    string DeviceName)
{
    public bool HasAudibleSignal => PeakAmplitude > 1e-4f;
}
