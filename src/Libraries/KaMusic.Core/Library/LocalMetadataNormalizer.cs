using System.Globalization;
using System.Text.RegularExpressions;
using KaMusic.Core.Contracts;

namespace KaMusic.Core.Library;

public readonly record struct ParsedArtistContribution(string Name, LocalArtistRole Role);

public static partial class LocalMetadataNormalizer
{
    public const string UnknownArtist = "未知艺术家";
    public const string VariousArtists = "Various Artists";

    /// <summary>ATL 8.2.0 多值分隔符，避开 `;` 防止拆碎 Steins;Gate 等标题或艺人名。</summary>
    public const char AtlMultiValueSeparator = '\u001F';

    private static readonly HashSet<string> ProtectedArtistNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AC/DC",
        "B'z",
        "Earth, Wind & Fire",
        "Simon & Garfunkel",
        "Guns N' Roses",
        "S/mileage",
        "Tyler, The Creator",
        "Crosby, Stills & Nash",
        "Crosby, Stills, Nash & Young",
        "Emerson, Lake & Palmer",
        "Peter, Paul and Mary",
        "Hall & Oates",
        "Daryl Hall & John Oates",
        "Florence + The Machine",
        "Mumford & Sons",
        "Of Monsters and Men",
        "Tears for Fears",
        "Above & Beyond",
        "Chase & Status",
        "Coheed and Cambria",
        "Nick Cave & The Bad Seeds",
        "Tom Petty and the Heartbreakers",
        "Bob Marley & The Wailers",
        "The Mamas & The Papas",
        "Sly & The Family Stone",
        "Kool & The Gang",
        "Ike & Tina Turner",
        "Brooks & Dunn",
        "Dan + Shay",
        "Twenty One Pilots",
        "GLIM SPANKY",
        "BUMP OF CHICKEN",
        "UNISON SQUARE GARDEN",
        "YOASOBI",
        "RADWIMPS",
        "Mrs. GREEN APPLE",
        "King Gnu",
        "back number",
        "ONE OK ROCK",
        "MY FIRST STORY",
        "THE ORAL CIGARETTES",
        "MAN WITH A MISSION",
        "ずっと真夜中でいいのに。",
        "ヨルシカ",
        "Steins;Gate",
        "R&B",
        "50/50",
        "10,000 Maniacs",
        "2NE1"
    };

    private static readonly HashSet<string> DsdCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "DSD", "DSF", "DFF", "DSD64", "DSD128", "DSD256", "DSD512"
    };

    private static readonly HashSet<string> LosslessCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "FLAC", "ALAC", "WAV", "PCM", "AIFF", "AIF", "APE", "WAVPACK", "WV", "TTA", "MLP", "TRUEHD"
    };

    [GeneratedRegex(@"\s+(?:feat\.?|ft\.?|featuring)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FeaturedRegex();

    [GeneratedRegex(@"\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring)\s+([^\)\]]+)[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BracketFeaturedRegex();

    /// <summary>
    ///     按“实用母带”口径判定音质档位：
    ///     DSD -> Dsd；无损且 (位深 > 16 或 采样率 > 48kHz) -> HiRes；无损 CD 规格 -> Lossless；有损 -> Lossy。
    ///     严格防护 ATL.Track.BitDepth = -1 的有损文件返回值。
    /// </summary>
    public static LocalAudioQualityTier ClassifyQualityTier(
        string? codec,
        bool? isLosslessCodecFamily,
        int bitDepth,
        int sampleRateHz)
    {
        var normalizedCodec = NormalizeCodec(codec, null);
        if (DsdCodecs.Contains(normalizedCodec))
            return LocalAudioQualityTier.Dsd;

        var isLossless = isLosslessCodecFamily ?? LosslessCodecs.Contains(normalizedCodec);
        if (isLossless)
        {
            var safeBitDepth = bitDepth > 0 ? bitDepth : 0;
            if (safeBitDepth > 16 || sampleRateHz > 48_000)
                return LocalAudioQualityTier.HiRes;

            return LocalAudioQualityTier.Lossless;
        }

        if (!string.IsNullOrWhiteSpace(normalizedCodec) || sampleRateHz > 0)
            return LocalAudioQualityTier.Lossy;

        return LocalAudioQualityTier.Unknown;
    }

    public static string NormalizeCodec(string? rawCodec, string? pathOrExtension)
    {
        var candidate = (rawCodec ?? string.Empty).Trim();
        if (candidate.Length > 0)
        {
            var upper = candidate.ToUpperInvariant();
            if (upper.Contains("DSF", StringComparison.Ordinal) || upper.Contains("DFF", StringComparison.Ordinal) || upper.Contains("DSD", StringComparison.Ordinal))
                return "DSD";
            if (upper.Contains("FLAC", StringComparison.Ordinal))
                return "FLAC";
            if (upper.Contains("ALAC", StringComparison.Ordinal))
                return "ALAC";
            if (upper.Contains("OPUS", StringComparison.Ordinal))
                return "OPUS";
            if (upper.Contains("VORBIS", StringComparison.Ordinal) || upper == "OGG")
                return "OGG";
            if (upper.Contains("WAVPACK", StringComparison.Ordinal) || upper == "WV")
                return "WV";
            if (upper.Contains("MONKEY", StringComparison.Ordinal) || upper == "APE")
                return "APE";
            if (upper.Contains("AIFF", StringComparison.Ordinal) || upper == "AIF")
                return "AIFF";
            if (upper.Contains("PCM", StringComparison.Ordinal) || upper.Contains("WAVE", StringComparison.Ordinal) || upper == "WAV")
                return "WAV";
            if (upper.Contains("AAC", StringComparison.Ordinal) || upper.Contains("MPEG-4", StringComparison.Ordinal) || upper == "MP4" || upper == "M4A")
                return "AAC";
            if (upper.Contains("MPEG", StringComparison.Ordinal) || upper == "MP3")
                return "MP3";
            if (upper.Contains("WMA", StringComparison.Ordinal) || upper.Contains("ASF", StringComparison.Ordinal))
                return "WMA";
            if (upper.Contains("WEBM", StringComparison.Ordinal))
                return "WEBM";
            if (upper.Contains("MATROSKA", StringComparison.Ordinal) || upper == "MKA")
                return "MKA";
        }

        var ext = Path.GetExtension(pathOrExtension ?? string.Empty).TrimStart('.').ToUpperInvariant();
        return ext switch
        {
            "DSF" or "DFF" => "DSD",
            "AIF" or "AIFF" => "AIFF",
            "M4A" => "AAC",
            "MP3" or "FLAC" or "WAV" or "OGG" or "OPUS" or "AAC" or "APE" or "WMA" or "WV" or "WEBM" or "MKA" => ext,
            _ => candidate.ToUpperInvariant()
        };
    }

    public static string NormalizeArtistDisplay(string? rawArtist, string fallback = UnknownArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist))
            return fallback;

        var segments = rawArtist.Split(
            AtlMultiValueSeparator,
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return fallback;

        return string.Join(", ", segments);
    }

    public static string ResolveAlbumArtist(
        string? rawAlbumArtist,
        string? rawTrackArtist,
        bool isCompilation)
    {
        var albumArtist = NormalizeArtistDisplay(rawAlbumArtist, string.Empty);
        if (!string.IsNullOrWhiteSpace(albumArtist))
            return albumArtist;

        if (isCompilation)
            return VariousArtists;

        var trackArtist = NormalizeArtistDisplay(rawTrackArtist, UnknownArtist);
        return trackArtist;
    }

    /// <summary>
    ///     解析曲目的歌手角色集合（AlbumArtist / TrackArtist / Featured），并受白名单保护，避免拆碎 AC/DC、Earth, Wind & Fire 等艺人。
    /// </summary>
    public static IReadOnlyList<ParsedArtistContribution> ExtractArtistContributions(
        string? rawAlbumArtist,
        string? rawTrackArtist,
        string? title,
        bool isCompilation)
    {
        var result = new List<ParsedArtistContribution>();
        var seen = new HashSet<(string Key, LocalArtistRole Role)>();

        void Add(string name, LocalArtistRole role)
        {
            var trimmed = name.Trim();
            if (trimmed.Length == 0 || string.Equals(trimmed, UnknownArtist, StringComparison.Ordinal))
                return;

            var key = NormalizeArtistKey(trimmed);
            if (key.Length == 0 || !seen.Add((key, role)))
                return;

            result.Add(new ParsedArtistContribution(trimmed, role));
        }

        // 1. AlbumArtist
        var resolvedAlbumArtist = ResolveAlbumArtist(rawAlbumArtist, rawTrackArtist, isCompilation);
        foreach (var name in SplitArtistField(resolvedAlbumArtist, extractFeatured: false).Primary)
            Add(name, LocalArtistRole.AlbumArtist);

        // 2. TrackArtist + Featured（从 TrackArtist 与标题括号内的 feat. 中提取）
        if (!string.IsNullOrWhiteSpace(rawTrackArtist))
        {
            var (primary, featured) = SplitArtistField(rawTrackArtist, extractFeatured: true);
            foreach (var name in primary)
                Add(name, LocalArtistRole.TrackArtist);
            foreach (var name in featured)
                Add(name, LocalArtistRole.Featured);
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            foreach (Match match in BracketFeaturedRegex().Matches(title))
            {
                var groupValue = match.Groups[1].Value;
                foreach (var name in SplitProtectedTokens(groupValue))
                    Add(name, LocalArtistRole.Featured);
            }
        }

        if (result.Count == 0)
            result.Add(new ParsedArtistContribution(UnknownArtist, LocalArtistRole.AlbumArtist));

        return result;
    }

    public static string NormalizeArtistKey(string name)
    {
        return string.Join(' ', name.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();
    }

    public static bool IsCompilationFlag(IDictionary<string, string>? additionalFields)
    {
        if (additionalFields is null || additionalFields.Count == 0)
            return false;

        foreach (var key in new[] { "COMPILATION", "TCMP", "cpil", "WM/IsCompilation" })
        {
            if (TryGetAdditionalField(additionalFields, key, out var val) &&
                (val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase) || val.Equals("yes", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    public static string ExtractDiscSubtitle(IDictionary<string, string>? additionalFields)
    {
        if (additionalFields is null || additionalFields.Count == 0)
            return string.Empty;

        foreach (var key in new[] { "DISCSUBTITLE", "TSST", "SETSUBTITLE", "SUBTITLE" })
        {
            if (TryGetAdditionalField(additionalFields, key, out var val) && !string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }

        return string.Empty;
    }

    public static double? TryParseReplayGainDb(IDictionary<string, string>? additionalFields, bool isAlbum)
    {
        if (additionalFields is null || additionalFields.Count == 0)
            return null;

        var keys = isAlbum
            ? new[] { "REPLAYGAIN_ALBUM_GAIN", "replaygain_album_gain", "R128_ALBUM_GAIN" }
            : new[] { "REPLAYGAIN_TRACK_GAIN", "replaygain_track_gain", "R128_TRACK_GAIN" };

        foreach (var key in keys)
        {
            if (!TryGetAdditionalField(additionalFields, key, out var raw) || string.IsNullOrWhiteSpace(raw))
                continue;

            var cleaned = raw.Trim();
            if (cleaned.EndsWith("dB", StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned[..^2].Trim();

            if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return key.StartsWith("R128_", StringComparison.OrdinalIgnoreCase) ? parsed / 256.0 : parsed;
        }

        return null;
    }

    public static string ExtractPrimaryGenre(string? rawGenre)
    {
        if (string.IsNullOrWhiteSpace(rawGenre))
            return string.Empty;

        var first = rawGenre.Split(
            [AtlMultiValueSeparator, ';', '/', '、'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();

        return first ?? string.Empty;
    }

    public static string ExtractDirectoryPath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) ||
            localPath.StartsWith("jellyfin://", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (LocalMediaAccess.IsContentUri(localPath))
        {
            var unescaped = Uri.UnescapeDataString(localPath);
            var lastSlash = unescaped.LastIndexOf('/');
            return lastSlash > 0 ? unescaped[..lastSlash] : unescaped;
        }

        return Path.GetDirectoryName(localPath) ?? string.Empty;
    }

    public static string? ResolveDecadeLabel(int year)
    {
        if (year < 1900 || year > 2100)
            return null;

        var decade = (year / 10) * 10;
        return $"{decade}s";
    }

    private static (List<string> Primary, List<string> Featured) SplitArtistField(string raw, bool extractFeatured)
    {
        var primary = new List<string>();
        var featured = new List<string>();

        var multiSegments = raw.Split(
            AtlMultiValueSeparator,
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in multiSegments)
        {
            var working = segment.Trim();
            if (working.Length == 0)
                continue;

            if (ProtectedArtistNames.Contains(working))
            {
                primary.Add(working);
                continue;
            }

            if (extractFeatured)
            {
                // 先剥离括号内 feat.
                foreach (Match match in BracketFeaturedRegex().Matches(working))
                {
                    foreach (var f in SplitProtectedTokens(match.Groups[1].Value))
                        featured.Add(f);
                }

                working = BracketFeaturedRegex().Replace(working, string.Empty).Trim();

                var featSplit = FeaturedRegex().Split(working);
                if (featSplit.Length > 1)
                {
                    foreach (var p in SplitProtectedTokens(featSplit[0]))
                        primary.Add(p);

                    for (var i = 1; i < featSplit.Length; i++)
                    {
                        foreach (var f in SplitProtectedTokens(featSplit[i]))
                            featured.Add(f);
                    }

                    continue;
                }
            }

            foreach (var token in SplitProtectedTokens(working))
                primary.Add(token);
        }

        return (primary, featured);
    }

    private static IEnumerable<string> SplitProtectedTokens(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            yield break;

        if (ProtectedArtistNames.Contains(trimmed))
        {
            yield return trimmed;
            yield break;
        }

        // 保守切分：仅切分明确的语义分隔符（; / 、 / ， / " / " 带空格的斜杠），绝不切分无空格斜杠如 AC/DC 或普通 &
        var parts = trimmed.Split(
            [";", "、", "，", " / "],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        foreach (var part in parts)
        {
            if (part.Length > 0)
                yield return part;
        }
    }

    private static bool TryGetAdditionalField(IDictionary<string, string> fields, string key, out string value)
    {
        if (fields.TryGetValue(key, out value!))
            return true;

        foreach (var pair in fields)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }
}

/// <summary>
///     自然数字排序比较器（Track 2 &lt; Track 10，Disc 2 &lt; Disc 10）。
/// </summary>
public sealed class NaturalStringComparer : IComparer<string?>
{
    public static NaturalStringComparer OrdinalIgnoreCase { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
            return 0;
        if (x is null)
            return -1;
        if (y is null)
            return 1;

        int ix = 0, iy = 0;
        while (ix < x.Length && iy < y.Length)
        {
            var cx = x[ix];
            var cy = y[iy];

            if (char.IsDigit(cx) && char.IsDigit(cy))
            {
                var startX = ix;
                while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                var startY = iy;
                while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                var spanX = x.AsSpan(startX, ix - startX).TrimStart('0');
                var spanY = y.AsSpan(startY, iy - startY).TrimStart('0');

                if (spanX.Length != spanY.Length)
                    return spanX.Length.CompareTo(spanY.Length);

                var numCmp = spanX.CompareTo(spanY, StringComparison.Ordinal);
                if (numCmp != 0)
                    return numCmp;

                // 数值相等时，前导零较少者靠前
                var rawLenCmp = (ix - startX).CompareTo(iy - startY);
                if (rawLenCmp != 0)
                    return rawLenCmp;
            }
            else
            {
                var ux = char.ToUpperInvariant(cx);
                var uy = char.ToUpperInvariant(cy);
                if (ux != uy)
                    return ux.CompareTo(uy);
                ix++;
                iy++;
            }
        }

        return x.Length.CompareTo(y.Length);
    }
}
