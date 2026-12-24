using Android.Content;
using Android.Graphics;
using Serilog;
using AndroidColor = Android.Graphics.Color;

namespace KaMusic.Android.Widgets;

internal sealed class WidgetRenderedAssets : IDisposable
{
    internal required string CacheKey { get; init; }
    internal required bool HasArtwork { get; init; }
    internal Bitmap? CircularDisc { get; init; }
    internal required Bitmap VinylSleeve { get; init; }
    internal Bitmap? GlassBackdrop { get; init; }
    internal Bitmap? SquareBackdrop { get; init; }

    public void Dispose()
    {
        CircularDisc?.Dispose();
        VinylSleeve.Dispose();
        GlassBackdrop?.Dispose();
        SquareBackdrop?.Dispose();
    }
}

/// <summary>
/// Renders cached widget artwork bitmaps. Invoked exclusively from AndroidMusicWidgetUpdater's
/// serialized background worker so cached Bitmaps are never disposed while another thread parcels them.
/// </summary>
internal static class WidgetArtworkRenderer
{
    private const int DiscSizePx = 224;
    private const int SleeveWidthPx = 200;
    private const int SleeveHeightPx = 146;
    private const int GlassBackdropWidthPx = 128;
    private const int GlassBackdropHeightPx = 64;
    private const int SquareBackdropSizePx = 112;
    private const int PaletteSampleSizePx = 24;

    private static readonly object CacheLock = new();
    private static WidgetRenderedAssets? _cached;
    private static Bitmap? _vinylDiscTemplate;

    internal static bool IsCached(string cacheKey, bool hasArtwork)
    {
        var effectiveKey = BuildEffectiveKey(cacheKey, hasArtwork);
        lock (CacheLock)
        {
            return _cached != null && string.Equals(_cached.CacheKey, effectiveKey, StringComparison.Ordinal);
        }
    }

    internal static bool TryGetCached(string cacheKey, bool hasArtwork, out WidgetRenderedAssets? assets)
    {
        var effectiveKey = BuildEffectiveKey(cacheKey, hasArtwork);
        lock (CacheLock)
        {
            if (_cached != null && string.Equals(_cached.CacheKey, effectiveKey, StringComparison.Ordinal))
            {
                assets = _cached;
                return true;
            }
        }

        assets = null;
        return false;
    }

    internal static WidgetRenderedAssets GetOrRender(Context context, string cacheKey, Bitmap? artwork)
    {
        var hasArt = artwork is { IsRecycled: false, Width: > 0, Height: > 0 };
        var effectiveKey = BuildEffectiveKey(cacheKey, hasArt);

        lock (CacheLock)
        {
            if (_cached != null && string.Equals(_cached.CacheKey, effectiveKey, StringComparison.Ordinal))
                return _cached;
        }

        var palette = hasArt ? ExtractPalette(artwork!) : AndroidMusicWidgetLogic.DefaultPalette;
        var ringColor = new AndroidColor(palette.RingArgb);
        var ambientColor = new AndroidColor(palette.AmbientArgb);
        var needsLegacyCornerMask = !OperatingSystem.IsAndroidVersionAtLeast(31);

        var rendered = new WidgetRenderedAssets
        {
            CacheKey = effectiveKey,
            HasArtwork = hasArt,
            CircularDisc = hasArt ? RenderCircularDisc(artwork!, ringColor) : null,
            VinylSleeve = RenderVinylSleeve(context, hasArt ? artwork : null),
            GlassBackdrop = hasArt
                ? RenderGlassBackdrop(ambientColor, GlassBackdropWidthPx, GlassBackdropHeightPx, richMood: false, needsLegacyCornerMask)
                : null,
            SquareBackdrop = hasArt
                ? RenderGlassBackdrop(ambientColor, SquareBackdropSizePx, SquareBackdropSizePx, richMood: true, needsLegacyCornerMask)
                : null
        };

        WidgetRenderedAssets? previous;
        lock (CacheLock)
        {
            previous = _cached;
            _cached = rendered;
        }

        previous?.Dispose();
        return rendered;
    }

    internal static void ClearCache()
    {
        WidgetRenderedAssets? previousAssets;
        Bitmap? previousVinyl;
        lock (CacheLock)
        {
            previousAssets = _cached;
            _cached = null;
            previousVinyl = _vinylDiscTemplate;
            _vinylDiscTemplate = null;
        }

        previousAssets?.Dispose();
        previousVinyl?.Dispose();
    }

    private static string BuildEffectiveKey(string cacheKey, bool hasArtwork) =>
        hasArtwork && !string.IsNullOrWhiteSpace(cacheKey)
            ? $"art:{cacheKey}"
            : "empty";

    private static WidgetPaletteArgb ExtractPalette(Bitmap artwork)
    {
        if (artwork.IsRecycled || artwork.Width <= 0 || artwork.Height <= 0)
            return AndroidMusicWidgetLogic.DefaultPalette;

        Bitmap? tiny = null;
        try
        {
            tiny = Bitmap.CreateScaledBitmap(artwork, PaletteSampleSizePx, PaletteSampleSizePx, true);
            if (tiny == null)
                return AndroidMusicWidgetLogic.DefaultPalette;

            var width = tiny.Width;
            var height = tiny.Height;
            var pixels = new int[width * height];
            tiny.GetPixels(pixels, 0, width, 0, 0, width, height);
            return AndroidMusicWidgetLogic.ExtractPaletteColors(pixels);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Widget palette extraction failed");
            return AndroidMusicWidgetLogic.DefaultPalette;
        }
        finally
        {
            if (tiny != null && !ReferenceEquals(tiny, artwork))
                tiny.Dispose();
        }
    }

    private static Bitmap? GetOrDecodeVinylTemplate(Context context)
    {
        lock (CacheLock)
        {
            if (_vinylDiscTemplate is { IsRecycled: false })
                return _vinylDiscTemplate;
        }

        var decoded = BitmapFactory.DecodeResource(context.Resources, Resource.Drawable.widget_vinyl_disc);
        if (decoded == null)
            return null;

        lock (CacheLock)
        {
            if (_vinylDiscTemplate is { IsRecycled: false })
            {
                decoded.Dispose();
                return _vinylDiscTemplate;
            }
            _vinylDiscTemplate = decoded;
            return decoded;
        }
    }

    private static Bitmap RenderCircularDisc(Bitmap artwork, AndroidColor ringColor)
    {
        var output = Bitmap.CreateBitmap(DiscSizePx, DiscSizePx, Bitmap.Config.Argb8888!);
        using var canvas = new Canvas(output);
        var center = DiscSizePx / 2f;
        var outerRadius = center - 3.5f;
        var innerRadius = outerRadius * 0.70f;

        using (var shadowPaint = new Paint(PaintFlags.AntiAlias))
        {
            shadowPaint.Color = AndroidColor.Argb(68, 0, 0, 0);
            canvas.DrawCircle(center, center + 1.8f, outerRadius + 1.3f, shadowPaint);
        }

        var ringTop = Blend(ringColor, AndroidColor.White, 0.24f);
        var ringBottom = Blend(ringColor, AndroidColor.Argb(255, 20, 26, 40), 0.22f);
        using (var ringPaint = new Paint(PaintFlags.AntiAlias))
        {
            using var ringShader = new LinearGradient(
                0f, 0f, DiscSizePx, DiscSizePx,
                ringTop, ringBottom, Shader.TileMode.Clamp!);
            ringPaint.SetShader(ringShader);
            canvas.DrawCircle(center, center, outerRadius, ringPaint);
        }

        using (var rimPaint = new Paint(PaintFlags.AntiAlias))
        {
            rimPaint.SetStyle(Paint.Style.Stroke);
            rimPaint.StrokeWidth = 1.8f;
            rimPaint.Color = AndroidColor.Argb(96, 255, 255, 255);
            canvas.DrawCircle(center, center, outerRadius - 0.9f, rimPaint);
        }

        using (var groovePaint = new Paint(PaintFlags.AntiAlias))
        {
            groovePaint.Color = AndroidColor.Argb(90, 12, 16, 26);
            canvas.DrawCircle(center, center, innerRadius + 2.2f, groovePaint);
        }

        canvas.Save();
        using (var clipPath = new global::Android.Graphics.Path())
        {
            clipPath.AddCircle(center, center, innerRadius, global::Android.Graphics.Path.Direction.Cw!);
            canvas.ClipPath(clipPath);
            DrawCenterCrop(canvas, artwork, center - innerRadius, center - innerRadius, innerRadius * 2f, innerRadius * 2f);
        }
        canvas.Restore();

        using (var innerRim = new Paint(PaintFlags.AntiAlias))
        {
            innerRim.SetStyle(Paint.Style.Stroke);
            innerRim.StrokeWidth = 1.4f;
            innerRim.Color = AndroidColor.Argb(72, 255, 255, 255);
            canvas.DrawCircle(center, center, innerRadius, innerRim);
        }

        return output;
    }

    private static Bitmap RenderVinylSleeve(Context context, Bitmap? artwork)
    {
        var output = Bitmap.CreateBitmap(SleeveWidthPx, SleeveHeightPx, Bitmap.Config.Argb8888!);
        using var canvas = new Canvas(output);

        const float sleeveSize = 124f;
        const float sleeveLeft = 16f;
        const float sleeveTop = (SleeveHeightPx - sleeveSize) / 2f;
        const float sleeveRadius = 14f;

        const float discSize = 110f;
        var discLeft = sleeveLeft + sleeveSize - discSize * 0.56f;
        var discTop = (SleeveHeightPx - discSize) / 2f;
        using (var discRect = new RectF(discLeft, discTop, discLeft + discSize, discTop + discSize))
        {
            var vinyl = GetOrDecodeVinylTemplate(context);
            if (vinyl is { IsRecycled: false })
            {
                using var paint = new Paint(PaintFlags.AntiAlias | PaintFlags.FilterBitmap);
                canvas.DrawBitmap(vinyl, null, discRect, paint);
            }
            else
            {
                using var fallbackDisc = new Paint(PaintFlags.AntiAlias);
                fallbackDisc.Color = AndroidColor.Argb(255, 22, 22, 26);
                canvas.DrawOval(discRect, fallbackDisc);
            }
        }

        using (var shadowRect = new RectF(sleeveLeft + 2.5f, sleeveTop + 4.5f, sleeveLeft + sleeveSize + 2.5f, sleeveTop + sleeveSize + 4.5f))
        using (var shadowPaint = new Paint(PaintFlags.AntiAlias))
        {
            shadowPaint.Color = AndroidColor.Argb(110, 0, 0, 0);
            canvas.DrawRoundRect(shadowRect, sleeveRadius, sleeveRadius, shadowPaint);
        }

        using (var sleeveRect = new RectF(sleeveLeft, sleeveTop, sleeveLeft + sleeveSize, sleeveTop + sleeveSize))
        {
            canvas.Save();
            using var clip = new global::Android.Graphics.Path();
            clip.AddRoundRect(sleeveRect, sleeveRadius, sleeveRadius, global::Android.Graphics.Path.Direction.Cw!);
            canvas.ClipPath(clip);

            if (artwork is { IsRecycled: false, Width: > 0, Height: > 0 })
            {
                DrawCenterCrop(canvas, artwork, sleeveLeft, sleeveTop, sleeveSize, sleeveSize);
            }
            else
            {
                using var bgPaint = new Paint(PaintFlags.AntiAlias);
                using var shader = new LinearGradient(
                    sleeveLeft, sleeveTop, sleeveLeft + sleeveSize, sleeveTop + sleeveSize,
                    AndroidColor.Argb(220, 48, 52, 60),
                    AndroidColor.Argb(238, 22, 24, 30),
                    Shader.TileMode.Clamp!);
                bgPaint.SetShader(shader);
                canvas.DrawRect(sleeveRect, bgPaint);

                var cx = sleeveLeft + sleeveSize / 2f;
                var cy = sleeveTop + sleeveSize / 2f;
                using var ringPaint = new Paint(PaintFlags.AntiAlias);
                ringPaint.SetStyle(Paint.Style.Stroke);
                ringPaint.StrokeWidth = 1.4f;
                ringPaint.Color = AndroidColor.Argb(40, 255, 255, 255);
                canvas.DrawCircle(cx, cy, sleeveSize * 0.30f, ringPaint);
                canvas.DrawCircle(cx, cy, sleeveSize * 0.16f, ringPaint);
            }
            canvas.Restore();

            using var borderPaint = new Paint(PaintFlags.AntiAlias);
            borderPaint.SetStyle(Paint.Style.Stroke);
            borderPaint.StrokeWidth = 1.4f;
            borderPaint.Color = AndroidColor.Argb(56, 255, 255, 255);
            canvas.DrawRoundRect(sleeveRect, sleeveRadius, sleeveRadius, borderPaint);
        }

        return output;
    }

    private static Bitmap RenderGlassBackdrop(
        AndroidColor ambientColor,
        int widthPx,
        int heightPx,
        bool richMood,
        bool clipRoundedCorners)
    {
        var output = Bitmap.CreateBitmap(widthPx, heightPx, Bitmap.Config.Argb8888!);
        using var canvas = new Canvas(output);

        if (clipRoundedCorners)
        {
            var radius = MathF.Min(widthPx, heightPx) * 0.18f;
            using var rect = new RectF(0f, 0f, widthPx, heightPx);
            using var clip = new global::Android.Graphics.Path();
            clip.AddRoundRect(rect, radius, radius, global::Android.Graphics.Path.Direction.Cw!);
            canvas.ClipPath(clip);
        }

        var alphaStart = richMood ? 196 : 118;
        var alphaEnd = richMood ? 218 : 148;
        var startColor = AndroidColor.Argb(
            alphaStart,
            AndroidColor.GetRedComponent(ambientColor),
            AndroidColor.GetGreenComponent(ambientColor),
            AndroidColor.GetBlueComponent(ambientColor));
        var deepBase = Blend(ambientColor, AndroidColor.Argb(255, 10, 12, 20), richMood ? 0.60f : 0.76f);
        var endColor = AndroidColor.Argb(
            alphaEnd,
            AndroidColor.GetRedComponent(deepBase),
            AndroidColor.GetGreenComponent(deepBase),
            AndroidColor.GetBlueComponent(deepBase));

        using (var bgPaint = new Paint(PaintFlags.AntiAlias))
        {
            using var linear = new LinearGradient(
                0f, 0f, widthPx, heightPx,
                startColor, endColor, Shader.TileMode.Clamp!);
            bgPaint.SetShader(linear);
            canvas.DrawRect(0f, 0f, widthPx, heightPx, bgPaint);
        }

        using (var glowPaint = new Paint(PaintFlags.AntiAlias))
        {
            var glowCenter = Blend(ambientColor, AndroidColor.White, 0.35f);
            using var radial = new RadialGradient(
                widthPx * 0.18f,
                heightPx * 0.22f,
                widthPx * 0.65f,
                AndroidColor.Argb(richMood ? 68 : 40,
                    AndroidColor.GetRedComponent(glowCenter),
                    AndroidColor.GetGreenComponent(glowCenter),
                    AndroidColor.GetBlueComponent(glowCenter)),
                AndroidColor.Transparent,
                Shader.TileMode.Clamp!);
            glowPaint.SetShader(radial);
            canvas.DrawRect(0f, 0f, widthPx, heightPx, glowPaint);
        }

        return output;
    }

    private static void DrawCenterCrop(Canvas canvas, Bitmap source, float left, float top, float targetW, float targetH)
    {
        var srcW = (float)source.Width;
        var srcH = (float)source.Height;
        var scale = Math.Max(targetW / srcW, targetH / srcH);
        var scaledW = srcW * scale;
        var scaledH = srcH * scale;
        var dx = left + (targetW - scaledW) / 2f;
        var dy = top + (targetH - scaledH) / 2f;
        using var dest = new RectF(dx, dy, dx + scaledW, dy + scaledH);
        using var paint = new Paint(PaintFlags.AntiAlias | PaintFlags.FilterBitmap);
        canvas.DrawBitmap(source, null, dest, paint);
    }

    private static AndroidColor Blend(AndroidColor from, AndroidColor to, float amount)
    {
        var t = Math.Clamp(amount, 0f, 1f);
        var r = (int)Math.Round(AndroidColor.GetRedComponent(from) * (1f - t) + AndroidColor.GetRedComponent(to) * t);
        var g = (int)Math.Round(AndroidColor.GetGreenComponent(from) * (1f - t) + AndroidColor.GetGreenComponent(to) * t);
        var b = (int)Math.Round(AndroidColor.GetBlueComponent(from) * (1f - t) + AndroidColor.GetBlueComponent(to) * t);
        return AndroidColor.Argb(255, r, g, b);
    }
}
