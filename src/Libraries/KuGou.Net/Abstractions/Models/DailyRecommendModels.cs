using System.Text.Json.Serialization;

namespace KuGou.Net.Abstractions.Models;

/// <summary>
///     每日推荐响应数据 (对应 data 节点)
/// </summary>
public record DailyRecommendResponse : KgBaseModel
{
    /// <summary>
    ///     推荐日期 (例如: "20260131")
    /// </summary>
    [property: JsonPropertyName("creation_date")]
    public string Date { get; set; } = "";

    /// <summary>
    ///     每日推荐封面图 
    /// </summary>
    [property: JsonPropertyName("cover_img_url")]
    public string CoverUrl { get; set; } = "";

    /// <summary>
    ///     副标题
    /// </summary>
    [property: JsonPropertyName("sub_title")]
    public string SubTitle { get; set; } = "";

    /// <summary>
    ///     歌曲列表
    /// </summary>
    [property: JsonPropertyName("song_list")]
    public List<DailyRecommendSong> Songs { get; set; } = new();
}

/// <summary>
///     每日推荐单曲信息
/// </summary>
public record DailyRecommendSong : KgBaseModel
{
    /// <summary>
    ///     歌曲名称
    /// </summary>
    [property: JsonPropertyName("songname")]
    public string Name { get; set; } = "";

    /// <summary>
    ///     歌手名称 
    /// </summary>
    [property: JsonPropertyName("author_name")]
    public string SingerName { get; set; } = "";

    /// <summary>
    ///     文件 Hash (标准音质/128k)
    /// </summary>
    [property: JsonPropertyName("hash")]
    public string Hash { get; set; } = "";

    /// <summary>
    ///     时长 (秒)
    /// </summary>
    [property: JsonPropertyName("time_length")]
    public int Duration { get; set; }

    /// <summary>
    ///     专辑 ID
    /// </summary>
    [property: JsonPropertyName("album_id")]
    public string AlbumId { get; set; } = "";

    /// <summary>
    ///     专辑名称
    /// </summary>
    [property: JsonPropertyName("album_name")]
    public string AlbumName { get; set; } = "";

    /// <summary>
    ///     歌曲 ID (AudioID)
    /// </summary>
    [property: JsonPropertyName("songid")]
    public long AudioId { get; set; }

    /// <summary>
    ///     混合 ID 
    /// </summary>
    [property: JsonPropertyName("mixsongid")]
    public int MixSongId { get; set; } 

    /// <summary>
    ///     封面
    /// </summary>
    [property: JsonPropertyName("sizable_cover")]
    public string? SizableCover
    {
       get;
    set => field = value?.Replace("{size}", "400");
    }

    /// <summary>
    ///     推荐理由/文案 (例如: "人气歌曲推荐")
    /// </summary>
    [property: JsonPropertyName("rec_copy_write")]
    public string RecommendReason { get; set; } = "";

    /// <summary>
    ///     子推荐语 (例如: "昨日收听破万")
    /// </summary>
    [property: JsonPropertyName("rec_sub_copy_write")]
    public string RecommendSubReason { get; set; } = "";

    /// <summary>
    ///     320K 音质对应的 Hash。
    /// </summary>
    [property: JsonPropertyName("hash_320")]
    public string Hash320 { get; set; } = "";

    /// <summary>
    ///     320K 音质文件大小。
    /// </summary>
    [property: JsonPropertyName("filesize_320")]
    public long FileSize320 { get; set; }

    /// <summary>
    ///     FLAC 无损音质对应的 Hash。
    /// </summary>
    [property: JsonPropertyName("hash_flac")]
    public string HashFlac { get; set; } = "";

    /// <summary>
    ///     FLAC 无损音质文件大小。
    /// </summary>
    [property: JsonPropertyName("filesize_flac")]
    public long FileSizeFlac { get; set; }

    /// <summary>
    ///     Hi-Res 音质对应的 Hash。
    /// </summary>
    [property: JsonPropertyName("hash_192")]
    public string HashHiRes { get; set; } = "";

    /// <summary>
    ///     权限位 (0=免费, 8=免费/会员混杂, 10=VIP, 1=付费)
    /// </summary>
    [property: JsonPropertyName("privilege")]
    public int Privilege { get; set; }

    /// <summary>
    ///     是否原唱 (1=是, 0=否)
    /// </summary>
    [property: JsonPropertyName("is_original")]
    public int IsOriginal { get; set; }

    /// <summary>
    ///     歌手列表 (复用已有的 SingerLite)
    /// </summary>
    [property: JsonPropertyName("singerinfo")]
    public List<SingerLite> Singers { get; set; } = new();

    /// <summary>
    ///     自定义推荐源平台标识（如 ytmusic / netease，酷狗原生接口为空）。
    /// </summary>
    [property: JsonPropertyName("source_platform")]
    public string SourcePlatform { get; set; } = "";

    /// <summary>
    ///     自定义推荐源细分频道名（如 歌曲合辑 / 网易云每日推荐）。
    /// </summary>
    [property: JsonPropertyName("source_feed")]
    public string SourceFeed { get; set; } = "";

    /// <summary>
    ///     自定义推荐源原始曲目 ID。
    /// </summary>
    [property: JsonPropertyName("source_id")]
    public string SourceId { get; set; } = "";

    /// <summary>
    ///     获取可用封面 URL
    /// </summary>
    public string GetCoverUrl(int size = 400)
    {
        if (string.IsNullOrEmpty(SizableCover)) return "";
        return SizableCover.Replace("{size}", size.ToString());
    }
}
