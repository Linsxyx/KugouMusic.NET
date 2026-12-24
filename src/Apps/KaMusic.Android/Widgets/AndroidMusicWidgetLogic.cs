namespace KaMusic.Android.Widgets;

internal enum WidgetLayoutKind
{
    Compact,
    Bar,
    Square,
    TallNarrow,
    Medium,
    Card,
    Large
}

internal enum WidgetActionKind
{
    None,
    PlayPause,
    Previous,
    Next,
    ToggleFavorite,
    CyclePlayMode,
    ToggleFloatingLyric
}

internal readonly record struct WidgetPaletteArgb(int RingArgb, int AmbientArgb);

/// <summary>
/// Platform-independent pure logic for Android home-screen music widget sizing,
/// action routing, timeline update throttling, and album-art palette extraction.
/// </summary>
internal static class AndroidMusicWidgetLogic
{
    internal const long DefaultProgressThrottleMs = 1500;

    internal static readonly WidgetPaletteArgb DefaultPalette = new(
        RingArgb: unchecked((int)0xC8AAAEB6),
        AmbientArgb: unchecked((int)0xFF181A20));

    internal static WidgetLayoutKind ResolveLegacyLayout(int minWidthDp, int minHeightDp)
    {
        if (minHeightDp >= 230)
            return minWidthDp >= 210 ? WidgetLayoutKind.Large : WidgetLayoutKind.TallNarrow;

        if (minHeightDp >= 110)
        {
            if (minWidthDp >= 290)
                return WidgetLayoutKind.Card;
            if (minWidthDp >= 210)
                return WidgetLayoutKind.Medium;
            return WidgetLayoutKind.Square;
        }

        return minWidthDp >= 210 ? WidgetLayoutKind.Bar : WidgetLayoutKind.Compact;
    }

    internal static bool IsPlaybackTrigger(WidgetActionKind action) =>
        action is WidgetActionKind.PlayPause or WidgetActionKind.Previous or WidgetActionKind.Next;

    /// <summary>
    /// Decides whether a widget click should start the mediaPlayback foreground service
    /// synchronously inside the AppWidget click exemption. Non-playback actions (favorite,
    /// play mode, floating lyric) never start a mediaPlayback FGS.
    /// </summary>
    internal static bool ShouldUseForegroundServiceForAction(
        bool hasSession,
        bool hasSong,
        bool isPlaying,
        bool isForegroundServiceActive,
        bool isForegroundHostActive,
        WidgetActionKind action)
    {
        if (!IsPlaybackTrigger(action))
            return false;

        if (hasSession && hasSong && (isPlaying || isForegroundServiceActive || isForegroundHostActive))
            return false;

        return true;
    }

    internal static bool ShouldPushTimelineUpdate(
        bool hasActiveWidgets,
        bool isAppInBackground,
        bool isScreenInteractive,
        bool isPlaying,
        string currentLyric,
        string lastPushedLyric,
        int currentPermille,
        int lastPushedPermille,
        long currentSecond,
        long lastPushedSecond,
        long nowTickMs,
        long lastPushTickMs,
        long throttleMs = DefaultProgressThrottleMs)
    {
        if (!hasActiveWidgets || !isAppInBackground || !isScreenInteractive || !isPlaying)
            return false;

        if (!string.Equals(currentLyric, lastPushedLyric, StringComparison.Ordinal))
            return true;

        if (nowTickMs - lastPushTickMs < throttleMs)
            return false;

        return currentPermille != lastPushedPermille || currentSecond != lastPushedSecond;
    }

    internal static WidgetPaletteArgb ExtractPaletteColors(ReadOnlySpan<int> argbPixels)
    {
        if (argbPixels.IsEmpty)
            return DefaultPalette;

        double weightedR = 0, weightedG = 0, weightedB = 0, totalWeight = 0;
        double fallbackR = 0, fallbackG = 0, fallbackB = 0;
        var totalPixels = 0;

        for (var i = 0; i < argbPixels.Length; i++)
        {
            var pixel = argbPixels[i];
            var a = (pixel >>> 24) & 0xFF;
            if (a < 180)
                continue;

            var r = (pixel >>> 16) & 0xFF;
            var g = (pixel >>> 8) & 0xFF;
            var b = pixel & 0xFF;
            fallbackR += r;
            fallbackG += g;
            fallbackB += b;
            totalPixels++;

            var (_, sat, val) = RgbToHsv(r, g, b);
            if (val < 0.14f || val > 0.96f || sat < 0.14f)
                continue;

            var weight = (0.35 + sat * 1.4) * (1.0 - Math.Abs(val - 0.58));
            weightedR += r * weight;
            weightedG += g * weight;
            weightedB += b * weight;
            totalWeight += weight;
        }

        if (totalPixels == 0)
            return DefaultPalette;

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

        var (hue, saturation, value) = RgbToHsv(baseR, baseG, baseB);

        var ringArgb = HsvToArgb(
            240,
            hue,
            Math.Clamp(saturation * 0.52f + 0.10f, 0.12f, 0.50f),
            Math.Clamp(value * 0.35f + 0.60f, 0.70f, 0.90f));

        var ambientArgb = HsvToArgb(
            255,
            hue,
            Math.Clamp(saturation * 0.68f, 0.16f, 0.58f),
            Math.Clamp(value * 0.44f, 0.18f, 0.36f));

        return new WidgetPaletteArgb(ringArgb, ambientArgb);
    }

    internal static (float H, float S, float V) RgbToHsv(int r, int g, int b)
    {
        var rf = r / 255f;
        var gf = g / 255f;
        var bf = b / 255f;
        var max = MathF.Max(rf, MathF.Max(gf, bf));
        var min = MathF.Min(rf, MathF.Min(gf, bf));
        var delta = max - min;

        float h;
        if (delta <= 1e-6f)
            h = 0f;
        else if (max == rf)
            h = 60f * (((gf - bf) / delta) % 6f);
        else if (max == gf)
            h = 60f * (((bf - rf) / delta) + 2f);
        else
            h = 60f * (((rf - gf) / delta) + 4f);

        if (h < 0f)
            h += 360f;

        var s = max <= 1e-6f ? 0f : delta / max;
        return (h, s, max);
    }

    internal static int HsvToArgb(int alpha, float h, float s, float v)
    {
        var c = v * s;
        var hh = ((h % 360f) + 360f) % 360f / 60f;
        var x = c * (1f - MathF.Abs(hh % 2f - 1f));
        var m = v - c;

        float rf, gf, bf;
        if (hh < 1f) (rf, gf, bf) = (c, x, 0f);
        else if (hh < 2f) (rf, gf, bf) = (x, c, 0f);
        else if (hh < 3f) (rf, gf, bf) = (0f, c, x);
        else if (hh < 4f) (rf, gf, bf) = (0f, x, c);
        else if (hh < 5f) (rf, gf, bf) = (x, 0f, c);
        else (rf, gf, bf) = (c, 0f, x);

        var r = Math.Clamp((int)MathF.Round((rf + m) * 255f), 0, 255);
        var g = Math.Clamp((int)MathF.Round((gf + m) * 255f), 0, 255);
        var b = Math.Clamp((int)MathF.Round((bf + m) * 255f), 0, 255);
        var a = Math.Clamp(alpha, 0, 255);
        return (a << 24) | (r << 16) | (g << 8) | b;
    }
}
