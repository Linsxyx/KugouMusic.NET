using System;
using System.Collections.Generic;
using System.Numerics;

// 霓虹透视 MAD 主题的核心数据模型与封面霓虹调色板推导逻辑

namespace AvaloniaSilkEffects.Neon;

public readonly record struct NeonWord(string Text, double Start, double End);

public sealed record NeonLine(
    string Text,
    double Start,
    double End,
    IReadOnlyList<NeonWord> Words);

public sealed record NeonSongMetadata(
    string? Title,
    string? Artist,
    string? Album);

public readonly record struct NeonAudioFrame(
    float Overall,
    float Bass,
    float Mid,
    float High,
    float[]? SpectrumBands = null);

public sealed record NeonPalette(
    EffectColor DeepBg,
    EffectColor HorizonBg,
    EffectColor PrimaryNeon,
    EffectColor SecondaryNeon,
    EffectColor HotAccent,
    EffectColor TextCore)
{
    public static NeonPalette CyberTokyoDefault { get; } = new(
        DeepBg: new(0.018f, 0.022f, 0.062f, 1f),
        HorizonBg: new(0.075f, 0.032f, 0.165f, 1f),
        PrimaryNeon: new(0.08f, 0.92f, 1.00f, 1f),      // Electric Cyan
        SecondaryNeon: new(1.00f, 0.18f, 0.66f, 1f),    // Tokyo Magenta
        HotAccent: new(0.62f, 0.36f, 1.00f, 1f),        // Ultraviolet
        TextCore: new(0.96f, 0.99f, 1.00f, 1f));

    private static readonly (float PrimaryHue, float SecondaryHue, float AccentHue)[] CuratedTriads =
    [
        (190f, 326f, 268f), // Electric Cyan + Tokyo Magenta + Ultraviolet
        (174f, 342f, 44f),  // Mint Cyber + Neon Rose + Electric Amber
        (206f, 292f, 152f), // Azure Laser + Hyper Violet + Acid Emerald
        (334f, 196f, 258f), // Hot Pink + Ice Cyan + Indigo
    ];

    /// <summary>
    /// 从专辑封面色板提取并霓虹化为高对比度日系电音配色（保证深邃背景与发光字体的极致可读性）。
    /// </summary>
    public static NeonPalette FromCoverColors(IReadOnlyList<EffectColor>? coverColors, EffectColor? userAccent, uint songSeed)
    {
        var triad = CuratedTriads[songSeed % (uint)CuratedTriads.Length];
        var primaryHue = triad.PrimaryHue;
        var secondaryHue = triad.SecondaryHue;
        var accentHue = triad.AccentHue;

        if (coverColors is { Count: > 0 })
        {
            var foundPrimary = false;
            var foundSecondary = false;
            for (var i = 0; i < coverColors.Count; i++)
            {
                var (h, s, v) = RgbToHsv(coverColors[i]);
                if (s < 0.22f || v < 0.16f)
                    continue;
                if (!foundPrimary)
                {
                    primaryHue = h;
                    foundPrimary = true;
                }
                else if (!foundSecondary && HueDistance(h, primaryHue) >= 42f)
                {
                    secondaryHue = h;
                    foundSecondary = true;
                    break;
                }
            }

            if (foundPrimary && !foundSecondary)
                secondaryHue = (primaryHue + 145f) % 360f;
            if (foundPrimary)
                accentHue = (primaryHue + 235f) % 360f;
        }
        else if (userAccent is { } accent)
        {
            var (h, s, _) = RgbToHsv(accent);
            if (s >= 0.25f)
            {
                primaryHue = h;
                secondaryHue = (h + 142f) % 360f;
                accentHue = (h + 238f) % 360f;
            }
        }

        // Keep background ultra-deep and saturated in cool indigo/primary hue so additive neon glows pop cleanly.
        var bgHue = LerpHue(232f, primaryHue, 0.35f);
        var horizonHue = LerpHue(285f, secondaryHue, 0.45f);

        return new NeonPalette(
            DeepBg: HsvToRgb(bgHue, 0.72f, 0.065f),
            HorizonBg: HsvToRgb(horizonHue, 0.78f, 0.18f),
            PrimaryNeon: HsvToRgb(primaryHue, 0.88f, 1.00f),
            SecondaryNeon: HsvToRgb(secondaryHue, 0.86f, 1.00f),
            HotAccent: HsvToRgb(accentHue, 0.82f, 1.00f),
            TextCore: new EffectColor(0.97f, 0.99f, 1.00f, 1f));
    }

    private static (float H, float S, float V) RgbToHsv(EffectColor c)
    {
        var max = MathF.Max(c.R, MathF.Max(c.G, c.B));
        var min = MathF.Min(c.R, MathF.Min(c.G, c.B));
        var delta = max - min;
        float h = 0f;
        if (delta > 1e-4f)
        {
            if (max == c.R) h = 60f * (((c.G - c.B) / delta) % 6f);
            else if (max == c.G) h = 60f * ((c.B - c.R) / delta + 2f);
            else h = 60f * ((c.R - c.G) / delta + 4f);
            if (h < 0f) h += 360f;
        }
        var s = max > 1e-4f ? delta / max : 0f;
        return (h, s, max);
    }

    private static EffectColor HsvToRgb(float h, float s, float v)
    {
        h = ((h % 360f) + 360f) % 360f;
        var c = v * s;
        var x = c * (1f - MathF.Abs((h / 60f) % 2f - 1f));
        var m = v - c;
        (float r, float g, float b) = h switch
        {
            < 60f => (c, x, 0f),
            < 120f => (x, c, 0f),
            < 180f => (0f, c, x),
            < 240f => (0f, x, c),
            < 300f => (x, 0f, c),
            _ => (c, 0f, x),
        };
        return new EffectColor(r + m, g + m, b + m, 1f);
    }

    private static float HueDistance(float a, float b)
    {
        var d = MathF.Abs(a - b) % 360f;
        return d > 180f ? 360f - d : d;
    }

    private static float LerpHue(float a, float b, float t)
    {
        var diff = ((b - a + 540f) % 360f) - 180f;
        return (a + diff * t + 360f) % 360f;
    }
}

public sealed record NeonSongContext(
    string TrackId,
    IReadOnlyList<NeonLine> Lines,
    NeonSongMetadata Metadata,
    string FontFamily,
    NeonPalette Palette,
    double? DurationSeconds = null);
