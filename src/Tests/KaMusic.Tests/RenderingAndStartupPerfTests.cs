using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaLyrics;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Lumiere.Light;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Services;
using SkiaSharp;

namespace KaMusic.Tests;

public sealed class RenderingAndStartupPerfTests
{
    [Fact]
    public void StaticImageBlurProcessor_CreateBlurredPixels_BlursRawBgraWithoutPngAndRespectsMaxWidth()
    {
        const int width = 64;
        const int height = 64;
        var snapshot = CreateSplitBgraSnapshot(width, height);

        // Zero blur preserves sharp color split.
        var crisp = StaticImageBlurProcessor.CreateBlurredPixels(snapshot, blurRadius: 0, displayWidth: 320);
        Assert.Equal(width, crisp.Width);
        Assert.Equal(height, crisp.Height);
        Assert.Equal(width * 4, crisp.Stride);
        Assert.Equal(255, crisp.Pixels[(32 * width + 10) * 4 + 2]); // Red on left
        Assert.Equal(0, crisp.Pixels[(32 * width + 10) * 4 + 0]);   // No blue on left

        // Positive blur creates and disposes SKImageFilter across repeated calls and smooths the boundary.
        BgraPixelSnapshot? blurred = null;
        for (var i = 0; i < 8; i++)
            blurred = StaticImageBlurProcessor.CreateBlurredPixels(snapshot, blurRadius: 24, displayWidth: 128);

        Assert.NotNull(blurred);
        Assert.Equal(width, blurred.Width);
        Assert.Equal(height, blurred.Height);

        var centerOffset = (32 * width + 32) * 4;
        var blue = blurred.Pixels[centerOffset + 0];
        var red = blurred.Pixels[centerOffset + 2];
        var alpha = blurred.Pixels[centerOffset + 3];
        Assert.True(alpha > 200, $"Expected opaque center pixel after blur, got alpha={alpha}");
        Assert.True(red > 30 && blue > 30, $"Expected blended boundary pixel after blur, got R={red}, B={blue}");

        // Large inputs clamp output width to MaxOutputWidth while preserving aspect ratio.
        var oversized = CreateSolidPremulBgraSnapshot(1200, 600, r: 100, g: 150, b: 200, a: 255);
        var scaled = StaticImageBlurProcessor.CreateBlurredPixels(oversized, blurRadius: 12, displayWidth: 960);
        Assert.Equal(StaticImageBlurProcessor.MaxOutputWidth, scaled.Width);
        Assert.Equal(480, scaled.Height);
    }

    [Fact]
    public void StaticImageBlurProcessor_CreateBlurredPng_ProducesValidPngWithDisposedBlurFilter()
    {
        using var source = new SKBitmap(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul);
        source.Erase(new SKColor(180, 90, 40, 255));
        using var encoded = source.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = encoded.ToArray();

        var blurredPng = StaticImageBlurProcessor.CreateBlurredPng(bytes, blurRadius: 16, displayWidth: 128);
        Assert.NotEmpty(blurredPng);

        using var decoded = SKBitmap.Decode(blurredPng);
        Assert.NotNull(decoded);
        Assert.Equal(32, decoded.Width);
        Assert.Equal(32, decoded.Height);
    }

    [Fact]
    public void StaticImageBlurProcessor_SampleUnpremulRgba_ExtractsStraightAlphaPaletteAndSkipsTransparent()
    {
        var semiTransparent = CreateSolidPremulBgraSnapshot(64, 64, r: 220, g: 40, b: 20, a: 200);
        var rgba = StaticImageBlurProcessor.SampleUnpremulRgba(semiTransparent, 50, 50);
        Assert.Equal(50 * 50 * 4, rgba.Length);

        var colors = PaletteExtractor.Extract(rgba);
        Assert.Single(colors);
        Assert.InRange(colors[0].R, 0.84f, 0.88f);
        Assert.InRange(colors[0].G, 0.14f, 0.18f);
        Assert.InRange(colors[0].B, 0.06f, 0.10f);

        var transparent = CreateSolidPremulBgraSnapshot(32, 32, r: 0, g: 0, b: 0, a: 0);
        var transparentRgba = StaticImageBlurProcessor.SampleUnpremulRgba(transparent, 50, 50);
        Assert.Empty(PaletteExtractor.Extract(transparentRgba));
    }

    [Fact]
    public void CoverThumbnailConverter_WrapsRemoteUrlsWithDefaultOrParameterWidthAndPassesThroughLocal()
    {
        var converter = CoverThumbnailConverter.Instance;
        const string remoteUrl = "https://img.kugou.com/stdmusic/400/cover.jpg";

        Assert.Null(converter.Convert(null, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("", converter.Convert("", typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal(
            "avares://KaMusic.AvaloniaCore/Assets/default_song.webp",
            converter.Convert("avares://KaMusic.AvaloniaCore/Assets/default_song.webp", typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal(
            "/tmp/local-cover.jpg",
            converter.Convert("/tmp/local-cover.jpg", typeof(string), 128, CultureInfo.InvariantCulture));

        var defaultWrapped = Assert.IsType<string>(converter.Convert(remoteUrl, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal($"kg-thumb:{CoverThumbnailConverter.DefaultDecodeWidth}|{remoteUrl}", defaultWrapped);

        Assert.Equal($"kg-thumb:128|{remoteUrl}", converter.Convert(remoteUrl, typeof(string), "128", CultureInfo.InvariantCulture));
        Assert.Equal($"kg-thumb:384|{remoteUrl}", converter.Convert(remoteUrl, typeof(string), 384, CultureInfo.InvariantCulture));
        Assert.Equal($"kg-thumb:256|{remoteUrl}", converter.Convert(remoteUrl, typeof(string), 256.0, CultureInfo.InvariantCulture));
        Assert.Equal(defaultWrapped, converter.Convert(remoteUrl, typeof(string), "not-a-number", CultureInfo.InvariantCulture));
        Assert.Equal(defaultWrapped, converter.Convert(remoteUrl, typeof(string), -42, CultureInfo.InvariantCulture));
        Assert.Equal(defaultWrapped, converter.Convert(defaultWrapped, typeof(string), 384, CultureInfo.InvariantCulture));

        var custom = new CoverThumbnailConverter { DecodeWidth = 256 };
        Assert.Equal($"kg-thumb:256|{remoteUrl}", custom.Convert(remoteUrl, typeof(string), null, CultureInfo.InvariantCulture));

        Assert.Throws<NotSupportedException>(() =>
            converter.ConvertBack(defaultWrapped, typeof(string), null, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void EffectTextureCache_NeverDisposesProcessWideDefaultTypeface()
    {
        var defaultTypeface = SKTypeface.Default;
        Assert.NotEqual(IntPtr.Zero, defaultTypeface.Handle);

        for (var i = 0; i < 5; i++)
            EffectTextureCache.DisposeResolvedTypeface(defaultTypeface);

        Assert.NotEqual(IntPtr.Zero, SKTypeface.Default.Handle);
        using (var font = new SKFont(SKTypeface.Default, 18f))
            Assert.True(font.MeasureText("KaMusic") > 0f);

        for (var i = 0; i < 5; i++)
        {
            var size = EffectTextureCache.MeasureText("KaMusic 歌词", "__NonExistent_Font_Family_9999__", 24f, 400);
            Assert.True(size.X > 0f);
            Assert.True(size.Y > 0f);
        }

        Assert.NotEqual(IntPtr.Zero, SKTypeface.Default.Handle);
    }

    [Fact]
    public void LumiereSprites_ProceduralSpriteGenerators_RenderValidBitmapsWithoutShaderLeaks()
    {
        for (var i = 0; i < 4; i++)
        {
            using var dot = LumiereSprites.DrawDot(64);
            using var star = LumiereSprites.DrawStar(64);
            using var bokeh = LumiereSprites.DrawBokeh(64);
            using var streak = LumiereSprites.DrawStreak(128, 16);

            Assert.Equal((64, 64), (dot.Width, dot.Height));
            Assert.Equal((64, 64), (star.Width, star.Height));
            Assert.Equal((64, 64), (bokeh.Width, bokeh.Height));
            Assert.Equal((128, 16), (streak.Width, streak.Height));
            Assert.True(dot.GetPixel(32, 32).Alpha > 200);
            Assert.True(star.GetPixel(32, 32).Alpha > 200);
            Assert.True(streak.GetPixel(64, 8).Alpha > 200);
        }
    }

    [Fact]
    public void KaraokeTextBlock_CachesDistinctUnplayedAndPlayedFormattedTextsAcrossProgressUpdates()
    {
        var control = new KaraokeTextBlock
        {
            Text = "逐字高亮歌词",
            FontSize = 24d,
            Foreground = Brushes.White,
            PlayedForeground = Brushes.Gold
        };

        var (unplayed, played) = control.GetOrCreateFormattedTexts(320d);
        Assert.NotSame(unplayed, played);
        Assert.Same(unplayed, control.CachedUnplayedFormattedText);
        Assert.Same(played, control.CachedPlayedFormattedText);

        // Progress, ClipMode, and Opacity updates must never invalidate cached FormattedText instances.
        foreach (var progress in new[] { 0.1d, 0.35d, 0.72d, 1.0d })
        {
            control.Progress = progress;
            var pair = control.GetOrCreateFormattedTexts(320d);
            Assert.Same(unplayed, pair.Unplayed);
            Assert.Same(played, pair.Played);
        }

        control.ClipMode = KaraokeClipMode.ByControlWidth;
        control.Opacity = 0.85d;
        Assert.Same(unplayed, control.CachedUnplayedFormattedText);
        Assert.Same(played, control.CachedPlayedFormattedText);

        // Updating played styling invalidates only the played cache.
        control.PlayedForeground = Brushes.Cyan;
        Assert.Same(unplayed, control.CachedUnplayedFormattedText);
        Assert.Null(control.CachedPlayedFormattedText);

        var (_, refreshedPlayed) = control.GetOrCreateFormattedTexts(320d);
        Assert.NotSame(played, refreshedPlayed);
        Assert.Same(unplayed, control.CachedUnplayedFormattedText);

        // Updating unplayed styling invalidates only the unplayed cache.
        control.UnplayedOpacity = 0.5d;
        Assert.Null(control.CachedUnplayedFormattedText);
        Assert.Same(refreshedPlayed, control.CachedPlayedFormattedText);

        var (refreshedUnplayed, _) = control.GetOrCreateFormattedTexts(320d);
        Assert.NotSame(unplayed, refreshedUnplayed);

        // Updating text/font invalidates both caches.
        control.Text = "新的歌词";
        Assert.Null(control.CachedUnplayedFormattedText);
        Assert.Null(control.CachedPlayedFormattedText);
    }

    [Fact]
    public void LyricClockGating_StopsWhenWindowMinimizedHiddenOrBackgroundSuspended()
    {
        var validBounds = new Size(400, 300);

        Assert.True(LyricView.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isActive: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: false,
            itemCount: 3,
            bounds: validBounds,
            hasTopLevel: true,
            hostWindowState: WindowState.Normal));

        Assert.False(LyricView.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isActive: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: false,
            itemCount: 3,
            bounds: validBounds,
            hasTopLevel: true,
            hostWindowState: WindowState.Minimized));

        Assert.False(LyricView.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isActive: true,
            isVisible: true,
            isEffectivelyVisible: false,
            isBackgroundSuspended: false,
            itemCount: 3,
            bounds: validBounds,
            hasTopLevel: true,
            hostWindowState: WindowState.Normal));

        Assert.False(LyricView.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isActive: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: true,
            itemCount: 3,
            bounds: validBounds,
            hasTopLevel: true,
            hostWindowState: WindowState.Normal));

        Assert.True(LyricLineControl.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: false,
            isActiveLine: true,
            wordVisualCount: 4,
            hasTopLevel: true,
            hostWindowState: WindowState.Maximized));

        Assert.False(LyricLineControl.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isVisible: true,
            isEffectivelyVisible: true,
            isBackgroundSuspended: false,
            isActiveLine: true,
            wordVisualCount: 4,
            hasTopLevel: true,
            hostWindowState: WindowState.Minimized));

        Assert.False(LyricLineControl.EvaluatePositionClockActive(
            isPositionClockRunning: true,
            isVisible: true,
            isEffectivelyVisible: false,
            isBackgroundSuspended: false,
            isActiveLine: true,
            wordVisualCount: 4,
            hasTopLevel: true,
            hostWindowState: WindowState.Normal));

        try
        {
            var view = new LyricView { IsActive = true, IsPositionClockRunning = true };
            var lineControl = new LyricLineControl { IsPositionClockRunning = true };
            LyricRenderingState.SetBackgroundSuspended(true);
            Assert.False(view.ShouldRunPositionClock());
            Assert.False(lineControl.ShouldRunPositionClock());
        }
        finally
        {
            LyricRenderingState.SetBackgroundSuspended(false);
        }

        Assert.False(LyricRenderingState.ShouldTrackActivatableLifetime(isAndroid: false, isIOS: false, isBrowser: false));
        Assert.True(LyricRenderingState.ShouldTrackActivatableLifetime(isAndroid: true, isIOS: false, isBrowser: false));
        Assert.True(LyricRenderingState.ShouldTrackActivatableLifetime(isAndroid: false, isIOS: true, isBrowser: false));
        Assert.True(LyricRenderingState.ShouldTrackActivatableLifetime(isAndroid: false, isIOS: false, isBrowser: true));
    }

    [Fact]
    public void PendoloVisualizerControl_CachesImmutableBrushesAndPensWithinConfiguredBounds()
    {
        var control = new PendoloVisualizerControl();
        var accent = Color.FromArgb(110, 155, 200, 190);

        var brush1 = control.GetBrush(accent);
        var brush2 = control.GetBrush(accent);
        Assert.Same(brush1, brush2);

        var pen1 = control.GetPen(accent, 2.2);
        var pen2 = control.GetPen(accent, 2.2);
        var penThin = control.GetPen(accent, 0.8);
        Assert.Same(pen1, pen2);
        Assert.NotSame(pen1, penThin);
        Assert.Same(brush1, pen1.Brush);
        Assert.Same(brush1, penThin.Brush);

        for (var i = 0; i < 200; i++)
        {
            var color = Color.FromArgb(255, (byte)(i % 256), (byte)((i * 3) % 256), (byte)((i * 7) % 256));
            _ = control.GetPen(color, 1.0);
        }

        Assert.InRange(control.CachedBrushCount, 1, 128);
        Assert.InRange(control.CachedPenCount, 1, 128);
    }

    [Fact]
    public void MouseParallax3D_DefersRotate3DTransformUntilEnabledAndDetachesWhenDisabled()
    {
        var control = new Border { Width = 300, Height = 200 };
        var parallax = new MouseParallax3D(control);

        parallax.Attach();
        Assert.Null(control.RenderTransform);

        parallax.Configure(enabled: false, maxTilt: 14, response: 7.5, originX: 0.5, originY: 0.5);
        Assert.Null(control.RenderTransform);

        parallax.Configure(enabled: true, maxTilt: 14, response: 7.5, originX: 0.5, originY: 0.5);
        Assert.Null(control.RenderTransform);

        parallax.Detach();
        Assert.Null(control.RenderTransform);
    }

    [Fact]
    public void PendoloTextCache_ReusesFormattedTextAcrossAlphaChangesWithCachedBrush()
    {
        var control = new PendoloVisualizerControl();
        var cache = new PendoloTextCache();
        var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);

        cache.BeginFrame();
        var c1 = Color.FromArgb(200, 255, 255, 255);
        var first = cache.Get(0, "夜色降临在沉默的海港", typeface, 24, 600, c1, control.GetBrush(c1));
        cache.EndFrame();

        cache.BeginFrame();
        var c2 = Color.FromArgb(140, 255, 255, 255);
        var second = cache.Get(0, "夜色降临在沉默的海港", typeface, 24, 600, c2, control.GetBrush(c2));
        cache.EndFrame();

        Assert.Same(first, second);
    }

    [Theory]
    [InlineData(false, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Standard, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.BlurredCover, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Standard, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, true)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Pendolo, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, true)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Koma, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.BlurredCover, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Koma, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Fume, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Fume, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.BlurredCover, true)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Sonnet, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Sonnet, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.BlurredCover, true)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Lumiere, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Lumiere, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.BlurredCover, true)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Tempera, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Tempera, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.BlurredCover, true)]
    public void NowPlayingViewModel_SharedCoverBackdropActive_MatchesOpaqueThemeContract(
        bool isOpen,
        KugouAvaloniaPlayer.Models.NowPlayingThemePreset preset,
        KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode mode,
        bool expected)
    {
        Assert.Equal(expected, KugouAvaloniaPlayer.ViewModels.NowPlayingViewModel.ShouldUseSharedCoverBackdrop(isOpen, preset, mode));
    }

    [Theory]
    [InlineData(false, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Fume, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, false, false, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Fume, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, false, true, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Fume, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, true, false, true)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Fume, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.BlurredCover, false, false, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Fume, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.BlurredCover, true, false, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Sonnet, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, false, false, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Sonnet, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, true, false, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Lumiere, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, true, false, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Tempera, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, true, false, false)]
    [InlineData(true, KugouAvaloniaPlayer.Models.NowPlayingThemePreset.Koma, KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode.LatentMaterial, true, false, false)]
    public void NowPlayingViewModel_FumeBackdropRouting_EnforcesSingleContextByDefaultAndParallaxFallback(
        bool isOpen,
        KugouAvaloniaPlayer.Models.NowPlayingThemePreset preset,
        KugouAvaloniaPlayer.Models.FoliaVisualizerBackgroundMode mode,
        bool fumeParallaxEnabled,
        bool expectedInline,
        bool expectedExternal)
    {
        var actualInline = KugouAvaloniaPlayer.ViewModels.NowPlayingViewModel.ShouldUseFumeInlineLatentBackdrop(
            isOpen, preset, mode, fumeParallaxEnabled);
        var actualExternal = KugouAvaloniaPlayer.ViewModels.NowPlayingViewModel.ShouldUseExternalLatentBackdrop(
            isOpen, preset, mode, fumeParallaxEnabled);

        Assert.Equal(expectedInline, actualInline);
        Assert.Equal(expectedExternal, actualExternal);
        Assert.False(actualInline && actualExternal, "Inline and external Latent backdrops must never be active simultaneously.");
    }

    private static BgraPixelSnapshot CreateSplitBgraSnapshot(int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = y * stride + x * 4;
                if (x < width / 2)
                {
                    pixels[offset + 0] = 0;   // B
                    pixels[offset + 1] = 0;   // G
                    pixels[offset + 2] = 255; // R
                    pixels[offset + 3] = 255; // A
                }
                else
                {
                    pixels[offset + 0] = 255; // B
                    pixels[offset + 1] = 0;   // G
                    pixels[offset + 2] = 0;   // R
                    pixels[offset + 3] = 255; // A
                }
            }
        }

        return new BgraPixelSnapshot(pixels, width, height, stride);
    }

    private static BgraPixelSnapshot CreateSolidPremulBgraSnapshot(int width, int height, byte r, byte g, byte b, byte a)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        var pmR = (byte)Math.Round(r * (a / 255d));
        var pmG = (byte)Math.Round(g * (a / 255d));
        var pmB = (byte)Math.Round(b * (a / 255d));

        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = pmB;
            pixels[i + 1] = pmG;
            pixels[i + 2] = pmR;
            pixels[i + 3] = a;
        }

        return new BgraPixelSnapshot(pixels, width, height, stride);
    }
}
