using System.Text.Json;
using System.Text.Json.Serialization;

// 酷狗听歌等级与云端累计听歌时长模型（/v2/get_grade_info）。

namespace KuGou.Net.Abstractions.Models;

/// <summary>
///     听歌等级信息（/v2/get_grade_info 查询模式返回的 data 节点）。
/// </summary>
public record GradeInfoModel : KgBaseModel
{
    /// <summary>服务端累计听歌秒数。</summary>
    [property: JsonPropertyName("d_sec")]
    public long? TotalListenSeconds { get; set; }

    /// <summary>本次查询会话时长（秒）。</summary>
    [property: JsonPropertyName("duration")]
    public long? DurationSeconds { get; set; }

    /// <summary>当前听歌等级。</summary>
    [property: JsonPropertyName("p_grade")]
    public int? Grade { get; set; }

    /// <summary>当前等级积分。</summary>
    [property: JsonPropertyName("p_current_point")]
    public long? CurrentPoint { get; set; }

    /// <summary>当前等级所需积分。</summary>
    [property: JsonPropertyName("p_grade_point")]
    public long? GradePoint { get; set; }

    /// <summary>下一等级。</summary>
    [property: JsonPropertyName("p_next_grade")]
    public int? NextGrade { get; set; }

    /// <summary>下一等级所需积分。</summary>
    [property: JsonPropertyName("p_next_grade_point")]
    public long? NextGradePoint { get; set; }

    /// <summary>服务端时间文本。</summary>
    [property: JsonPropertyName("servertime")]
    public string? ServerTime { get; set; }

    [JsonIgnore]
    public bool IsSuccess => Status is 1 && (!ErrorCode.HasValue || ErrorCode.Value == 0);
}

/// <summary>
///     听歌等级时长上报结果。
/// </summary>
public readonly record struct GradeProgressReportResult(
    bool Accepted,
    int? Status,
    int? ErrorCode,
    JsonElement? Raw = null);
