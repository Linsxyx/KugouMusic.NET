using System;

// 音频节拍与瞬态能量检测器：基于多频段非对称包络与低频 Spectral Flux 差分输出节拍脉冲与平滑能量

namespace AvaloniaSilkEffects;

public readonly record struct AudioBeatState(
    float Overall,
    float Bass,
    float Mid,
    float High,
    float BeatImpulse,
    float Intensity);

/// <summary>
/// 面向实时视觉特效的音频频段平滑与低频瞬态（鼓点）脉冲检测器。
/// </summary>
public struct AudioBeatDetector
{
    private AudioEnergyTracker _overall;
    private AudioEnergyTracker _bass;
    private AudioEnergyTracker _mid;
    private AudioEnergyTracker _high;
    private AudioEnergyTracker _bassBaseline;
    private AudioEnergyTracker _intensity;
    private float _beatImpulse;
    private float _cooldownSeconds;

    public AudioBeatState Current { get; private set; }

    public void Reset()
    {
        _overall.Reset();
        _bass.Reset();
        _mid.Reset();
        _high.Reset();
        _bassBaseline.Reset();
        _intensity.Reset();
        _beatImpulse = 0f;
        _cooldownSeconds = 0f;
        Current = default;
    }

    public AudioBeatState Update(float rawOverall, float rawBass, float rawMid, float rawHigh, float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return Current;

        var dt = Math.Clamp(deltaSeconds, 0.0001f, 0.1f);
        var overall = _overall.Update(Math.Clamp(rawOverall, 0f, 1.5f), dt, attackRate: 18f, decayRate: 5.5f);
        var bass = _bass.Update(Math.Clamp(rawBass, 0f, 1.5f), dt, attackRate: 26f, decayRate: 7.5f);
        var mid = _mid.Update(Math.Clamp(rawMid, 0f, 1.5f), dt, attackRate: 20f, decayRate: 6.5f);
        var high = _high.Update(Math.Clamp(rawHigh, 0f, 1.5f), dt, attackRate: 24f, decayRate: 8.5f);

        // Slow baseline tracks average bass so sudden kick drums stand out as positive flux.
        var baseline = _bassBaseline.Update(rawBass, dt, attackRate: 2.2f, decayRate: 1.8f);
        var flux = MathF.Max(0f, rawBass - baseline * 1.12f - 0.06f);

        _cooldownSeconds = MathF.Max(0f, _cooldownSeconds - dt);
        _beatImpulse *= MathF.Exp(-6.8f * dt);

        if (flux > 0.055f && _cooldownSeconds <= 0f)
        {
            var strength = Math.Clamp(flux * 3.4f + rawBass * 0.35f, 0.25f, 1f);
            _beatImpulse = MathF.Max(_beatImpulse, strength);
            _cooldownSeconds = 0.14f;
        }

        // Long-horizon intensity indicator (distinguishes calm verse vs. high-energy chorus).
        var targetIntensity = Math.Clamp(overall * 0.55f + bass * 0.30f + high * 0.15f, 0f, 1f);
        var intensity = _intensity.Update(targetIntensity, dt, attackRate: 1.4f, decayRate: 0.7f);

        Current = new AudioBeatState(overall, bass, mid, high, _beatImpulse, intensity);
        return Current;
    }
}
