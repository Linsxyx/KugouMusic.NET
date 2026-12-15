using System.Diagnostics;
using AvaloniaSilkEffects.Engine;
using AvaloniaSilkEffects.Gpu;
using AvaloniaSilkEffects.Gpu.OpenGl;
using Silk.NET.OpenGL;

namespace AvaloniaSilkEffects;

public sealed class EffectDevice : IDisposable
{
    private readonly PostProcessPipeline _postProcessPipeline;
    private readonly EffectRenderContext _renderContext;
    private bool _disposed;

    internal EffectDevice(GL gl)
    {
        Gpu = new GlGpuDevice(gl);
        try
        {
            Primitives = new EffectPrimitiveRenderer(Gpu);
            Textures = new EffectTextureCache(Gpu);
            PostProcess = new PostProcessSettings();
            _postProcessPipeline = new PostProcessPipeline(Gpu);
            _renderContext = new EffectRenderContext(this, Primitives);
        }
        catch
        {
            Textures?.Dispose();
            Primitives?.Dispose();
            Gpu.Dispose();
            throw;
        }
    }

    internal GlGpuDevice Gpu { get; }
    public string OpenGlVersion => Gpu.ApiVersion;
    public string Renderer => Gpu.Renderer;
    public EffectPrimitiveRenderer Primitives { get; }
    public EffectTextureCache Textures { get; }
    public PostProcessSettings PostProcess { get; }
    public EffectDeviceFrameMetrics FrameMetrics { get; private set; }

    /// <summary>Renders into an OpenGL framebuffer the caller owns (tests, Avalonia's GL surface).</summary>
    internal void Render(
        IEffectScene scene,
        in EffectFrame frame,
        int targetFramebuffer,
        EffectColor clearColor,
        double prepareMilliseconds = 0, long prepareAllocatedBytes = 0,
        IBackdropPass? backdrop = null)
    {
        Render(scene, frame, Gpu.WrapFramebuffer(targetFramebuffer, frame.PixelSize.Width, frame.PixelSize.Height),
            clearColor, prepareMilliseconds, prepareAllocatedBytes, backdrop);
    }

    internal void Render(
        IEffectScene scene,
        in EffectFrame frame,
        GpuRenderTarget output,
        EffectColor clearColor,
        double prepareMilliseconds = 0, long prepareAllocatedBytes = 0,
        IBackdropPass? backdrop = null)
    {
        ThrowIfDisposed();
        var started = Stopwatch.GetTimestamp();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var resources = Gpu.Resources;
        Gpu.BeginFrame(output);
        Textures.BeginFrame();
        try
        {
            backdrop?.Update(frame);
            scene.Update(frame);
            var updated = Stopwatch.GetTimestamp();

            Primitives.Begin(frame.PixelSize.Width, frame.PixelSize.Height);
            _renderContext.PixelSize = frame.PixelSize;

            // 单上下文背景通道：先在输出帧缓冲上绘制背景，再把前景（及其独立后处理）无缝预乘合成叠加其上
            if (backdrop is not null)
            {
                Gpu.SetTarget(output);
                Gpu.SetBlend(GpuBlend.None);
                Gpu.Clear(clearColor.Premultiplied(), stencil: true);
                backdrop.Render(_renderContext);
                Primitives.Flush();
                Gpu.SetBlend(GpuBlend.Alpha);
            }

            var postProcessingEnabled = PostProcess.IsEnabled;
            _postProcessPipeline.Begin(
                frame.PixelSize.Width, frame.PixelSize.Height,
                backdrop is not null ? EffectColor.Transparent : clearColor,
                postProcessingEnabled, PostProcess.ResolutionScale, PostProcess.MultisampleCount,
                clearColorAttachment: backdrop is null);
            scene.Render(_renderContext);
            Primitives.Flush();
            var drawn = Stopwatch.GetTimestamp();
            _postProcessPipeline.End(output, PostProcess, blendOverOutput: backdrop is not null);
            var postProcessed = Stopwatch.GetTimestamp();
            Textures.Collect();
            var collected = Stopwatch.GetTimestamp();
            var timings = new EffectFrameTimings(prepareMilliseconds,
                Stopwatch.GetElapsedTime(started, updated).TotalMilliseconds,
                Stopwatch.GetElapsedTime(updated, drawn).TotalMilliseconds - resources.FrameCustomPostMilliseconds,
                Stopwatch.GetElapsedTime(drawn, postProcessed).TotalMilliseconds + resources.FrameCustomPostMilliseconds,
                Stopwatch.GetElapsedTime(postProcessed, collected).TotalMilliseconds,
                resources.FrameTextPreparationMilliseconds,
                prepareMilliseconds + Stopwatch.GetElapsedTime(started, collected).TotalMilliseconds,
                prepareAllocatedBytes + GC.GetAllocatedBytesForCurrentThread() - allocated)
            { TextWork = resources.TextWork };
            FrameMetrics = new EffectDeviceFrameMetrics(
                Primitives.FrameDrawCalls + _postProcessPipeline.FrameDrawCalls,
                Primitives.FrameFlushes,
                resources.FrameUploadedBytes,
                postProcessingEnabled,
                Textures.Count,
                Textures.ResidentBytes)
            {
                MultisampleCount = _postProcessPipeline.MultisampleCount,
                Timings = timings,
                GpuResources = resources.Snapshot,
                CreatedTextures = resources.FrameCreatedTextures,
                ReleasedTextures = resources.FrameReleasedTextures,
            };
        }
        finally
        {
            Gpu.EndFrame();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Textures.Dispose();
        Primitives.Dispose();
        _postProcessPipeline.Dispose();
        Gpu.Dispose();
    }

    internal void Abandon()
    {
        if (_disposed)
            return;
        _disposed = true;
        Textures.Abandon();
        Gpu.Abandon();
    }
}

public readonly record struct EffectDeviceFrameMetrics(
    int DrawCalls,
    int Flushes,
    long UploadedBytes,
    bool PostProcessingEnabled,
    int ResidentTextures,
    long ResidentTextureBytes)
{
    public int MultisampleCount { get; init; } = 1;
    public EffectFrameTimings Timings { get; init; }
    public EffectGpuResourceStatistics GpuResources { get; init; }
    public int CreatedTextures { get; init; }
    public int ReleasedTextures { get; init; }
}
