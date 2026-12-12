using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using AvaloniaSilkEffects.Engine;

// Koma 非直条平面排版导演引擎：将视觉词组编排为 6 套日系文字 PV 构图，并自动挂载贴字微装饰件、纸卡线框与大底字

namespace AvaloniaSilkEffects.Koma;

internal sealed record KomaGlyphPlacement(
    string Glyph,
    Vector2 Position,
    float FontSize,
    int FontWeight,
    float Rotation,
    KomaGlyphStyle Style,
    double StartTime,
    double EndTime,
    int ClusterIndex,
    int OrderInShot,
    bool UseBlockReveal,
    float DepthOffset,
    bool AlignToBaseline = true);

internal sealed record KomaCardPlacement(
    Vector2 Center,
    Vector2 Size,
    float Rotation,
    bool FilledInk,
    bool DashedBorder,
    double StartTime,
    float DepthOffset);

internal enum KomaOrnamentKind
{
    /// <summary>挂在字脚的竖排细笔刷/条码排线。</summary>
    HatchBars,
    /// <summary>双线同心半圆弧。</summary>
    DoubleArc,
    /// <summary>半调波点矩阵（含 2% 点睛色点缀）。</summary>
    HalftoneWedge,
    /// <summary>平面排版参考虚线 / 裁切刻度。</summary>
    DashedGuide,
    /// <summary>交错双正弦波纹（DNA/弹簧线）。</summary>
    InterlacedSine,
    /// <summary>实心节拍方块（■），收束词尾或充当光标强调。</summary>
    SolidBlock,
    /// <summary>十字星标 / 细对角刻度。</summary>
    CrossMark,
}

internal sealed record KomaOrnamentPlacement(
    KomaOrnamentKind Kind,
    Vector2 Position,
    Vector2 Size,
    float Rotation,
    double StartTime,
    bool UseAccent,
    float DepthOffset);

internal sealed record KomaHorizonArc(
    Vector2 Center,
    float Radius,
    float Thickness,
    float StartAngle,
    float SweepAngle,
    bool UseAccent);

internal readonly record struct KomaStencilCut(
    Vector2 Origin,
    Vector2 Direction,
    float Width,
    bool Enabled);

internal sealed class KomaShotLayout
{
    public required IReadOnlyList<KomaGlyphPlacement> Glyphs { get; init; }
    public required IReadOnlyList<KomaCardPlacement> Cards { get; init; }
    public required IReadOnlyList<KomaOrnamentPlacement> Ornaments { get; init; }
    public KomaGlyphPlacement? GhostWatermark { get; init; }
    public KomaHorizonArc? HorizonArc { get; init; }
    public KomaStencilCut StencilCut { get; init; }
    public Vector2 HeroCenter { get; init; }
    public float HeroDepth { get; init; }
    public float HeroRadius { get; init; }
}

/// <summary>
/// 根据镜头构图原型在标准设计坐标系（1280x720，原点居中）内生成非直条平面排版。
/// </summary>
internal static class KomaLayoutEngine
{
    public const float DesignWidth = 1280f;
    public const float DesignHeight = 720f;

    private readonly record struct BoxBounds(Vector2 Min, Vector2 Max)
    {
        public Vector2 Center => (Min + Max) * 0.5f;
        public Vector2 Size => Max - Min;
        public bool IsValid => Max.X > Min.X && Max.Y > Min.Y;
    }

    public static KomaShotLayout Build(KomaShot shot, VectorGlyphAtlas atlas, string fontFamily)
    {
        var rng = new DeterministicRandom(shot.VariantSeed);
        var glyphs = new List<KomaGlyphPlacement>(32);
        var cards = new List<KomaCardPlacement>(4);
        var ornaments = new List<KomaOrnamentPlacement>(12);
        KomaGlyphPlacement? ghost = null;
        KomaHorizonArc? horizonArc = null;
        var stencilCut = new KomaStencilCut(Vector2.Zero, new Vector2(1, -0.35f), 0f, false);

        switch (shot.Composition)
        {
            case KomaCompositionKind.StaircasePivot:
                BuildStaircasePivot(shot, atlas, fontFamily, rng, glyphs, cards, ornaments, out ghost, out horizonArc);
                break;
            case KomaCompositionKind.HeroOrbital:
                BuildHeroOrbital(shot, atlas, fontFamily, rng, glyphs, cards, ornaments, out ghost, out horizonArc);
                break;
            case KomaCompositionKind.EditorialCardStack:
                BuildEditorialCardStack(shot, atlas, fontFamily, rng, glyphs, cards, ornaments, out ghost, out horizonArc);
                break;
            case KomaCompositionKind.DiagonalStagger:
                BuildDiagonalStagger(shot, atlas, fontFamily, rng, glyphs, cards, ornaments, out ghost, out horizonArc);
                break;
            case KomaCompositionKind.ArcSpine:
                BuildArcSpine(shot, atlas, fontFamily, rng, glyphs, cards, ornaments, out ghost, out horizonArc);
                break;
            case KomaCompositionKind.StencilSlash:
                BuildStencilSlash(shot, atlas, fontFamily, rng, glyphs, cards, ornaments, out ghost, out stencilCut);
                break;
        }

        ResolveClusterCollisions(glyphs, cards, ornaments);
        NormalizeIntoSafeStage(glyphs, cards, ornaments, ref ghost);

        // 定位主角爆发中心，用于砸屏冲击波环与星芒放射线精准定位
        var heroCenter = Vector2.Zero;
        var heroDepth = 90f;
        var heroRadius = 110f;
        var maxSize = 0f;
        foreach (var g in glyphs)
        {
            if (g.FontSize > maxSize)
            {
                maxSize = g.FontSize;
                heroCenter = g.Position;
                heroDepth = g.DepthOffset;
                heroRadius = g.FontSize * 0.65f;
            }
        }

        return new KomaShotLayout
        {
            Glyphs = glyphs,
            Cards = cards,
            Ornaments = ornaments,
            GhostWatermark = ghost,
            HorizonArc = horizonArc,
            StencilCut = stencilCut,
            HeroCenter = heroCenter,
            HeroDepth = heroDepth,
            HeroRadius = heroRadius,
        };
    }

    /// <summary>
    /// 招牌 L 形折角阶梯构图（直接致敬日系文字 PV：左上微斜竖排 → 中部倾框空心+实心混排 → 右下 90° 拐横排砸出主角大字 + 实心黑块 + 贴字饰件）。
    /// </summary>
    private static void BuildStaircasePivot(
        KomaShot shot,
        VectorGlyphAtlas atlas,
        string fontFamily,
        DeterministicRandom rng,
        List<KomaGlyphPlacement> glyphs,
        List<KomaCardPlacement> cards,
        List<KomaOrnamentPlacement> ornaments,
        out KomaGlyphPlacement? ghost,
        out KomaHorizonArc? horizonArc)
    {
        ghost = null;
        var order = 0;
        var flipSign = rng.NextSingle() < 0.25f ? -1f : 1f;
        var tiltLead = -0.17f * flipSign;   // 约 -10°
        var tiltBox = -0.16f * flipSign;    // 约 -9°
        var tiltHero = 0.12f * flipSign;    // 约 +7°

        var clusters = shot.Clusters;
        var cursor = new Vector2(-210f * flipSign, -210f);
        var boxAnchor = Vector2.Zero;
        var heroCenter = Vector2.Zero;
        var heroFontSize = 148f;

        for (var ci = 0; ci < clusters.Count; ci++)
        {
            var cluster = clusters[ci];
            var isVertical = ci < clusters.Count - 1 && cluster.Role is KomaClusterRole.Lead or KomaClusterRole.Boxed && !IsMostlyLatin(cluster);

            if (cluster.Role == KomaClusterRole.Lead)
            {
                var size = cluster.Units.Count > 3 ? 64f : 76f;
                var box = PlaceCluster(
                    cluster, ci, atlas, fontFamily,
                    origin: cursor,
                    fontSize: size,
                    fontWeight: 800,
                    rotation: tiltLead,
                    vertical: isVertical,
                    alternateOutline: false,
                    firstOutline: false,
                    forceStyle: KomaGlyphStyle.Solid,
                    blockReveal: false,
                    depthOffset: 10f,
                    glyphs, ref order);

                // 字脚垂挂竖排笔刷排线（截图 `ど` 底下同款）
                var foot = new Vector2(box.Center.X + 8f * flipSign, box.Max.Y + 32f);
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.HatchBars, foot, new Vector2(size * 0.56f, 66f), tiltLead,
                    cluster.EndTime - 0.08, UseAccent: false, DepthOffset: 4f));

                // 缝隙里的双线半圆弧
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.DoubleArc,
                    new Vector2(box.Max.X + 26f * flipSign, box.Max.Y + 26f),
                    new Vector2(36f, 36f),
                    -0.35f * flipSign,
                    cluster.EndTime, UseAccent: true, DepthOffset: 6f));

                cursor = new Vector2(box.Max.X + 78f * flipSign, box.Max.Y - 12f);
            }
            else if (cluster.Role == KomaClusterRole.Boxed)
            {
                var size = cluster.Units.Count > 3 ? 68f : 86f;
                var box = PlaceCluster(
                    cluster, ci, atlas, fontFamily,
                    origin: cursor,
                    fontSize: size,
                    fontWeight: 800,
                    rotation: tiltBox,
                    vertical: isVertical,
                    alternateOutline: false,
                    firstOutline: true, // 首字粗空心描边、次字高密度实心（截图 `実` + `は` 同款）
                    forceStyle: null,
                    blockReveal: false,
                    depthOffset: 24f,
                    glyphs, ref order);

                boxAnchor = box.Center;
                // 倾斜细黑线框纸片卡片
                cards.Add(new KomaCardPlacement(
                    Center: box.Center,
                    Size: box.Size + new Vector2(30f, 34f),
                    Rotation: tiltBox,
                    FilledInk: false,
                    DashedBorder: false,
                    StartTime: cluster.StartTime,
                    DepthOffset: 16f));

                // 贴在框左侧的半调波点小阵（带 2% 点睛色）
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.HalftoneWedge,
                    new Vector2(box.Min.X - 38f * flipSign, box.Max.Y - 34f),
                    new Vector2(46f, 74f),
                    tiltBox,
                    cluster.StartTime + 0.08, UseAccent: true, DepthOffset: 18f));

                // 90° 拐点：落到框的右下角准备横向砸出 Hero
                cursor = new Vector2(box.Max.X + 24f * flipSign, box.Max.Y - 10f);
            }
            else if (cluster.Role == KomaClusterRole.Hero)
            {
                var size = cluster.Units.Count == 1 ? 196f : cluster.Units.Count == 2 ? 146f : 108f;
                heroFontSize = size;
                var box = PlaceCluster(
                    cluster, ci, atlas, fontFamily,
                    origin: cursor,
                    fontSize: size,
                    fontWeight: 900,
                    rotation: tiltHero * 1.35f,
                    vertical: false,
                    alternateOutline: false,
                    firstOutline: false,
                    forceStyle: KomaGlyphStyle.Solid,
                    blockReveal: true,
                    depthOffset: 105f,
                    glyphs, ref order);

                heroCenter = box.Center;
                // 主角词顶部压一道排版虚线参考线
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.DashedGuide,
                    new Vector2(box.Center.X + 46f * flipSign, box.Min.Y - 14f),
                    new Vector2(box.Size.X + 180f, 16f),
                    -0.18f * flipSign,
                    cluster.StartTime, UseAccent: false, DepthOffset: 60f));

                // 主角词下方挂交错双正弦波纹（截图 `魔ラ` 底下 XXXXX 同款）
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.InterlacedSine,
                    new Vector2(box.Center.X + 52f * flipSign, box.Max.Y + 26f),
                    new Vector2(MathF.Max(150f, box.Size.X + 90f), 38f),
                    -0.08f * flipSign,
                    cluster.StartTime + 0.06, UseAccent: false, DepthOffset: 50f));

                cursor = new Vector2(box.Max.X + 44f * flipSign, box.Center.Y - 12f);
            }
            else // Tail
            {
                var size = 66f;
                var box = PlaceCluster(
                    cluster, ci, atlas, fontFamily,
                    origin: cursor,
                    fontSize: size,
                    fontWeight: 700,
                    rotation: -0.09f * flipSign,
                    vertical: false,
                    alternateOutline: false,
                    firstOutline: false,
                    forceStyle: KomaGlyphStyle.Solid,
                    blockReveal: true,
                    depthOffset: 34f,
                    glyphs, ref order);

                // 词尾砸一个标志性的实心黑方块（截图最右侧 `■` 同款）
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.SolidBlock,
                    new Vector2(box.Max.X + 42f * flipSign, box.Center.Y),
                    new Vector2(56f, 64f),
                    -0.15f * flipSign,
                    cluster.Units[^1].StartTime + 0.06, UseAccent: false, DepthOffset: 38f));
            }
        }

        // 若没有 Tail 词组，依然在 Hero 右侧挂一个节拍实心色块增强平面收束
        if (clusters.Count > 0 && clusters[^1].Role == KomaClusterRole.Hero)
        {
            ornaments.Add(new KomaOrnamentPlacement(
                KomaOrnamentKind.SolidBlock,
                new Vector2(heroCenter.X + heroFontSize * 0.92f * flipSign, heroCenter.Y - 12f),
                new Vector2(52f, 58f),
                -0.14f * flipSign,
                clusters[^1].EndTime - 0.04, UseAccent: true, DepthOffset: 36f));
        }

        // 背后 3.1x 巨大淡灰空心底字（强烈纵深视差，敢于局部出血出画）
        if (shot.HasHeroWatermark)
        {
            var wmCenter = boxAnchor != Vector2.Zero
                ? Vector2.Lerp(boxAnchor, heroCenter, 0.55f) + new Vector2(28f * flipSign, -16f)
                : heroCenter + new Vector2(24f * flipSign, -20f);
            ghost = new KomaGlyphPlacement(
                shot.HeroGlyph, wmCenter, heroFontSize * 2.85f, 900,
                -0.14f * flipSign, KomaGlyphStyle.GhostWatermark,
                shot.StartTime, shot.EndTime, 0, -1, false, -145f);
        }

        // 顶部巨型构图黑弧（截图顶部横贯画面的弧线留白框）
        horizonArc = new KomaHorizonArc(
            Center: new Vector2(0f, -1580f),
            Radius: 1275f,
            Thickness: 18f,
            StartAngle: MathF.PI * 0.34f,
            SweepAngle: MathF.PI * 0.32f,
            UseAccent: false);
    }

    /// <summary>主角大字居中偏侧锚定 + 上下紧凑环绕副词组 + 裁切参考线。</summary>
    private static void BuildHeroOrbital(
        KomaShot shot,
        VectorGlyphAtlas atlas,
        string fontFamily,
        DeterministicRandom rng,
        List<KomaGlyphPlacement> glyphs,
        List<KomaCardPlacement> cards,
        List<KomaOrnamentPlacement> ornaments,
        out KomaGlyphPlacement? ghost,
        out KomaHorizonArc? horizonArc)
    {
        ghost = null;
        var order = 0;
        var sign = rng.NextSingle() < 0.5f ? 1f : -1f;
        var clusters = shot.Clusters;

        var heroIdx = 0;
        for (var i = 0; i < clusters.Count; i++)
            if (clusters[i].Role == KomaClusterRole.Hero) { heroIdx = i; break; }

        var heroCluster = clusters[heroIdx];
        var heroSize = heroCluster.Units.Count == 1 ? 245f : heroCluster.Units.Count == 2 ? 172f : 124f;
        var heroBox = PlaceCluster(
            heroCluster, heroIdx, atlas, fontFamily,
            origin: new Vector2(-heroSize * 0.45f, -18f),
            fontSize: heroSize,
            fontWeight: 900,
            rotation: 0.13f * sign,
            vertical: false,
            alternateOutline: heroCluster.Units.Count >= 2,
            firstOutline: false,
            forceStyle: null,
            blockReveal: true,
            depthOffset: 110f,
            glyphs, ref order);

        // 左上贴边引导组
        var topCursor = new Vector2(heroBox.Min.X - 42f, heroBox.Min.Y - 96f);
        for (var i = 0; i < heroIdx; i++)
        {
            var c = clusters[i];
            var box = PlaceCluster(
                c, i, atlas, fontFamily,
                origin: topCursor,
                fontSize: 56f,
                fontWeight: 800,
                rotation: -0.07f * sign,
                vertical: false,
                alternateOutline: false,
                firstOutline: false,
                forceStyle: KomaGlyphStyle.Solid,
                blockReveal: false,
                depthOffset: 18f,
                glyphs, ref order);

            cards.Add(new KomaCardPlacement(
                box.Center, box.Size + new Vector2(24f, 18f), -0.07f * sign,
                FilledInk: false, DashedBorder: true, StartTime: c.StartTime, DepthOffset: 12f));
            topCursor = new Vector2(box.Max.X + 26f, box.Min.Y - 10f);
        }

        // 右下贴边收尾组（仅在最后一个收尾组末尾加实心方块，避免多组时方块压字）
        var botCursor = new Vector2(heroBox.Center.X - 24f, heroBox.Max.Y + 46f);
        for (var i = heroIdx + 1; i < clusters.Count; i++)
        {
            var c = clusters[i];
            var box = PlaceCluster(
                c, i, atlas, fontFamily,
                origin: botCursor,
                fontSize: 60f,
                fontWeight: 800,
                rotation: -0.05f * sign,
                vertical: false,
                alternateOutline: true,
                firstOutline: true,
                forceStyle: null,
                blockReveal: true,
                depthOffset: 28f,
                glyphs, ref order);

            if (i == clusters.Count - 1)
            {
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.SolidBlock,
                    new Vector2(box.Max.X + 46f, box.Center.Y),
                    new Vector2(44f, 44f), 0.12f * sign, c.Units[^1].StartTime + 0.05, UseAccent: true, DepthOffset: 30f));
            }
            botCursor = new Vector2(box.Max.X + 26f, box.Center.Y);
        }

        // 环绕装饰：半调点阵 + 十字准星 + 排版参考虚线
        ornaments.Add(new KomaOrnamentPlacement(
            KomaOrnamentKind.HalftoneWedge,
            new Vector2(heroBox.Max.X + 54f, heroBox.Min.Y + 18f),
            new Vector2(60f, 80f), 0.08f * sign, shot.StartTime + 0.08, UseAccent: true, DepthOffset: 15f));
        ornaments.Add(new KomaOrnamentPlacement(
            KomaOrnamentKind.DashedGuide,
            new Vector2(heroBox.Center.X, heroBox.Max.Y + 14f),
            new Vector2(heroBox.Size.X + 180f, 12f), 0.04f * sign, shot.StartTime, UseAccent: false, DepthOffset: 22f));
        ornaments.Add(new KomaOrnamentPlacement(
            KomaOrnamentKind.CrossMark,
            new Vector2(heroBox.Min.X - 58f, heroBox.Max.Y + 26f),
            new Vector2(28f, 28f), 0.25f, shot.StartTime + 0.05, UseAccent: false, DepthOffset: 20f));

        if (shot.HasHeroWatermark)
        {
            ghost = new KomaGlyphPlacement(
                shot.HeroGlyph, heroBox.Center + new Vector2(-18f * sign, -14f),
                heroSize * 2.4f, 900, -0.09f * sign, KomaGlyphStyle.GhostWatermark,
                shot.StartTime, shot.EndTime, 0, -1, false, -70f);
        }

        horizonArc = new KomaHorizonArc(
            Center: new Vector2(780f * sign, 560f),
            Radius: 680f,
            Thickness: 10f,
            StartAngle: sign > 0 ? MathF.PI * 0.95f : -MathF.PI * 0.35f,
            SweepAngle: MathF.PI * 0.45f,
            UseAccent: false);
    }

    /// <summary>杂志剪贴卡叠层：白卡黑字与黑卡白字交错拼接，带软投影与交错波浪线。</summary>
    private static void BuildEditorialCardStack(
        KomaShot shot,
        VectorGlyphAtlas atlas,
        string fontFamily,
        DeterministicRandom rng,
        List<KomaGlyphPlacement> glyphs,
        List<KomaCardPlacement> cards,
        List<KomaOrnamentPlacement> ornaments,
        out KomaGlyphPlacement? ghost,
        out KomaHorizonArc? horizonArc)
    {
        ghost = null;
        horizonArc = null;
        var order = 0;
        var clusters = shot.Clusters;
        var y = -(clusters.Count - 1) * 56f;
        var tiltDir = rng.NextSingle() < 0.5f ? 1f : -1f;

        for (var i = 0; i < clusters.Count; i++)
        {
            var c = clusters[i];
            var isHero = c.Role == KomaClusterRole.Hero;
            var isDarkCard = isHero || (i % 2 == 1);
            var rot = (i % 2 == 0 ? -0.11f : 0.08f) * tiltDir;
            var xOffset = (i % 2 == 0 ? -90f : 70f) * tiltDir;
            var fontSize = isHero ? 104f : 72f;
            var measuredW = MeasureClusterWidth(c, atlas, fontFamily, fontSize, isHero ? 900 : 800);

            var box = PlaceCluster(
                c, i, atlas, fontFamily,
                origin: new Vector2(xOffset - measuredW * 0.5f, y),
                fontSize: fontSize,
                fontWeight: isHero ? 900 : 800,
                rotation: rot,
                vertical: false,
                alternateOutline: false,
                firstOutline: !isDarkCard && c.Units.Count >= 2,
                forceStyle: isDarkCard ? KomaGlyphStyle.InvertedSolid : null,
                blockReveal: isHero,
                depthOffset: 16f + i * 14f,
                glyphs, ref order);

            cards.Add(new KomaCardPlacement(
                box.Center,
                box.Size + new Vector2(44f, 30f),
                rot,
                FilledInk: isDarkCard,
                DashedBorder: !isDarkCard && i == 0,
                StartTime: c.StartTime,
                DepthOffset: 12f + i * 14f));

            if (isHero)
            {
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.InterlacedSine,
                    new Vector2(box.Max.X + 46f, box.Max.Y + 18f),
                    new Vector2(124f, 30f), rot, c.StartTime + 0.06, UseAccent: true, DepthOffset: 34f));
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.DoubleArc,
                    new Vector2(box.Min.X - 38f, box.Min.Y - 12f),
                    new Vector2(36f, 36f), rot + 0.6f, c.StartTime, UseAccent: false, DepthOffset: 24f));
            }

            var nextFontSize = i + 1 < clusters.Count
                ? (clusters[i + 1].Role == KomaClusterRole.Hero ? 104f : 72f)
                : fontSize;
            y += (fontSize + nextFontSize) * 0.5f + 56f;
        }

        if (shot.HasHeroWatermark)
        {
            ghost = new KomaGlyphPlacement(
                shot.HeroGlyph, new Vector2(120f * tiltDir, -20f),
                310f, 900, 0.14f * tiltDir, KomaGlyphStyle.GhostWatermark,
                shot.StartTime, shot.EndTime, 0, -1, false, -60f);
        }
    }

    /// <summary>多层错落阶梯构图：沿陡峭对角轴分 2~3 层阶梯咬合（绝不拉成长条横幅出屏），虚实混排 + 字脚排线 + 导轨虚线。</summary>
    private static void BuildDiagonalStagger(
        KomaShot shot,
        VectorGlyphAtlas atlas,
        string fontFamily,
        DeterministicRandom rng,
        List<KomaGlyphPlacement> glyphs,
        List<KomaCardPlacement> cards,
        List<KomaOrnamentPlacement> ornaments,
        out KomaGlyphPlacement? ghost,
        out KomaHorizonArc? horizonArc)
    {
        ghost = null;
        var order = 0;
        var slopeSign = rng.NextSingle() < 0.5f ? 1f : -1f;
        var baseRot = -0.14f * slopeSign;
        var count = shot.Clusters.Count;
        var heroCenter = Vector2.Zero;
        var y = -(count - 1) * 62f;
        var lastBoxMax = Vector2.Zero;

        for (var i = 0; i < count; i++)
        {
            var c = shot.Clusters[i];
            var isHero = c.Role == KomaClusterRole.Hero;
            var fontSize = isHero
                ? (c.Units.Count <= 2 ? 148f : 118f)
                : (c.Units.Count >= 4 ? 66f : 76f);
            var rot = baseRot + (i % 2 == 0 ? -0.04f : 0.06f);
            // 沿对角阶梯逐层错开 X 位置，形成紧凑立体的斜向雕塑团块，而不是拉成 1700px 宽的直条
            var frac = count == 1 ? 0f : (i / (float)(count - 1) - 0.5f);
            var rowCenterX = frac * 220f * slopeSign + (i % 2 == 0 ? -45f : 45f);
            var measuredW = MeasureClusterWidth(c, atlas, fontFamily, fontSize, isHero ? 900 : 800);

            var box = PlaceCluster(
                c, i, atlas, fontFamily,
                origin: new Vector2(rowCenterX - measuredW * 0.5f, y),
                fontSize: fontSize,
                fontWeight: isHero ? 900 : 800,
                rotation: rot,
                vertical: false,
                alternateOutline: !isHero,
                firstOutline: false,
                forceStyle: isHero ? KomaGlyphStyle.Solid : null,
                blockReveal: isHero,
                depthOffset: isHero ? 88f : 22f + i * 14f,
                glyphs, ref order);

            lastBoxMax = new Vector2(box.Max.X, box.Center.Y);

            if (isHero)
            {
                heroCenter = box.Center;
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.HatchBars,
                    new Vector2(box.Min.X + 28f, box.Max.Y + 34f),
                    new Vector2(54f, 62f), rot, c.StartTime, UseAccent: false, DepthOffset: 42f));
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.HalftoneWedge,
                    new Vector2(box.Max.X + 38f, box.Min.Y + 12f),
                    new Vector2(52f, 68f), rot, c.StartTime + 0.05, UseAccent: true, DepthOffset: 46f));
            }
            else if (i == 0)
            {
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.DashedGuide,
                    new Vector2(box.Center.X + 54f, box.Min.Y - 22f),
                    new Vector2(box.Size.X + 160f, 12f), baseRot, c.StartTime, UseAccent: false, DepthOffset: 16f));
            }

            var nextSize = i + 1 < count
                ? (shot.Clusters[i + 1].Role == KomaClusterRole.Hero ? 128f : 74f)
                : fontSize;
            y += (fontSize + nextSize) * 0.5f + 26f;
        }

        ornaments.Add(new KomaOrnamentPlacement(
            KomaOrnamentKind.SolidBlock,
            lastBoxMax + new Vector2(44f, 0f),
            new Vector2(44f, 48f), baseRot, shot.Clusters[^1].Units[^1].StartTime + 0.05, UseAccent: true, DepthOffset: 54f));

        if (shot.HasHeroWatermark)
        {
            ghost = new KomaGlyphPlacement(
                shot.HeroGlyph, heroCenter + new Vector2(-28f, -18f),
                320f, 900, baseRot * 0.5f, KomaGlyphStyle.GhostWatermark,
                shot.StartTime, shot.EndTime, 0, -1, false, -135f);
        }

        horizonArc = new KomaHorizonArc(
            Center: new Vector2(0f, 1620f),
            Radius: 1320f,
            Thickness: 14f,
            StartAngle: -MathF.PI * 0.66f,
            SweepAngle: MathF.PI * 0.32f,
            UseAccent: false);
    }

    /// <summary>巨弧依附构图：大半径弧带切过画面边缘，词组沿弧线切线方向展开。</summary>
    private static void BuildArcSpine(
        KomaShot shot,
        VectorGlyphAtlas atlas,
        string fontFamily,
        DeterministicRandom rng,
        List<KomaGlyphPlacement> glyphs,
        List<KomaCardPlacement> cards,
        List<KomaOrnamentPlacement> ornaments,
        out KomaGlyphPlacement? ghost,
        out KomaHorizonArc? horizonArc)
    {
        ghost = null;
        var order = 0;
        var topArc = rng.NextSingle() < 0.6f;
        var arcCenter = new Vector2(0f, topArc ? -1120f : 1120f);
        var arcRadius = 920f;

        horizonArc = new KomaHorizonArc(
            Center: arcCenter,
            Radius: arcRadius,
            Thickness: 22f,
            StartAngle: topArc ? MathF.PI * 0.25f : -MathF.PI * 0.75f,
            SweepAngle: MathF.PI * 0.50f,
            UseAccent: false);

        var count = shot.Clusters.Count;
        var spreadAngle = MathF.Min(0.42f, 0.13f * count);
        var baseAngle = topArc ? MathF.PI * 0.5f : -MathF.PI * 0.5f;
        var textRadius = arcRadius + (topArc ? 155f : 145f);

        // 按实际测量宽度决定是否分层沿同心弧错落排布（防止长英文/长中文词组挤在同一条弧弦上叠成一团）
        var yStep = 0f;
        for (var i = 0; i < count; i++)
        {
            var c = shot.Clusters[i];
            var frac = count == 1 ? 0f : (i / (float)(count - 1) - 0.5f);
            var theta = baseAngle - frac * spreadAngle * (topArc ? 1f : -1f);
            var isHero = c.Role == KomaClusterRole.Hero;
            var size = isHero ? 116f : 72f;
            var measuredW = MeasureClusterWidth(c, atlas, fontFamily, size, isHero ? 900 : 800);

            // 同心弧分层：每组沿半径微步错开并带自然弧切线倾角，允许极轻边缘交错，绝不互相踩字
            var radialShift = (i - (count - 1) * 0.5f) * (size * 1.18f) * (topArc ? 1f : -1f);
            var pt = arcCenter + new Vector2(MathF.Cos(theta), MathF.Sin(theta)) * (textRadius + radialShift);
            var tangentRot = (theta - baseAngle) * 0.72f;
            var rightVec = new Vector2(MathF.Cos(tangentRot), MathF.Sin(tangentRot));

            var box = PlaceCluster(
                c, i, atlas, fontFamily,
                origin: pt - rightVec * (measuredW * 0.5f) + new Vector2(0f, yStep * 0.08f),
                fontSize: size,
                fontWeight: isHero ? 900 : 800,
                rotation: tangentRot,
                vertical: false,
                alternateOutline: false,
                firstOutline: !isHero && i % 2 == 1,
                forceStyle: isHero ? KomaGlyphStyle.Solid : null,
                blockReveal: isHero,
                depthOffset: 24f + i * 16f,
                glyphs, ref order);

            if (isHero)
            {
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.InterlacedSine,
                    new Vector2(box.Center.X, box.Max.Y + 30f),
                    new Vector2(box.Size.X + 60f, 30f), tangentRot, c.StartTime + 0.05, UseAccent: true, DepthOffset: 24f));
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.DoubleArc,
                    new Vector2(box.Min.X - 36f, box.Min.Y - 12f),
                    new Vector2(36f, 36f), tangentRot, c.StartTime, UseAccent: false, DepthOffset: 18f));
            }
            yStep += size * 0.2f;
        }

        if (shot.HasHeroWatermark)
        {
            ghost = new KomaGlyphPlacement(
                shot.HeroGlyph, new Vector2(0f, topArc ? 50f : -50f),
                330f, 900, 0.06f, KomaGlyphStyle.GhostWatermark,
                shot.StartTime, shot.EndTime, 0, -1, false, -65f);
        }
    }

    /// <summary>硬件模板斜切反相构图：大斜角分割线横贯中央，词组跨线呈现黑底白字与白底黑字的极致平面张力。</summary>
    private static void BuildStencilSlash(
        KomaShot shot,
        VectorGlyphAtlas atlas,
        string fontFamily,
        DeterministicRandom rng,
        List<KomaGlyphPlacement> glyphs,
        List<KomaCardPlacement> cards,
        List<KomaOrnamentPlacement> ornaments,
        out KomaGlyphPlacement? ghost,
        out KomaStencilCut stencilCut)
    {
        ghost = null;
        var order = 0;
        var sign = rng.NextSingle() < 0.5f ? 1f : -1f;
        var angle = -0.32f * sign;
        var dir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));

        stencilCut = new KomaStencilCut(
            Origin: new Vector2(0f, 16f),
            Direction: dir,
            Width: 260f,
            Enabled: true);

        var y = -(shot.Clusters.Count - 1) * 58f;
        for (var i = 0; i < shot.Clusters.Count; i++)
        {
            var c = shot.Clusters[i];
            var isHero = c.Role == KomaClusterRole.Hero;
            var size = isHero ? 136f : 80f;
            var xOffset = (i % 2 == 0 ? -120f : 60f) * sign;
            var measuredW = MeasureClusterWidth(c, atlas, fontFamily, size, 900);

            var box = PlaceCluster(
                c, i, atlas, fontFamily,
                origin: new Vector2(xOffset - measuredW * 0.5f, y),
                fontSize: size,
                fontWeight: 900,
                rotation: angle * 0.35f,
                vertical: false,
                alternateOutline: false,
                firstOutline: !isHero && i == 0,
                forceStyle: isHero ? KomaGlyphStyle.Solid : null,
                blockReveal: isHero,
                depthOffset: 24f + i * 10f,
                glyphs, ref order);

            if (isHero)
            {
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.SolidBlock,
                    new Vector2(box.Max.X + 40f, box.Center.Y),
                    new Vector2(52f, 52f), angle, c.StartTime + 0.04, UseAccent: true, DepthOffset: 36f));
                ornaments.Add(new KomaOrnamentPlacement(
                    KomaOrnamentKind.CrossMark,
                    new Vector2(box.Min.X - 46f, box.Min.Y),
                    new Vector2(28f, 28f), 0f, c.StartTime, UseAccent: true, DepthOffset: 30f));
            }
            y += size * 1.24f;
        }

        if (shot.HasHeroWatermark)
        {
            ghost = new KomaGlyphPlacement(
                shot.HeroGlyph, new Vector2(18f * sign, 0f),
                360f, 900, angle * 0.4f, KomaGlyphStyle.GhostWatermark,
                shot.StartTime, shot.EndTime, 0, -1, false, -55f);
        }
    }

    private static BoxBounds PlaceCluster(
        KomaClusterSpec cluster,
        int clusterIndex,
        VectorGlyphAtlas atlas,
        string fontFamily,
        Vector2 origin,
        float fontSize,
        int fontWeight,
        float rotation,
        bool vertical,
        bool alternateOutline,
        bool firstOutline,
        KomaGlyphStyle? forceStyle,
        bool blockReveal,
        float depthOffset,
        List<KomaGlyphPlacement> target,
        ref int order)
    {
        var cos = MathF.Cos(rotation);
        var sin = MathF.Sin(rotation);
        var right = new Vector2(cos, sin);
        var down = new Vector2(-sin, cos);

        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        var localCursor = Vector2.Zero;
        var glyphIdxInCluster = 0;

        for (var uIndex = 0; uIndex < cluster.Units.Count; uIndex++)
        {
            var unit = cluster.Units[uIndex];
            var style = forceStyle ??
                (firstOutline && uIndex == 0 ? KomaGlyphStyle.Outline
                : alternateOutline && (uIndex % 2 == 1) ? KomaGlyphStyle.Outline
                : KomaGlyphStyle.Solid);

            if (unit.IsWordUnit && unit.Text.Length > 1)
            {
                // 英文整词按单字连续紧排，整体共享单词时间戳，且不拆行错乱
                var e = StringInfo.GetTextElementEnumerator(unit.Text);
                while (e.MoveNext())
                {
                    var gText = e.GetTextElement();
                    var m = atlas.GetOrAdd(gText, fontFamily, fontWeight, preferJapanese: false);
                    var adv = MathF.Max(0.32f, m.Advance) * fontSize * 0.96f;
                    var worldPos = origin + right * (localCursor.X + adv * 0.5f) + down * localCursor.Y;

                    target.Add(new KomaGlyphPlacement(
                        gText, worldPos, fontSize, fontWeight, rotation, style,
                        unit.StartTime, unit.EndTime, clusterIndex, order++,
                        blockReveal && glyphIdxInCluster == 0, depthOffset, AlignToBaseline: true));

                    ExpandBounds(ref min, ref max, worldPos, fontSize * 0.55f, fontSize * 0.55f);
                    localCursor.X += adv;
                    glyphIdxInCluster++;
                }
                localCursor.X += fontSize * 0.34f;
            }
            else
            {
                var isJp = unit.Text.Length > 0 && unit.Text[0] is (>= '\u3040' and <= '\u30FF');
                var m = atlas.GetOrAdd(unit.Text, fontFamily, fontWeight, preferJapanese: isJp);
                var stepX = MathF.Max(0.76f, m.Advance) * fontSize * 1.05f;
                var stepY = fontSize * 1.06f;
                var worldPos = vertical
                    ? origin + right * localCursor.X + down * (localCursor.Y + stepY * 0.5f)
                    : origin + right * (localCursor.X + stepX * 0.5f) + down * localCursor.Y;

                target.Add(new KomaGlyphPlacement(
                    unit.Text, worldPos, fontSize, fontWeight, rotation, style,
                    unit.StartTime, unit.EndTime, clusterIndex, order++,
                    blockReveal && glyphIdxInCluster == 0, depthOffset, AlignToBaseline: !vertical));

                ExpandBounds(ref min, ref max, worldPos, fontSize * 0.54f, fontSize * 0.54f);

                if (vertical) localCursor.Y += stepY;
                else localCursor.X += stepX;
                glyphIdxInCluster++;
            }
        }

        if (!float.IsFinite(min.X))
            return new BoxBounds(origin, origin + new Vector2(fontSize, fontSize));

        return new BoxBounds(min, max);
    }

    /// <summary>精确预测量词组实际渲染宽度（正确支持多字母英文词与中日韩混排，杜绝估算偏差导致叠字）。</summary>
    private static float MeasureClusterWidth(KomaClusterSpec cluster, VectorGlyphAtlas atlas, string fontFamily, float fontSize, int fontWeight)
    {
        var width = 0f;
        for (var uIndex = 0; uIndex < cluster.Units.Count; uIndex++)
        {
            var unit = cluster.Units[uIndex];
            if (unit.IsWordUnit && unit.Text.Length > 1)
            {
                var e = StringInfo.GetTextElementEnumerator(unit.Text);
                while (e.MoveNext())
                {
                    var m = atlas.GetOrAdd(e.GetTextElement(), fontFamily, fontWeight, preferJapanese: false);
                    width += MathF.Max(0.32f, m.Advance) * fontSize * 0.96f;
                }
                if (uIndex + 1 < cluster.Units.Count)
                    width += fontSize * 0.34f;
            }
            else
            {
                var isJp = unit.Text.Length > 0 && unit.Text[0] is (>= '\u3040' and <= '\u30FF');
                var m = atlas.GetOrAdd(unit.Text, fontFamily, fontWeight, preferJapanese: isJp);
                width += MathF.Max(0.76f, m.Advance) * fontSize * 1.05f;
            }
        }
        return width;
    }

    /// <summary>
    /// 通用词组碰撞分离器：允许适度艺术性微重叠（约 8% 边缘轻吻），但凡超过阈值则沿最小分离轴自动推开，
    /// 并同步带动挂载在对应词组上的纸卡与微饰件，彻底杜绝任意语种/构图下字叠成一团。
    /// </summary>
    private static void ResolveClusterCollisions(
        List<KomaGlyphPlacement> glyphs,
        List<KomaCardPlacement> cards,
        List<KomaOrnamentPlacement> ornaments)
    {
        if (glyphs.Count <= 1) return;
        var maxCluster = -1;
        foreach (var g in glyphs)
            if (g.ClusterIndex > maxCluster) maxCluster = g.ClusterIndex;
        var clusterCount = maxCluster + 1;
        if (clusterCount <= 1) return;

        var mins = new Vector2[clusterCount];
        var maxs = new Vector2[clusterCount];
        var has = new bool[clusterCount];
        var deltas = new Vector2[clusterCount];

        void RecomputeBoxes()
        {
            for (var c = 0; c < clusterCount; c++)
            {
                mins[c] = new Vector2(float.PositiveInfinity);
                maxs[c] = new Vector2(float.NegativeInfinity);
                has[c] = false;
            }
            foreach (var g in glyphs)
            {
                var c = g.ClusterIndex;
                if (c < 0 || c >= clusterCount) continue;
                var pos = g.Position + deltas[c];
                // 略收紧字盒至 0.44x 字体尺寸，天然保留 ~10% 适度艺术边缘微重叠
                var half = new Vector2(g.FontSize * 0.44f, g.FontSize * 0.42f);
                mins[c] = Vector2.Min(mins[c], pos - half);
                maxs[c] = Vector2.Max(maxs[c], pos + half);
                has[c] = true;
            }
        }

        // 最多 4 轮迭代松弛即可彻底解开多重挤压
        for (var iter = 0; iter < 4; iter++)
        {
            RecomputeBoxes();
            var moved = false;
            for (var a = 0; a < clusterCount; a++)
            {
                if (!has[a]) continue;
                for (var b = a + 1; b < clusterCount; b++)
                {
                    if (!has[b]) continue;
                    var overlapX = MathF.Min(maxs[a].X, maxs[b].X) - MathF.Max(mins[a].X, mins[b].X);
                    var overlapY = MathF.Min(maxs[a].Y, maxs[b].Y) - MathF.Max(mins[a].Y, mins[b].Y);
                    if (overlapX <= 0f || overlapY <= 0f) continue;

                    // 优先纵向推开（保持横向阅读流，不把句子撑出左右屏幕）
                    var cA = (mins[a] + maxs[a]) * 0.5f;
                    var cB = (mins[b] + maxs[b]) * 0.5f;
                    if (overlapY <= overlapX * 1.35f)
                    {
                        var dirY = cB.Y >= cA.Y ? 1f : -1f;
                        var push = overlapY * 0.55f + 6f;
                        deltas[a].Y -= dirY * push * 0.45f;
                        deltas[b].Y += dirY * push * 0.55f;
                    }
                    else
                    {
                        var dirX = cB.X >= cA.X ? 1f : -1f;
                        var push = overlapX * 0.55f + 6f;
                        deltas[a].X -= dirX * push * 0.45f;
                        deltas[b].X += dirX * push * 0.55f;
                    }
                    moved = true;
                }
            }
            if (!moved) break;
        }

        // 检查是否有实际位移，同步更新字形、就近纸卡与就近微饰件
        var anyMoved = false;
        for (var c = 0; c < clusterCount; c++)
            if (deltas[c].LengthSquared() > 0.25f) { anyMoved = true; break; }
        if (!anyMoved) return;

        // 记录原始词组中心用于就近匹配卡片与饰件
        var origCenters = new Vector2[clusterCount];
        var origCounts = new int[clusterCount];
        foreach (var g in glyphs)
        {
            if (g.ClusterIndex >= 0 && g.ClusterIndex < clusterCount)
            {
                origCenters[g.ClusterIndex] += g.Position;
                origCounts[g.ClusterIndex]++;
            }
        }
        for (var c = 0; c < clusterCount; c++)
            if (origCounts[c] > 0) origCenters[c] /= origCounts[c];

        int NearestCluster(Vector2 pt)
        {
            var best = 0;
            var bestDist = float.PositiveInfinity;
            for (var c = 0; c < clusterCount; c++)
            {
                if (origCounts[c] == 0) continue;
                var d = Vector2.DistanceSquared(pt, origCenters[c]);
                if (d < bestDist) { bestDist = d; best = c; }
            }
            return best;
        }

        for (var i = 0; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            if (g.ClusterIndex >= 0 && g.ClusterIndex < clusterCount)
                glyphs[i] = g with { Position = g.Position + deltas[g.ClusterIndex] };
        }
        for (var i = 0; i < cards.Count; i++)
        {
            var ci = NearestCluster(cards[i].Center);
            cards[i] = cards[i] with { Center = cards[i].Center + deltas[ci] };
        }
        for (var i = 0; i < ornaments.Count; i++)
        {
            var ci = NearestCluster(ornaments[i].Position);
            ornaments[i] = ornaments[i] with { Position = ornaments[i].Position + deltas[ci] };
        }
    }

    /// <summary>允许巨字与构图大胆出血、贴近画幅张力边缘（舍弃过度保守的安全边距，换取 MAD 视觉霸屏感）。</summary>
    private static void NormalizeIntoSafeStage(
        List<KomaGlyphPlacement> glyphs,
        List<KomaCardPlacement> cards,
        List<KomaOrnamentPlacement> ornaments,
        ref KomaGlyphPlacement? ghost)
    {
        if (glyphs.Count == 0) return;
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);

        foreach (var g in glyphs)
            ExpandBounds(ref min, ref max, g.Position, g.FontSize * 0.50f, g.FontSize * 0.50f);
        foreach (var c in cards)
            ExpandBounds(ref min, ref max, c.Center, c.Size.X * 0.48f, c.Size.Y * 0.48f);

        var center = (min + max) * 0.5f;
        var size = max - min;
        var safeW = DesignWidth * 0.74f;
        var safeH = DesignHeight * 0.70f;
        var scale = MathF.Min(1.22f, MathF.Min(safeW / MathF.Max(1f, size.X), safeH / MathF.Max(1f, size.Y)));
        scale = Math.Clamp(scale, 0.36f, 1.22f);
        // 视觉重心略微上移 26px，避开底部悬浮播放条同时保留上边缘大方留白/出血张力
        var stageOffset = new Vector2(0f, -26f);

        for (var i = 0; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            glyphs[i] = g with
            {
                Position = (g.Position - center) * scale + stageOffset,
                FontSize = g.FontSize * scale,
            };
        }
        for (var i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            cards[i] = c with
            {
                Center = (c.Center - center) * scale + stageOffset,
                Size = c.Size * scale,
            };
        }
        for (var i = 0; i < ornaments.Count; i++)
        {
            var o = ornaments[i];
            ornaments[i] = o with
            {
                Position = (o.Position - center) * scale + stageOffset,
                Size = o.Size * scale,
            };
        }
        if (ghost is { } wm)
        {
            ghost = wm with
            {
                Position = (wm.Position - center) * scale + stageOffset,
                FontSize = wm.FontSize * scale,
                AlignToBaseline = false,
            };
        }
    }

    private static bool IsMostlyLatin(KomaClusterSpec cluster)
    {
        var latin = 0;
        foreach (var u in cluster.Units)
            if (u.IsWordUnit) latin++;
        return latin * 2 >= cluster.Units.Count;
    }

    private static void ExpandBounds(ref Vector2 min, ref Vector2 max, Vector2 center, float halfW, float halfH)
    {
        min = Vector2.Min(min, center - new Vector2(halfW, halfH));
        max = Vector2.Max(max, center + new Vector2(halfW, halfH));
    }
}
