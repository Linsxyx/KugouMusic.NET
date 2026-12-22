namespace KaMusic.Core.Lyrics.Parsers;

public interface ILyricParser
{
    string Extension { get; }

    List<ParsedLyricLine> Parse(string content);
}
