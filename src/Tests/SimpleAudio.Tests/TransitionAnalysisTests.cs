using ManagedBass;
using SimpleAudio;
using Xunit;

namespace SimpleAudio.Tests;

[Collection("BASS")]
public class TransitionAnalysisTests
{
    [Theory]
    [InlineData(7)]
    [InlineData(44)]
    public async Task EdgeRmsIncludesPartialFramesAndReusesOnlyMatchingWindows(int seconds)
    {
        var file = Path.Combine(Path.GetTempPath(), $"edge-{Guid.NewGuid():N}.wav");
        Assert.True(Bass.Init(0) || Bass.LastError == Errors.Already, Bass.LastError.ToString());
        Bass.CurrentDevice = 0;
        try
        {
            WriteTrack(file, seconds);
            var track = new PreparedTrack { Id = "track", Source = file, IsLocal = true };
            await new ManagedBassTransitionAnalysisService().AnalyzeAsync(track, track);
            Assert.True(PersistentAudioAnalysisCache.TryLoadTrackAnalysis(file, true, out var analysis));

            // Reference the original stereo PCM, independent of the 512-frame analysis blocks.
            var pcm = File.ReadAllBytes(file);
            double Rms(int start, int end)
            {
                double sum = 0;
                for (var i = start * 22050 * 4; i < end * 22050 * 4; i += 2)
                {
                    var sample = BitConverter.ToInt16(pcm, 44 + i) / 32768f;
                    sum += sample * sample;
                }
                return Math.Sqrt(sum / ((end - start) * 22050 * 2));
            }

            Assert.Equal(Rms(0, Math.Min(seconds, 10)), analysis.StartRms, 8);
            Assert.Equal(Rms(Math.Max(0, seconds - 12), seconds), analysis.EndRms, 8);
            Assert.Equal(analysis.StartRms, analysis.StartDynamicRms);
            Assert.Equal(Rms(Math.Max(0, seconds - 10), seconds), analysis.EndDynamicRms, 8);
        }
        finally
        {
            Bass.CurrentDevice = 0;
            Bass.Free();
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ExpandedDynamicStartWindowDoesNotReuseIntroRms()
    {
        var file = Path.Combine(Path.GetTempPath(), $"edge-dyn-{Guid.NewGuid():N}.wav");
        Assert.True(Bass.Init(0) || Bass.LastError == Errors.Already, Bass.LastError.ToString());
        Bass.CurrentDevice = 0;
        try
        {
            WriteTrack(file, 44, introAmplitude: 0.25, tailSilenceStartSec: 38);
            var track = new PreparedTrack { Id = "track-dyn", Source = file, IsLocal = true };
            await new ManagedBassTransitionAnalysisService().AnalyzeAsync(track, track);
            Assert.True(PersistentAudioAnalysisCache.TryLoadTrackAnalysis(file, true, out var analysis));

            Assert.True(analysis.InvalidTailSec > 4.0);
            Assert.True(analysis.DynamicWindowSec > 12.0);
            Assert.NotEqual(analysis.StartRms, analysis.StartDynamicRms);

            var pcm = File.ReadAllBytes(file);
            var dynamicFrames = (int)Math.Ceiling(analysis.DynamicWindowSec * 22050);
            double sum = 0;
            for (var i = 0; i < dynamicFrames * 4; i += 2)
            {
                var sample = BitConverter.ToInt16(pcm, 44 + i) / 32768f;
                sum += sample * sample;
            }
            var expectedDynamicRms = Math.Sqrt(sum / (dynamicFrames * 2));
            Assert.Equal(expectedDynamicRms, analysis.StartDynamicRms, 8);
        }
        finally
        {
            Bass.CurrentDevice = 0;
            Bass.Free();
            File.Delete(file);
        }
    }

    private static void WriteTrack(string path, int seconds, double? introAmplitude = null, double? tailSilenceStartSec = null)
    {
        const int rate = 22050;
        var frames = rate * seconds;
        var byteCount = frames * 4;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + byteCount);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(rate);
        writer.Write(rate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(byteCount);
        for (var i = 0; i < frames; i++)
        {
            var t = (double)i / rate;
            var amplitude = tailSilenceStartSec is { } silenceStart && t >= silenceStart
                ? 0.0
                : introAmplitude is { } introAmp && t < 10
                    ? introAmp
                    : t < 39 ? 0.65 : 0.85;
            var sample = (short)(short.MaxValue * amplitude * Math.Sin(2 * Math.PI * 440 * t));
            writer.Write(sample);
            writer.Write(t < 39 ? sample : (short)0);
        }
    }
}
