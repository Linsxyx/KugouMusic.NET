using KuGou.Net.Adapters.Lyrics;

namespace KaMusic.Core.Lyrics.Parsers;

internal sealed class KrcLyricParser : ILyricParser
{
    public string Extension => ".krc";

    public List<ParsedLyricLine> Parse(string content)
    {
        var result = new List<ParsedLyricLine>();
        var krc = KrcParser.Parse(content);

        foreach (var line in krc.Lines)
        {
            var lyricLine = new ParsedLyricLine
            {
                Content = line.Content,
                Translation = line.Translation,
                Romanization = line.Romanization,
                StartTime = line.StartTime,
                Duration = line.Duration
            };

            MapWords(lyricLine, line.Words);
            result.Add(lyricLine);
        }

        result.Sort(static (left, right) => left.StartTime.CompareTo(right.StartTime));
        return result;
    }

    private static void MapWords(ParsedLyricLine line, IReadOnlyList<KrcWord> words)
    {
        if (words.Count == 0)
            return;

        line.IsKrcWordLevel = true;
        foreach (var word in words)
        {
            line.Words.Add(new ParsedLyricWord
            {
                Text = word.Text,
                StartTime = word.StartTime,
                Duration = word.Duration
            });
        }

        MapTranslationWords(line);
    }

    private static void MapTranslationWords(ParsedLyricLine line)
    {
        if (string.IsNullOrWhiteSpace(line.Translation) || line.Duration <= 0)
            return;

        var chars = line.Translation.ToCharArray();
        if (chars.Length == 0)
            return;

        line.HasWordLevelTranslation = true;

        var perCharDuration = Math.Max(40, line.Duration / chars.Length);
        for (var i = 0; i < chars.Length; i++)
        {
            var startTime = line.StartTime + i * perCharDuration;
            if (startTime > line.StartTime + line.Duration)
                startTime = line.StartTime + line.Duration;

            line.TranslationWords.Add(new ParsedLyricWord
            {
                Text = chars[i].ToString(),
                StartTime = startTime,
                Duration = perCharDuration
            });
        }
    }
}
