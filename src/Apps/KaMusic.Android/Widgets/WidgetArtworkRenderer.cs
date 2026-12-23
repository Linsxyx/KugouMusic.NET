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

internal static class WidgetArtworkRenderer
{
    private const int DiscSizePx = 256;
    private const int SleeveWidthPx = 224;
    private const int SleeveHeightPx = 164;
    private const int BackdropWidthPx = 160;
    private const int BackdropHeightPx = 80;

    // Neutral understated charcoal-gray defaults when idle (no colorful tint).
    private static readonly AndroidColor DefaultRingColor = AndroidColor.Argb(200, 170, 174, 182);
    private static readonly AndroidColor DefaultAmbientColor = AndroidColor.Argb(255, 24, 26, 32);

    private static readonly object CacheLock = new();
    private static WidgetRenderedAssets? _cached;

    internal static WidgetRenderedAssets GetOrRender(Context context, string cacheKey, Bitmap? artwork)
    {
        var hasArt = artwork is { IsRecycled: false, Width: > 0, Height: > 0 };
        var effectiveKey = hasArt
            ? $"art:{cacheKey}:{artwork!.Width}x{artwork.Height}"
            : "empty";

        lock (CacheLock)
        {
            if (_cached != null && string.Equals(_cached.CacheKey, effectiveKey, StringComparison.Ordinal))
                return _cached;
        }

        var (ringColor, ambientColor) = hasArt ? ExtractPalette(artwork) : (DefaultRingColor, DefaultAmbientColor);
        var rendered = new WidgetRenderedAssets
        {
            CacheKey = effectiveKey,
            HasArtwork = hasArt,
            CircularDisc = hasArt ? RenderCircularDisc(artwork!, ringColor) : null,
            VinylSleeve = RenderVinylSleeve(context, hasArt ? artwork : null),
            GlassBackdrop = hasArt ? RenderGlassBackdrop(ambientColor, richMood: false) : null,
            SquareBackdrop = hasArt ? RenderGlassBackdrop(ambientColor, richMood: true) : null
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

    private static (AndroidColor Ring, AndroidColor Ambient) ExtractPalette(Bitmap? artwork)
    {
        if (artwork == null || artwork.IsRecycled || artwork.Width <= 0 || artwork.Height <= 0)
            return (DefaultRingColor, DefaultAmbientColor);

        try
        {
            using var tiny = Bitmap.CreateScaledBitmap(artwork, 24, 24, true);
            if (tiny == null)
                return (DefaultRingColor, DefaultAmbientColor);

            var hsv = new float[3];
            double weightedR = 0, weightedG = 0, weightedB = 0, totalWeight = 0;
            double fallbackR = 0, fallbackG = 0, fallbackB = 0;
            var totalPixels = 0;

            for (var y = 0; y < tiny.Height; y++)
            {
                for (var x = 0; x < tiny.Width; x++)
                {
                    var pixel = tiny.GetPixel(x, y);
                    var a = AndroidColor.GetAlphaComponent(pixel);
                    if (a < 180)
                        continue;

                    var r = AndroidColor.GetRedComponent(pixel);
                    var g = AndroidColor.GetGreenComponent(pixel);
                    var b = AndroidColor.GetBlueComponent(pixel);
                    fallbackR += r;
                    fallbackG += g;
                    fallbackB += b;
                    totalPixels++;

                    AndroidColor.RGBToHSV(r, g, b, hsv);
                    var sat = hsv[1];
                    var val = hsv[2];
                    if (val < 0.14f || val > 0.96f || sat < 0.14f)
                        continue;

                    var weight = (0.35 + sat * 1.4) * (1.0 - Math.Abs(val - 0.58));
                    weightedR += r * weight;
                    weightedG += g * weight;
                    weightedB += b * weight;
                    totalWeight += weight;
                }
            }

            if (totalPixels == 0)
                return (DefaultRingColor, DefaultAmbientColor);

            int baseR, baseG, baseB;
            if (totalWeight > 0.01)
            {
                baseR = (int)Math.Clamp(weightedR / totalWeight, 0, 255);
                baseG = (int)Math.Clamp(weightedG / totalWeight, 0, 255);
                baseB = (int)Math.Clamp(weightedB / totalWeight, 0, 255);
            }
            else
            {
                baseR = (int)Math.Clamp(fallbackR / totalPixels, 0, 255);
                baseG = (int)Math.Clamp(fallbackG / totalPixels, 0, 255);
                baseB = (int)Math.Clamp(fallbackB / totalPixels, 0, 255);
            }

            AndroidColor.RGBToHSV(baseR, baseG, baseB, hsv);

            var ringHsv = new[]
            {
                hsv[0],
                Math.Clamp(hsv[1] * 0.52f + 0.10f, 0.12f, 0.50f),
                Math.Clamp(hsv[2] * 0.35f + 0.60f, 0.70f, 0.90f)
            };
            var ringColor = AndroidColor.HSVToColor(240, ringHsv);

            var ambientHsv = new[]
            {
                hsv[0],
                Math.Clamp(hsv[1] * 0.68f, 0.16f, 0.58f),
                Math.Clamp(hsv[2] * 0.44f, 0.18f, 0.36f)
            };
            var ambientColor = AndroidColor.HSVToColor(255, ambientHsv);

            return (ringColor, ambientColor);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Widget palette extraction failed");
            return (DefaultRingColor, DefaultAmbientColor);
        }
    }

    private static Bitmap RenderCircularDisc(Bitmap artwork, AndroidColor ringColor)
    {
        var output = Bitmap.CreateBitmap(DiscSizePx, DiscSizePx, Bitmap.Config.Argb8888!);
        using var canvas = new Canvas(output);
        var center = DiscSizePx / 2f;
        var outerRadius = center - 4f;
        var innerRadius = outerRadius * 0.70f;

        using (var shadowPaint = new Paint(PaintFlags.AntiAlias))
        {
            shadowPaint.Color = AndroidColor.Argb(68, 0, 0, 0);
            canvas.DrawCircle(center, center + 2f, outerRadius + 1.5f, shadowPaint);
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
            rimPaint.StrokeWidth = 2f;
            rimPaint.Color = AndroidColor.Argb(96, 255, 255, 255);
            canvas.DrawCircle(center, center, outerRadius - 1f, rimPaint);
        }

        using (var groovePaint = new Paint(PaintFlags.AntiAlias))
        {
            groovePaint.Color = AndroidColor.Argb(90, 12, 16, 26);
            canvas.DrawCircle(center, center, innerRadius + 2.5f, groovePaint);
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
            innerRim.StrokeWidth = 1.5f;
            innerRim.Color = AndroidColor.Argb(72, 255, 255, 255);
            canvas.DrawCircle(center, center, innerRadius, innerRim);
        }

        return output;
    }

    private static Bitmap RenderVinylSleeve(Context context, Bitmap? artwork)
    {
        var output = Bitmap.CreateBitmap(SleeveWidthPx, SleeveHeightPx, Bitmap.Config.Argb8888!);
        using var canvas = new Canvas(output);

        const float sleeveSize = 140f;
        const float sleeveLeft = 18f;
        const float sleeveTop = (SleeveHeightPx - sleeveSize) / 2f;
        const float sleeveRadius = 16f;

        var discSize = 124f;
        var discLeft = sleeveLeft + sleeveSize - discSize * 0.56f;
        var discTop = (SleeveHeightPx - discSize) / 2f;
        using (var discRect = new RectF(discLeft, discTop, discLeft + discSize, discTop + discSize))
        {
            using var vinyl = BitmapFactory.DecodeResource(context.Resources, Resource.Drawable.widget_vinyl_disc);
            if (vinyl != null)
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

        using (var shadowRect = new RectF(sleeveLeft + 3f, sleeveTop + 5f, sleeveLeft + sleeveSize + 3f, sleeveTop + sleeveSize + 5f))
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
                ringPaint.StrokeWidth = 1.5f;
                ringPaint.Color = AndroidColor.Argb(40, 255, 255, 255);
                canvas.DrawCircle(cx, cy, sleeveSize * 0.30f, ringPaint);
                canvas.DrawCircle(cx, cy, sleeveSize * 0.16f, ringPaint);
            }
            canvas.Restore();

            using var borderPaint = new Paint(PaintFlags.AntiAlias);
            borderPaint.SetStyle(Paint.Style.Stroke);
            borderPaint.StrokeWidth = 1.5f;
            borderPaint.Color = AndroidColor.Argb(56, 255, 255, 255);
            canvas.DrawRoundRect(sleeveRect, sleeveRadius, sleeveRadius, borderPaint);
        }

        return output;
    }

    private static Bitmap RenderGlassBackdrop(AndroidColor ambientColor, bool richMood)
    {
        var output = Bitmap.CreateBitmap(BackdropWidthPx, BackdropHeightPx, Bitmap.Config.Argb8888!);
        using var canvas = new Canvas(output);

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
                0f, 0f, BackdropWidthPx, BackdropHeightPx,
                startColor, endColor, Shader.TileMode.Clamp!);
            bgPaint.SetShader(linear);
            canvas.DrawRect(0f, 0f, BackdropWidthPx, BackdropHeightPx, bgPaint);
        }

        using (var glowPaint = new Paint(PaintFlags.AntiAlias))
        {
            var glowCenter = Blend(ambientColor, AndroidColor.White, 0.35f);
            using var radial = new RadialGradient(
                BackdropWidthPx * 0.18f,
                BackdropHeightPx * 0.22f,
                BackdropWidthPx * 0.65f,
                AndroidColor.Argb(richMood ? 68 : 40,
                    AndroidColor.GetRedComponent(glowCenter),
                    AndroidColor.GetGreenComponent(glowCenter),
                    AndroidColor.GetBlueComponent(glowCenter)),
                AndroidColor.Transparent,
                Shader.TileMode.Clamp!);
            glowPaint.SetShader(radial);
            canvas.DrawRect(0f, 0f, BackdropWidthPx, BackdropHeightPx, glowPaint);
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
