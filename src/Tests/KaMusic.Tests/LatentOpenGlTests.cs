using System.Runtime.InteropServices;
using Avalonia;
using KugouAvaloniaPlayer.Controls;
using AvaloniaSilkEffects.Backgrounds;
using Silk.NET.OpenGL;

namespace AvaloniaSilkEffects.Tests;

public sealed class MacOpenGlFactAttribute : FactAttribute
{
    private const string OpenGlFramework = "/System/Library/Frameworks/OpenGL.framework/OpenGL";
    private static readonly Lazy<string?> SkipReason = new(ProbeSkipReason);

    [DllImport(OpenGlFramework)]
    private static extern int CGLChoosePixelFormat(int[] attributes, out nint format, out int count);

    [DllImport(OpenGlFramework)]
    private static extern int CGLCreateContext(nint format, nint share, out nint context);

    [DllImport(OpenGlFramework)]
    private static extern int CGLDestroyContext(nint context);

    [DllImport(OpenGlFramework)]
    private static extern int CGLDestroyPixelFormat(nint format);

    public MacOpenGlFactAttribute()
    {
        if (SkipReason.Value is { } reason)
            Skip = reason;
    }

    private static string? ProbeSkipReason()
    {
        if (!OperatingSystem.IsMacOS())
            return "Requires macOS CGL desktop OpenGL.";

        nint format = 0;
        nint context = 0;
        try
        {
            var err = CGLChoosePixelFormat([99, 0x4100, 73, 0], out format, out var count);
            if (err != 0 || format == 0 || count <= 0)
                return "No accelerated OpenGL/CGL pixel format available on this macOS host.";

            if (CGLCreateContext(format, 0, out context) != 0 || context == 0)
                return "No accelerated OpenGL/CGL pixel format available on this macOS host.";

            return null;
        }
        catch (Exception)
        {
            return "No accelerated OpenGL/CGL pixel format available on this macOS host.";
        }
        finally
        {
            if (context != 0)
                _ = CGLDestroyContext(context);
            if (format != 0)
                _ = CGLDestroyPixelFormat(format);
        }
    }
}

public sealed class LatentOpenGlTests
{
    private const string Framework = "/System/Library/Frameworks/OpenGL.framework/OpenGL";
    [DllImport(Framework)] private static extern int CGLChoosePixelFormat(int[] attributes,out nint format,out int count);
    [DllImport(Framework)] private static extern int CGLCreateContext(nint format,nint share,out nint context);
    [DllImport(Framework)] private static extern int CGLSetCurrentContext(nint context);
    [DllImport(Framework)] private static extern nint CGLGetCurrentContext();
    [DllImport(Framework)] private static extern int CGLDestroyContext(nint context);
    [DllImport(Framework)] private static extern int CGLDestroyPixelFormat(nint format);

    [MacOpenGlFact]
    public unsafe void FumeBackgroundRespondsToAudioWithFrozenTimeAndCamera()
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
                var size = new PixelSize(480, 320);
                target.EnsureSize(size.Width, size.Height);
                var shapes = FumeBackgroundScene.Build(null, 480, 320);
                foreach (var kind in Enum.GetValues<FumeShapeKind>())
                {
                    var article = new FumeArticleLayout
                    {
                        Width = 480, Height = 320, ViewportHeight = 320,
                        PaperBounds = new(0, 0, 480, 320), Blocks = [], ChronologicalBlocks = [],
                        BlocksBySourceIndex = new Dictionary<int, FumeArticleBlock>()
                    };
                    var shape = shapes.First(s => s.Kind == kind) with { X = 240, Y = 90, Size = 120, Opacity = 0.16 };
                    var scene = new FumeEffectScene();
                    scene.Initialize(device);
                    scene.Resize(size, 1);
                    try
                    {
                        byte[] Capture(double energy)
                        {
                            scene.Publish(new Rect(0, 0, 480, 320), new FumeFrame(
                                article, [shape], 2, -1, 2, 240, 160, 1,
                                new(energy, energy, energy, energy, energy), 1, 1, 0, "Arial", true));
                            device.Render(scene, new EffectFrame(TimeSpan.FromSeconds(2), TimeSpan.Zero, size, 1, 0),
                                (int)target.Framebuffer, EffectColor.Transparent);
                            var pixels = new byte[size.Width * size.Height * 4];
                            fixed (byte* p = pixels)
                                gl.ReadPixels(0, 0, (uint)size.Width, (uint)size.Height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                            Assert.Equal(GLEnum.NoError, gl.GetError());
                            return pixels;
                        }
                        var silent = Capture(0);
                        Assert.Contains(silent, value => value != 0);
                        var loud = Capture(1);
                        Assert.False(silent.SequenceEqual(loud), $"{kind} must react to audio without camera or time changes.");
                        Assert.True(silent.SequenceEqual(Capture(0)), $"{kind} must return to its silent state.");
                    }
                    finally { scene.DisposeGpuResources(); }
                }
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

    [MacOpenGlFact]
    public unsafe void SonnetRecreatesEvictedGlyphTextures()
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
                var theme = new Sonnet.SonnetTheme(EffectColor.Transparent, EffectColor.White,
                    EffectColor.White, EffectColor.White);
                var program = Sonnet.SonnetProgramCompiler.Compile(
                    [new Sonnet.SonnetLine("歌词恢复", 0, 10, [new("歌词恢复", 0, 10)])], "eviction");
                var scene = new Sonnet.SonnetScene(program, theme, new Sonnet.SonnetTuning
                {
                    ShowOnlyText = true, ShowChromaticSplit = false, EnableTransitions = false,
                });
                scene.Initialize(device);
                scene.Resize(size, 1);
                try
                {
                    var frame = new EffectFrame(TimeSpan.FromSeconds(2), TimeSpan.Zero, size, 1, 0);
                    byte[] Capture()
                    {
                        device.Render(scene, frame, (int)target.Framebuffer, EffectColor.Transparent);
                        var pixels = new byte[size.Width * size.Height * 4];
                        fixed (byte* p = pixels)
                            gl.ReadPixels(0, 0, (uint)size.Width, (uint)size.Height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                        Assert.Equal(GLEnum.NoError, gl.GetError());
                        return pixels;
                    }
                    var before = Capture();
                    Assert.Contains(before, value => value != 0);
                    // Simulate a cached paragraph becoming idle while other lyrics play.
                    for (var i = 0; i < 160; i++) device.Textures.BeginFrame();
                    device.Textures.Collect();
                    Assert.Equal(0, device.Textures.Count);
                    var after = Capture();
                    Assert.True(before.SequenceEqual(after), "Revisiting cached lyrics after eviction must render identical pixels.");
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

    [MacOpenGlFact]
    public unsafe void CoverOnlyMaterialIgnoresGoldAccentAndRendersFifthAndSixthCoverColors()
    {
        var previous = CGLGetCurrentContext();
        Assert.Equal(0,CGLChoosePixelFormat([99,0x4100,73,0],out var format,out _));
        nint native = 0;
        try
        {
            Assert.Equal(0,CGLCreateContext(format,0,out native));
            Assert.Equal(0,CGLSetCurrentContext(native));
            var library = NativeLibrary.Load(Framework);
            try
            {
                using var gl = GL.GetApi(name => NativeLibrary.TryGetExport(library,name,out var address) ? address : 0);
                using var device = new EffectDevice(gl);
                using var target = new EffectFramebuffer(gl);
                var size = new PixelSize(320,180);
                target.EnsureSize(size.Width,size.Height);
                var scene = new LatentBackgroundScene();
                scene.Initialize(device);
                scene.Resize(size,1);
                try
                {
                    byte[] Capture(LatentPalette palette)
                    {
                        scene.Palette = palette;
                        device.Render(scene,new EffectFrame(TimeSpan.Zero,TimeSpan.Zero,size,1,0),
                            (int)target.Framebuffer,EffectColor.Transparent);
                        var pixels = new byte[size.Width*size.Height*4];
                        fixed (byte* p = pixels)
                            gl.ReadPixels(0,0,(uint)size.Width,(uint)size.Height,PixelFormat.Rgba,PixelType.UnsignedByte,p);
                        Assert.Equal(GLEnum.NoError,gl.GetError());
                        return pixels;
                    }
                    var blue = new EffectColor(.08f,.2f,.8f);
                    var palette = new LatentPalette(new(.031f,.047f,.086f),EffectColor.White,
                        new(.38f,.49f,.57f),new(214/255f,169/255f,31/255f),
                        Enumerable.Repeat(blue,6).ToArray()) { UseCoverColorsOnly = true };
                    var coverOnly = Capture(palette);
                    for (var i=0;i<coverOnly.Length;i+=4)
                        Assert.True(coverOnly[i+2] > coverOnly[i] && coverOnly[i+2] > coverOnly[i+1],
                            "A blue cover must stay blue across the material without a gold region.");
                    Assert.Equal(coverOnly,Capture(palette with { Accent = new(1,0,0) }));
                    Assert.False(coverOnly.SequenceEqual(Capture(palette with { UseCoverColorsOnly = false })),
                        "The cover-only preset must differ from the old theme-tinted material.");
                    foreach (var index in new[] { 4,5 })
                    {
                        var cover = palette.Cover.ToArray();
                        cover[index] = new(.8f,.1f,.1f);
                        Assert.False(coverOnly.SequenceEqual(Capture(palette with { Cover = cover })),
                            $"Cover color {index+1} must participate in the rendered material.");
                    }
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

    [MacOpenGlFact]
    public unsafe void FrozenShadersRenderResizeAndRecreateOnRealGl()
    {
        var previous = CGLGetCurrentContext();
        Assert.Equal(0,CGLChoosePixelFormat([99,0x4100,73,0],out var format,out _));
        nint native = 0;
        try
        {
            Assert.Equal(0,CGLCreateContext(format,0,out native));
            Assert.Equal(0,CGLSetCurrentContext(native));
            var library = NativeLibrary.Load(Framework);
            try
            {
                using var gl = GL.GetApi(name => NativeLibrary.TryGetExport(library,name,out var address) ? address : 0);
                using var device = new EffectDevice(gl);
                using var target = new EffectFramebuffer(gl);
                var scene = new LatentBackgroundScene();
                scene.Initialize(device);
                try
                {
                    for (var iteration=0;iteration<3;iteration++)
                    {
                        var size = new PixelSize(128+iteration*16,72+iteration*8);
                        target.EnsureSize(size.Width,size.Height);
                        scene.Resize(size,1.5);
                        var frame = new EffectFrame(TimeSpan.Zero,TimeSpan.Zero,size,1.5,0);
                        device.Render(scene,frame,(int)target.Framebuffer,EffectColor.Transparent);
                        var pixels = new byte[size.Width*size.Height*4];
                        fixed (byte* p = pixels)
                            gl.ReadPixels(0,0,(uint)size.Width,(uint)size.Height,PixelFormat.Rgba,PixelType.UnsignedByte,p);
                        Assert.Equal(GLEnum.NoError,gl.GetError());
                        Assert.All(Enumerable.Range(0,size.Width*size.Height),i => Assert.Equal((byte)255,pixels[i*4+3]));
                        Assert.True(pixels.Where((_,i)=>i%4!=3).Distinct().Count()>8,"Material must contain spatial/color variation.");
                        var first = pixels.ToArray();
                        scene.Palette = LatentPalette.Midnight with
                        {
                            Cover = new EffectColor[] { new(1,0,0),new(1,.4f,0),new(.7f,.1f,0),new(.9f,.3f,.1f) }
                        };
                        device.Render(scene,frame,(int)target.Framebuffer,EffectColor.Transparent);
                        fixed (byte* p = pixels)
                            gl.ReadPixels(0,0,(uint)size.Width,(uint)size.Height,PixelFormat.Rgba,PixelType.UnsignedByte,p);
                        Assert.False(first.SequenceEqual(pixels),"Cover palette must change the rendered material.");
                        Assert.Equal(3,device.FrameMetrics.DrawCalls);
                        scene.Palette = LatentPalette.Midnight;
                        scene.DisposeGpuResources();
                        scene.Initialize(device);
                    }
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

    [MacOpenGlFact]
    public void FumeStaticGeometryMeshEliminatesPerFramePolylineUploadsAndReducesRetinaVram()
    {
        TemperaOpenGlTests.WithGl(gl =>
        {
            var device = new EffectDevice(gl);
            var ledger = device.Gpu.Resources;
            using (device)
            using (var target = new EffectFramebuffer(gl))
            {
                var size = new PixelSize(2880, 1640);
                target.EnsureSize(size.Width, size.Height);
                var lines = Enumerable.Range(0, 32).Select(i => new AvaloniaLyrics.LyricLine
                {
                    Text = i % 3 == 0 ? $"夜空中最亮的星 第{i + 1}句" : $"Floating through the city lights line {i + 1}",
                    Start = TimeSpan.FromSeconds(1 + i * 3.5),
                    Duration = TimeSpan.FromSeconds(3.2),
                }).ToArray();
                var article = FumeArticleLayoutEngine.Build(lines, 1440, 820, "PingFang SC", 1.0, 1.0)!;
                var shapes = FumeBackgroundScene.Build(article, 1440, 820, "fume-batch3");

                var scene = new FumeEffectScene();
                var backdrop = new AvaloniaSilkEffects.Engine.LatentBackdropPass { Palette = LatentPalette.Midnight };
                scene.Initialize(device);
                scene.Resize(size, 2.0);
                backdrop.Initialize(device);
                backdrop.Resize(size, 2.0);
                try
                {
                    // 1. Steady-state background-only frames (empty Blocks) must upload <= 1 Spark glow batch (tiny bytes, zero polyline vertex upload).
                    var emptyArticle = new FumeArticleLayout
                    {
                        Width = article.Width, Height = article.Height, ViewportHeight = 820,
                        PaperBounds = article.PaperBounds, Blocks = [], ChronologicalBlocks = [],
                        BlocksBySourceIndex = new Dictionary<int, FumeArticleBlock>()
                    };
                    var bgFrame = new FumeFrame(emptyArticle, shapes, 4.0, -1, 4.0,
                        article.Width * 0.5, article.Height * 0.5, 0.5,
                        new(0.5, 0.5, 0.5, 0.5, 0.5), 1.0, 1.0, 1.0, "PingFang SC", true);
                    scene.Publish(new Rect(0, 0, 1440, 820), bgFrame);
                    device.Render(scene, new EffectFrame(TimeSpan.FromSeconds(4.0), TimeSpan.FromSeconds(1 / 60d), size, 2.0, 0),
                        (int)target.Framebuffer, EffectColor.Transparent, backdrop: backdrop);
                    Assert.True(scene.GeometryBufferBytes > 0, "Expected static EffectPolylineMesh VBO to be allocated.");

                    // Second frame: static polyline strokes upload 0 bytes; only batched Spark glow quads upload (~3 KB vs ~812 KB previously).
                    device.Render(scene, new EffectFrame(TimeSpan.FromSeconds(4.02), TimeSpan.FromSeconds(1 / 60d), size, 2.0, 1),
                        (int)target.Framebuffer, EffectColor.Transparent, backdrop: backdrop);
                    var bgMetrics = device.FrameMetrics;
                    Assert.True(bgMetrics.Flushes <= 2, $"Expected <= 2 flushes for batched Fume background, got {bgMetrics.Flushes}.");
                    Assert.True(bgMetrics.UploadedBytes < 16 * 1024,
                        $"Expected < 16 KiB dynamic upload for Fume background (was ~812 KiB), got {bgMetrics.UploadedBytes} B.");

                    // 2. Full 32-line Overview mode at Retina 2x stays well below 60 MiB texture VRAM and uploads almost zero bytes once warm.
                    var ovScale = Math.Min(1440.0 / Math.Max(1, article.Width), 820.0 / Math.Max(1, article.Height)) * 0.9;
                    var fullFrame = new FumeFrame(article, shapes, 20.0, 5, 20.0,
                        article.Width * 0.5, article.Height * 0.5, ovScale,
                        new(0.5, 0.5, 0.5, 0.5, 0.5), 1.0, 1.0, 1.0, "PingFang SC", true);
                    scene.Publish(new Rect(0, 0, 1440, 820), fullFrame);
                    device.Render(scene, new EffectFrame(TimeSpan.FromSeconds(20.0), TimeSpan.FromSeconds(1 / 60d), size, 2.0, 2),
                        (int)target.Framebuffer, EffectColor.Transparent, backdrop: backdrop);
                    device.Render(scene, new EffectFrame(TimeSpan.FromSeconds(20.02), TimeSpan.FromSeconds(1 / 60d), size, 2.0, 3),
                        (int)target.Framebuffer, EffectColor.Transparent, backdrop: backdrop);
                    var ovMetrics = device.FrameMetrics;
                    Assert.True(ovMetrics.GpuResources.TextureBytes < 60L * 1024 * 1024,
                        $"Expected Retina Fume texture VRAM < 60 MiB, got {ovMetrics.GpuResources.TextureBytes / 1048576.0:F1} MiB.");
                    Assert.True(ovMetrics.UploadedBytes < 32 * 1024,
                        $"Expected warm Overview upload < 32 KiB/f (was ~812 KiB/f), got {ovMetrics.UploadedBytes} B.");

                    // 3. Idle-frame prewarm warms upcoming lyric rows when zoomed into line 0.
                    scene.DisposeGpuResources();
                    var firstBlock = article.ChronologicalBlocks[0];
                    var playFrame = new FumeFrame(article, shapes, firstBlock.Line.Start.TotalSeconds + 0.5, firstBlock.SourceLineIndex, 1.5,
                        firstBlock.X + firstBlock.Width * 0.5, firstBlock.Y + firstBlock.Height * 0.5, 1.2,
                        new(0.4, 0.4, 0.4, 0.4, 0.4), 1.0, 1.0, 1.0, "PingFang SC", false);
                    scene.Publish(new Rect(0, 0, 1440, 820), playFrame);
                    device.Render(scene, new EffectFrame(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1 / 60d), size, 2.0, 4),
                        (int)target.Framebuffer, EffectColor.Transparent, backdrop: backdrop);
                    var rowsAfterFirst = scene.CachedRowTextureCount;
                    for (var f = 0; f < 6; f++)
                    {
                        device.Render(scene, new EffectFrame(TimeSpan.FromSeconds(1.52 + f * 0.016), TimeSpan.FromSeconds(1 / 60d), size, 2.0, (ulong)(5 + f)),
                            (int)target.Framebuffer, EffectColor.Transparent, backdrop: backdrop);
                    }
                    Assert.True(scene.CachedRowTextureCount >= rowsAfterFirst, "Prewarm should populate or preserve upcoming rows.");
                    Assert.Equal(GLEnum.NoError, gl.GetError());
                }
                finally
                {
                    scene.DisposeGpuResources();
                    backdrop.DisposeGpuResources();
                }
            }
            Assert.Equal(default, ledger.Snapshot);
        });
    }
}
