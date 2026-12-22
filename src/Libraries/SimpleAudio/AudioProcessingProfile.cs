using System.Collections.Immutable;

namespace SimpleAudio;

/// <summary>
///     不可变音频处理配置快照：集中承载 10 段均衡器、空间音效、倍速、音量、响度平衡与声道适配策略，
///     供单轨与双轨播放器一次性原子下发并跨 Deck 一致同步。
/// </summary>
public sealed record AudioProcessingProfile
{
    public const int EqBandCount = 10;
    public const float MinPlaybackSpeed = 0.5f;
    public const float MaxPlaybackSpeed = 2.0f;
    public const float MinReverbTimeMs = 100f;
    public const float MaxReverbTimeMs = 3000f;
    public const float DefaultReverbTimeMs = 1500f;

    public static readonly ImmutableArray<float> FlatEqGains = ImmutableArray.Create(new float[EqBandCount]);

    public static AudioProcessingProfile Default { get; } = new();

    public ImmutableArray<float> EqGains { get; init; } = FlatEqGains;
    public bool SurroundEnabled { get; init; }
    public float StereoWidth { get; init; }
    public float ReverbAmount { get; init; }
    public float ReverbTimeMs { get; init; } = DefaultReverbTimeMs;
    public float ChorusMix { get; init; }
    public float EchoMix { get; init; }
    public float PlaybackSpeed { get; init; } = 1.0f;
    public float Volume { get; init; } = 1.0f;
    public bool VolumeNormalizationEnabled { get; init; }
    public AudioChannelMode ChannelMode { get; init; } = AudioChannelMode.Auto;

    public bool HasAnySpatialEffect =>
        StereoWidth > 0.001f || ReverbAmount > 0.001f || ChorusMix > 0.001f || EchoMix > 0.001f;

    public float[] CopyEqGains()
    {
        var copy = new float[EqBandCount];
        if (!EqGains.IsDefault && EqGains.Length == EqBandCount)
        {
            EqGains.CopyTo(copy);
        }

        return copy;
    }

    public AudioProcessingProfile WithEq(float[]? gains)
    {
        if (gains == null || gains.Length != EqBandCount)
        {
            return this;
        }

        return this with { EqGains = ImmutableArray.Create(gains) };
    }

    public AudioProcessingProfile WithSurround(bool enabled)
    {
        if (enabled)
        {
            return this with
            {
                SurroundEnabled = true,
                StereoWidth = SimpleAudioPlayer.LiveHouseStereoWidth,
                ReverbAmount = SimpleAudioPlayer.LiveHouseReverbAmount,
                ReverbTimeMs = SimpleAudioPlayer.LiveHouseReverbTimeMs,
                ChorusMix = SimpleAudioPlayer.LiveHouseChorusMix,
                EchoMix = SimpleAudioPlayer.LiveHouseEchoMix
            };
        }

        return this with
        {
            SurroundEnabled = false,
            StereoWidth = 0f,
            ReverbAmount = 0f,
            ReverbTimeMs = SimpleAudioPlayer.LiveHouseReverbTimeMs,
            ChorusMix = 0f,
            EchoMix = 0f
        };
    }

    public AudioProcessingProfile WithSpatial(
        float? stereoWidth = null,
        float? reverbAmount = null,
        float? reverbTimeMs = null,
        float? chorusMix = null,
        float? echoMix = null)
    {
        var nextStereo = stereoWidth.HasValue ? Math.Clamp(stereoWidth.Value, 0f, 1f) : StereoWidth;
        var nextReverb = reverbAmount.HasValue ? Math.Clamp(reverbAmount.Value, 0f, 1f) : ReverbAmount;
        var nextReverbTime = reverbTimeMs.HasValue
            ? Math.Clamp(reverbTimeMs.Value, MinReverbTimeMs, MaxReverbTimeMs)
            : ReverbTimeMs;
        var nextChorus = chorusMix.HasValue ? Math.Clamp(chorusMix.Value, 0f, 1f) : ChorusMix;
        var nextEcho = echoMix.HasValue ? Math.Clamp(echoMix.Value, 0f, 1f) : EchoMix;
        var hasSpatial = nextStereo > 0.001f || nextReverb > 0.001f || nextChorus > 0.001f || nextEcho > 0.001f;

        return this with
        {
            StereoWidth = nextStereo,
            ReverbAmount = nextReverb,
            ReverbTimeMs = nextReverbTime,
            ChorusMix = nextChorus,
            EchoMix = nextEcho,
            SurroundEnabled = hasSpatial
        };
    }

    public AudioProcessingProfile WithPlaybackSpeed(float speed) =>
        this with { PlaybackSpeed = Math.Clamp(speed, MinPlaybackSpeed, MaxPlaybackSpeed) };

    public AudioProcessingProfile WithVolume(float volume) =>
        this with { Volume = Math.Clamp(volume, 0f, 1f) };

    public AudioProcessingProfile WithVolumeNormalization(bool enabled) =>
        this with { VolumeNormalizationEnabled = enabled };

    public AudioProcessingProfile WithChannelMode(AudioChannelMode mode) =>
        this with { ChannelMode = mode };

    internal AudioProcessingProfile Normalize()
    {
        var eq = !EqGains.IsDefault && EqGains.Length == EqBandCount ? EqGains : FlatEqGains;
        var stereo = Math.Clamp(StereoWidth, 0f, 1f);
        var reverb = Math.Clamp(ReverbAmount, 0f, 1f);
        var reverbTime = Math.Clamp(ReverbTimeMs, MinReverbTimeMs, MaxReverbTimeMs);
        var chorus = Math.Clamp(ChorusMix, 0f, 1f);
        var echo = Math.Clamp(EchoMix, 0f, 1f);
        var hasSpatial = stereo > 0.001f || reverb > 0.001f || chorus > 0.001f || echo > 0.001f;

        return this with
        {
            EqGains = eq,
            StereoWidth = stereo,
            ReverbAmount = reverb,
            ReverbTimeMs = reverbTime,
            ChorusMix = chorus,
            EchoMix = echo,
            SurroundEnabled = SurroundEnabled || hasSpatial,
            PlaybackSpeed = Math.Clamp(PlaybackSpeed, MinPlaybackSpeed, MaxPlaybackSpeed),
            Volume = Math.Clamp(Volume, 0f, 1f)
        };
    }
}
