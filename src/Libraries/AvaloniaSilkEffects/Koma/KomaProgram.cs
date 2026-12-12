using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using AvaloniaSilkEffects.Lyrics.Timing;

// Koma（帧画）MAD 导演编译器：编排高戏剧性入场特效、炸裂退场特效、暴烈 3D 切镜与非直条视觉词组

namespace AvaloniaSilkEffects.Koma;

public sealed record KomaWord(string Text, double StartTime, double EndTime);

public sealed record KomaLine(string Text, double StartTime, double EndTime, IReadOnlyList<KomaWord> Words);

public sealed record KomaSongMetadata(string? Title, string? Artist, string? Album);

public sealed record KomaTheme(
    string FontFamily,
    KomaColorMode ColorMode = KomaColorMode.PaperWhite,
    EffectColor? AccentColor = null,
    bool EnablePolarityFlips = true,
    float CameraIntensity = 1.0f,
    bool EnableKineticFx = true)
{
    public KomaPalette ResolvePalette() => KomaPalette.Create(ColorMode, AccentColor);
}

public sealed record KomaSongContext(
    string Seed,
    KomaProgram Program,
    KomaTheme Theme,
    KomaSongMetadata Metadata);

public enum KomaCompositionKind
{
    /// <summary>L 形折角阶梯：竖排垂线 → 倾框虚实混排 → 90° 拐角砸出巨型主角字 + 实心黑块收尾。</summary>
    StaircasePivot,
    /// <summary>巨字霸屏冲击：300px 级主角字斜切压屏甚至出血，配紧凑环绕副词与爆发饰件。</summary>
    HeroOrbital,
    /// <summary>杂志剪贴卡爆裂叠层：大倾角白卡与反相墨卡交错穿插，强立体阴影。</summary>
    EditorialCardStack,
    /// <summary>陡峭斜轴错落咬合：±22° 对角冲刺排版，实心与粗描边剧烈反差。</summary>
    DiagonalStagger,
    /// <summary>巨弧天际狂澜：超大黑弧斜切画面，词组沿弧切线高速排布。</summary>
    ArcSpine,
    /// <summary>硬件模板双极斜切：宽幅斜切反相带横贯视口，跨线字一半墨黑一半纸白。</summary>
    StencilSlash,
}

public enum KomaEntranceKind
{
    /// <summary>无痕遮罩滑出（AE 招牌文字 PV 入场）：字形从隐形基准切缝中丝滑升出，带速度剪切与细亮切线。</summary>
    MaskSlideUp,
    /// <summary>3D 丝带折纸展开：整组字形像折扇纸片绕前沿丝滑翻折展平，伴随顺次波浪延迟。</summary>
    RibbonUnfold,
    /// <summary>惯性丝滑滑移：沿词组切线方向带速度倾斜剪切滑入，两条极细空心线框残影追随合拢。</summary>
    KineticGlide,
    /// <summary>版画墨韵晕开：先勾勒出极细空心轮廓，卡点瞬间由斜向有机墨浪伴随点睛光边灌满实心。</summary>
    InkBloomUnfurl,
    /// <summary>双色拉帘快门揭示：墨黑+点睛色双层窄帘横扫过字面，文字随帘尾无缝裁切显露。</summary>
    ShutterSweep,
    /// <summary>3D 景深悬浮归位：字形从前后景深虚化态优雅漂移对焦，丝滑锁死到平面构图位。</summary>
    ElasticDriftSnap,
}

public enum KomaExitKind
{
    /// <summary>3D 炸裂飞散：整组字形在 3D 空间高速翻滚向外炸开，并迸发出数十片旋转几何碎片。</summary>
    ShatterExplode,
    /// <summary>斜切双半斩断：硬件模板一刀斜斩，上半画与下半画沿切线反向高速错开抽离。</summary>
    GuillotineSplit,
    /// <summary>超高速穿镜掠过：字形向镜头扑面冲来并急剧放大虚化色散，掠出画外。</summary>
    HyperZoomPast,
    /// <summary>故障条带撕裂：强烈 RGB 分离 + 多段水平撕裂闪白后抽离清屏。</summary>
    GlitchRip,
    /// <summary>余烬灼烧消解：SDF 噪点剧烈焚烧，边缘爆出高亮强调色焰边。</summary>
    InkBurnDissolve,
}

public enum KomaCameraCutKind
{
    /// <summary>丝滑甩镜滚转：柔顺弧形甩镜 + 适度滚转与轻微径向模糊。</summary>
    WhipRollCut,
    /// <summary>变焦穿刺推进：平滑拉高 FOV 推进穿镜，旧句自然失焦掠过。</summary>
    HyperZoomThrough,
    /// <summary>3D 轨道摆镜：镜头绕空间字阵优雅偏航甩弧，凸显前后深度视差。</summary>
    OrbitSwing,
    /// <summary>光学拉焦平移：平顺侧移配合景深拉焦与极细点睛光丝划过（无粗重扫屏矩形与硬闪屏）。</summary>
    RackFocusDrift,
}

public enum KomaGlyphStyle
{
    Solid,
    Outline,
    GhostWatermark,
    InvertedSolid,
    AccentSolid,
}

public enum KomaClusterRole
{
    Lead,
    Boxed,
    Hero,
    Tail,
}

public sealed record KomaUnitTiming(string Text, double StartTime, double EndTime, bool IsWordUnit);

public sealed record KomaClusterSpec(
    KomaClusterRole Role,
    IReadOnlyList<KomaUnitTiming> Units,
    double StartTime,
    double EndTime);

public sealed record KomaShot(
    int Index,
    KomaLine Line,
    IReadOnlyList<KomaClusterSpec> Clusters,
    KomaCompositionKind Composition,
    KomaEntranceKind Entrance,
    KomaExitKind Exit,
    KomaCameraCutKind CameraCut,
    bool InvertPolarity,
    bool PreferJapaneseFont,
    bool HasHeroWatermark,
    string HeroGlyph,
    double HeroHitTime,
    double StartTime,
    double EndTime,
    double RenderEndTime,
    double GapBefore,
    double GapAfter,
    Vector3 StagePosition,
    Vector3 StageEulerRadians,
    uint VariantSeed);

public sealed class KomaProgram
{
    public required IReadOnlyList<KomaShot> Shots { get; init; }

    public int ShotIndexAt(double time)
    {
        if (Shots.Count == 0) return -1;
        var lo = 0;
        var hi = Shots.Count - 1;
        var result = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (Shots[mid].StartTime <= time)
            {
                result = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return result;
    }
}

/// <summary>
/// Koma MAD 节目单编译器：为每句歌词分配差异化的入场特效、退场特效、3D 暴烈运镜与极性反相节奏。
/// </summary>
public static class KomaProgramCompiler
{
    private static readonly KomaCompositionKind[] AllCompositions =
    [
        KomaCompositionKind.StaircasePivot,
        KomaCompositionKind.HeroOrbital,
        KomaCompositionKind.EditorialCardStack,
        KomaCompositionKind.DiagonalStagger,
        KomaCompositionKind.ArcSpine,
        KomaCompositionKind.StencilSlash,
    ];

    private static readonly KomaEntranceKind[] AllEntrances =
    [
        KomaEntranceKind.MaskSlideUp,
        KomaEntranceKind.RibbonUnfold,
        KomaEntranceKind.KineticGlide,
        KomaEntranceKind.InkBloomUnfurl,
        KomaEntranceKind.ShutterSweep,
        KomaEntranceKind.ElasticDriftSnap,
    ];

    private static readonly KomaExitKind[] AllExits =
    [
        KomaExitKind.ShatterExplode,
        KomaExitKind.GuillotineSplit,
        KomaExitKind.HyperZoomPast,
        KomaExitKind.GlitchRip,
        KomaExitKind.InkBurnDissolve,
    ];

    private static readonly KomaCameraCutKind[] AllCameraCuts =
    [
        KomaCameraCutKind.WhipRollCut,
        KomaCameraCutKind.HyperZoomThrough,
        KomaCameraCutKind.OrbitSwing,
        KomaCameraCutKind.RackFocusDrift,
    ];

    public static IReadOnlyList<KomaLine> InstrumentalLines(KomaSongMetadata metadata)
    {
        var title = string.IsNullOrWhiteSpace(metadata.Title) ? "KOMA" : metadata.Title.Trim();
        var artist = string.IsNullOrWhiteSpace(metadata.Artist) ? "OVERDRIVE" : metadata.Artist.Trim();
        var list = new List<KomaLine>(28);
        string[] motifs = [title, "衝撃 / IMPACT", artist, "拍動 / PULSE", title, "崩壊 / BREAK"];
        for (var i = 0; i < 28; i++)
        {
            var start = i * 4.2;
            var end = start + 3.6;
            list.Add(new KomaLine(motifs[i % motifs.Length], start, end, []));
        }
        return list;
    }

    public static KomaProgram Compile(IReadOnlyList<KomaLine> lines, string seed)
    {
        var rng = new DeterministicRandom(DeterministicRandom.Hash(string.IsNullOrEmpty(seed) ? "koma" : seed));
        var shots = new List<KomaShot>(lines.Count);

        var stagePos = Vector3.Zero;
        var prevComp = (KomaCompositionKind)(-1);
        var prevEntrance = (KomaEntranceKind)(-1);
        var prevExit = (KomaExitKind)(-1);
        var prevCut = (KomaCameraCutKind)(-1);

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var start = Math.Max(0, line.StartTime);
            var end = Math.Max(start + 0.2, line.EndTime);
            var gapBefore = i > 0 ? Math.Max(0, start - shots[i - 1].EndTime) : 1.5;
            var gapAfter = i + 1 < lines.Count ? Math.Max(0, lines[i + 1].StartTime - end) : 2.5;

            var units = ExpandUnits(line, start, end);
            var clusters = BuildSemanticClusters(units);
            var lastUnitEnd = units.Count > 0 ? units[^1].EndTime : end;
            var renderEnd = LyricTimingHelper.CalculateRenderEndTime(start, end, lastUnitEnd);
            var holdTail = Math.Min(0.60, Math.Max(0.28, gapAfter * 0.45));
            renderEnd = Math.Max(renderEnd, Math.Max(end, lastUnitEnd) + holdTail);

            KomaCompositionKind composition;
            if (i == 0)
            {
                composition = KomaCompositionKind.StaircasePivot;
            }
            else
            {
                composition = PickNonRepeating(AllCompositions, prevComp, ref rng);
                if (clusters.Count <= 1 && composition == KomaCompositionKind.StaircasePivot)
                    composition = KomaCompositionKind.HeroOrbital;
            }
            prevComp = composition;

            var entrance = i == 0
                ? KomaEntranceKind.MaskSlideUp
                : PickNonRepeating(AllEntrances, prevEntrance, ref rng);
            prevEntrance = entrance;

            var exit = PickNonRepeating(AllExits, prevExit, ref rng);
            prevExit = exit;

            var cameraCut = PickNonRepeating(AllCameraCuts, prevCut, ref rng);
            prevCut = cameraCut;

            // 大跨度 3D 空间走廊：夸张的 Z 纵深 + 左右急甩 + 高低错层，让每次换句都有过山车般的运镜张力
            if (i > 0)
            {
                var stepZ = cameraCut == KomaCameraCutKind.HyperZoomThrough ? -1240f : -920f;
                var lateralSign = (i & 1) == 0 ? 1f : -1f;
                var stepX = lateralSign * NextRange(ref rng, 280f, 540f);
                var stepY = NextRange(ref rng, -210f, 210f);
                stagePos += new Vector3(stepX, stepY, stepZ);
            }

            // 戏剧化 3D 舞台倾角（不再畏手畏脚！）
            var rollDeg = NextRange(ref rng, -14.5f, 14.5f);
            var yawDeg = NextRange(ref rng, -19.0f, 19.0f);
            var pitchDeg = NextRange(ref rng, -9.5f, 9.5f);
            var euler = new Vector3(
                pitchDeg * MathF.PI / 180f,
                yawDeg * MathF.PI / 180f,
                rollDeg * MathF.PI / 180f);

            var heroGlyph = PickHeroWatermarkGlyph(clusters, out var heroHitTime);
            var preferJapanese = ContainsJapaneseKana(line.Text);
            // 段落级极性切换（每 4 句保持一整段统一极性，绝不相邻句白→黑→白反复闪烁！）
            var invertPolarity = ((i / 4) % 2) == 1;
            var variantSeed = rng.NextUInt() | 1u;

            shots.Add(new KomaShot(
                Index: i,
                Line: line,
                Clusters: clusters,
                Composition: composition,
                Entrance: entrance,
                Exit: exit,
                CameraCut: cameraCut,
                InvertPolarity: invertPolarity,
                PreferJapaneseFont: preferJapanese,
                HasHeroWatermark: !string.IsNullOrWhiteSpace(heroGlyph),
                HeroGlyph: heroGlyph,
                HeroHitTime: heroHitTime,
                StartTime: start,
                EndTime: end,
                RenderEndTime: renderEnd,
                GapBefore: gapBefore,
                GapAfter: gapAfter,
                StagePosition: stagePos,
                StageEulerRadians: euler,
                VariantSeed: variantSeed));
        }

        return new KomaProgram { Shots = shots };
    }

    private static T PickNonRepeating<T>(T[] pool, T previous, ref DeterministicRandom rng) where T : struct, Enum
    {
        var idx = NextInt(ref rng, pool.Length);
        var picked = pool[idx];
        if (EqualityComparer<T>.Default.Equals(picked, previous))
            picked = pool[(idx + 1 + NextInt(ref rng, pool.Length - 1)) % pool.Length];
        return picked;
    }

    private static List<KomaUnitTiming> ExpandUnits(KomaLine line, double lineStart, double lineEnd)
    {
        var result = new List<KomaUnitTiming>();
        if (line.Words.Count > 0)
        {
            foreach (var word in line.Words)
            {
                var text = word.Text;
                if (string.IsNullOrWhiteSpace(text)) continue;
                var wStart = Math.Max(lineStart, word.StartTime);
                var wEnd = Math.Max(wStart + 0.02, word.EndTime);
                AppendSplitWord(result, text, wStart, wEnd);
            }
        }

        if (result.Count == 0 && !string.IsNullOrWhiteSpace(line.Text))
            AppendSplitWord(result, line.Text.Trim(), lineStart, lineEnd);

        return result;
    }

    private static void AppendSplitWord(List<KomaUnitTiming> target, string text, double start, double end)
    {
        var pieces = new List<(string Text, bool IsWord)>();
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }

            if (IsAsciiWordChar(text[i]))
            {
                var begin = i;
                while (i < text.Length && (IsAsciiWordChar(text[i]) || text[i] is '\'' or '-')) i++;
                pieces.Add((text[begin..i], true));
            }
            else
            {
                var len = StringInfo.GetNextTextElementLength(text, i);
                if (len <= 0) len = 1;
                pieces.Add((text.Substring(i, len), false));
                i += len;
            }
        }

        if (pieces.Count == 0) return;
        if (pieces.Count == 1)
        {
            target.Add(new KomaUnitTiming(pieces[0].Text, start, end, pieces[0].IsWord));
            return;
        }

        var slices = LyricTimingHelper.DistributeEvenly(pieces.Count, start, end);
        for (var k = 0; k < pieces.Count; k++)
            target.Add(new KomaUnitTiming(pieces[k].Text, slices[k].Start, Math.Max(slices[k].Start + 0.02, slices[k].End), pieces[k].IsWord));
    }

    private static List<KomaClusterSpec> BuildSemanticClusters(List<KomaUnitTiming> units)
    {
        if (units.Count == 0) return [];
        if (units.Count <= 2) return [MakeCluster(KomaClusterRole.Hero, units)];

        var rawGroups = new List<List<KomaUnitTiming>>();
        var current = new List<KomaUnitTiming> { units[0] };
        var prevKind = ClassifyUnit(units[0]);

        for (var i = 1; i < units.Count; i++)
        {
            var u = units[i];
            var kind = ClassifyUnit(u);
            var isPunctuation = IsPunctuation(u.Text);
            var pauseBreak = (u.StartTime - units[i - 1].EndTime) >= 0.22;

            if (isPunctuation)
            {
                if (current.Count > 0) { rawGroups.Add(current); current = []; }
                continue;
            }

            var scriptSwitch = prevKind != kind && current.Count >= 1 &&
                               ((prevKind == ScriptKind.Hiragana && kind == ScriptKind.Han) ||
                                (prevKind == ScriptKind.Han && kind == ScriptKind.Katakana) ||
                                (prevKind == ScriptKind.Katakana && kind == ScriptKind.Han) ||
                                (prevKind == ScriptKind.Latin && kind != ScriptKind.Latin) ||
                                (prevKind != ScriptKind.Latin && kind == ScriptKind.Latin));

            var tooLong = (kind == ScriptKind.Latin && current.Count >= 2) ||
                          (kind != ScriptKind.Latin && current.Count >= 3);

            if (current.Count > 0 && (pauseBreak || scriptSwitch || tooLong))
            {
                rawGroups.Add(current);
                current = [];
            }

            current.Add(u);
            prevKind = kind;
        }
        if (current.Count > 0) rawGroups.Add(current);

        if (rawGroups.Count == 1 && rawGroups[0].Count >= 4)
        {
            var all = rawGroups[0];
            rawGroups.Clear();
            var n = all.Count;
            if (n <= 5)
            {
                rawGroups.Add(all.GetRange(0, 2));
                rawGroups.Add(all.GetRange(2, Math.Max(1, n - 3)));
                if (n >= 4) rawGroups.Add(all.GetRange(n - 1, 1));
            }
            else
            {
                var c1 = Math.Clamp(n / 4, 2, 3);
                var c2 = Math.Clamp(n / 3, 2, 3);
                var c3 = Math.Clamp(n - c1 - c2, 1, 3);
                rawGroups.Add(all.GetRange(0, c1));
                rawGroups.Add(all.GetRange(c1, c2));
                var restStart = c1 + c2;
                if (n - restStart > c3)
                {
                    rawGroups.Add(all.GetRange(restStart, c3));
                    rawGroups.Add(all.GetRange(restStart + c3, n - restStart - c3));
                }
                else rawGroups.Add(all.GetRange(restStart, n - restStart));
            }
        }

        // 避免末尾留下孤立单字虚词/助词（如 `最新的` 被拆成 `最新` + `的`）
        if (rawGroups.Count >= 2 && rawGroups[^1].Count == 1 && IsTrailingParticle(rawGroups[^1][0].Text))
        {
            rawGroups[^2].Add(rawGroups[^1][0]);
            rawGroups.RemoveAt(rawGroups.Count - 1);
        }

        // 限制最多 4 组，把多余短组就近合并
        while (rawGroups.Count > 4)
        {
            var minIdx = 0;
            var minLen = int.MaxValue;
            for (var i = 0; i < rawGroups.Count - 1; i++)
            {
                var combined = rawGroups[i].Count + rawGroups[i + 1].Count;
                if (combined < minLen) { minLen = combined; minIdx = i; }
            }
            rawGroups[minIdx].AddRange(rawGroups[minIdx + 1]);
            rawGroups.RemoveAt(minIdx + 1);
        }

        var heroIndex = PickHeroGroupIndex(rawGroups);
        var result = new List<KomaClusterSpec>(rawGroups.Count);
        for (var i = 0; i < rawGroups.Count; i++)
        {
            var role = i == heroIndex ? KomaClusterRole.Hero
                : i == 0 ? KomaClusterRole.Lead
                : i < heroIndex ? KomaClusterRole.Boxed
                : KomaClusterRole.Tail;
            result.Add(MakeCluster(role, rawGroups[i]));
        }
        return result;
    }

    private static int PickHeroGroupIndex(List<List<KomaUnitTiming>> groups)
    {
        if (groups.Count <= 1) return 0;
        var bestIdx = groups.Count >= 3 ? groups.Count - 2 : groups.Count - 1;
        var bestScore = double.NegativeInfinity;
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            var duration = g[^1].EndTime - g[0].StartTime;
            var hanBonus = 0.0;
            // 英文词组优先选实词（字长 >= 4），避免把 `to your` / `in the` 这种虚词错当成主角大字
            var contentWordBonus = 0.0;
            foreach (var u in g)
            {
                if (ClassifyUnit(u) == ScriptKind.Han) hanBonus += 0.45;
                else if (u.IsWordUnit && u.Text.Length >= 5) contentWordBonus += 0.55;
                else if (u.IsWordUnit && u.Text.Length <= 2) contentWordBonus -= 0.25;
            }
            var posBias = i == 0 ? -0.35 : (i == groups.Count - 1 && groups.Count >= 3 ? 0.1 : 0.45);
            var brevityBonus = g.Count == 1 ? 0.55 : (g.Count == 2 ? 0.40 : (g.Count == 3 ? 0.12 : -0.25));
            var score = duration * 0.4 + hanBonus + contentWordBonus + posBias + brevityBonus;
            if (score >= bestScore) { bestScore = score; bestIdx = i; }
        }
        return bestIdx;
    }

    private static KomaClusterSpec MakeCluster(KomaClusterRole role, List<KomaUnitTiming> units) =>
        new(role, units, units[0].StartTime, units[^1].EndTime);

    private static string PickHeroWatermarkGlyph(IReadOnlyList<KomaClusterSpec> clusters, out double hitTime)
    {
        static string NormalizeWatermark(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            // 英文整词水印取大写首字母（避免整串长英文挤进单格图集变小发虚）
            if (IsAsciiWordChar(raw[0]))
                return char.ToUpperInvariant(raw[0]).ToString();
            return raw;
        }

        foreach (var cluster in clusters)
        {
            if (cluster.Role != KomaClusterRole.Hero) continue;
            foreach (var u in cluster.Units)
            {
                if (ClassifyUnit(u) == ScriptKind.Han) { hitTime = u.StartTime; return u.Text; }
            }
            if (cluster.Units.Count > 0) { hitTime = cluster.Units[0].StartTime; return NormalizeWatermark(cluster.Units[0].Text); }
        }
        if (clusters.Count > 0 && clusters[0].Units.Count > 0)
        {
            hitTime = clusters[0].Units[0].StartTime;
            return NormalizeWatermark(clusters[0].Units[0].Text);
        }
        hitTime = 0;
        return string.Empty;
    }

    private enum ScriptKind { Han, Hiragana, Katakana, Latin, Other }

    private static ScriptKind ClassifyUnit(KomaUnitTiming u)
    {
        if (string.IsNullOrEmpty(u.Text)) return ScriptKind.Other;
        var ch = u.Text[0];
        if (ch is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF') return ScriptKind.Han;
        if (ch is >= '\u3040' and <= '\u309F') return ScriptKind.Hiragana;
        if (ch is >= '\u30A0' and <= '\u30FF') return ScriptKind.Katakana;
        if (IsAsciiWordChar(ch)) return ScriptKind.Latin;
        return ScriptKind.Other;
    }

    private static bool IsAsciiWordChar(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9');

    private static int NextInt(ref DeterministicRandom rng, int maxExclusive) =>
        maxExclusive <= 1 ? 0 : (int)(rng.NextUInt() % (uint)maxExclusive);

    private static float NextRange(ref DeterministicRandom rng, float min, float max) =>
        min + rng.NextSingle() * (max - min);

    private static bool ContainsJapaneseKana(string text)
    {
        foreach (var ch in text)
        {
            if (ch is (>= '\u3040' and <= '\u309F') or (>= '\u30A0' and <= '\u30FF'))
                return true;
        }
        return false;
    }

    private static bool IsTrailingParticle(string text) =>
        text is "的" or "得" or "地" or "了" or "着" or "过" or "吗" or "呢" or "啊" or "吧" or "呀" or "哦" or "嘛"
            or "の" or "を" or "に" or "は" or "が" or "へ" or "と" or "で";

    private static bool IsPunctuation(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return true;
        foreach (var c in s)
            if (!char.IsPunctuation(c) && !char.IsSymbol(c) && !char.IsWhiteSpace(c)) return false;
        return true;
    }
}
