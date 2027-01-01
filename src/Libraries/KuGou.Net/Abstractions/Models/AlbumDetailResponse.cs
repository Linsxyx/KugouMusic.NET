using System.Text.Json.Serialization;

namespace KuGou.Net.Abstractions.Models;

/// <summary>
///     专辑基础详情（对应 /kmr/v2/albums）。
/// </summary>
public record AlbumDetailInfo : KgBaseModel
{
    /// <summary>
    ///     专辑 ID。
    /// </summary>
    [property: JsonPropertyName("album_id")]
    public long AlbumId { get; set; }

    /// <summary>
    ///     专辑名称。
    /// </summary>
    [property: JsonPropertyName("album_name")]
    public string AlbumName { get; set; } = string.Empty;

    /// <summary>
    ///     专辑艺人名称。
    /// </summary>
    [property: JsonPropertyName("author_name")]
    public string AuthorName { get; set; } = string.Empty;

    /// <summary>
    ///     发行日期。
    /// </summary>
    [property: JsonPropertyName("publish_date")]
    public string PublishDate { get; set; } = string.Empty;

    /// <summary>
    ///     可变尺寸封面模板地址。
    /// </summary>
    [property: JsonPropertyName("sizable_cover")]
    public string? SizableCover { get; set; }

    /// <summary>
    ///     专辑简介。
    /// </summary>
    [property: JsonPropertyName("intro")]
    public string Intro { get; set; } = string.Empty;

    /// <summary>
    ///     语种。
    /// </summary>
    [property: JsonPropertyName("language")]
    public string Language { get; set; } = string.Empty;

    /// <summary>
    ///     专辑类型。
    /// </summary>
    [property: JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>
    ///     专辑作者列表。
    /// </summary>
    [property: JsonPropertyName("authors")]
    public List<AlbumSongAuthor> Authors { get; set; } = new();

    /// <summary>
    ///     已替换尺寸占位符的封面地址。
    /// </summary>
    [JsonIgnore]
    public string Cover => string.IsNullOrWhiteSpace(SizableCover)
        ? string.Empty
        : SizableCover.Replace("{size}", "400");

    /// <summary>
    ///     主艺人 ID（用于专辑收藏等接口）。
    /// </summary>
    [JsonIgnore]
    public long PrimaryAuthorId => Authors.FirstOrDefault(a => a.AuthorId > 0)?.AuthorId ?? 0;

    /// <summary>
    ///     规范化后的专辑艺人展示文本。
    /// </summary>
    [JsonIgnore]
    public string DisplayArtist
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(AuthorName))
                return AuthorName.Trim();

            var names = Authors
                .Select(a => a.AuthorName?.Trim())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToArray();
            return names.Length > 0 ? string.Join("、", names) : string.Empty;
        }
    }

    /// <summary>
    ///     规范化后的发行日期（仅保留日期部分，过滤无效占位日期）。
    /// </summary>
    [JsonIgnore]
    public string NormalizedPublishDate
    {
        get
        {
            if (string.IsNullOrWhiteSpace(PublishDate))
                return string.Empty;

            var trimmed = PublishDate.Trim();
            var spaceIndex = trimmed.IndexOf(' ');
            var datePart = spaceIndex > 0 ? trimmed[..spaceIndex] : trimmed;
            return datePart.StartsWith("0000-", StringComparison.Ordinal) ? string.Empty : datePart;
        }
    }
}
