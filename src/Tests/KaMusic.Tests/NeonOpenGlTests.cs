using System.Runtime.InteropServices;
using Avalonia;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Neon;
using Silk.NET.OpenGL;
using SkiaSharp;

namespace AvaloniaSilkEffects.Tests;

public sealed class NeonOpenGlTests
{
    private const string Framework = "/System/Library/Frameworks/OpenGL.framework/OpenGL";
    [DllImport(Framework)] private static extern int CGLChoosePixelFormat(int[] attributes, out nint format, out int count);
    [DllImport(Framework)] private static extern int CGLCreateContext(nint format, nint share, out nint context);
    [DllImport(Framework)] private static extern int CGLSetCurrentContext(nint context);
    [DllImport(Framework)] private static extern nint CGLGetCurrentContext();
    [DllImport(Framework)] private static extern int CGLDestroyContext(nint context);
    [DllImport(Framework)] private static extern int CGLDestroyPixelFormat(nint format);

    [Fact]
    public void BeatDetectorProducesImpulseOnBassTransient()
    {
        var detector = new AudioBeatDetector();
        for (var i = 0; i < 30; i++)
            detector.Update(0.15f, 0.12f, 0.15f, 0.1f, 1f / 60f);

        Assert.True(detector.Current.BeatImpulse < 0.05f);

        var kick = detector.Update(0.85f, 0.92f, 0.45f, 0.35f, 1f / 60f);
        Assert.True(kick.BeatImpulse >= 0.4f, $"Expected beat impulse >= 0.4, got {kick.BeatImpulse}");

        for (var i = 0; i < 45; i++)
            detector.Update(0.15f, 0.12f, 0.15f, 0.1f, 1f / 60f);
        Assert.True(detector.Current.BeatImpulse < 0.15f);
    }

    [Fact]
    public void ProgramCameraIsDeterministicAcrossSeek()
    {
        var lines = BuildSampleLyrics();
        var program = NeonProgram.Compile(lines, "neon-test-track", 30.0);
        Assert.Equal(lines.Count, program.Shots.Count);

        program.EvaluateCamera(3.2, 0.2f, 0.5f, out var poseA, out var velA, out var flashA);
        program.EvaluateCamera(11.4, 0.8f, 0.9f, out _, out _, out _);
        program.EvaluateCamera(3.2, 0.2f, 0.5f, out var poseB, out var velB, out var flashB);

        Assert.Equal(poseA, poseB);
        Assert.Equal(velA, velB);
        Assert.Equal(flashA, flashB);
    }

    [MacOpenGlFact]
    public unsafe void NeonSceneRendersAllPhasesOnRealGl()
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

                var lines = BuildSampleLyrics();
                var palette = NeonPalette.CyberTokyoDefault;
                var context = new NeonSongContext(
                    "neon-cyber-demo-01",
                    lines,
                    new NeonSongMetadata("ELECTRIC HORIZON // 霓虹视界", "KA-SYNTH feat. MIKU", "TOKYO OVERDRIVE"),
                    "PingFang SC",
                    palette,
                    30.0);

                var scene = new NeonEffectScene(context);
                scene.Initialize(device);
                scene.Resize(size, 1);

                var spectrum = new float[24];
                byte[] RenderAt(double seconds, float bass, float mid, float high)
                {
                    for (var i = 0; i < spectrum.Length; i++)
                    {
                        var phase = (float)seconds * 4.5f + i * 0.42f;
                        var bandBase = i < 6 ? bass : i < 16 ? mid : high;
                        spectrum[i] = Math.Clamp(bandBase * (0.55f + 0.45f * MathF.Sin(phase)), 0.08f, 1.0f);
                    }

                    scene.Audio = new NeonAudioFrame((bass + mid + high) / 3f, bass, mid, high, spectrum);
                    var frame = new EffectFrame(TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(1.0 / 60.0), size, 1, 0);
                    device.Render(scene, frame, (int)target.Framebuffer, new EffectColor(0.02f, 0.025f, 0.06f, 1f));
                    var pixels = new byte[size.Width * size.Height * 4];
                    fixed (byte* p = pixels)
                        gl.ReadPixels(0, 0, (uint)size.Width, (uint)size.Height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                    Assert.Equal(GLEnum.NoError, gl.GetError());
                    return pixels;
                }

                try
                {
                    var captureDir = Environment.GetEnvironmentVariable("NEON_CAPTURE_DIR");
                    void MaybeSave(byte[] pixels, string fileName)
                    {
                        if (string.IsNullOrWhiteSpace(captureDir)) return;
                        Directory.CreateDirectory(captureDir);
                        using var bitmap = new SKBitmap(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
                        for (var y = 0; y < size.Height; y++)
                            Marshal.Copy(pixels, (size.Height - 1 - y) * size.Width * 4, bitmap.GetPixels() + y * bitmap.RowBytes, size.Width * 4);
                        using var image = SKImage.FromBitmap(bitmap);
                        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                        using var output = File.Create(Path.Combine(captureDir, fileName));
                        encoded.SaveTo(output);
                    }

                    // 1. Intro / Instrumental 3D holographic showcase
                    var fIntro = RenderAt(0.45, 0.55f, 0.45f, 0.35f);
                    MaybeSave(fIntro, "01-intro-showcase.png");

                    // 2. Active line 1 mid-word ignition (kick drum transient!)
                    RenderAt(2.55, 0.15f, 0.35f, 0.25f);
                    var fWordHit = RenderAt(2.62, 0.92f, 0.72f, 0.58f);
                    MaybeSave(fWordHit, "02-word-ignition.png");
                    Assert.False(fIntro.SequenceEqual(fWordHit));

                    // 3. Whip-pan / corridor transition between line 1 & line 2
                    var fTrans = RenderAt(4.35, 0.88f, 0.65f, 0.70f);
                    MaybeSave(fTrans, "03-whip-transition.png");

                    // 4. Line 2 active (likely VerticalMonolith or SplitHorizon)
                    var fLine2 = RenderAt(5.55, 0.76f, 0.80f, 0.62f);
                    MaybeSave(fLine2, "04-line2-active.png");

                    // 5. Line 3 active + Line 2 dissolving
                    var fDissolve = RenderAt(8.05, 0.84f, 0.68f, 0.75f);
                    MaybeSave(fDissolve, "05-dissolve-and-next.png");

                    // 6. Line 4 energetic chorus burst
                    var fChorus = RenderAt(10.85, 0.96f, 0.85f, 0.82f);
                    MaybeSave(fChorus, "06-chorus-burst.png");

                    // Verify frame metrics stay tight (instanced rendering keeps draw calls very low!)
                    Assert.True(device.FrameMetrics.DrawCalls < 30, $"Expected low draw calls, got {device.FrameMetrics.DrawCalls}");
                }
                finally
                {
                    scene.DisposeGpuResources();
                }
            }
            finally { NativeLibrary.Free(library); }
        }
        finally
        {
            CGLSetCurrentContext(previous);
            if (native != 0) CGLDestroyContext(native);
            CGLDestroyPixelFormat(format);
        }
    }

    private static List<NeonLine> BuildSampleLyrics() =>
    [
        new(
            "加速する光の中で 君の名を呼ぶ",
            1.8, 4.2,
            [
                new("加速", 1.8, 2.2),
                new("する", 2.2, 2.5),
                new("光", 2.5, 2.95),
                new("の", 2.95, 3.1),
                new("中で ", 3.1, 3.45),
                new("君の名を", 3.45, 3.85),
                new("呼ぶ", 3.85, 4.2),
            ]),
        new(
            "穿越霓虹的边界",
            4.5, 7.2,
            [
                new("穿", 4.5, 4.8),
                new("越", 4.8, 5.15),
                new("霓虹", 5.15, 5.95),
                new("的", 5.95, 6.2),
                new("边界", 6.2, 7.2),
            ]),
        new(
            "INTO THE ELECTRIC NIGHT",
            7.6, 10.1,
            [
                new("INTO ", 7.6, 8.0),
                new("THE ", 8.0, 8.25),
                new("ELECTRIC ", 8.25, 9.25),
                new("NIGHT", 9.25, 10.1),
            ]),
        new(
            "今夜心跳与星轨共振",
            10.3, 13.5,
            [
                new("今夜", 10.3, 10.75),
                new("心跳", 10.75, 11.35),
                new("与", 11.35, 11.55),
                new("星轨", 11.55, 12.45),
                new("共振", 12.45, 13.5),
            ]),
    ];
}
