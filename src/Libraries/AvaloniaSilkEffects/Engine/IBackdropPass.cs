using Avalonia;
using AvaloniaSilkEffects.Backgrounds;

// 统一 Render Graph 背景通道契约：允许背景与前景在同一 OpenGL 上下文中顺序渲染，彻底告别双 OpenGL 控件割裂

namespace AvaloniaSilkEffects.Engine;

/// <summary>
/// 可插拔背景渲染通道，在前景 <see cref="IEffectScene"/> 之前运行于同一个 <see cref="EffectDevice"/> 上下文中。
/// </summary>
public interface IBackdropPass
{
    void Initialize(EffectDevice device);
    void Resize(PixelSize pixelSize, double renderScaling);
    void Update(in EffectFrame frame);
    void Render(EffectRenderContext context);
    void DisposeGpuResources();
}

/// <summary>
/// 将动态流体材质背景（<see cref="LatentBackgroundScene"/>）收编为标准 <see cref="IBackdropPass"/>，
/// 直接在前景主题的同一个 OpenGL 上下文中渲染，省去第二套 OpenGlControlBase 与双份合成开销。
/// </summary>
public sealed class LatentBackdropPass : IBackdropPass
{
    private readonly LatentBackgroundScene _inner = new();

    public LatentAudio Audio
    {
        get => _inner.Audio;
        set => _inner.Audio = value;
    }

    public LatentPalette Palette
    {
        get => _inner.Palette;
        set => _inner.Palette = value;
    }

    public void Initialize(EffectDevice device) => _inner.Initialize(device);
    public void Resize(PixelSize pixelSize, double renderScaling) => _inner.Resize(pixelSize, renderScaling);
    public void Update(in EffectFrame frame) => _inner.Update(frame);
    public void Render(EffectRenderContext context) => _inner.Render(context);
    public void DisposeGpuResources() => _inner.DisposeGpuResources();
}
