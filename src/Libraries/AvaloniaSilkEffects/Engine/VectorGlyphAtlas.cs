using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using AvaloniaSilkEffects.Gpu;
using SkiaSharp;

// 公共 144px 4 通道纯净外轮廓矢量字形图集：R=精确矢量填充、G=Clear挖空纯净粗描边、B=纯净极细线框、A=柔化接触投影，供所有原生 OpenGL 主题共享

namespace AvaloniaSilkEffects.Engine;

internal readonly record struct VectorGlyphKey(string Glyph, string FontFamily, int FontWeight, bool PreferJapanese);

internal readonly record struct VectorGlyphMetrics(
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
/// 所有原生 OpenGL 主题共享的高清 4 通道矢量字形图集（2048x2048 RGBA8，144px 光栅化）：
/// 使用 <c>StrokeAndFill + SKBlendMode.Clear</c> 提取纯净外轮廓，彻底消除中文字体内部笔画自交重叠线。
/// </summary>
internal sealed class VectorGlyphAtlas : IDisposable
{
    private const int AtlasSize = 2048;
    private const float RasterFontSize = 144f;
    private const int CellPadding = 18;
    private const int CellMargin = 2;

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
    private readonly Dictionary<VectorGlyphKey, VectorGlyphMetrics> _entries = [];
    private readonly Dictionary<(string Family, int Weight, bool PreferJp), SKTypeface?> _familyCache = [];
    private int _cursorX = CellMargin;
    private int _cursorY = CellMargin;
    private int _rowHeight;
    private bool _disposed;
    private byte[] _uploadBuffer = [];

    public VectorGlyphAtlas(GpuDevice gpu)
    {
        _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
        var clear = new byte[AtlasSize * AtlasSize * 4];
        _texture = gpu.CreateTexture(AtlasSize, AtlasSize, clear, GpuFilter.Linear);
        gpu.Resources.Texture(_texture.Id, clear.Length);
    }

    public GpuTexture Texture => _texture;
    public int GlyphCount => _entries.Count;

    public VectorGlyphMetrics GetOrAdd(string glyph, string fontFamily, int fontWeight, bool preferJapanese = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = new VectorGlyphKey(glyph, fontFamily, fontWeight, preferJapanese);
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

    private SKTypeface ResolveDisplayTypeface(string requestedFamily, int fontWeight, bool preferJapanese, string glyph)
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

        if (primary is not null && ContainsAllGlyphs(primary, glyph))
            return primary;

        return MatchFallbackWithStyle(glyph, style, preferJapanese) ?? primary ?? SKTypeface.Default;
    }

    private static SKTypeface? MatchBestDisplayFamily(string? requestedFamily, SKFontStyle style, bool preferJapanese)
    {
        if (OperatingSystem.IsAndroid())
        {
            // Android fallback families need not be addressable by their display names.
            var face = SKFontManager.Default.MatchCharacter(null, style,
                preferJapanese ? ["ja"] : ["zh-Hans"], preferJapanese ? 'あ' : '歌');
            if (face is not null) return face;
        }

        var candidates = preferJapanese ? JapaneseDisplayFonts : ChineseDisplayFonts;
        foreach (var name in candidates)
        {
            var matched = SKFontManager.Default.MatchFamily(name, style);
            if (matched is not null && !string.Equals(matched.FamilyName, SKTypeface.Default.FamilyName, StringComparison.OrdinalIgnoreCase))
            {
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

        string[] bcp47 = preferJapanese ? ["ja", "zh-Hans"] : ["zh-Hans", "ja"];
        foreach (var rune in glyph.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            var matched = SKFontManager.Default.MatchCharacter(null, style, bcp47, rune.Value);
            if (matched is not null)
                return matched;
        }

        return null;
    }

    private static bool ContainsAllGlyphs(SKTypeface typeface, string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (!Rune.IsWhiteSpace(rune) && !typeface.ContainsGlyph(rune.Value))
                return false;
        }
        return true;
    }

    private VectorGlyphMetrics RasterizeAndPack(VectorGlyphKey key)
    {
        var typeface = ResolveDisplayTypeface(key.FontFamily, key.FontWeight, key.PreferJapanese, key.Glyph);
        var ownsTypeface = !_familyCache.ContainsValue(typeface) && !ReferenceEquals(typeface, SKTypeface.Default);

        try
        {
            using var font = new SKFont(typeface, RasterFontSize)
            {
                Edging = SKFontEdging.Antialias,
                Subpixel = true,
                Hinting = SKFontHinting.Slight,
                Embolden = false,
            };

            font.GetFontMetrics(out var fontMetrics);
            var advancePx = font.MeasureText(key.Glyph, out var bounds);
            var fontVerticalCenter = (fontMetrics.Ascent + fontMetrics.Descent) * 0.5f / RasterFontSize;

            if (string.IsNullOrWhiteSpace(key.Glyph) || bounds.Width <= 0.25f || bounds.Height <= 0.25f)
            {
                var adv = MathF.Max(0.28f, advancePx / RasterFontSize);
                return new VectorGlyphMetrics(Vector2.Zero, Vector2.Zero, Vector2.Zero, Vector2.Zero,
                    Vector2.Zero, new Vector2(adv, 0.8f), fontVerticalCenter, adv, false);
            }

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
                Reset();

            var atlasX = _cursorX;
            var atlasY = _cursorY;
            _cursorX += cellW + CellMargin;
            _rowHeight = Math.Max(_rowHeight, cellH);

            var drawX = CellPadding - inkLeft;
            var drawY = CellPadding - inkTop;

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

            // G: 纯净外轮廓矢量粗描边（StrokeAndFill + Clear 挖空内部消除笔画自交线）
            DrawExteriorContour(boldStrokeBmp, glyphPath, hasPath, key.Glyph, font, drawX, drawY, MathF.Max(8.5f, font.Size * 0.088f));

            // B: 纯净外轮廓矢量极细线框
            DrawExteriorContour(thinStrokeBmp, glyphPath, hasPath, key.Glyph, font, drawX, drawY, MathF.Max(4.2f, font.Size * 0.038f));

            // A: 高斯柔化接触阴影
            using (var c = new SKCanvas(shadowBmp))
            {
                c.Clear(SKColors.Transparent);
                using var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 5.2f);
                using var p = new SKPaint { IsAntialias = true, Color = SKColors.White, Style = SKPaintStyle.Fill, MaskFilter = blur };
                if (hasPath) c.DrawPath(glyphPath!, p);
                else c.DrawText(key.Glyph, drawX, drawY, SKTextAlign.Left, font, p);
                c.Flush();
            }

            var byteCount = cellW * cellH * 4;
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

            return new VectorGlyphMetrics(uvMin, uvMax, quadMin, quadMax, inkMin, inkMax, baselineCenter, advancePx * invEm, true);
        }
        finally
        {
            if (ownsTypeface)
                typeface.Dispose();
        }
    }

    private static void DrawExteriorContour(
        SKBitmap target,
        SKPath? path,
        bool hasPath,
        string glyph,
        SKFont font,
        float drawX,
        float drawY,
        float strokeWidth)
    {
        using var c = new SKCanvas(target);
        c.Clear(SKColors.Transparent);
        using var outerPaint = new SKPaint
        {
            IsAntialias = true,
            Color = SKColors.White,
            Style = SKPaintStyle.StrokeAndFill,
            StrokeWidth = strokeWidth,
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
            c.DrawPath(path!, outerPaint);
            c.DrawPath(path!, clearInner);
        }
        else
        {
            c.DrawText(glyph, drawX, drawY, SKTextAlign.Left, font, outerPaint);
            c.DrawText(glyph, drawX, drawY, SKTextAlign.Left, font, clearInner);
        }
        c.Flush();
    }

    public void Abandon()
    {
        _texture.Abandon();
        Dispose();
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
        _gpu.Resources.ReleaseTexture(_texture.Id);
    }
}
