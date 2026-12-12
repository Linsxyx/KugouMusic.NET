using System;

// Koma 90/8/2 版画级克制配色系统：支持纸白高调版、暗墨版及副歌/模板反相极性，自动提纯专辑封面点睛单色

namespace AvaloniaSilkEffects.Koma;

public enum KomaColorMode
{
    /// <summary>高调纸白版画（参考日系文字 PV：90% 暖白纸面 + 8% 浓墨黑 + 2% 点睛色）。</summary>
    PaperWhite,
    /// <summary>暗调炭墨版画（90% 深炭黑 + 8% 纸白字 + 2% 封面高纯度点睛色）。</summary>
    CharcoalInk,
}

public readonly record struct KomaPalette(
    EffectColor Paper,
    EffectColor PaperEdge,
    EffectColor Ink,
    EffectColor MutedInk,
    EffectColor GhostInk,
    EffectColor Shadow,
    EffectColor Accent,
    bool IsDark)
{
    public static KomaPalette Create(KomaColorMode mode, EffectColor? coverAccent = null)
    {
        var accent = RefineSpotAccent(coverAccent, mode == KomaColorMode.CharcoalInk);
        return mode == KomaColorMode.CharcoalInk
            ? new KomaPalette(
                Paper: new EffectColor(0.068f, 0.072f, 0.084f, 1f),
                PaperEdge: new EffectColor(0.032f, 0.035f, 0.044f, 1f),
                Ink: new EffectColor(0.955f, 0.952f, 0.938f, 1f),
                MutedInk: new EffectColor(0.56f, 0.58f, 0.62f, 1f),
                GhostInk: new EffectColor(0.24f, 0.25f, 0.29f, 1f),
                Shadow: new EffectColor(0f, 0f, 0f, 0.42f),
                Accent: accent,
                IsDark: true)
            : new KomaPalette(
                Paper: new EffectColor(0.975f, 0.974f, 0.966f, 1f),
                PaperEdge: new EffectColor(0.865f, 0.870f, 0.882f, 1f),
                Ink: new EffectColor(0.055f, 0.058f, 0.068f, 1f),
                MutedInk: new EffectColor(0.42f, 0.44f, 0.48f, 1f),
                GhostInk: new EffectColor(0.76f, 0.77f, 0.79f, 1f),
                Shadow: new EffectColor(0.10f, 0.11f, 0.14f, 0.22f),
                Accent: accent,
                IsDark: false);
    }

    /// <summary>返回反相极性色板，用于模板斜切半屏反相与段落反相切换。</summary>
    public KomaPalette Inverted() => Create(IsDark ? KomaColorMode.PaperWhite : KomaColorMode.CharcoalInk, Accent);

    /// <summary>在两个色板之间做平滑光学插值，彻底消除切句时 1 帧黑白硬闪屏。</summary>
    public static KomaPalette Lerp(in KomaPalette a, in KomaPalette b, float t)
    {
        var k = Math.Clamp(t, 0f, 1f);
        if (k <= 0.001f) return a;
        if (k >= 0.999f) return b;
        return new KomaPalette(
            Paper: LerpColor(a.Paper, b.Paper, k),
            PaperEdge: LerpColor(a.PaperEdge, b.PaperEdge, k),
            Ink: LerpColor(a.Ink, b.Ink, k),
            MutedInk: LerpColor(a.MutedInk, b.MutedInk, k),
            GhostInk: LerpColor(a.GhostInk, b.GhostInk, k),
            Shadow: LerpColor(a.Shadow, b.Shadow, k),
            Accent: LerpColor(a.Accent, b.Accent, k),
            IsDark: k < 0.5f ? a.IsDark : b.IsDark);
    }

    private static EffectColor LerpColor(EffectColor a, EffectColor b, float t) =>
        new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, a.A + (b.A - a.A) * t);

    /// <summary>
    /// 提纯封面/主题点睛色：保证高饱和、无脏灰感；若输入色过暗或接近黑白灰，则回落到经典印刷铬黄。
    /// </summary>
    private static EffectColor RefineSpotAccent(EffectColor? raw, bool darkBg)
    {
        if (raw is not { } c)
            return darkBg ? new EffectColor(0.96f, 0.79f, 0.24f, 1f) : new EffectColor(0.90f, 0.72f, 0.14f, 1f);

        RgbToHsl(c.R, c.G, c.B, out var h, out var s, out var l);
        if (s < 0.16f || l < 0.08f || l > 0.94f)
            return darkBg ? new EffectColor(0.96f, 0.79f, 0.24f, 1f) : new EffectColor(0.90f, 0.72f, 0.14f, 1f);

        var targetS = Math.Clamp(MathF.Max(s * 1.18f, 0.68f), 0.68f, 0.92f);
        var targetL = darkBg ? Math.Clamp(l, 0.56f, 0.72f) : Math.Clamp(l, 0.44f, 0.58f);
        HslToRgb(h, targetS, targetL, out var r, out var g, out var b);
        return new EffectColor(r, g, b, 1f);
    }

    private static void RgbToHsl(float r, float g, float b, out float h, out float s, out float l)
    {
        var max = MathF.Max(r, MathF.Max(g, b));
        var min = MathF.Min(r, MathF.Min(g, b));
        l = (max + min) * 0.5f;
        var d = max - min;
        if (d < 1e-5f)
        {
            h = 0f;
            s = 0f;
            return;
        }
        s = l > 0.5f ? d / (2f - max - min) : d / (max + min);
        if (max == r) h = ((g - b) / d + (g < b ? 6f : 0f)) / 6f;
        else if (max == g) h = ((b - r) / d + 2f) / 6f;
        else h = ((r - g) / d + 4f) / 6f;
    }

    private static void HslToRgb(float h, float s, float l, out float r, out float g, out float b)
    {
        if (s <= 1e-5f)
        {
            r = g = b = l;
            return;
        }
        var q = l < 0.5f ? l * (1f + s) : l + s - l * s;
        var p = 2f * l - q;
        r = HueToRgb(p, q, h + 1f / 3f);
        g = HueToRgb(p, q, h);
        b = HueToRgb(p, q, h - 1f / 3f);
    }

    private static float HueToRgb(float p, float q, float t)
    {
        if (t < 0f) t += 1f;
        if (t > 1f) t -= 1f;
        if (t < 1f / 6f) return p + (q - p) * 6f * t;
        if (t < 0.5f) return q;
        if (t < 2f / 3f) return p + (q - p) * (2f / 3f - t) * 6f;
        return p;
    }
}
