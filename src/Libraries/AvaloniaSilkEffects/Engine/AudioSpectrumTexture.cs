using System;
using AvaloniaSilkEffects.Gpu;

// 零分配 64x1 RGBA8 频谱 GPU 纹理：将实时 FFT 数据直接喂给 GLSL（R=平滑频谱、G=快速包络、B=峰值保持、A=255）

namespace AvaloniaSilkEffects.Engine;

/// <summary>
/// 实时 64-bin 音频频谱 GPU 纹理，供任意主题在 Shader 中直接通过 <c>sampler2D</c> 采样。
/// </summary>
internal sealed class AudioSpectrumTexture : IDisposable
{
    public const int Width = MusicFeatureAnalyzer.BinCount;

    private readonly GpuDevice _gpu;
    private readonly GpuTexture _texture;
    private readonly byte[] _pixels = new byte[Width * 4];
    private bool _disposed;

    public AudioSpectrumTexture(GpuDevice gpu)
    {
        _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
        for (var i = 0; i < Width; i++) _pixels[i * 4 + 3] = 255;
        _texture = gpu.CreateTexture(Width, 1, _pixels, GpuFilter.Linear);
        gpu.Resources.Texture(_texture.Id, _pixels.Length);
    }

    public GpuTexture Texture => _texture;

    /// <summary>将分析器当前的 64-bin 频谱状态原地刷新到 GPU 纹理（零托管分配）。</summary>
    public void Upload(MusicFeatureAnalyzer analyzer)
    {
        if (_disposed) return;
        var smooth = analyzer.SmoothedBins;
        var fast = analyzer.FastBins;
        var peak = analyzer.PeakBins;
        for (var i = 0; i < Width; i++)
        {
            var dst = i * 4;
            _pixels[dst] = ToByte(smooth[i]);
            _pixels[dst + 1] = ToByte(fast[i]);
            _pixels[dst + 2] = ToByte(peak[i]);
            _pixels[dst + 3] = 255;
        }
        _gpu.UpdateTextureRegion(_texture, 0, 0, Width, 1, _pixels);
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _texture.Dispose();
        _gpu.Resources.ReleaseTexture(_texture.Id);
    }
}
