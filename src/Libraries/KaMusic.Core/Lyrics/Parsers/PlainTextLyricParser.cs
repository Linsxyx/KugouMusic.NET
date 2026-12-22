namespace KaMusic.Core.Lyrics.Parsers;

internal sealed class PlainTextLyricParser : ILyricParser
{
    private const int PlainLineDurationMs = 5000;

    public string Extension => ".txt";

    public List<ParsedLyricLine> Parse(string content)
    {
        var result = new List<ParsedLyricLine>();
        var plainLines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        var index = 0;
        foreach (var rawLine in plainLines)
        {
            var text = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(text))
                continue;

            result.Add(new ParsedLyricLine
            {
                Content = text,
                StartTime = index * PlainLineDurationMs,
                Duration = PlainLineDurationMs,
                Translation = ""
            });

            index++;
        }

        return result;
    }
}
