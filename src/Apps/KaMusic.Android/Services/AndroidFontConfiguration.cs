using Avalonia.Media;
using SkiaSharp;

namespace KaMusic.Android.Services;

/// <summary>
/// Builds Android <see cref="FontManagerOptions"/> keeping Inter for Latin/numeric typography
/// while ensuring reliable CJK glyph fallback across all weights on Android devices and emulators.
/// </summary>
internal static class AndroidFontConfiguration
{
    private const string InterDefaultFamily = "fonts:Inter#Inter";

    private static readonly UnicodeRange[] CjkRanges =
    [
        UnicodeRange.Parse("U+2000-U+206F"), // General punctuation (·, …, —, quotes)
        UnicodeRange.Parse("U+2E80-U+9FFF"), // CJK radicals, punctuation, Kana, Ext-A, Unified Ideographs
        UnicodeRange.Parse("U+F900-U+FAFF"), // CJK compatibility ideographs
        UnicodeRange.Parse("U+FF00-U+FFEF"), // Halfwidth & fullwidth forms
    ];

    private static readonly string[] KnownAndroidCjkFamilies =
    [
        "Noto Sans CJK SC",
        "Noto Sans SC",
        "Noto Sans CJK",
        "Source Han Sans CN",
        "Droid Sans Fallback",
        "sans-serif",
    ];

    public static FontManagerOptions CreateOptions()
    {
        var families = DiscoverCjkFamilies();
        var fallbacks = new List<FontFallback>(families.Count * (CjkRanges.Length + 1));

        foreach (var familyName in families)
        {
            var fontFamily = new FontFamily(familyName);
            foreach (var range in CjkRanges)
            {
                fallbacks.Add(new FontFallback
                {
                    FontFamily = fontFamily,
                    UnicodeRange = range,
                });
            }
        }

        // Catch-all fallback so any remaining non-Inter script resolves via system CJK/sans-serif.
        foreach (var familyName in families)
        {
            fallbacks.Add(new FontFallback
            {
                FontFamily = new FontFamily(familyName),
            });
        }

        return new FontManagerOptions
        {
            DefaultFamilyName = InterDefaultFamily,
            FontFallbacks = fallbacks,
        };
    }

    private static List<string> DiscoverCjkFamilies()
    {
        var discovered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? familyName)
        {
            if (!string.IsNullOrWhiteSpace(familyName) && seen.Add(familyName))
                discovered.Add(familyName);
        }

        try
        {
            var fontManager = SKFontManager.Default;
            string[] locales = ["zh-Hans", "zh-CN", "zh"];
            SKFontStyle[] styles = [SKFontStyle.Normal, SKFontStyle.Bold];
            int[] sampleCodepoints = ['中', '乐', '歌', '，', '·'];

            foreach (var style in styles)
            {
                foreach (var codepoint in sampleCodepoints)
                {
                    using var typeface = fontManager.MatchCharacter(null, style, locales, codepoint);
                    TryAdd(typeface?.FamilyName);
                }
            }
        }
        catch
        {
            // Fall back to known Android CJK font family names below.
        }

        foreach (var fallback in KnownAndroidCjkFamilies)
            TryAdd(fallback);

        return discovered;
    }
}
