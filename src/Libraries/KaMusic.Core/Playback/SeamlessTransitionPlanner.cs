using KaMusic.Core.Contracts;
using SimpleAudio;

namespace KaMusic.Core.Playback;

public readonly record struct PlaybackTelemetryPoint(
    double PositionSeconds,
    double DurationSeconds,
    double Rms,
    double Brightness);

/// <summary>
///     歌曲尾部声学采样环形窗口与无缝过渡策略计算器。
/// </summary>
public sealed class TailTelemetryBuffer(int capacity = TailTelemetryBuffer.DefaultCapacity)
{
    public const int DefaultCapacity = 320;
    private readonly Queue<PlaybackTelemetryPoint> _points = new();
    private double _lastPosition;

    public int Count => _points.Count;

    public void Clear() => _points.Clear();

    public void Capture(AudioAnalysisSnapshot snapshot)
    {
        if (snapshot.DurationSeconds <= 0 || snapshot.PositionSeconds < 0)
            return;

        if (_points.Count > 0 && snapshot.PositionSeconds + 0.15 < _lastPosition)
            _points.Clear();

        _lastPosition = snapshot.PositionSeconds;
        if (capacity <= 0)
            return;
        if (_points.Count == capacity)
            _points.Dequeue();

        _points.Enqueue(new PlaybackTelemetryPoint(
            snapshot.PositionSeconds,
            snapshot.DurationSeconds,
            snapshot.Rms,
            snapshot.Brightness));

        var minPosition = Math.Max(0, snapshot.PositionSeconds - 15.0);
        while (_points.Count > 0 && _points.Peek().PositionSeconds < minPosition)
            _points.Dequeue();
    }

    public TailPlaybackMetrics? BuildMetrics()
    {
        if (_points.Count == 0)
            return null;

        var cutoff = _lastPosition - 8.0;
        var peakRms = double.NegativeInfinity;
        var rms = 0d;
        var brightness = 0d;
        var count = 0;
        foreach (var point in _points)
        {
            if (!(point.PositionSeconds >= cutoff))
                continue;

            peakRms = Math.Max(peakRms, point.Rms);
            rms += point.Rms;
            brightness += point.Brightness;
            count++;
        }

        if (count == 0)
            return null;

        var silenceThreshold = Math.Max(peakRms * 0.18, 0.0025);
        var lastActive = default(PlaybackTelemetryPoint);
        foreach (var point in _points)
            if (point.PositionSeconds >= cutoff && point.Rms >= silenceThreshold)
                lastActive = point;

        var tailSilenceSec = lastActive.PositionSeconds <= 0
            ? 0
            : Math.Max(0, _lastPosition - lastActive.PositionSeconds);

        return new TailPlaybackMetrics
        {
            TailRms = rms / count,
            TailBrightness = brightness / count,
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
