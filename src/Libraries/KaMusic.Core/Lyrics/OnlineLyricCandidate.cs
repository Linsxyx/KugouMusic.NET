using System.Text.Json.Serialization;

namespace KaMusic.Core.Lyrics;

/// <summary>
///     在线歌词搜索返回的候选版本信息，同时用于持久化用户手动选择的歌词版本。
/// </summary>
public sealed record OnlineLyricCandidate
{
    public required string Id { get; init; }
    public required string AccessKey { get; init; }
    public string RequestFormat { get; init; } = "krc";
    public string Song { get; init; } = string.Empty;
    public string Singer { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public string Creator { get; init; } = string.Empty;
    public string ProductFrom { get; init; } = string.Empty;
    public int Score { get; init; }
    public int ContentType { get; init; }
    public string Language { get; init; } = string.Empty;
    public bool HasTranslation { get; init; }
    public bool HasRomanization { get; init; }

    [JsonIgnore]
    public string FormatLabel => ContentType switch
    {
        1 => "LRC",
        2 => "纯文本",
        _ => string.Equals(RequestFormat, "lrc", StringComparison.OrdinalIgnoreCase) ? "LRC" : "逐字 KRC"
    };

    [JsonIgnore]
    public string SourceLabel => ProductFrom switch
    {
        "" => string.Empty,
        var value when string.Equals(value, "ugc", StringComparison.OrdinalIgnoreCase) => "用户贡献",
        var value => value
    };

    [JsonIgnore]
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Id) && !string.IsNullOrWhiteSpace(AccessKey);

    [JsonIgnore]
    public double DurationSeconds => DurationMs > 0 ? DurationMs / 1000.0 : 0;
}

[JsonSerializable(typeof(OnlineLyricCandidate))]
internal sealed partial class LyricSelectionJsonContext : JsonSerializerContext;
