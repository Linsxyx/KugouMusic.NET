using KaMusic.Core.Contracts;
using SimpleAudio;
using ZLinq;

namespace KaMusic.Core.Playback;

public readonly record struct PlaybackTelemetryPoint(
    double PositionSeconds,
    double DurationSeconds,
    double Rms,
    double Brightness);

/// <summary>
///     歌曲尾部声学采样环形窗口与无缝过渡策略计算器（纯无 UI 逻辑，供桌面/移动端/CLI 共享）。
/// </summary>
public sealed class TailTelemetryBuffer(int capacity = TailTelemetryBuffer.DefaultCapacity)
{
    public const int DefaultCapacity = 320;
    private readonly List<PlaybackTelemetryPoint> _points = [];

    public int Count => _points.Count;

    public void Clear() => _points.Clear();

    public void Capture(AudioAnalysisSnapshot snapshot)
    {
        if (snapshot.DurationSeconds <= 0 || snapshot.PositionSeconds < 0)
            return;

        if (_points.Count > 0 && snapshot.PositionSeconds + 0.15 < _points[^1].PositionSeconds)
            _points.Clear();

        _points.Add(new PlaybackTelemetryPoint(
            snapshot.PositionSeconds,
            snapshot.DurationSeconds,
            snapshot.Rms,
            snapshot.Brightness));

        while (_points.Count > capacity)
            _points.RemoveAt(0);

        var minPosition = Math.Max(0, snapshot.PositionSeconds - 15.0);
        while (_points.Count > 0 && _points[0].PositionSeconds < minPosition)
            _points.RemoveAt(0);
    }

    public TailPlaybackMetrics? BuildMetrics()
    {
        if (_points.Count == 0)
            return null;

        var points = _points.AsValueEnumerable()
            .Where(x => x.PositionSeconds >= _points[^1].PositionSeconds - 8.0)
            .ToList();
        if (points.Count == 0)
            return null;

        var peakRms = points.AsValueEnumerable().Max(x => x.Rms);
        var silenceThreshold = Math.Max(peakRms * 0.18, 0.0025);
        var lastActive = points.AsValueEnumerable().LastOrDefault(x => x.Rms >= silenceThreshold);
        var lastPoint = points[^1];
        var tailSilenceSec = lastActive.PositionSeconds <= 0
            ? 0
            : Math.Max(0, lastPoint.PositionSeconds - lastActive.PositionSeconds);

        return new TailPlaybackMetrics
        {
            TailRms = points.AsValueEnumerable().Average(x => x.Rms),
            TailBrightness = points.AsValueEnumerable().Average(x => x.Brightness),
            TailSilenceSec = tailSilenceSec
        };
    }
}

public static class SeamlessTransitionPlanner
{
    public const double AnalysisWindowSec = 15.0;
    public const double FallbackMixDurationSec = 6.8;
    public const double FallbackMixEntrySec = 4.6;
    public const double PreloadWindowSec = 18.0;

    public static string BuildTrackTransitionKey(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath))
            return $"local:{track.LocalFilePath}";

        return $"remote:{track.Hash}:{track.DurationSeconds:0.###}";
    }

    public static TransitionProfile BuildFallbackProfile(double availableOverlapSec)
    {
        var overlapSec = Math.Clamp(Math.Min(availableOverlapSec, FallbackMixEntrySec), 2.4, FallbackMixEntrySec);
        var releaseSec = Math.Max(1.4, FallbackMixDurationSec - overlapSec);
        return TransitionProfile.Default with
        {
            MixEntrySec = FallbackMixEntrySec,
            MixDurationSec = overlapSec + releaseSec,
            OverlapSec = overlapSec,
            ReleaseSec = releaseSec,
            MixBreathSec = Math.Clamp(TransitionProfile.Default.MixBreathSec, 0.95, overlapSec * 0.68),
            IncomingSettleSec = overlapSec + releaseSec * 0.55,
            OutgoingDuckStrength = 0.5f,
            IncomingGainCap = 0.94f,
            OutgoingToneDepth = 0.42f,
            IncomingToneDepth = 0.18f,
            OutgoingReverbAmount = 0.08f,
            IncomingReverbAmount = 0.04f,
            StereoWidth = 0.07f,
            Confidence = 0.2f
        };
    }

    public static TransitionProfile BuildPreserveOutroHandoffProfile(TransitionProfile analyzedProfile) =>
        analyzedProfile with
        {
            IsSilentHandoff = true,
            OverlapSec = 0.35,
            ReleaseSec = 0.55,
            MixDurationSec = 0.9
        };
}
