using System.Text.RegularExpressions;
using ZLinq;

namespace KaMusic.Core.Lyrics.Parsers;

internal sealed class QrcLyricParser : ILyricParser
{
    private static readonly Regex LineRegex = new(@"^\[(\d+),(\d+)\](.*)$");
    private static readonly Regex WordRegex = new(@"(.*?)\((\d+),(\d+)\)");

    public string Extension => ".qrc";

    public List<ParsedLyricLine> Parse(string content)
    {
        var result = new List<ParsedLyricLine>();
        var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var match = LineRegex.Match(line);
            if (!match.Success)
                continue;

            var lyricLine = new ParsedLyricLine
            {
                StartTime = long.Parse(match.Groups[1].Value),
                Duration = long.Parse(match.Groups[2].Value),
                Translation = "",
                IsKrcWordLevel = true
            };

            var contentPart = match.Groups[3].Value;
            foreach (Match wordMatch in WordRegex.Matches(contentPart))
            {
                var text = wordMatch.Groups[1].Value;
                if (string.IsNullOrEmpty(text))
                    continue;

                var startTime = double.Parse(wordMatch.Groups[2].Value);
                var duration = double.Parse(wordMatch.Groups[3].Value);

                lyricLine.Words.Add(new ParsedLyricWord
                {
                    Text = text,
                    StartTime = startTime,
                    Duration = duration
                });
            }

            lyricLine.Content = string.Concat(lyricLine.Words.AsValueEnumerable().Select(static x => x.Text).ToList());
            if (!string.IsNullOrWhiteSpace(lyricLine.Content))
                result.Add(lyricLine);
        }

        result.Sort(static (left, right) => left.StartTime.CompareTo(right.StartTime));
        return result;
    }
}
