using System;
using System.Globalization;
using Avalonia.Data.Converters;
using KugouAvaloniaPlayer.Services;

namespace KugouAvaloniaPlayer.Converters;

/// <summary>
/// Wraps <see cref="BoundedDiskCachedWebImageLoader.ForThumbnailCover(string?, int)"/> for AXAML bindings,
/// accepting an optional pixel width via <c>ConverterParameter</c> (default <see cref="DefaultDecodeWidth"/>).
/// </summary>
public sealed class CoverThumbnailConverter : IValueConverter
{
    public const int DefaultDecodeWidth = 192;

    public static CoverThumbnailConverter Instance { get; } = new();

    public int DecodeWidth { get; set; } = DefaultDecodeWidth;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string source)
            return value;

        var width = ResolveDecodeWidth(parameter, DecodeWidth);
        return BoundedDiskCachedWebImageLoader.ForThumbnailCover(source, width);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }

    private static int ResolveDecodeWidth(object? parameter, int fallback)
    {
        var parsed = parameter switch
        {
            int i => i,
            long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
            double d when double.IsFinite(d) => (int)Math.Round(d),
            float f when float.IsFinite(f) => (int)Math.Round(f),
            string s when int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var px) => px,
            _ => fallback
        };

        return parsed > 0 ? parsed : (fallback > 0 ? fallback : DefaultDecodeWidth);
    }
}
