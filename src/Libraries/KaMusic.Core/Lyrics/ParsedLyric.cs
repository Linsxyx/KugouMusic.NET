using MemoryPack;

namespace KaMusic.Core.Lyrics;

public sealed record DownloadedOnlineLyric(string Content, string Extension);

/// <summary>
///     纯无 UI 歌词文档，供桌面端、移动端、CLI、Wayland/任务栏歌词统一消费。
/// </summary>
public sealed class ParsedLyricDocument
{
    public static ParsedLyricDocument Empty { get; } = new([]);

    public ParsedLyricDocument(IReadOnlyList<ParsedLyricLine> lines)
    {
        Lines = lines ?? [];
    }

    public IReadOnlyList<ParsedLyricLine> Lines { get; }

    public bool IsEmpty => Lines.Count == 0;
}

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class ParsedLyricLine
{
    [MemoryPackOrder(0)]
    public string Content { get; set; } = "";

    [MemoryPackOrder(1)]
    public string Translation { get; set; } = "";

    [MemoryPackOrder(2)]
    public string Romanization { get; set; } = "";

    [MemoryPackOrder(3)]
    public double StartTime { get; set; }

    [MemoryPackOrder(4)]
    public double Duration { get; set; }

    [MemoryPackOrder(5)]
    public bool HasWordLevelTranslation { get; set; }

    [MemoryPackOrder(6)]
    public bool IsKrcWordLevel { get; set; }

    [MemoryPackOrder(7)]
    public List<ParsedLyricWord> Words { get; set; } = new();

    [MemoryPackOrder(8)]
    public List<ParsedLyricWord> TranslationWords { get; set; } = new();
}

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class ParsedLyricWord
{
    [MemoryPackOrder(0)]
    public string Text { get; set; } = "";

    [MemoryPackOrder(1)]
    public double StartTime { get; set; }

    [MemoryPackOrder(2)]
    public double Duration { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
internal sealed partial class ParsedLyricCachePayload
{
    [MemoryPackOrder(0)]
    public int SchemaVersion { get; set; }

    [MemoryPackOrder(1)]
    public string Identity { get; set; } = "";

    [MemoryPackOrder(2)]
    public List<ParsedLyricLine> Lines { get; set; } = new();
}
