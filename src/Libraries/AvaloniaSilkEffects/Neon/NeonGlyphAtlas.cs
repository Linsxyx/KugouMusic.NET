using System;
using System.Collections.Generic;
using System.Numerics;
using AvaloniaSilkEffects.Gpu;
using SkiaSharp;

// 基于 SkiaSharp 与 O(N) 欧氏距离变换（EDT）的单字 SDF GPU 图集：支持 CJK 字体回退与增量局部上传，放大绝不发虚

namespace AvaloniaSilkEffects.Neon;

internal readonly record struct NeonGlyphEntry(
    Vector2 UvMin,
    Vector2 UvMax,
    float QuadWidth,
    float QuadHeight,
    float Advance,
    float BearingX,
    float BearingY);

internal sealed class NeonGlyphAtlas : IDisposable
{
    private const int AtlasSize = 2048;
    private const float BaseFontSize = 68f;
    private const int CellPadding = 12;
    private const float SdfSpreadPixels = 10f;
    private const float InfinityDist = 1e12f;

    private readonly GpuDevice _gpu;
    private readonly Dictionary<GlyphKey, NeonGlyphEntry> _entries = [];
    private GpuTexture? _texture;
    private int _cursorX = 2;
    private int _cursorY = 2;
    private int _rowHeight;
    private bool _disposed;

    // Reusable scratch buffers for separable 2D EDT to keep per-glyph rasterization fast and low-GC.
    private float[] _insideDist = [];
    private float[] _outsideDist = [];
    private float[] _edtF = [];
    private float[] _edtD = [];
    private int[] _edtV = [];
    private float[] _edtZ = [];
    private byte[] _uploadBuffer = [];

    private readonly record struct GlyphKey(string Text, string FontFamily, bool Bold);

    public NeonGlyphAtlas(GpuDevice gpu)
    {
        _gpu = gpu;
    }

    public GpuTexture Texture => _texture ??= CreateBackingTexture();

    public NeonGlyphEntry GetOrAdd(string glyphText, string fontFamily, bool bold = true)
    {
        if (string.IsNullOrEmpty(glyphText))
            return default;

        var key = new GlyphKey(glyphText, fontFamily, bold);
        if (_entries.TryGetValue(key, out var existing))
            return existing;

        var entry = RasterizeAndPack(key);
        _entries[key] = entry;
        return entry;
    }

    public void Reset()
    {
        _entries.Clear();
        _cursorX = 2;
        _cursorY = 2;
        _rowHeight = 0;
    }

    private GpuTexture CreateBackingTexture()
    {
        var tex = _gpu.CreateTexture(AtlasSize, AtlasSize, ReadOnlySpan<byte>.Empty, GpuFilter.Linear);
        _gpu.Resources.Texture(tex.Id, (long)AtlasSize * AtlasSize * 4);
        return tex;
    }

    private unsafe NeonGlyphEntry RasterizeAndPack(GlyphKey key)
    {
        var style = key.Bold ? SKFontStyle.Bold : SKFontStyle.Normal;
        using var typeface = EffectTextureCache.ResolveTypeface(key.FontFamily, style, key.Text);
        using var font = new SKFont(typeface, BaseFontSize)
        {
            Edging = SKFontEdging.Antialias,
            Subpixel = true,
        };

        var advancePx = font.MeasureText(key.Text, out var bounds);
        if (bounds.IsEmpty)
        {
            // Whitespace or non-rendering character: keep advance without touching atlas pixels.
            var spaceAdvance = MathF.Max(advancePx, BaseFontSize * 0.36f) / BaseFontSize;
            return new NeonGlyphEntry(Vector2.Zero, Vector2.Zero, 0f, 0f, spaceAdvance, 0f, 0f);
        }

        var tightW = Math.Max(1, (int)MathF.Ceiling(bounds.Width));
        var tightH = Math.Max(1, (int)MathF.Ceiling(bounds.Height));
        var cellW = Math.Min(AtlasSize - 4, tightW + CellPadding * 2);
        var cellH = Math.Min(AtlasSize - 4, tightH + CellPadding * 2);

        if (_cursorX + cellW + 2 > AtlasSize)
        {
            _cursorX = 2;
            _cursorY += _rowHeight + 2;
            _rowHeight = 0;
        }
        if (_cursorY + cellH + 2 > AtlasSize)
        {
            // Atlas full (only happens after thousands of unique CJK glyphs); reset cleanly.
            Reset();
        }

        using var bitmap = new SKBitmap(new SKImageInfo(cellW, cellH, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Color = SKColors.White,
        };
        canvas.Clear(SKColors.Transparent);
        var drawX = CellPadding - bounds.Left;
        var drawY = CellPadding - bounds.Top;
        canvas.DrawText(key.Text, drawX, drawY, SKTextAlign.Left, font, paint);
        canvas.Flush();

        var pixelCount = cellW * cellH;
        EnsureScratch(pixelCount, Math.Max(cellW, cellH));
        var src = new ReadOnlySpan<byte>((void*)bitmap.GetPixels(), pixelCount * 4);

        for (var i = 0; i < pixelCount; i++)
        {
            var alpha = src[i * 4 + 3] / 255f;
            if (alpha >= 0.5f)
            {
                _outsideDist[i] = 0f;
                _insideDist[i] = InfinityDist;
            }
            else
            {
                _outsideDist[i] = InfinityDist;
                _insideDist[i] = 0f;
            }
        }

        ComputeEdt2D(_outsideDist, cellW, cellH);
        ComputeEdt2D(_insideDist, cellW, cellH);

        var uploadSpan = _uploadBuffer.AsSpan(0, pixelCount * 4);
        var invH = 1f / MathF.Max(1f, cellH - 1f);
        for (var y = 0; y < cellH; y++)
        {
            var vGrad = (byte)Math.Clamp((int)MathF.Round(y * invH * 255f), 0, 255);
            var rowOffset = y * cellW;
            for (var x = 0; x < cellW; x++)
            {
                var idx = rowOffset + x;
                var coverage = src[idx * 4 + 3];
                // Sub-pixel edge refinement: adjust distance near boundary using fractional alpha.
                var dOut = MathF.Min(MathF.Sqrt(_outsideDist[idx]), SdfSpreadPixels * 2f);
                var dIn = MathF.Min(MathF.Sqrt(_insideDist[idx]), SdfSpreadPixels * 2f);
                var signedDist = dIn - dOut + (coverage / 255f - 0.5f);
                var sdfNorm = Math.Clamp(0.5f + signedDist / (2f * SdfSpreadPixels), 0f, 1f);

                var dst = idx * 4;
                uploadSpan[dst] = (byte)MathF.Round(sdfNorm * 255f); // R: SDF (0.5 = edge)
                uploadSpan[dst + 1] = coverage;                      // G: Crisp alpha
                uploadSpan[dst + 2] = vGrad;                         // B: Vertical gradient ramp
                uploadSpan[dst + 3] = 255;                           // A: Solid
            }
        }

        var atlasTex = Texture;
        _gpu.UpdateTextureRegion(atlasTex, _cursorX, _cursorY, cellW, cellH, uploadSpan);

        var invAtlas = 1f / AtlasSize;
        var uvMin = new Vector2((_cursorX + 0.5f) * invAtlas, (_cursorY + 0.5f) * invAtlas);
        var uvMax = new Vector2((_cursorX + cellW - 0.5f) * invAtlas, (_cursorY + cellH - 0.5f) * invAtlas);

        _cursorX += cellW + 2;
        if (cellH > _rowHeight)
            _rowHeight = cellH;

        var invFont = 1f / BaseFontSize;
        var quadW = cellW * invFont;
        var quadH = cellH * invFont;
        var advance = MathF.Max(advancePx, tightW * 0.92f) * invFont;
        // Center offset relative to glyph's typographic origin (horizontal center of advance, vertical center near cap-height/2).
        var bearingX = (bounds.Left - CellPadding + cellW * 0.5f) * invFont;
        var bearingY = -(bounds.Top - CellPadding + cellH * 0.5f) * invFont;

        return new NeonGlyphEntry(uvMin, uvMax, quadW, quadH, advance, bearingX, bearingY);
    }

    private void EnsureScratch(int pixelCount, int maxDim)
    {
        if (_insideDist.Length < pixelCount)
        {
            _insideDist = new float[pixelCount];
            _outsideDist = new float[pixelCount];
            _uploadBuffer = new byte[pixelCount * 4];
        }
        if (_edtF.Length < maxDim + 2)
        {
            var n = maxDim + 16;
            _edtF = new float[n];
            _edtD = new float[n];
            _edtV = new int[n];
            _edtZ = new float[n + 1];
        }
    }

    /// <summary>
    /// Felzenszwalb & Huttenlocher 线性时间 O(W*H) 可分离 2D 平方欧氏距离变换。
    /// </summary>
    private void ComputeEdt2D(float[] grid, int width, int height)
    {
        // Pass 1: transform columns
        for (var x = 0; x < width; x++)
        {
            for (var y = 0; y < height; y++)
                _edtF[y] = grid[y * width + x];
            ComputeEdt1D(_edtF, _edtD, height);
            for (var y = 0; y < height; y++)
                grid[y * width + x] = _edtD[y];
        }

        // Pass 2: transform rows
        for (var y = 0; y < height; y++)
        {
            var offset = y * width;
            for (var x = 0; x < width; x++)
                _edtF[x] = grid[offset + x];
            ComputeEdt1D(_edtF, _edtD, width);
            for (var x = 0; x < width; x++)
                grid[offset + x] = _edtD[x];
        }
    }

    private void ComputeEdt1D(float[] f, float[] d, int n)
    {
        var v = _edtV;
        var z = _edtZ;
        var k = 0;
        v[0] = 0;
        z[0] = float.NegativeInfinity;
        z[1] = float.PositiveInfinity;

        for (var q = 1; q < n; q++)
        {
            float s;
            while (true)
            {
                var r = v[k];
                var fq = f[q];
                var fr = f[r];
                if (fq >= InfinityDist * 0.5f && fr >= InfinityDist * 0.5f)
                {
                    s = float.PositiveInfinity;
                    break;
                }
                s = ((fq + q * q) - (fr + r * r)) / (2f * (q - r));
                if (s > z[k] || k == 0)
                {
                    if (s <= z[k] && k == 0)
                    {
                        v[0] = q;
                        z[0] = float.NegativeInfinity;
                        z[1] = float.PositiveInfinity;
                        goto NextQ;
                    }
                    break;
                }
                k--;
            }
            k++;
            v[k] = q;
            z[k] = s;
            z[k + 1] = float.PositiveInfinity;
            NextQ:;
        }

        k = 0;
        for (var q = 0; q < n; q++)
        {
            while (z[k + 1] < q)
                k++;
            var dx = q - v[k];
            d[q] = dx * dx + f[v[k]];
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_texture is not null)
        {
            _gpu.Resources.ReleaseTexture(_texture.Id);
            _texture.Dispose();
            _texture = null;
        }
        _entries.Clear();
    }
}
