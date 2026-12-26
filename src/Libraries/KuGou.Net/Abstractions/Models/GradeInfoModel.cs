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

    /// <summary>
    ///     服务端返回的累计听歌时长（酷狗 /v2/get_grade_info 中该字段单位为分钟，而非秒）。
    ///     展示或计算累计秒数请优先使用 <see cref="EffectiveListenSeconds" />。
    /// </summary>
    [property: JsonPropertyName("duration")]
    public long? DurationSeconds { get; set; }

    /// <summary>
    ///     归一化后的云端累计听歌秒数：优先取 <see cref="TotalListenSeconds" />（d_sec，秒），
    ///     缺失时回退到 <see cref="DurationSeconds" />（服务端 duration 字段，分钟 × 60）。
    /// </summary>
    [JsonIgnore]
    public long? EffectiveListenSeconds =>
        TotalListenSeconds is >= 0
            ? TotalListenSeconds
            : DurationSeconds is >= 0
                ? DurationSeconds * 60L
                : null;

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
    JsonElement? Raw = null,
    long? ServerTotalSeconds = null,
    long? ServerDurationMinutes = null,
    int? ServerGrade = null,
    long? ServerCurrentPoint = null)
{
    /// <summary>服务端本次响应携带的归一化累计秒数（优先 d_sec，缺失时回退 duration × 60）。</summary>
    public long? ServerEffectiveSeconds =>
        ServerTotalSeconds is >= 0
            ? ServerTotalSeconds
            : ServerDurationMinutes is >= 0
                ? ServerDurationMinutes * 60L
                : null;
}

/// <summary>
///     CSCC 真实播放事件上报结果（d.kugou.com /v3/qrydid -> /v2/gen -> /v2/post）。
/// </summary>
public readonly record struct CsccListenReportResult(
    bool Accepted,
    string Stage,
    int? Status,
    int? ErrorCode,
    string? Message = null,
    JsonElement? Raw = null);

/// <summary>
///     概念版云端听歌历史上传/删除结果（/playhistory/youth/v1/upload_songs）。
/// </summary>
public sealed record YouthPlayHistoryUploadResult(
    bool Accepted,
    string? NextCursor,
    IReadOnlyList<long> UploadedMixSongIds,
    IReadOnlyList<long> FailedMixSongIds,
    string? ErrorMessage = null,
    JsonElement? Raw = null);
