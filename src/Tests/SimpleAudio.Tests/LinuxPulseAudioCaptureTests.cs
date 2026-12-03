using SimpleAudio.Capture;
using Xunit;
using Xunit.Abstractions;

namespace SimpleAudio.Tests;

public sealed class LinuxPulseAudioCaptureTests(ITestOutputHelper output)
{
    [Fact]
    public async Task CaptureAsync_PreservesFramesAcrossPartialPipeReads()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var recorder = new TestRecorder(
            "printf '\\000'\nsleep 0.05\nprintf '\\100\\000\\100\\000\\100\\000\\100\\000\\100\\000\\100\\000\\100\\000\\100'");
        var backend = new LinuxPulseAudioCaptureBackend(recorder.Path);
        var result = await backend.CaptureAsync(TimeSpan.FromSeconds(4.0 / 48000),
            new AudioCaptureOptions { TargetSampleRate = 48000, TargetChannels = 2 });

        Assert.Equal(Enumerable.Repeat(new byte[] { 0, 64 }, 8).SelectMany(bytes => bytes), result.PcmData);
        Assert.Equal(0.5f, result.PeakAmplitude);
    }

    [Fact]
    public async Task CaptureAsync_ReportsRecorderFailureInsteadOfReturningSilence()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var recorder = new TestRecorder("printf 'server unavailable' >&2\nexit 7");
        var backend = new LinuxPulseAudioCaptureBackend(recorder.Path);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.CaptureAsync(TimeSpan.FromSeconds(1), new AudioCaptureOptions()));
        Assert.Contains("server unavailable", exception.Message);
        Assert.Contains("7", exception.Message);
    }

    [Fact]
    public async Task CaptureAsync_CancelsWhileRecorderIsIdle()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var recorder = new TestRecorder("sleep 30");
        var backend = new LinuxPulseAudioCaptureBackend(recorder.Path);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            backend.CaptureAsync(TimeSpan.FromSeconds(10), new AudioCaptureOptions(), cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    [Trait("Category", "LiveAudioCapture")]
    public async Task LiveLinuxCapture_ReadsMonitorAndDefaultInputWithoutUploading()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("RUN_LIVE_AUDIO_CAPTURE") != "1")
        {
            output.WriteLine("设置 RUN_LIVE_AUDIO_CAPTURE=1 后运行本机音频采集验证（不上传）。");
            return;
        }

        var capture = new SystemAudioCapture();
        foreach (var device in capture.GetCaptureDevices())
            output.WriteLine($"{device.BackendName}: [{device.DeviceId}] {device.Name}, loopback={device.IsLoopback}");

        foreach (var loopback in new[] { true, false })
        {
            var result = await capture.CaptureAsync(TimeSpan.FromSeconds(2),
                new AudioCaptureOptions { PreferLoopback = loopback });
            output.WriteLine($"loopback={loopback}, backend={result.BackendName}, device={result.DeviceName}, " +
                $"source={result.SourceSampleRate}Hz/{result.SourceChannels}ch, bytes={result.PcmData.Length}, " +
                $"peak={result.PeakAmplitude:F6}, rms={result.RmsAmplitude:F6}");
            Assert.Equal(32000, result.PcmData.Length);
            Assert.Equal(8000, result.SampleRate);
            Assert.Equal(1, result.Channels);
            if (loopback)
                Assert.Equal(LinuxPulseAudioCaptureBackend.BackendIdentifier, result.BackendName);
        }
    }

    private sealed class TestRecorder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"simpleaudio-recorder-{Guid.NewGuid():N}");

        public TestRecorder(string body)
        {
            File.WriteAllText(Path, "#!/bin/sh\n" + body + "\n");
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => File.Delete(Path);
    }
}
