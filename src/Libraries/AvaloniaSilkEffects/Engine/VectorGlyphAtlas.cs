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
    private SKBitmap? _fillScratch;
    private SKBitmap? _boldStrokeScratch;
    private SKBitmap? _thinStrokeScratch;
    private SKBitmap? _shadowScratch;
    private SKCanvas? _fillCanvas;
    private SKCanvas? _boldStrokeCanvas;
    private SKCanvas? _thinStrokeCanvas;
    private SKCanvas? _shadowCanvas;
    private SKPaint? _fillPaint;
    private SKPaint? _strokePaint;
    private SKPaint? _shadowPaint;
    private SKMaskFilter? _shadowBlur;

    public VectorGlyphAtlas(GpuDevice gpu)
    {
        _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
        var clear = new byte[AtlasSize * AtlasSize * 4];
        _texture = gpu.CreateTexture(AtlasSize, AtlasSize, clear, GpuFilter.Linear);
        gpu.Resources.Texture(_texture.Id, clear.Length);
    }

    public GpuTexture Texture => _texture;
    public int GlyphCount => _entries.Count;

    public bool Contains(string glyph, string fontFamily, int fontWeight, bool preferJapanese = false) =>
        _entries.ContainsKey(new VectorGlyphKey(glyph, fontFamily, fontWeight, preferJapanese));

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

            EnsureScratchBitmaps();
            var fillBmp = _fillScratch!;
            var boldStrokeBmp = _boldStrokeScratch!;
            var thinStrokeBmp = _thinStrokeScratch!;
            var shadowBmp = _shadowScratch!;
            var clipRect = new SKRectI(0, 0, cellW, cellH);

            using var glyphPath = font.GetTextPath(key.Glyph, new SKPoint(drawX, drawY));
            var hasPath = glyphPath is not null && !glyphPath.IsEmpty;

            // R: 矢量实心填充
            var fillCanvas = _fillCanvas!;
            fillCanvas.Save();
            fillCanvas.ClipRect(clipRect);
            fillCanvas.Clear(SKColors.Transparent);
            if (hasPath) fillCanvas.DrawPath(glyphPath!, _fillPaint!);
            else fillCanvas.DrawText(key.Glyph, drawX, drawY, SKTextAlign.Left, font, _fillPaint!);
            fillCanvas.Flush();
            fillCanvas.Restore();

            // G: 外扩 StrokeAndFill，打包阶段直接按 (255 - R) 扣除实心内部得到纯净外轮廓（省去两次重复路径光栅化）
            DrawStrokeAndFill(_boldStrokeCanvas!, _strokePaint!, clipRect, glyphPath, hasPath, key.Glyph, font, drawX, drawY, MathF.Max(8.5f, font.Size * 0.088f));

            // B: 极细外轮廓 StrokeAndFill
            DrawStrokeAndFill(_thinStrokeCanvas!, _strokePaint!, clipRect, glyphPath, hasPath, key.Glyph, font, drawX, drawY, MathF.Max(4.2f, font.Size * 0.038f));

            // A: 高斯柔化接触阴影
            var shadowCanvas = _shadowCanvas!;
            shadowCanvas.Save();
            shadowCanvas.ClipRect(clipRect);
            shadowCanvas.Clear(SKColors.Transparent);
            if (hasPath) shadowCanvas.DrawPath(glyphPath!, _shadowPaint!);
            else shadowCanvas.DrawText(key.Glyph, drawX, drawY, SKTextAlign.Left, font, _shadowPaint!);
            shadowCanvas.Flush();
            shadowCanvas.Restore();

            var byteCount = cellW * cellH * 4;
            if (_uploadBuffer.Length < byteCount)
                _uploadBuffer = new byte[byteCount];

            PackFourChannels(fillBmp, boldStrokeBmp, thinStrokeBmp, shadowBmp, cellW, cellH, _uploadBuffer);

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

    private void EnsureScratchBitmaps()
    {
        if (_fillScratch is not null) return;
        var info = new SKImageInfo(256, 256, SKColorType.Alpha8, SKAlphaType.Premul);
        _fillScratch = new SKBitmap(info);
        _boldStrokeScratch = new SKBitmap(info);
        _thinStrokeScratch = new SKBitmap(info);
        _shadowScratch = new SKBitmap(info);
        _fillCanvas = new SKCanvas(_fillScratch);
        _boldStrokeCanvas = new SKCanvas(_boldStrokeScratch);
        _thinStrokeCanvas = new SKCanvas(_thinStrokeScratch);
        _shadowCanvas = new SKCanvas(_shadowScratch);
        _fillPaint = new SKPaint { IsAntialias = true, Color = SKColors.White, Style = SKPaintStyle.Fill };
        _strokePaint = new SKPaint
        {
            IsAntialias = true,
            Color = SKColors.White,
            Style = SKPaintStyle.StrokeAndFill,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
        };
        _shadowBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 5.2f);
        _shadowPaint = new SKPaint { IsAntialias = true, Color = SKColors.White, Style = SKPaintStyle.Fill, MaskFilter = _shadowBlur };
    }

    private static unsafe void PackFourChannels(
        SKBitmap fillBmp, SKBitmap boldStrokeBmp, SKBitmap thinStrokeBmp, SKBitmap shadowBmp,
        int cellW, int cellH, byte[] uploadBuffer)
    {
        var fillPtr = (byte*)fillBmp.GetPixels();
        var boldPtr = (byte*)boldStrokeBmp.GetPixels();
        var thinPtr = (byte*)thinStrokeBmp.GetPixels();
        var shadPtr = (byte*)shadowBmp.GetPixels();
        var fillStride = fillBmp.RowBytes;
        var boldStride = boldStrokeBmp.RowBytes;
        var thinStride = thinStrokeBmp.RowBytes;
        var shadStride = shadowBmp.RowBytes;

        fixed (byte* dstBase = uploadBuffer)
        {
            for (var y = 0; y < cellH; y++)
            {
                var dst = dstBase + y * cellW * 4;
                var rRow = fillPtr + y * fillStride;
                var gRow = boldPtr + y * boldStride;
                var bRow = thinPtr + y * thinStride;
                var aRow = shadPtr + y * shadStride;
                for (var x = 0; x < cellW; x++)
                {
                    var r = rRow[x];
                    var invR = 255 - r;
                    dst[0] = r;
                    dst[1] = (byte)((gRow[x] * invR + 127) / 255);
                    dst[2] = (byte)((bRow[x] * invR + 127) / 255);
                    dst[3] = aRow[x];
                    dst += 4;
                }
            }
        }
    }

    private static void DrawStrokeAndFill(
        SKCanvas canvas,
        SKPaint strokePaint,
        SKRectI clipRect,
        SKPath? path,
        bool hasPath,
        string glyph,
        SKFont font,
        float drawX,
        float drawY,
        float strokeWidth)
    {
        canvas.Save();
        canvas.ClipRect(clipRect);
        canvas.Clear(SKColors.Transparent);
        strokePaint.StrokeWidth = strokeWidth;
        if (hasPath)
            canvas.DrawPath(path!, strokePaint);
        else
            canvas.DrawText(glyph, drawX, drawY, SKTextAlign.Left, font, strokePaint);
        canvas.Flush();
        canvas.Restore();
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
        _fillCanvas?.Dispose();
        _boldStrokeCanvas?.Dispose();
        _thinStrokeCanvas?.Dispose();
        _shadowCanvas?.Dispose();
        _fillPaint?.Dispose();
        _strokePaint?.Dispose();
        _shadowPaint?.Dispose();
        _shadowBlur?.Dispose();
        _fillScratch?.Dispose();
        _boldStrokeScratch?.Dispose();
        _thinStrokeScratch?.Dispose();
        _shadowScratch?.Dispose();
        _fillCanvas = _boldStrokeCanvas = _thinStrokeCanvas = _shadowCanvas = null;
        _fillPaint = _strokePaint = _shadowPaint = null;
        _shadowBlur = null;
        _fillScratch = _boldStrokeScratch = _thinStrokeScratch = _shadowScratch = null;
        _texture.Dispose();
        _gpu.Resources.ReleaseTexture(_texture.Id);
    }
}
