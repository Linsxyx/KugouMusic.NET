using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using AvaloniaSilkEffects.Engine;
using Silk.NET.OpenGL;

// 公共原生 OpenGL 3.3 动效引擎内核（Engine/）的数学单元测试与真实 GL 硬件实例化 / 频谱纹理 / 封面纹理验证

namespace AvaloniaSilkEffects.Tests;

public sealed class EngineOpenGlTests
{
    private const string Framework = "/System/Library/Frameworks/OpenGL.framework/OpenGL";
    [DllImport(Framework)] private static extern int CGLChoosePixelFormat(int[] attributes, out nint format, out int count);
    [DllImport(Framework)] private static extern int CGLCreateContext(nint format, nint share, out nint context);
    [DllImport(Framework)] private static extern int CGLSetCurrentContext(nint context);
    [DllImport(Framework)] private static extern nint CGLGetCurrentContext();
    [DllImport(Framework)] private static extern int CGLDestroyContext(nint context);
    [DllImport(Framework)] private static extern int CGLDestroyPixelFormat(nint format);

    [Fact]
    public void Camera3DMatchesRightHandedYDownConventionAndAspectExtents()
    {
        var cam = Camera3D.BuildFromOrbit(
            target: Vector3.Zero,
            distance: 800f,
            yawRadians: 0f,
            pitchRadians: 0f,
            rollRadians: 0f,
            fovYRadians: MathF.PI / 3f,
            aspect: 16f / 10f);

        Assert.True(cam.Right.X > 0.99f, $"Expected +X right, got {cam.Right}");
        Assert.True(cam.Down.Y > 0.99f, $"Expected +Y down, got {cam.Down}");
        Assert.True(cam.Forward.Z < -0.99f, $"Expected -Z forward, got {cam.Forward}");

        var extents = cam.FocusHalfExtents;
        Assert.InRange(extents.X / extents.Y, 1.59f, 1.61f);
        Assert.Equal(0f, Camera3D.ComputeDefocus(cam, Vector3.Zero));
        Assert.True(Camera3D.ComputeDefocus(cam, new Vector3(0, 0, -500f)) > 0.5f);
    }

    [Fact]
    public void MusicFeatureAnalyzerResamplesFftAndDetectsBeatOnset()
    {
        var analyzer = new MusicFeatureAnalyzer();
        var quiet = new float[32];
        for (var i = 0; i < 10; i++)
            analyzer.Update(new MusicVisualInput(0, 0, 0, SpectrumBins: quiet), 1f / 60f);

        var kick = new float[32];
        for (var i = 0; i < 6; i++) kick[i] = 0.92f;
        for (var i = 6; i < 18; i++) kick[i] = 0.45f;
        var state = analyzer.Update(new MusicVisualInput(0, 0, 0, SpectrumBins: kick), 1f / 60f);

        Assert.True(state.Bass > 0.3f);
        Assert.True(state.BeatImpulse > 0.25f, $"Expected beat impulse on kick onset, got {state.BeatImpulse}");
        Assert.Equal(MusicFeatureAnalyzer.BinCount, analyzer.SmoothedBins.Length);
        Assert.True(analyzer.FastBins[0] > analyzer.FastBins[60]);
    }

    [MacOpenGlFact]
    public unsafe void HardwareInstancingSpectrumAndCoverTexturesWorkOnRealGl()
    {
        var previous = CGLGetCurrentContext();
        Assert.Equal(0, CGLChoosePixelFormat([99, 0x4100, 73, 0], out var format, out _));
        nint native = 0;
        try
        {
            Assert.Equal(0, CGLCreateContext(format, 0, out native));
            Assert.Equal(0, CGLSetCurrentContext(native));
            var library = NativeLibrary.Load(Framework);
            try
            {
                using var gl = GL.GetApi(name => NativeLibrary.TryGetExport(library, name, out var address) ? address : 0);
                using var device = new EffectDevice(gl);
                using var target = new EffectFramebuffer(gl);
                var size = new PixelSize(640, 360);
                target.EnsureSize(size.Width, size.Height);

                var scene = new InstancedProbeScene();
                scene.Initialize(device);
                scene.Resize(size, 1);
                try
                {
                    var frame = new EffectFrame(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1.0 / 60.0), size, 1, 1);
                    device.Render(scene, frame, (int)target.Framebuffer, new EffectColor(0.05f, 0.05f, 0.06f));
                    Assert.Equal(GLEnum.NoError, gl.GetError());
                    Assert.Equal(2, scene.LastInstancedDrawCalls);
                    Assert.True(scene.CoverPaletteCount >= 1);

                    var pixels = new byte[size.Width * size.Height * 4];
                    fixed (byte* p = pixels)
                        gl.ReadPixels(0, 0, (uint)size.Width, (uint)size.Height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                    Assert.Equal(GLEnum.NoError, gl.GetError());

                    // 确认实例化几何体确实绘制到了帧缓冲（存在高亮像素）
                    var brightPixels = 0;
                    for (var i = 0; i < pixels.Length; i += 4)
                    {
                        if (pixels[i] > 180 || pixels[i + 1] > 180)
                            brightPixels++;
                    }
                    Assert.True(brightPixels > 500, $"Expected instanced 3D geometry to render visible pixels, found {brightPixels}.");

                    // 同步验证单上下文 IBackdropPass（LatentBackdropPass）+ 独立后处理前景无缝预乘合成
                    var backdrop = new LatentBackdropPass
                    {
                        Palette = AvaloniaSilkEffects.Backgrounds.LatentPalette.Midnight with
                        {
                            Cover = [new EffectColor(0.20f, 0.45f, 0.90f, 1f), new EffectColor(0.85f, 0.30f, 0.50f, 1f)],
                            UseCoverColorsOnly = true,
                        },
                    };
                    var fgScene = new ForegroundPostProbeScene();
                    backdrop.Initialize(device);
                    backdrop.Resize(size, 1);
                    fgScene.Initialize(device);
                    fgScene.Resize(size, 1);
                    try
                    {
                        device.Render(fgScene, frame, (int)target.Framebuffer, EffectColor.Transparent, backdrop: backdrop);
                        Assert.Equal(GLEnum.NoError, gl.GetError());
                        var compPixels = new byte[size.Width * size.Height * 4];
                        fixed (byte* p = compPixels)
                            gl.ReadPixels(0, 0, (uint)size.Width, (uint)size.Height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                        Assert.Equal(GLEnum.NoError, gl.GetError());

                        // 角落像素应由 LatentBackdropPass 填充（非全黑透明），中心像素应为前景亮白方块
                        var cornerIdx = (10 * size.Width + 10) * 4;
                        var centerIdx = ((size.Height / 2) * size.Width + (size.Width / 2)) * 4;
                        Assert.Equal(255, compPixels[cornerIdx + 3]);
                        Assert.True(compPixels[cornerIdx] + compPixels[cornerIdx + 1] + compPixels[cornerIdx + 2] > 15,
                            "Expected LatentBackdropPass to paint the corner pixels.");
                        Assert.True(compPixels[centerIdx] > 210 && compPixels[centerIdx + 1] > 210 && compPixels[centerIdx + 2] > 210,
                            "Expected post-processed foreground quad to composite cleanly over the backdrop.");
                    }
                    finally
                    {
                        fgScene.DisposeGpuResources();
                        backdrop.DisposeGpuResources();
                    }
                }
                finally
                {
                    scene.DisposeGpuResources();
                }
            }
            finally
            {
                NativeLibrary.Free(library);
            }
        }
        finally
        {
            _ = CGLSetCurrentContext(previous);
            if (native != 0) _ = CGLDestroyContext(native);
            _ = CGLDestroyPixelFormat(format);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1001:Types that own disposable fields should be disposable",
        Justification = "GPU resources are owned by the OpenGL context and released in DisposeGpuResources().")]
    private sealed class InstancedProbeScene : EffectScene
    {
        private InstancedPrimitives3D? _instanced;
        private AudioSpectrumTexture? _spectrum;
        private CoverGpuAsset? _cover;
        private readonly MusicFeatureAnalyzer _analyzer = new();
        private PixelSize _size = new(640, 360);

        public int LastInstancedDrawCalls { get; private set; }
        public int CoverPaletteCount => _cover?.Palette.Count ?? 0;

        public override void Initialize(EffectDevice device)
        {
            base.Initialize(device);
            _instanced = new InstancedPrimitives3D(device.Gpu);
            _spectrum = new AudioSpectrumTexture(device.Gpu);

            // 构造一张 32x32 彩色测试封面并验证 Mipmap 上传与色板提取
            var rgba = new byte[32 * 32 * 4];
            for (var i = 0; i < 32 * 32; i++)
            {
                rgba[i * 4] = (byte)(i % 2 == 0 ? 235 : 40);
                rgba[i * 4 + 1] = (byte)(i % 3 == 0 ? 190 : 60);
                rgba[i * 4 + 2] = 95;
                rgba[i * 4 + 3] = 255;
            }
            _cover = CoverTextureHelper.CreateFromRgba(device.Gpu, 32, 32, rgba);
        }

        public override void Resize(PixelSize pixelSize, double renderScaling) => _size = pixelSize;

        public override void Update(in EffectFrame frame)
        {
            var bins = new float[32];
            for (var i = 0; i < bins.Length; i++) bins[i] = 0.5f + 0.4f * MathF.Sin(i * 0.4f);
            _analyzer.Update(new MusicVisualInput(0.6f, 0.7f, 0.5f, SpectrumBins: bins), 1f / 60f);
            _spectrum?.Upload(_analyzer);
        }

        public override void Render(EffectRenderContext context)
        {
            if (_instanced is null) return;
            var cam = Camera3D.BuildFromOrbit(Vector3.Zero, 800f, 0f, 0f, 0f, 48f * MathF.PI / 180f, _size.Width / (float)_size.Height);
            _instanced.Clear();
            for (var i = 0; i < 120; i++)
            {
                var ang = i * 0.25f;
                var pos = new Vector3(MathF.Cos(ang) * 240f, MathF.Sin(ang) * 140f, (i % 7 - 3) * 40f);
                _instanced.AddTriangle(pos, 26f, Quaternion.CreateFromYawPitchRoll(ang, ang * 0.5f, ang), new EffectColor(0.95f, 0.80f, 0.20f, 1f));
            }
            for (var i = 0; i < 80; i++)
            {
                var ang = i * 0.31f;
                var pos = new Vector3(MathF.Sin(ang) * 180f, MathF.Cos(ang) * 110f, 0f);
                _instanced.AddQuad(pos, new Vector2(36f, 14f), Quaternion.CreateFromYawPitchRoll(0f, 0f, ang), EffectColor.White);
            }
            LastInstancedDrawCalls = _instanced.Flush(cam.ViewProj);
        }

        public override void DisposeGpuResources()
        {
            _instanced?.Dispose();
            _spectrum?.Dispose();
            _cover?.Dispose();
        }
    }

    private sealed class ForegroundPostProbeScene : EffectScene
    {
        private readonly ShapeNode _rect = new()
        {
            Shape = EffectShapeKind.Rectangle,
            Size = new Vector2(180, 120),
            Color = EffectColor.White,
        };

        public override void Resize(PixelSize pixelSize, double renderScaling)
        {
            _rect.Position = new Vector2(pixelSize.Width * 0.5f - 90f, pixelSize.Height * 0.5f - 60f);
        }

        public override void Update(in EffectFrame frame)
        {
            Device.PostProcess.Reset();
            Device.PostProcess.Bloom = 0.25f;
            Device.PostProcess.MultisampleCount = 4;
        }

        public override void Render(EffectRenderContext context) => context.Render(_rect);
    }

    [MacOpenGlFact]
    public unsafe void StreamingRingBufferWrapsAndRendersAccuratelyAcrossManyFlushes()
    {
        var previous = CGLGetCurrentContext();
        Assert.Equal(0, CGLChoosePixelFormat([99, 0x4100, 73, 0], out var format, out _));
        nint native = 0;
        try
        {
            Assert.Equal(0, CGLCreateContext(format, 0, out native));
            Assert.Equal(0, CGLSetCurrentContext(native));
            var library = NativeLibrary.Load(Framework);
            try
            {
                using var gl = GL.GetApi(name => NativeLibrary.TryGetExport(library, name, out var address) ? address : 0);
                using var device = new EffectDevice(gl);
                using var target = new EffectFramebuffer(gl);
                var size = new PixelSize(320, 180);
                target.EnsureSize(size.Width, size.Height);

                var scene = new RingBufferStressScene();
                scene.Initialize(device);
                scene.Resize(size, 1);
                try
                {
                    for (var i = 0; i < 6; i++)
                    {
                        var frame = new EffectFrame(TimeSpan.FromSeconds(i / 60.0), TimeSpan.FromSeconds(1.0 / 60.0), size, 1, (ulong)i);
                        device.Render(scene, frame, (int)target.Framebuffer, new EffectColor(0, 0, 0, 1));
                        Assert.Equal(GLEnum.NoError, gl.GetError());
                    }

                    Assert.True(device.FrameMetrics.Flushes >= 40, $"Expected >=40 flushes, got {device.FrameMetrics.Flushes}");
                    Assert.True(device.FrameMetrics.UploadedBytes > 256 * 1024,
                        $"Expected streaming uploads to exceed initial 256 KiB ring capacity, got {device.FrameMetrics.UploadedBytes}");

                    var pixels = new byte[size.Width * size.Height * 4];
                    fixed (byte* p = pixels)
                        gl.ReadPixels(0, 0, (uint)size.Width, (uint)size.Height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                    Assert.Equal(GLEnum.NoError, gl.GetError());

                    // Verify final flush quad at center (160, 90) rendered bright green after multiple ring wraps.
                    var centerIdx = ((size.Height / 2) * size.Width + (size.Width / 2)) * 4;
                    Assert.True(pixels[centerIdx + 1] > 200,
                        $"Expected center green marker >200 after ring-buffer wraps, got RGBA=({pixels[centerIdx]},{pixels[centerIdx + 1]},{pixels[centerIdx + 2]},{pixels[centerIdx + 3]})");
                }
                finally { scene.DisposeGpuResources(); }
            }
            finally { NativeLibrary.Free(library); }
        }
        finally
        {
            _ = CGLSetCurrentContext(previous);
            if (native != 0) _ = CGLDestroyContext(native);
            _ = CGLDestroyPixelFormat(format);
        }
    }

    private sealed class RingBufferStressScene : EffectScene
    {
        private EffectTexture? _texA;
        private EffectTexture? _texB;

        public override void Initialize(EffectDevice device)
        {
            base.Initialize(device);
            _texA = device.Textures.CreateRgba([255, 80, 40, 255], 1, 1);
            _texB = device.Textures.CreateRgba([40, 240, 90, 255], 1, 1);
        }

        public override void Render(EffectRenderContext context)
        {
            if (_texA is null || _texB is null) return;
            // Alternate textures across 44 batches with 60 quads each (> 570 KiB/frame) to force multi-wrap + auto-grow.
            for (var batch = 0; batch < 44; batch++)
            {
                var tex = (batch & 1) == 0 ? _texA : _texB;
                for (var q = 0; q < 60; q++)
                {
                    var x = (batch * 7 + q * 3) % 300;
                    var y = (batch * 5 + q * 2) % 160;
                    context.Primitives.DrawTexture(tex, Matrix3x2.CreateTranslation(x, y), new Vector2(8, 8), 1f, EffectBlendMode.Alpha, EffectColor.White);
                }
            }
            // Final marker quad at center using _texB (bright green).
            context.Primitives.DrawTexture(_texB, Matrix3x2.CreateTranslation(140, 70), new Vector2(40, 40), 1f, EffectBlendMode.Alpha, EffectColor.White);
        }

        public override void DisposeGpuResources()
        {
            if (_texA is not null) Device.Textures.Release(_texA);
            if (_texB is not null) Device.Textures.Release(_texB);
            _texA = _texB = null;
        }
    }
}
