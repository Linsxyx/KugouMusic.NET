using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AvaloniaSilkEffects.Gpu;
using SkiaSharp;

// 公共专辑封面 GPU 纹理与主色板桥接器：将封面图像一次上传为 Mipmap 纹理并提取高纯度色板，供 3D 场景与 Shader 复用

namespace AvaloniaSilkEffects.Engine;

/// <summary>
/// 专辑封面 GPU 资产封装（纹理 + 提取主色板），生命周期随切歌统一管理。
/// </summary>
internal sealed class CoverGpuAsset : IDisposable
{
    private bool _disposed;

    public CoverGpuAsset(GpuTexture texture, IReadOnlyList<EffectColor> palette)
    {
        Texture = texture;
        Palette = palette;
    }

    public GpuTexture Texture { get; }
    public IReadOnlyList<EffectColor> Palette { get; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Texture.Dispose();
    }
}

/// <summary>
/// 从编码图片字节或 RGBA 像素构建带 Mipmap 的封面 GPU 纹理，并提取 5 色协调色板。
/// </summary>
internal static class CoverTextureHelper
{
    private const int MaxCoverDimension = 512;

    public static unsafe CoverGpuAsset? CreateFromEncodedBytes(GpuDevice gpu, ReadOnlySpan<byte> encodedBytes)
    {
        if (encodedBytes.IsEmpty) return null;
        using var data = SKData.CreateCopy(encodedBytes);
        using var decoded = SKBitmap.Decode(data);
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
            return null;

        var targetW = decoded.Width;
        var targetH = decoded.Height;
        if (targetW > MaxCoverDimension || targetH > MaxCoverDimension)
        {
            var scale = MaxCoverDimension / (float)Math.Max(targetW, targetH);
            targetW = Math.Max(1, (int)MathF.Round(targetW * scale));
            targetH = Math.Max(1, (int)MathF.Round(targetH * scale));
        }

        using var rgba = new SKBitmap(new SKImageInfo(targetW, targetH, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(rgba))
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawBitmap(decoded, new SKRect(0, 0, targetW, targetH), paint);
            canvas.Flush();
        }

        var pixels = new ReadOnlySpan<byte>((void*)rgba.GetPixels(), rgba.ByteCount);
        return CreateFromRgba(gpu, targetW, targetH, pixels);
    }

    public static CoverGpuAsset CreateFromRgba(GpuDevice gpu, int width, int height, ReadOnlySpan<byte> rgba)
    {
        var texture = gpu.CreateTexture(width, height, rgba, GpuFilter.LinearMipmap);
        gpu.Resources.Texture(texture.Id, rgba.Length);
        var palette = ExtractPalette(width, height, rgba, maxColors: 5);
        return new CoverGpuAsset(texture, palette);
    }

    private static EffectColor[] ExtractPalette(int width, int height, ReadOnlySpan<byte> rgba, int maxColors)
    {
        var samples = new List<(EffectColor Color, float Score)>(64);
        var stepX = Math.Max(1, width / 8);
        var stepY = Math.Max(1, height / 8);

        for (var y = stepY / 2; y < height; y += stepY)
        {
            for (var x = stepX / 2; x < width; x += stepX)
            {
                var idx = (y * width + x) * 4;
                if (idx + 3 >= rgba.Length) continue;
                var a = rgba[idx + 3] / 255f;
                if (a < 0.5f) continue;
                var r = Math.Clamp(rgba[idx] / 255f / a, 0f, 1f);
                var g = Math.Clamp(rgba[idx + 1] / 255f / a, 0f, 1f);
                var b = Math.Clamp(rgba[idx + 2] / 255f / a, 0f, 1f);
                var max = MathF.Max(r, MathF.Max(g, b));
                var min = MathF.Min(r, MathF.Min(g, b));
                var sat = max > 0.001f ? (max - min) / max : 0f;
                var lum = r * 0.299f + g * 0.587f + b * 0.114f;
                var score = sat * 1.4f + (1f - MathF.Abs(lum - 0.52f) * 1.5f) * 0.6f;
                samples.Add((new EffectColor(r, g, b, 1f), score));
            }
        }

        samples.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        var chosen = new List<EffectColor>(maxColors);
        foreach (var (col, _) in samples)
        {
            var distinct = true;
            foreach (var existing in chosen)
            {
                var dr = col.R - existing.R;
                var dg = col.G - existing.G;
                var db = col.B - existing.B;
                if (dr * dr + dg * dg + db * db < 0.045f)
                {
                    distinct = false;
                    break;
                }
            }
            if (distinct)
            {
                chosen.Add(col);
                if (chosen.Count >= maxColors) break;
            }
        }

        return chosen.Count > 0 ? [.. chosen] : [new EffectColor(0.90f, 0.72f, 0.14f, 1f)];
    }
}
