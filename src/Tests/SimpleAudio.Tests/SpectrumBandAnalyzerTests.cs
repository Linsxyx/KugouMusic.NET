using Xunit;

namespace SimpleAudio.Tests;

public sealed class SpectrumBandAnalyzerTests
{
    [Fact]
    public void ReusedAnalyzerTracksSampleRateAndClearsOldPeaks()
    {
        var analyzer = new SimpleAudioPlayer.SpectrumBandAnalyzer();
        var fft = new float[1024];
        var bands = new float[28];
        fft[0] = 1;
        fft[100] = 0.25f;

        foreach (var rate in new[] { 44100, 48000, 8000, 96000, 44100 })
        {
            analyzer.Update(fft, rate, bands);
            var scale = Math.Min(16000d, rate / 2d) / 42;
            for (var i = 0; i < bands.Length; i++)
            {
                var low = 42 * Math.Pow(scale, (double)i / bands.Length);
                var high = 42 * Math.Pow(scale, (i + 1d) / bands.Length);
                var containsPeak = Math.Floor(low * 2048 / rate) <= 100 &&
                                   Math.Ceiling(high * 2048 / rate) > 100;
                Assert.Equal(containsPeak, bands[i] > 0);
            }
        }

        fft[100] = 0;
        analyzer.Update(fft, 44100, bands);
        Assert.All(bands, value => Assert.Equal(0f, value));
    }
}
