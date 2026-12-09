using System;

// 音频节拍与瞬态冲击检测器：基于快慢双包络差分（Spectral Flux）提取平滑能量与鼓点脉冲

namespace AvaloniaSilkEffects;

/// <summary>
/// 帧级音频能量与节拍脉冲状态。
/// </summary>
public readonly record struct KomaAudioFrame(float Energy, float Bass, float Vocal);

/// <summary>
/// 基于快慢双包络差分的实时音频节拍检测器。
/// </summary>
public struct AudioBeatDetector
{
    private AudioEnergyTracker _energy;
    private AudioEnergyTracker _bassFast;
    private AudioEnergyTracker _bassSlow;
    private AudioEnergyTracker _vocal;
    private float _beatImpulse;
    private float _cooldown;

    public float Energy => _energy.Current;
    public float Bass => _bassFast.Current;
    public float Vocal => _vocal.Current;
    public float BeatImpulse => _beatImpulse;

    public void Reset()
    {
        _energy.Reset();
        _bassFast.Reset();
        _bassSlow.Reset();
        _vocal.Reset();
        _beatImpulse = 0f;
        _cooldown = 0f;
    }

    public void Update(in KomaAudioFrame input, float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return;

        var dt = MathF.Min(deltaSeconds, 0.1f);
        var targetEnergy = Math.Clamp(input.Energy, 0f, 1f);
        var targetBass = Math.Clamp(input.Bass, 0f, 1f);
        var targetVocal = Math.Clamp(input.Vocal, 0f, 1f);

        _energy.Update(targetEnergy, dt, attackRate: 12f, decayRate: 4.5f);
        var fast = _bassFast.Update(targetBass, dt, attackRate: 28f, decayRate: 8f);
        var slow = _bassSlow.Update(targetBass, dt, attackRate: 3.2f, decayRate: 2.2f);
        _vocal.Update(targetVocal, dt, attackRate: 16f, decayRate: 5.5f);

        _cooldown = MathF.Max(0f, _cooldown - dt);
        var flux = fast - slow;
        if (flux > 0.085f && fast > 0.22f && _cooldown <= 0f)
        {
            var strength = Math.Clamp((flux - 0.06f) * 3.4f, 0.25f, 1f);
            _beatImpulse = MathF.Max(_beatImpulse, strength);
            _cooldown = 0.14f;
        }
        else
        {
            _beatImpulse *= MathF.Exp(-9.5f * dt);
            if (_beatImpulse < 0.002f) _beatImpulse = 0f;
        }
    }
}
