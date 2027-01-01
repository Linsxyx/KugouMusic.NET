using System.Globalization;
using System.Text;

namespace KaMusic.Core.Library;

/// <summary>
///     零外部依赖、100% NativeAOT 兼容的中文拼音排序与 A–Z / # 分桶工具。
///     覆盖全部 CJK 统一表意文字（U+4E00..U+9FFF，简繁通用）、日文假名与拉丁变音符号，
///     并优先尊重音轨显式写入的 Sort* 标签。
/// </summary>
public static class PinyinSortHelper
{
    public readonly record struct SortInfo(string SortKey, string SortBucket, string PinyinSearch);

    private static readonly string[] EnglishArticles = ["the ", "a ", "an "];

    public static SortInfo Build(string? text, string? explicitSortTag = null, bool stripLeadingArticle = false)
    {
        var source = !string.IsNullOrWhiteSpace(explicitSortTag)
            ? explicitSortTag.Trim()
            : (text ?? string.Empty).Trim();

        if (source.Length == 0)
            return new SortInfo(string.Empty, "#", string.Empty);

        var normalizedForSort = stripLeadingArticle ? StripLeadingArticle(source) : source;
        if (normalizedForSort.Length == 0)
            normalizedForSort = source;

        var sortBuilder = new StringBuilder(normalizedForSort.Length * 2);
        var fullPinyinBuilder = new StringBuilder(source.Length * 2);
        var initialsBuilder = new StringBuilder(source.Length);
        var bucket = '#';

        AppendConverted(normalizedForSort, sortBuilder, null, null, ref bucket);

        // 拼音搜索字段基于原始文本（保留冠词与完整词形），便于用户输入全拼或首字母缩写（如 zjl -> 周杰伦）
        var dummyBucket = '#';
        AppendConverted(source, null, fullPinyinBuilder, initialsBuilder, ref dummyBucket);

        var sortKey = sortBuilder.ToString().Trim();
        var fullPinyin = fullPinyinBuilder.ToString().Trim();
        var initials = initialsBuilder.ToString().Trim();

        var search = string.Empty;
        if (fullPinyin.Length > 0 && initials.Length > 0 && !string.Equals(fullPinyin, initials, StringComparison.Ordinal))
            search = $"{fullPinyin} {initials}";
        else if (fullPinyin.Length > 0)
            search = fullPinyin;

        return new SortInfo(sortKey, bucket.ToString(), search);
    }

    public static string GetSortBucket(string? text, string? explicitSortTag = null, bool stripLeadingArticle = false)
    {
        return Build(text, explicitSortTag, stripLeadingArticle).SortBucket;
    }

    public static string? TryLookupCjkSyllable(char ch)
    {
        int cp = ch;
        if (cp < PinyinTableData.RangeStart || cp > PinyinTableData.RangeEnd)
            return null;

        var offset = (cp - PinyinTableData.RangeStart) * 2;
        var packed = PinyinTableData.PackedIndices;
        if (offset + 1 >= packed.Length)
            return null;

        var idx = (DecodeBase64Byte(packed[offset]) << 6) | DecodeBase64Byte(packed[offset + 1]);
        if ((uint)idx >= (uint)PinyinTableData.Syllables.Length)
            return null;

        var syllable = PinyinTableData.Syllables[idx];
        return syllable.Length == 0 ? null : syllable;
    }

    private static void AppendConverted(
        string text,
        StringBuilder? sortBuilder,
        StringBuilder? fullPinyinBuilder,
        StringBuilder? initialsBuilder,
        ref char bucket)
    {
        var decomposed = text.Normalize(NormalizationForm.FormKD);
        var inAsciiWord = false;

        foreach (var ch in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark)
                continue;

            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
            {
                var lower = char.ToLowerInvariant(ch);
                if (bucket == '#')
                    bucket = char.ToUpperInvariant(lower);

                sortBuilder?.Append(lower);
                fullPinyinBuilder?.Append(lower);
                if (!inAsciiWord)
                {
                    initialsBuilder?.Append(lower);
                    inAsciiWord = true;
                }

                continue;
            }

            if (ch is >= '0' and <= '9')
            {
                sortBuilder?.Append(ch);
                fullPinyinBuilder?.Append(ch);
                if (!inAsciiWord)
                {
                    initialsBuilder?.Append(ch);
                    inAsciiWord = true;
                }

                continue;
            }

            inAsciiWord = false;

            if (TryLookupCjkSyllable(ch) is { } syllable)
            {
                if (bucket == '#')
                    bucket = char.ToUpperInvariant(syllable[0]);

                sortBuilder?.Append(syllable);
                sortBuilder?.Append(' ');
                fullPinyinBuilder?.Append(syllable);
                initialsBuilder?.Append(syllable[0]);
                continue;
            }

            if (TryMapKanaRomaji(ch) is { } kana)
            {
                if (bucket == '#' && kana.Length > 0 && kana[0] is >= 'a' and <= 'z')
                    bucket = char.ToUpperInvariant(kana[0]);

                sortBuilder?.Append(kana);
                fullPinyinBuilder?.Append(kana);
                if (kana.Length > 0)
                    initialsBuilder?.Append(kana[0]);
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (sortBuilder is { Length: > 0 } && sortBuilder[^1] != ' ')
                    sortBuilder.Append(' ');
                if (fullPinyinBuilder is { Length: > 0 } && fullPinyinBuilder[^1] != ' ')
                    fullPinyinBuilder.Append(' ');
            }
            else if (char.IsLetterOrDigit(ch))
            {
                var lower = char.ToLowerInvariant(ch);
                sortBuilder?.Append(lower);
                fullPinyinBuilder?.Append(lower);
            }
        }
    }

    private static string StripLeadingArticle(string text)
    {
        foreach (var article in EnglishArticles)
        {
            if (text.Length > article.Length &&
                text.StartsWith(article, StringComparison.OrdinalIgnoreCase))
            {
                return text[article.Length..].TrimStart();
            }
        }

        return text;
    }

    private static int DecodeBase64Byte(byte b) => b switch
    {
        >= (byte)'A' and <= (byte)'Z' => b - 'A',
        >= (byte)'a' and <= (byte)'z' => b - 'a' + 26,
        >= (byte)'0' and <= (byte)'9' => b - '0' + 52,
        (byte)'+' => 62,
        (byte)'/' => 63,
        _ => 0
    };

    private static string? TryMapKanaRomaji(char ch)
    {
        // 将片假名统一折叠至平假名区间（U+30A1..U+30F6 -> U+3041..U+3096）
        if (ch is >= '\u30A1' and <= '\u30F6')
            ch = (char)(ch - 0x60);

        return ch switch
        {
            'あ' or 'ぁ' => "a",
            'い' or 'ぃ' => "i",
            'う' or 'ぅ' or 'ゔ' => "u",
            'え' or 'ぇ' => "e",
            'お' or 'ぉ' => "o",
            'か' => "ka", 'き' => "ki", 'く' => "ku", 'け' => "ke", 'こ' => "ko",
            'が' => "ga", 'ぎ' => "gi", 'ぐ' => "gu", 'げ' => "ge", 'ご' => "go",
            'さ' => "sa", 'し' => "shi", 'す' => "su", 'せ' => "se", 'そ' => "so",
            'ざ' => "za", 'じ' => "ji", 'ず' => "zu", 'ぜ' => "ze", 'ぞ' => "zo",
            'た' => "ta", 'ち' => "chi", 'つ' or 'っ' => "tsu", 'て' => "te", 'と' => "to",
            'だ' => "da", 'ぢ' => "ji", 'づ' => "zu", 'で' => "de", 'ど' => "do",
            'な' => "na", 'に' => "ni", 'ぬ' => "nu", 'ね' => "ne", 'の' => "no",
            'は' => "ha", 'ひ' => "hi", 'ふ' => "fu", 'へ' => "he", 'ほ' => "ho",
            'ば' => "ba", 'び' => "bi", 'ぶ' => "bu", 'べ' => "be", 'ぼ' => "bo",
            'ぱ' => "pa", 'ぴ' => "pi", 'ぷ' => "pu", 'ぺ' => "pe", 'ぽ' => "po",
            'ま' => "ma", 'み' => "mi", 'む' => "mu", 'め' => "me", 'も' => "mo",
            'や' or 'ゃ' => "ya", 'ゆ' or 'ゅ' => "yu", 'よ' or 'ょ' => "yo",
            'ら' => "ra", 'り' => "ri", 'る' => "ru", 'れ' => "re", 'ろ' => "ro",
            'わ' or 'ゎ' => "wa", 'ゐ' => "wi", 'ゑ' => "we", 'を' => "wo", 'ん' => "n",
            _ => null
        };
    }
}
