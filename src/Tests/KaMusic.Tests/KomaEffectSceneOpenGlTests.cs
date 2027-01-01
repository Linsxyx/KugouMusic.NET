using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using AvaloniaSilkEffects.Koma;
using Silk.NET.OpenGL;

// Koma（帧画）原生 OpenGL 3.3 场景的语义切词单元测试与真实 GL 渲染/Seek 确定性验证

namespace AvaloniaSilkEffects.Tests;

public sealed class KomaEffectSceneOpenGlTests
{
    private const string Framework = "/System/Library/Frameworks/OpenGL.framework/OpenGL";
    [DllImport(Framework)] private static extern int CGLChoosePixelFormat(int[] attributes, out nint format, out int count);
    [DllImport(Framework)] private static extern int CGLCreateContext(nint format, nint share, out nint context);
    [DllImport(Framework)] private static extern int CGLSetCurrentContext(nint context);
    [DllImport(Framework)] private static extern nint CGLGetCurrentContext();
    [DllImport(Framework)] private static extern int CGLDestroyContext(nint context);
    [DllImport(Framework)] private static extern int CGLDestroyPixelFormat(nint format);

    [Fact]
    public void ProgramCompilerSplitsMixedScriptIntoNonLinearClusters()
    {
        var lines = BuildShowcaseLines();
        var program = KomaProgramCompiler.Compile(lines, "koma-test-seed");

        Assert.Equal(lines.Count, program.Shots.Count);
        // 首句日语混排（けど実は魔ラ）应切出多角色视觉词组而非单条直排
        var first = program.Shots[0];
        Assert.Equal(KomaCompositionKind.StaircasePivot, first.Composition);
        Assert.True(first.Clusters.Count >= 3, $"Expected >=3 clusters, got {first.Clusters.Count}");
        Assert.Contains(first.Clusters, c => c.Role == KomaClusterRole.Hero);

        // 相邻镜头不重复相同构图原型
        for (var i = 1; i < program.Shots.Count; i++)
            Assert.NotEqual(program.Shots[i - 1].Composition, program.Shots[i].Composition);
    }

    [Fact]
    public void KomaCameraRespectsCameraIntensityTuningOption()
    {
        var lines = BuildShowcaseLines();
        var program = KomaProgramCompiler.Compile(lines, "koma-intensity-test");
        var calm = KomaCamera.Evaluate(program, 1, 3.38, 16f / 9f, 0.8f, 0.6f, cameraIntensity: 0.35f);
        var wild = KomaCamera.Evaluate(program, 1, 3.38, 16f / 9f, 0.8f, 0.6f, cameraIntensity: 1.45f);
        Assert.True(wild.FovRadians >= calm.FovRadians);
        Assert.NotEqual(calm.ViewProj, wild.ViewProj);
    }

    [Fact]
    public void KomaCameraTransitionsSmoothlyAcrossShotBoundaryWithoutFrameZeroSpike()
    {
        var lines = BuildShowcaseLines();
        var program = KomaProgramCompiler.Compile(lines, "koma-continuity-test");
        var boundary = program.Shots[1].StartTime;
        var before = KomaCamera.Evaluate(program, 0, boundary - 0.0001, 16f / 9f, 0f, 0f);
        var atStart = KomaCamera.Evaluate(program, 1, boundary, 16f / 9f, 0f, 0f);
        var mid = KomaCamera.Evaluate(program, 1, boundary + 0.16, 16f / 9f, 0f, 0f);

        // 切镜首帧 u=0 时速度包络为 0，且摄影机焦点与上一句末帧连续，消除 1 帧闪跳
        Assert.Equal(0f, atStart.TransitionVelocity, 3);
        Assert.True(mid.TransitionVelocity > 0.3f, $"Expected smooth mid-cut velocity ramp, got {mid.TransitionVelocity}");
        Assert.True(System.Numerics.Vector3.Distance(before.Target, atStart.Target) < 1.0f,
            $"Camera target jumped across shot boundary: {before.Target} -> {atStart.Target}");
    }

    [Fact]
    public void EnglishHeroSelectionPrefersContentWordAndSingleInitialWatermark()
    {
        var line = new KomaLine("You're losing to your precious pride", 0.1, 4.0, []);
        var program = KomaProgramCompiler.Compile([line], "koma-en-hero-test");
        var shot = program.Shots[0];
        var hero = shot.Clusters.First(c => c.Role == KomaClusterRole.Hero);
        var heroText = string.Join(" ", hero.Units.Select(u => u.Text));

        Assert.DoesNotContain("to your", heroText, StringComparison.OrdinalIgnoreCase);
        Assert.True(shot.HeroGlyph.Length <= 1, $"Expected single initial watermark for Latin lyric, got '{shot.HeroGlyph}'");

        // 验证色盘平滑插值
        var light = new KomaTheme(FontFamily: "Hiragino Sans", ColorMode: KomaColorMode.PaperWhite).ResolvePalette();
        var dark = light.Inverted();
        var midPal = KomaPalette.Lerp(light, dark, 0.5f);
        Assert.InRange(midPal.Paper.R, 0.40f, 0.60f);
    }

    [MacOpenGlFact]
    public unsafe void KomaSceneRendersCleanlyAndRestoresOnSeek()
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
                var size = new PixelSize(1280, 720);
                target.EnsureSize(size.Width, size.Height);

                var lines = BuildShowcaseLines();
                var program = KomaProgramCompiler.Compile(lines, "koma-visual-showcase");
                var theme = new KomaTheme(
                    FontFamily: "Hiragino Sans",
                    ColorMode: KomaColorMode.PaperWhite,
                    AccentColor: new EffectColor(0.92f, 0.74f, 0.14f, 1f),
                    EnablePolarityFlips: false);
                var context = new KomaSongContext("koma-visual-showcase", program, theme,
                    new KomaSongMetadata("魔ラ / KOMA PV", "KaMusic Original", "Editorial Stage"));

                var scene = new KomaEffectScene(context);
                scene.Initialize(device);
                scene.Resize(size, 1);

                try
                {
                    byte[] RenderAt(double seconds, float bass = 0.25f)
                    {
                        scene.Audio = new KomaAudioFrame(bass, bass, bass * 0.8f);
                        var frame = new EffectFrame(TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(1.0 / 60.0), size, 1, 1);
                        device.Render(scene, frame, (int)target.Framebuffer, new EffectColor(0.97f, 0.97f, 0.96f));
                        var pixels = new byte[size.Width * size.Height * 4];
                        fixed (byte* p = pixels)
                            gl.ReadPixels(0, 0, (uint)size.Width, (uint)size.Height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                        Assert.Equal(GLEnum.NoError, gl.GetError());
                        return pixels;
                    }

                    // 开启极性闪切以便完整测试 MAD 冲击表现
                    var madTheme = theme with { EnablePolarityFlips = true };
                    scene.SetSong(context with { Theme = madTheme });

                    // 1. 验证首句渲染有效且随时间变化
                    var shot0Impact = RenderAt(1.56, 0.72f);
                    var shot1Mid = RenderAt(4.92, 0.68f);
                    Assert.False(shot0Impact.SequenceEqual(shot1Mid));

                    // 2. 验证每个构图都无 GL 错误
                    var captureDir = Environment.GetEnvironmentVariable("KOMA_CAPTURE_DIR");
                    if (!string.IsNullOrWhiteSpace(captureDir))
                    {
                        Directory.CreateDirectory(captureDir);
                        void Save(byte[] pixels, string name)
                        {
                            using var bitmap = new SkiaSharp.SKBitmap(size.Width, size.Height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul);
                            for (var y = 0; y < size.Height; y++)
                                Marshal.Copy(pixels, (size.Height - 1 - y) * size.Width * 4, bitmap.GetPixels() + y * bitmap.RowBytes, size.Width * 4);
                            using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
                            using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 95);
                            using var output = File.Create(Path.Combine(captureDir, name));
                            encoded.SaveTo(output);
                        }

                        Save(shot0Impact, "01-hero-slam-shockwave.png");
                        Save(RenderAt(2.35, 0.35f), "02-staircase-settled.png");
                        Save(RenderAt(3.32, 0.85f), "03-cut-exit-whip.png");
                        Save(shot1Mid, "04-shot2-impact.png");
                        Save(RenderAt(7.14, 0.80f), "05-shot3-entrance-motion.png");
                        Save(RenderAt(10.94, 0.90f), "06-shot4-exit-slash.png");
                        Save(RenderAt(15.30, 0.75f), "07-shot5-climax.png");

                        // 暗墨版画：精准复现用户截图里的 `私が降らせてあげるから` 验证字体锐度、空心描边与基线对齐！
                        var jpLine = new KomaLine("私が降らせてあげるから", 0.1, 4.0,
                        [
                            new("私", 0.1, 0.4), new("が", 0.4, 0.7),
                            new("降", 0.7, 1.1), new("ら", 1.1, 1.4), new("せ", 1.4, 1.7),
                            new("て", 1.7, 2.0), new("あ", 2.0, 2.3), new("げ", 2.3, 2.6),
                            new("る", 2.6, 2.9), new("か", 2.9, 3.2), new("ら", 3.2, 3.6),
                        ]);
                        var jpProgram = KomaProgramCompiler.Compile([jpLine, jpLine], "koma-jp-verify");
                        // 强制第 2 句为 HeroOrbital 复现完全一致的构图
                        var shots = jpProgram.Shots.ToArray();
                        shots[0] = shots[0] with { Composition = KomaCompositionKind.HeroOrbital, InvertPolarity = false };
                        var jpCtx = new KomaSongContext("koma-jp-verify", new KomaProgram { Shots = shots },
                            madTheme with { ColorMode = KomaColorMode.CharcoalInk, AccentColor = new EffectColor(0.95f, 0.78f, 0.14f, 1f) },
                            new KomaSongMetadata("狐雨", "KaMusic", "Koma"));
                        scene.SetSong(jpCtx);
                        Save(RenderAt(3.80, 0.15f), "08-jp-font-verify.png");

                        // 暗墨版画：精准复现用户中文歌截图里的 `打电话请你去看最新的` 验证空心字无内部自交重影 + 多层错落不裁边！
                        var zhLine = new KomaLine("打电话请你去看最新的", 0.1, 4.0, []);
                        var zhProgram = KomaProgramCompiler.Compile([zhLine], "koma-zh-verify");
                        var zhShots = zhProgram.Shots.ToArray();
                        zhShots[0] = zhShots[0] with { Composition = KomaCompositionKind.DiagonalStagger, InvertPolarity = false };
                        var zhCtx = new KomaSongContext("koma-zh-verify", new KomaProgram { Shots = zhShots },
                            madTheme with { ColorMode = KomaColorMode.CharcoalInk, AccentColor = new EffectColor(0.95f, 0.78f, 0.14f, 1f) },
                            new KomaSongMetadata("多余的解释", "许嵩", "自定义"));
                        scene.SetSong(zhCtx);
                        Save(RenderAt(3.80, 0.15f), "09-zh-font-verify.png");

                        // 纸白版画：精准复现用户英文歌截图里的 `You're losing to your precious pride` 在 ArcSpine 下不堆叠！
                        var enLine = new KomaLine("You're losing to your precious pride", 0.1, 4.0, []);
                        var enProgram = KomaProgramCompiler.Compile([enLine], "koma-en-arc-verify");
                        var enShots = enProgram.Shots.ToArray();
                        enShots[0] = enShots[0] with { Composition = KomaCompositionKind.ArcSpine, InvertPolarity = false };
                        var enCtx = new KomaSongContext("koma-en-arc-verify", new KomaProgram { Shots = enShots },
                            madTheme with { ColorMode = KomaColorMode.PaperWhite, AccentColor = new EffectColor(0.92f, 0.74f, 0.14f, 1f) },
                            new KomaSongMetadata("DEMON'S SHOT", "KaMusic", "Koma"));
                        scene.SetSong(enCtx);
                        Save(RenderAt(3.80, 0.15f), "10-en-arcspine-verify.png");
                    }

                    // 3. 验证 Seek 确定性（无音频变化时）
                    scene.SetSong(context);
                    var a = RenderAt(1.55, 0f);
                    _ = RenderAt(12.60, 0f);
                    var b = RenderAt(1.55, 0f);
                    // 仅比较画布非噪点部分（BackdropFragment 含固定时间种子，同时间点应完全一致）
                    Assert.True(a.SequenceEqual(b), "Seeking back to the same timestamp must produce identical pixels.");

                    // Reusing the same scene after a GL surface recreation must also
                    // release the second generation of atlas, FFT and mesh resources.
                    scene.DisposeGpuResources();
                    var baseline = device.Gpu.Resources.Snapshot;
                    scene.Initialize(device);
                    scene.Resize(size, 1);
                    Assert.True(a.SequenceEqual(RenderAt(1.55, 0f)));
                    scene.DisposeGpuResources();
                    Assert.Equal(baseline, device.Gpu.Resources.Snapshot);
                    Assert.Equal(GLEnum.NoError, gl.GetError());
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

    [MacOpenGlFact]
    public unsafe void KomaPrewarmsUpcomingGlyphsAndAdaptsRetinaMsaa()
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
                var lines = BuildShowcaseLines();
                var program = KomaProgramCompiler.Compile(lines, "koma-batch2-prewarm");
                var theme = new KomaTheme(
                    FontFamily: "Hiragino Sans",
                    ColorMode: KomaColorMode.PaperWhite,
                    AccentColor: new EffectColor(0.92f, 0.74f, 0.14f, 1f),
                    EnablePolarityFlips: false);
                var context = new KomaSongContext("koma-batch2-prewarm", program, theme,
                    new KomaSongMetadata("魔ラ / KOMA PV", "KaMusic Original", "Editorial Stage"));

                // 1. Verify prewarm populates upcoming shot glyphs during idle frames and matches cold pixels bit-for-bit.
                var size = new PixelSize(640, 360);
                (byte[] Shot1Pixels, int AddedOnCut, int GlyphsBeforeCut) RunParity(bool enablePrewarm)
                {
                    using var device = new EffectDevice(gl);
                    using var target = new EffectFramebuffer(gl);
                    target.EnsureSize(size.Width, size.Height);
                    var scene = new KomaEffectScene(context) { EnableGlyphPrewarm = enablePrewarm };
                    scene.Initialize(device);
                    scene.Resize(size, 1);
                    try
                    {
                        void Step(double seconds)
                        {
                            var frame = new EffectFrame(TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(1.0 / 60.0), size, 1, 0);
                            device.Render(scene, frame, (int)target.Framebuffer, new EffectColor(0.97f, 0.97f, 0.96f));
                            Assert.Equal(GLEnum.NoError, gl.GetError());
                        }

                        // Idle frames on Shot 0 (0.2s..3.0s) allow prewarm to rasterize Shot 1 glyphs ahead of the cut.
                        for (var f = 0; f < 30; f++)
                            Step(0.5 + f / 60.0);
                        var beforeCut = scene.AtlasGlyphCount;

                        // Jump into Shot 1 (starts at 3.2s).
                        Step(3.55);
                        var addedOnCut = scene.AtlasGlyphCount - beforeCut;
                        var pixels = new byte[size.Width * size.Height * 4];
                        fixed (byte* p = pixels)
                            gl.ReadPixels(0, 0, (uint)size.Width, (uint)size.Height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                        Assert.Equal(GLEnum.NoError, gl.GetError());
                        return (pixels, addedOnCut, beforeCut);
                    }
                    finally { scene.DisposeGpuResources(); }
                }

                var cold = RunParity(enablePrewarm: false);
                var warm = RunParity(enablePrewarm: true);
                Assert.True(warm.GlyphsBeforeCut > cold.GlyphsBeforeCut,
                    $"Expected prewarm to warm upcoming glyphs before shot cut (warm={warm.GlyphsBeforeCut}, cold={cold.GlyphsBeforeCut}).");
                Assert.True(warm.AddedOnCut < cold.AddedOnCut,
                    $"Expected fewer glyphs rasterized on cut frame when prewarm is enabled (warm={warm.AddedOnCut}, cold={cold.AddedOnCut}).");
                var maxDiff = 0;
                var diffPixels = 0;
                for (var i = 0; i < cold.Shot1Pixels.Length; i += 4)
                {
                    var d = Math.Max(
                        Math.Max(Math.Abs(cold.Shot1Pixels[i] - warm.Shot1Pixels[i]), Math.Abs(cold.Shot1Pixels[i + 1] - warm.Shot1Pixels[i + 1])),
                        Math.Max(Math.Abs(cold.Shot1Pixels[i + 2] - warm.Shot1Pixels[i + 2]), Math.Abs(cold.Shot1Pixels[i + 3] - warm.Shot1Pixels[i + 3])));
                    if (d > 0)
                    {
                        diffPixels++;
                        if (d > maxDiff) maxDiff = d;
                    }
                }
                Assert.True(maxDiff <= 1,
                    $"Glyph prewarm altered pixels beyond 1-LSB atlas UV rounding (maxDiff={maxDiff}, diffPixels={diffPixels}).");

                // 2. Verify Retina 2880x1640@2x adapts MSAA to 2x and slashes RT VRAM cleanly.
                var retinaDevice = new EffectDevice(gl);
                var ledger = retinaDevice.Gpu.Resources;
                using (retinaDevice)
                using (var retinaTarget = new EffectFramebuffer(gl))
                {
                    var retinaSize = new PixelSize(2880, 1640);
                    retinaTarget.EnsureSize(retinaSize.Width, retinaSize.Height);
                    var retinaScene = new KomaEffectScene(context);
                    var baselineTextures = ledger.Snapshot.Textures;
                    retinaScene.Initialize(retinaDevice);
                    retinaScene.Resize(retinaSize, 2.0);
                    try
                    {
                        var frame = new EffectFrame(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1.0 / 60.0), retinaSize, 2.0, 0);
                        retinaDevice.Render(retinaScene, frame, (int)retinaTarget.Framebuffer, new EffectColor(0.97f, 0.97f, 0.96f));
                        Assert.Equal(2, retinaDevice.PostProcess.MultisampleCount);
                        Assert.True(retinaDevice.FrameMetrics.GpuResources.RenderTargetBytes < 120L * 1024 * 1024,
                            $"Expected Retina Koma RT VRAM < 120 MiB, got {retinaDevice.FrameMetrics.GpuResources.RenderTargetBytes / 1048576.0:F1} MiB.");
                        Assert.Equal(GLEnum.NoError, gl.GetError());
                    }
                    finally { retinaScene.DisposeGpuResources(); }
                    Assert.Equal(baselineTextures, ledger.Snapshot.Textures);
                }
                Assert.Equal(default, ledger.Snapshot);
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

    private static IReadOnlyList<KomaLine> BuildShowcaseLines() =>
    [
        new("けど実は魔ラ", 0.2, 3.0,
        [
            new("け", 0.20, 0.50),
            new("ど", 0.50, 0.80),
            new("実", 0.85, 1.15),
            new("は", 1.15, 1.45),
            new("魔", 1.45, 2.05),
            new("ラ", 2.05, 2.60),
        ]),
        new("夜色撕开霓虹的边缘", 3.2, 6.8,
        [
            new("夜", 3.2, 3.5), new("色", 3.5, 3.8),
            new("撕", 3.9, 4.3), new("开", 4.3, 4.7),
            new("霓", 4.8, 5.2), new("虹", 5.2, 5.6),
            new("的", 5.6, 5.9), new("边", 5.9, 6.3), new("缘", 6.3, 6.7),
        ]),
        new("世界在节拍里折叠重构", 7.0, 10.6, []),
        new("光影与墨迹交错坠落", 10.8, 14.4, []),
        new("此刻帧画定格永恒", 14.6, 18.2, []),
        new("BREAK THE FRAME TONIGHT", 18.4, 22.0, []),
    ];
}
