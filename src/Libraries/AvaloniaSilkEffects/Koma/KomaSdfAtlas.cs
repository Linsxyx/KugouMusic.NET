using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using AvaloniaSilkEffects.Gpu;
using SkiaSharp;

// Koma 高清 4 通道矢量字形图集：R=精确矢量实心填充、G=精确矢量粗描边、B=极细线框(底字/残影)、A=柔化接触投影，彻底消除低分 SDF 糊边与圆角鼓包

namespace AvaloniaSilkEffects.Koma;

internal readonly record struct KomaGlyphKey(string Glyph, string FontFamily, int FontWeight, bool PreferJapanese);

internal readonly record struct KomaGlyphMetrics(
    Vector2 UvMin,
    Vector2 UvMax,
    Vector2 QuadMin,
    Vector2 QuadMax,
    Vector2 InkMin,
    Vector2 InkMax,
    float FontVerticalCenter,
    float Advance,
    bool HasPixels);

/// <summary>
/// 4 通道高清矢量字形图集（2048x2048 RGBA8，单字 144px 矢量光栅化）：
/// - R: Skia 精确矢量实心填充（锐利边角，无 SDF 变形）
/// - G: Skia 精确矢量外描边（中日假名粗细完全均匀，绝不鼓包糊边）
/// - B: Skia 极细线框（3x 巨型水印底字与动态细线残影专用）
/// - A: 预柔化接触投影（零额外 Blur Pass）
/// </summary>
internal sealed class KomaSdfAtlas : IDisposable
{
    private const int AtlasSize = 2048;
    private const float RasterFontSize = 144f;
    private const int CellPadding = 18;
    private const int CellMargin = 2;

    // 针对日文含假名句子的高质感粗黑展示字体优先级（保持汉字与假名同字体同字重，避免混排割裂）
    private static readonly string[] JapaneseDisplayFonts =
    [
        "Hiragino Kaku Gothic StdN",
        "Hiragino Sans",
        "Source Han Sans JP",
        "Noto Sans CJK JP",
        "Yu Gothic UI",
        "YuGothic",
        "Meiryo",
        "Hiragino Kaku Gothic ProN",
        "Noto Sans CJK SC",
        "Source Han Sans SC",
        "PingFang SC",
        "Microsoft YaHei",
    ];

    // 针对中文/通用展示字体的高字重优先级
    private static readonly string[] ChineseDisplayFonts =
    [
        "Source Han Sans SC",
        "Noto Sans CJK SC",
        "Hiragino Sans GB",
        "PingFang SC",
        "HarmonyOS Sans SC",
        "Microsoft YaHei",
        "WenQuanYi Zen Hei",
        "SimHei",
    ];

    private readonly GpuDevice _gpu;
    private readonly GpuTexture _texture;
    private readonly Dictionary<KomaGlyphKey, KomaGlyphMetrics> _entries = [];
    private readonly Dictionary<(string Family, int Weight, bool PreferJp), SKTypeface?> _familyCache = [];
    private int _cursorX = CellMargin;
    private int _cursorY = CellMargin;
    private int _rowHeight;
    private bool _disposed;
    private byte[] _uploadBuffer = [];

    public KomaSdfAtlas(GpuDevice gpu)
    {
        _gpu = gpu;
        var clear = new byte[AtlasSize * AtlasSize * 4];
        _texture = gpu.CreateTexture(AtlasSize, AtlasSize, clear, GpuFilter.Linear);
        gpu.Resources.Texture(_texture.Id, clear.Length);
    }

    public GpuTexture Texture => _texture;
    public int GlyphCount => _entries.Count;

    public KomaGlyphMetrics GetOrAdd(string glyph, string fontFamily, int fontWeight, bool preferJapanese = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = new KomaGlyphKey(glyph, fontFamily, fontWeight, preferJapanese);
        if (_entries.TryGetValue(key, out var existing))
            return existing;

        var entry = RasterizeAndPack(key);
        _entries[key] = entry;
        return entry;
    }

    public void Reset()
    {
        _entries.Clear();
        _cursorX = CellMargin;
        _cursorY = CellMargin;
        _rowHeight = 0;
    }

    /// <summary>
    /// 按语种（日文假名 vs 中文）与目标字重选择统一的展示型字体；若需回退单字，也严格保留 SKFontStyle 字重！
    /// </summary>
    private SKTypeface ResolveDisplayTypeface(string requestedFamily, int fontWeight, bool preferJapanese, string glyph, out bool needsEmbolden)
    {
        var targetWeight = fontWeight >= 850
            ? (int)SKFontStyleWeight.Black
            : fontWeight >= 750
                ? (int)SKFontStyleWeight.ExtraBold
                : fontWeight >= 600
                    ? (int)SKFontStyleWeight.Bold
                    : (int)SKFontStyleWeight.Medium;

        var style = new SKFontStyle(targetWeight, (int)SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        var cacheKey = (requestedFamily ?? "", targetWeight, preferJapanese);

        if (!_familyCache.TryGetValue(cacheKey, out var primary))
        {
            primary = MatchBestDisplayFamily(requestedFamily, style, preferJapanese);
            _familyCache[cacheKey] = primary;
        }

        SKTypeface chosen;
        if (primary is not null && ContainsAllGlyphs(primary, glyph))
        {
            chosen = primary;
        }
        else
        {
            chosen = MatchFallbackWithStyle(glyph, style, preferJapanese) ?? primary ?? SKTypeface.Default;
        }

        // 严禁开启 Skia 合成 Embolden：中文字体在合成加粗下会产生丑陋的笔画凸角与自交重影，始终保持原生矢量字形干净锐利
        needsEmbolden = false;
        return chosen;
    }

    private static SKTypeface? MatchBestDisplayFamily(string? requestedFamily, SKFontStyle style, bool preferJapanese)
    {
        var candidates = preferJapanese ? JapaneseDisplayFonts : ChineseDisplayFonts;
        foreach (var name in candidates)
        {
            var matched = SKFontManager.Default.MatchFamily(name, style);
            if (matched is not null && !string.Equals(matched.FamilyName, SKTypeface.Default.FamilyName, StringComparison.OrdinalIgnoreCase))
            {
                // 日文句确保候选字体真正包含平假名（避免中文字体顶替导致假名错落或回退变细）
                if (!preferJapanese || matched.ContainsGlyph('あ'))
                    return matched;
                matched.Dispose();
            }
            else
            {
                matched?.Dispose();
            }
        }

        if (!string.IsNullOrWhiteSpace(requestedFamily))
        {
            var req = SKFontManager.Default.MatchFamily(requestedFamily, style);
            if (req is not null)
                return req;
        }

        return null;
    }

    private static SKTypeface? MatchFallbackWithStyle(string glyph, SKFontStyle style, bool preferJapanese)
    {
        var candidates = preferJapanese ? JapaneseDisplayFonts : ChineseDisplayFonts;
        foreach (var name in candidates)
        {
            var tf = SKFontManager.Default.MatchFamily(name, style);
            if (tf is not null && ContainsAllGlyphs(tf, glyph))
                return tf;
            tf?.Dispose();
        }

        // 严格带 style 与语言偏好的单字匹配，绝不丢弃 Bold/Black 字重！
        string[] bcp47 = preferJapanese ? ["ja", "zh-Hans"] : ["zh-Hans", "ja"];
        foreach (var ch in glyph)
        {
            if (char.IsWhiteSpace(ch)) continue;
            var matched = SKFontManager.Default.MatchCharacter(null, style, bcp47, ch);
            if (matched is not null)
                return matched;
        }

        return null;
    }

    private static bool ContainsAllGlyphs(SKTypeface typeface, string text)
    {
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch) && !typeface.ContainsGlyph(ch))
                return false;
        }
        return true;
    }

    private KomaGlyphMetrics RasterizeAndPack(KomaGlyphKey key)
    {
        var typeface = ResolveDisplayTypeface(key.FontFamily, key.FontWeight, key.PreferJapanese, key.Glyph, out var embolden);
        var ownsTypeface = !_familyCache.ContainsValue(typeface) && !ReferenceEquals(typeface, SKTypeface.Default);

        try
        {
            using var font = new SKFont(typeface, RasterFontSize)
            {
                Edging = SKFontEdging.Antialias,
                Subpixel = true,
                Hinting = SKFontHinting.Slight,
                Embolden = embolden,
            };

            font.GetFontMetrics(out var fontMetrics);
            var advancePx = font.MeasureText(key.Glyph, out var bounds);
            var fontVerticalCenter = (fontMetrics.Ascent + fontMetrics.Descent) * 0.5f / RasterFontSize;

            if (string.IsNullOrWhiteSpace(key.Glyph) || bounds.Width <= 0.25f || bounds.Height <= 0.25f)
            {
                var adv = MathF.Max(0.28f, advancePx / RasterFontSize);
                return new KomaGlyphMetrics(Vector2.Zero, Vector2.Zero, Vector2.Zero, Vector2.Zero,
                    Vector2.Zero, new Vector2(adv, 0.8f), fontVerticalCenter, adv, false);
            }

            // 若极端宽字（如长符号/合成字）超出单格上限则等比收缩
            var scaleDown = 1f;
            const float maxContent = 216f;
            if (bounds.Width > maxContent || bounds.Height > maxContent)
            {
                scaleDown = maxContent / MathF.Max(bounds.Width, bounds.Height);
                font.Size = RasterFontSize * scaleDown;
                font.GetFontMetrics(out fontMetrics);
                advancePx = font.MeasureText(key.Glyph, out bounds);
            }

            var inkLeft = MathF.Floor(bounds.Left) - 2;
            var inkTop = MathF.Floor(bounds.Top) - 2;
            var inkRight = MathF.Ceiling(bounds.Right) + 2;
            var inkBottom = MathF.Ceiling(bounds.Bottom) + 2;

            var cellW = Math.Clamp((int)(inkRight - inkLeft) + CellPadding * 2, 8, 256);
            var cellH = Math.Clamp((int)(inkBottom - inkTop) + CellPadding * 2, 8, 256);

            if (_cursorX + cellW + CellMargin > AtlasSize)
            {
                _cursorX = CellMargin;
                _cursorY += _rowHeight + CellMargin;
                _rowHeight = 0;
            }
            if (_cursorY + cellH + CellMargin > AtlasSize)
            {
                Reset();
            }

            var atlasX = _cursorX;
            var atlasY = _cursorY;
            _cursorX += cellW + CellMargin;
            _rowHeight = Math.Max(_rowHeight, cellH);

            var drawX = CellPadding - inkLeft;
            var drawY = CellPadding - inkTop;

            // 使用 SkiaSharp 真实矢量路径绘制 4 个独立高清通道：
            // R = 矢量实心填充，G = 矢量均匀外描边（用于空心字），B = 矢量极细描边（用于大底字/残影），A = 高斯柔化投影
            var info = new SKImageInfo(cellW, cellH, SKColorType.Alpha8, SKAlphaType.Premul);
            using var fillBmp = new SKBitmap(info);
            using var boldStrokeBmp = new SKBitmap(info);
            using var thinStrokeBmp = new SKBitmap(info);
            using var shadowBmp = new SKBitmap(info);

            using var glyphPath = font.GetTextPath(key.Glyph, new SKPoint(drawX, drawY));
            var hasPath = glyphPath is not null && !glyphPath.IsEmpty;

            // R: 矢量实心填充
            using (var c = new SKCanvas(fillBmp))
            {
                c.Clear(SKColors.Transparent);
                using var p = new SKPaint { IsAntialias = true, Color = SKColors.White, Style = SKPaintStyle.Fill };
                if (hasPath) c.DrawPath(glyphPath!, p);
                else c.DrawText(key.Glyph, drawX, drawY, SKTextAlign.Left, font, p);
                c.Flush();
            }

            // G: 纯净外轮廓矢量粗描边 —— 先画扩边描边+填充，再用 SKBlendMode.Clear 挖空内部填充，
            // 彻底消除中文字体（如 `你`、`电`、`看`）内部笔画自交重叠线，只保留印刷级干净外轮廓！
            using (var c = new SKCanvas(boldStrokeBmp))
            {
                c.Clear(SKColors.Transparent);
                using var outerPaint = new SKPaint
                {
                    IsAntialias = true,
                    Color = SKColors.White,
                    Style = SKPaintStyle.StrokeAndFill,
                    StrokeWidth = MathF.Max(8.5f, font.Size * 0.088f),
                    StrokeJoin = SKStrokeJoin.Round,
                    StrokeCap = SKStrokeCap.Round,
                };
                using var clearInner = new SKPaint
                {
                    IsAntialias = true,
                    Color = SKColors.White,
                    Style = SKPaintStyle.Fill,
                    BlendMode = SKBlendMode.Clear,
                };
                if (hasPath)
                {
                    c.DrawPath(glyphPath!, outerPaint);
                    c.DrawPath(glyphPath!, clearInner);
                }
                else
                {
                    c.DrawText(key.Glyph, drawX, drawY, SKTextAlign.Left, font, outerPaint);
                    c.DrawText(key.Glyph, drawX, drawY, SKTextAlign.Left, font, clearInner);
                }
                c.Flush();
            }

            // B: 纯净外轮廓矢量极细线框（同样用 Clear 消除中文字体内部笔画交叉重影，巨型大底字与细线残影彻底干净！）
            using (var c = new SKCanvas(thinStrokeBmp))
            {
                c.Clear(SKColors.Transparent);
                using var outerPaint = new SKPaint
                {
                    IsAntialias = true,
                    Color = SKColors.White,
                    Style = SKPaintStyle.StrokeAndFill,
                    StrokeWidth = MathF.Max(4.2f, font.Size * 0.038f),
                    StrokeJoin = SKStrokeJoin.Round,
                    StrokeCap = SKStrokeCap.Round,
                };
                using var clearInner = new SKPaint
                {
                    IsAntialias = true,
                    Color = SKColors.White,
                    Style = SKPaintStyle.Fill,
                    BlendMode = SKBlendMode.Clear,
                };
                if (hasPath)
                {
                    c.DrawPath(glyphPath!, outerPaint);
                    c.DrawPath(glyphPath!, clearInner);
                }
                else
                {
                    c.DrawText(key.Glyph, drawX, drawY, SKTextAlign.Left, font, outerPaint);
                    c.DrawText(key.Glyph, drawX, drawY, SKTextAlign.Left, font, clearInner);
                }
                c.Flush();
            }

            // A: 柔滑高斯接触阴影
            using (var c = new SKCanvas(shadowBmp))
            {
                c.Clear(SKColors.Transparent);
                using var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 5.2f);
                using var p = new SKPaint
                {
                    IsAntialias = true,
                    Color = SKColors.White,
                    Style = SKPaintStyle.Fill,
                    MaskFilter = blur,
                };
                if (hasPath) c.DrawPath(glyphPath!, p);
                else c.DrawText(key.Glyph, drawX, drawY, SKTextAlign.Left, font, p);
                c.Flush();
            }

            var pixelCount = cellW * cellH;
            var byteCount = pixelCount * 4;
            if (_uploadBuffer.Length < byteCount)
                _uploadBuffer = new byte[byteCount];

            var fillPtr = fillBmp.GetPixels();
            var boldPtr = boldStrokeBmp.GetPixels();
            var thinPtr = thinStrokeBmp.GetPixels();
            var shadPtr = shadowBmp.GetPixels();
            var fillStride = fillBmp.RowBytes;
            var boldStride = boldStrokeBmp.RowBytes;
            var thinStride = thinStrokeBmp.RowBytes;
            var shadStride = shadowBmp.RowBytes;

            for (var y = 0; y < cellH; y++)
            {
                var dstRow = y * cellW * 4;
                var rRow = fillPtr + y * fillStride;
                var gRow = boldPtr + y * boldStride;
                var bRow = thinPtr + y * thinStride;
                var aRow = shadPtr + y * shadStride;
                for (var x = 0; x < cellW; x++)
                {
                    var dst = dstRow + x * 4;
                    _uploadBuffer[dst] = Marshal.ReadByte(rRow, x);
                    _uploadBuffer[dst + 1] = Marshal.ReadByte(gRow, x);
                    _uploadBuffer[dst + 2] = Marshal.ReadByte(bRow, x);
                    _uploadBuffer[dst + 3] = Marshal.ReadByte(aRow, x);
                }
            }

            _gpu.UpdateTextureRegion(_texture, atlasX, atlasY, cellW, cellH, _uploadBuffer.AsSpan(0, byteCount));

            var invEm = 1f / (RasterFontSize * scaleDown);
            var quadMin = new Vector2((inkLeft - CellPadding) * invEm, (inkTop - CellPadding) * invEm);
            var quadMax = new Vector2((inkLeft - CellPadding + cellW) * invEm, (inkTop - CellPadding + cellH) * invEm);
            var inkMin = new Vector2(bounds.Left * invEm, bounds.Top * invEm);
            var inkMax = new Vector2(bounds.Right * invEm, bounds.Bottom * invEm);
            var baselineCenter = (fontMetrics.Ascent + fontMetrics.Descent) * 0.5f * invEm;
            var uvMin = new Vector2((atlasX + 0.5f) / AtlasSize, (atlasY + 0.5f) / AtlasSize);
            var uvMax = new Vector2((atlasX + cellW - 0.5f) / AtlasSize, (atlasY + cellH - 0.5f) / AtlasSize);

            return new KomaGlyphMetrics(uvMin, uvMax, quadMin, quadMax, inkMin, inkMax, baselineCenter, advancePx * invEm, true);
        }
        finally
        {
            if (ownsTypeface)
                typeface.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _entries.Clear();
        foreach (var tf in _familyCache.Values)
            tf?.Dispose();
        _familyCache.Clear();
        _texture.Dispose();
    }
}
