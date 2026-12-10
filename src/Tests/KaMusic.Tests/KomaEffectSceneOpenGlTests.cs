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
        var calm = KomaCamera.Evaluate(program, 1, 3.30, 16f / 9f, 0.8f, 0.6f, cameraIntensity: 0.35f);
        var wild = KomaCamera.Evaluate(program, 1, 3.30, 16f / 9f, 0.8f, 0.6f, cameraIntensity: 1.45f);
        Assert.True(wild.FovRadians >= calm.FovRadians);
        Assert.NotEqual(calm.ViewProj, wild.ViewProj);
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
                    }

                    // 3. 验证 Seek 确定性（无音频变化时）
                    scene.SetSong(context);
                    var a = RenderAt(1.55, 0f);
                    _ = RenderAt(12.60, 0f);
                    var b = RenderAt(1.55, 0f);
                    // 仅比较画布非噪点部分（BackdropFragment 含固定时间种子，同时间点应完全一致）
                    Assert.True(a.SequenceEqual(b), "Seeking back to the same timestamp must produce identical pixels.");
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
            CGLSetCurrentContext(previous);
            if (native != 0) CGLDestroyContext(native);
            CGLDestroyPixelFormat(format);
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
