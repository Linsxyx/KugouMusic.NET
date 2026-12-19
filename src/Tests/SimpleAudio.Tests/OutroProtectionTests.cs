using ManagedBass;
using SimpleAudio;
using Xunit;

namespace SimpleAudio.Tests;

[Collection("BASS")]
public class OutroProtectionTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(0.79)]
    [InlineData(30)]
    [InlineData(double.NaN)]
    public void AmbiguousOrShortSilenceDoesNotStartAMix(double silence)
    {
        var analysis = new TrackAnalysisSnapshot { DurationSeconds = 30, ConfirmedTailSilenceSec = silence };
        Assert.Null(ManagedBassTransitionAnalysisService.GetProtectedEntry(analysis, 14));
    }

    [Fact]
    public async Task LivePauseAndQuietNextIntroCannotAuthorizeAnEarlyMix()
    {
        var current = new PreparedTrack
        {
            Id = "current", Source = "",
            CachedAnalysis = new TrackAnalysisSnapshot
            {
                IsReliable = true, DurationSeconds = 180, InvalidTailSec = 10, TailSilenceSec = 7
            },
            TailMetrics = new TailPlaybackMetrics { TailSilenceSec = 8 }
        };
        var next = new PreparedTrack
        {
            Id = "next", Source = "",
            CachedAnalysis = new TrackAnalysisSnapshot { IsReliable = true, IntroSilenceSec = 8 }
        };
        var analyzer = new ManagedBassTransitionAnalysisService();
        var profile = await analyzer.AnalyzeAsync(current, next);
        Assert.Null(profile.ProtectedEntryPositionSec);
        Assert.Null((await analyzer.AnalyzeAsync(current with { CachedAnalysis = null }, next)).ProtectedEntryPositionSec);
        Assert.Null(TransitionProfile.Default.ProtectedEntryPositionSec);
        var withSilence = current with
        {
            CachedAnalysis = current.CachedAnalysis with { ConfirmedTailSilenceSec = 3 }
        };
        var safe = await analyzer.AnalyzeAsync(withSilence, next);
        Assert.Equal(177.2, safe.ProtectedEntryPositionSec!.Value, precision: 5);
    }

    [Theory]
    [InlineData("quiet-solo")]
    [InlineData("last-note")]
    [InlineData("short-pause")]
    [InlineData("fade")]
    [InlineData("silence")]
    [InlineData("note-then-silence")]
    [InlineData("silence", 100)]
    [InlineData("final-sample", 100)]
    public async Task DecodedTailProtectsQuietMusicAndOnlySkipsContiguousSilence(string ending, int extraFrames = 0)
    {
        var file = Path.Combine(Path.GetTempPath(), $"outro-{Guid.NewGuid():N}.wav");
        Assert.True(Bass.Init(0) || Bass.LastError == Errors.Already, Bass.LastError.ToString());
        Bass.CurrentDevice = 0;
        try
        {
            WriteTrack(file, ending, extraFrames: extraFrames);
            var current = new PreparedTrack { Id = "track", Source = file, IsLocal = true, DurationSeconds = 43 };
            var next = new PreparedTrack { Id = "next", Source = "", CachedAnalysis = new TrackAnalysisSnapshot
                { IsReliable = true, IntroSilenceSec = 5 } };
            var profile = await new ManagedBassTransitionAnalysisService().AnalyzeAsync(current, next);
            Assert.True(PersistentAudioAnalysisCache.TryLoadTrackAnalysis(file, true, out var cached));
            var duration = 44 + extraFrames / 22050.0;
            Assert.Equal(duration, cached.DurationSeconds, 6);
            if (ending is "silence" or "note-then-silence")
            {
                var last = ending == "silence" ? 39 : 42;
                Assert.InRange(cached.ConfirmedTailSilenceSec, duration - last - 0.03, duration - last + 0.001);
                Assert.InRange(profile.ProtectedEntryPositionSec!.Value, last + 0.199, last + 0.231);
            }
            else
            {
                Assert.Null(profile.ProtectedEntryPositionSec);
            }
            var reloaded = await new ManagedBassTransitionAnalysisService().AnalyzeAsync(current, next);
            Assert.Equal(profile.ProtectedEntryPositionSec, reloaded.ProtectedEntryPositionSec);
        }
        finally
        {
            Bass.CurrentDevice = 0;
            Bass.Free();
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("silence", 1, true)]
    [InlineData("final-sample", 1, false)]
    [InlineData("silence", 22050, false)]
    public void TailScanChecksActualEndAfterSeek(string ending, int framesShort, bool expectSilence)
    {
        var file = Path.Combine(Path.GetTempPath(), $"tail-seek-{Guid.NewGuid():N}.wav");
        Assert.True(Bass.Init(0) || Bass.LastError == Errors.Already, Bass.LastError.ToString());
        Bass.CurrentDevice = 0;
        try
        {
            const int rate = 22050;
            WriteTrack(file, ending, extraFrames: 100);
            var handle = Bass.CreateStream(file, 0, 0, BassFlags.Decode | BassFlags.Float);
            Assert.NotEqual(0, handle);
            // Simulate a rounded seek. A one-frame gap can be read through, a
            // whole missing second must never count as verified silence.
            var start = 4 + (100 - framesShort) / (double)rate;
            ManagedBassTransitionAnalysisService.EstimateInvalidTail(handle, start, 40, rate, 2, out var silence);
            if (expectSilence)
                Assert.InRange(silence, 4.97, 5.01);
            else
                Assert.Equal(0, silence);
        }
        finally
        {
            Bass.Free();
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(0.0, 1, 0)]
    [InlineData(0.2, 1, 0)]
    [InlineData(0.5, 0.4, 0)]
    [InlineData(0.2, 2, 2.0206)]
    [InlineData(0.8, 1, 3)]
    public void OnlyTrimSustainedLoudIntrosAfterNormalization(double rms, float normalization, double expectedDb)
    {
        var gain = DualTrackAudioPlayer.GetSilentEntryGain(rms, normalization)!.Value;
        Assert.Equal(expectedDb, -20 * Math.Log10(gain), 4);
        Assert.Equal(gain, DualTrackAudioPlayer.RestoreIntroGain(gain, 0));
        Assert.InRange(DualTrackAudioPlayer.RestoreIntroGain(gain, 0.2), gain, 1f);
        Assert.Equal(1f, DualTrackAudioPlayer.RestoreIntroGain(gain, 0.45));
        Assert.Equal(1f, DualTrackAudioPlayer.RestoreIntroGain(gain, 1));
    }

    [Fact]
    public void IncompleteOrInvalidIntrosKeepTheFallback()
    {
        Assert.Null(ManagedBassTransitionAnalysisService.MeasureSustainedIntro([0.8], 48000, 512));
        Assert.Null(ManagedBassTransitionAnalysisService.MeasureSustainedIntro(new double[42], 48000, 42 * 512 - 1));
        Assert.Null(DualTrackAudioPlayer.GetSilentEntryGain(null, 1));
        Assert.Null(DualTrackAudioPlayer.GetSilentEntryGain(double.NaN, 1));
        Assert.Null(DualTrackAudioPlayer.GetSilentEntryGain(0.6, float.PositiveInfinity));
        Assert.False(TransitionProfile.Default.IsSilentHandoff);
    }

    [Theory]
    [InlineData("attack", false)]
    [InlineData("strong", true)]
    [InlineData("soft", false)]
    public async Task DecodedIntroDistinguishesSingleAccentFromSustainedLevel(string intro, bool trim)
    {
        var file = Path.Combine(Path.GetTempPath(), $"intro-{Guid.NewGuid():N}.wav");
        Assert.True(Bass.Init(0) || Bass.LastError == Errors.Already, Bass.LastError.ToString());
        Bass.CurrentDevice = 0;
        try
        {
            WriteTrack(file, "silence", intro);
            var track = new PreparedTrack { Id = "track", Source = file, IsLocal = true };
            var profile = await new ManagedBassTransitionAnalysisService().AnalyzeAsync(track, track);
            Assert.NotNull(profile.ProtectedEntryPositionSec);
            Assert.False(profile.IsSilentHandoff);
            var gain = DualTrackAudioPlayer.GetSilentEntryGain(profile.SustainedIntroRms, 1);
            Assert.NotNull(gain);
            Assert.Equal(trim, gain < 1);
            Assert.True(PersistentAudioAnalysisCache.TryLoadTrackAnalysis(file, true, out var cached));
            Assert.Equal(profile.SustainedIntroRms, cached.SustainedIntroRms);
        }
        finally
        {
            Bass.CurrentDevice = 0;
            Bass.Free();
            File.Delete(file);
        }
    }

    private static void WriteTrack(string path, string ending, string intro = "strong", int extraFrames = 0)
    {
        const int rate = 22050;
        var frames = rate * 44 + extraFrames;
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
            var amplitude = t < 39 ? 0.65 : ending switch
            {
                "quiet-solo" => 0.00035,
                "last-note" when t >= 43.6 => 0.008,
                "short-pause" when t < 43.5 => 0.04,
                "fade" => 0.08 * (44 - t) / 5,
                "note-then-silence" when t >= 41.6 && t < 42 => 0.003,
                _ => 0.0
            };
            if (t < 1 && (intro == "soft" || (intro == "attack" && t >= 0.08)))
                amplitude = 0.04;
            var sample = (short)(short.MaxValue * amplitude * Math.Sin(2 * Math.PI * 440 * t));
            if (ending == "final-sample" && i == frames - 1)
                sample = 8192;
            writer.Write(sample);
            writer.Write(t < 39 ? sample : (short)0);
        }
    }
}
