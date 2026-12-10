using System;

// 统一音乐特征总线：接收原始频谱或三段能量，提取多频段包络、瞬态节拍脉冲（Spectral Flux）、副歌趋势与 64-bin 频谱数组

namespace AvaloniaSilkEffects.Engine;

/// <summary>
/// 上游播放引擎喂给特效场景的原始音频输入（支持完整频谱数组或回退标量能量）。
/// </summary>
public readonly record struct MusicVisualInput(
    float Energy,
    float Bass,
    float Vocal,
    float Treble = 0f,
    float[]? SpectrumBins = null);

/// <summary>
/// 帧级平滑音乐特征快照，供所有原生 OpenGL 主题与 Shader 统一消费。
/// </summary>
public readonly record struct MusicVisualState(
    float Energy,
    float SubBass,
    float Bass,
    float Vocal,
    float Treble,
    float BeatImpulse,
    float ChorusEnergy);

/// <summary>
/// 实时音频特征分析器：零帧内堆分配，输出平滑多频段包络、瞬态鼓点脉冲、段落能量趋势与 64-bin 重采样频谱。
/// </summary>
public sealed class MusicFeatureAnalyzer
{
    public const int BinCount = 64;

    private readonly float[] _rawBins = new float[BinCount];
    private readonly float[] _smoothedBins = new float[BinCount];
    private readonly float[] _fastBins = new float[BinCount];
    private readonly float[] _peakBins = new float[BinCount];

    private AudioEnergyTracker _energy;
    private AudioEnergyTracker _subBass;
    private AudioEnergyTracker _bassFast;
    private AudioEnergyTracker _bassSlow;
    private AudioEnergyTracker _vocal;
    private AudioEnergyTracker _treble;
    private AudioEnergyTracker _chorusTrend;
    private float _beatImpulse;
    private float _cooldown;

    public MusicVisualState State { get; private set; }
    public ReadOnlySpan<float> SmoothedBins => _smoothedBins;
    public ReadOnlySpan<float> FastBins => _fastBins;
    public ReadOnlySpan<float> PeakBins => _peakBins;

    public void Reset()
    {
        Array.Clear(_smoothedBins);
        Array.Clear(_fastBins);
        Array.Clear(_peakBins);
        _energy.Reset();
        _subBass.Reset();
        _bassFast.Reset();
        _bassSlow.Reset();
        _vocal.Reset();
        _treble.Reset();
        _chorusTrend.Reset();
        _beatImpulse = 0f;
        _cooldown = 0f;
        State = default;
    }

    public MusicVisualState Update(in MusicVisualInput input, float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return State;

        var dt = MathF.Min(deltaSeconds, 0.1f);
        float targetEnergy, targetSub, targetBass, targetVocal, targetTreble;

        if (input.SpectrumBins is { Length: > 0 } raw)
        {
            ResampleAndSmoothBins(raw, dt);
            targetSub = AverageRange(_rawBins, 0, 6);
            targetBass = AverageRange(_rawBins, 0, 14);
            targetVocal = AverageRange(_rawBins, 14, 42);
            targetTreble = AverageRange(_rawBins, 42, BinCount);
            targetEnergy = AverageRange(_rawBins, 0, BinCount);
        }
        else
        {
            targetEnergy = Math.Clamp(input.Energy, 0f, 1f);
            targetBass = Math.Clamp(input.Bass, 0f, 1f);
            targetSub = targetBass;
            targetVocal = Math.Clamp(input.Vocal, 0f, 1f);
            targetTreble = Math.Clamp(input.Treble > 0f ? input.Treble : targetEnergy * 0.7f, 0f, 1f);
            SynthesizeBinsFromScalars(targetBass, targetVocal, targetTreble, dt);
        }

        var energy = _energy.Update(targetEnergy, dt, attackRate: 12f, decayRate: 4.5f);
        var subBass = _subBass.Update(targetSub, dt, attackRate: 24f, decayRate: 7f);
        var bassFast = _bassFast.Update(targetBass, dt, attackRate: 28f, decayRate: 8f);
        var bassSlow = _bassSlow.Update(targetBass, dt, attackRate: 3.2f, decayRate: 2.2f);
        var vocal = _vocal.Update(targetVocal, dt, attackRate: 16f, decayRate: 5.5f);
        var treble = _treble.Update(targetTreble, dt, attackRate: 18f, decayRate: 6f);
        var chorus = _chorusTrend.Update(targetEnergy, dt, attackRate: 0.45f, decayRate: 0.35f);

        _cooldown = MathF.Max(0f, _cooldown - dt);
        var flux = bassFast - bassSlow;
        if (flux > 0.085f && bassFast > 0.22f && _cooldown <= 0f)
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

        State = new MusicVisualState(energy, subBass, bassFast, vocal, treble, _beatImpulse, chorus);
        return State;
    }

    private void ResampleAndSmoothBins(float[] raw, float dt)
    {
        var smoothAttack = 1f - MathF.Exp(-14f * dt);
        var smoothDecay = 1f - MathF.Exp(-5.5f * dt);
        var fastAttack = 1f - MathF.Exp(-30f * dt);
        var fastDecay = 1f - MathF.Exp(-11f * dt);
        var peakFall = 0.48f * dt;
        var maxIdx = raw.Length - 1;

        for (var i = 0; i < BinCount; i++)
        {
            var pos = (i / (float)(BinCount - 1)) * maxIdx;
            var lo = (int)pos;
            var hi = Math.Min(maxIdx, lo + 1);
            var frac = pos - lo;
            var sample = Math.Clamp(raw[lo] + (raw[hi] - raw[lo]) * frac, 0f, 1f);
            _rawBins[i] = sample;

            var sCur = _smoothedBins[i];
            _smoothedBins[i] = sCur + (sample - sCur) * (sample >= sCur ? smoothAttack : smoothDecay);

            var fCur = _fastBins[i];
            _fastBins[i] = fCur + (sample - fCur) * (sample >= fCur ? fastAttack : fastDecay);

            _peakBins[i] = MathF.Max(sample, MathF.Max(0f, _peakBins[i] - peakFall));
        }
    }

    private void SynthesizeBinsFromScalars(float bass, float vocal, float treble, float dt)
    {
        var smoothAttack = 1f - MathF.Exp(-14f * dt);
        var smoothDecay = 1f - MathF.Exp(-5.5f * dt);
        var peakFall = 0.45f * dt;

        for (var i = 0; i < BinCount; i++)
        {
            var f = i / (float)(BinCount - 1);
            var sample = f < 0.25f
                ? bass * (1f - f * 0.6f)
                : f < 0.70f
                    ? vocal * (0.85f + 0.15f * MathF.Sin(f * 18f))
                    : treble * (1f - (f - 0.70f) * 0.9f);
            sample = Math.Clamp(sample, 0f, 1f);

            var sCur = _smoothedBins[i];
            var next = sCur + (sample - sCur) * (sample >= sCur ? smoothAttack : smoothDecay);
            _smoothedBins[i] = next;
            _fastBins[i] = next;
            _peakBins[i] = MathF.Max(next, MathF.Max(0f, _peakBins[i] - peakFall));
        }
    }

    private static float AverageRange(float[] bins, int start, int end)
    {
        if (end <= start) return 0f;
        var sum = 0f;
        for (var i = start; i < end; i++) sum += bins[i];
        return sum / (end - start);
    }
}
