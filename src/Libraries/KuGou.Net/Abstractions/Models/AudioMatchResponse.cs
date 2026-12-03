using System.Text.Json;
using System.Text.Json.Serialization;
using KuGou.Net.util;

namespace KuGou.Net.Abstractions.Models;

/// <summary>
///     听歌识曲响应。
/// </summary>
public record AudioMatchResponse : KgBaseModel
{
    [property: JsonPropertyName("server_time")] public int? ServerTime { get; set; }

    [property: JsonPropertyName("pcm_second")] public string PcmSecond { get; set; } = string.Empty;

    [property: JsonPropertyName("process")] public JsonElement? Process { get; set; }

    [property: JsonPropertyName("data")]
    [property: JsonConverter(typeof(AudioMatchItemListJsonConverter))]
    public List<AudioMatchItem> Data { get; set; } = [];
}

/// <summary>
///     单条识曲结果。
/// </summary>
public record AudioMatchItem
{
    [property: JsonPropertyName("songid")] public long SongId { get; set; }

    [property: JsonPropertyName("mixsongid")] public long MixSongId { get; set; }

    [property: JsonPropertyName("audio_id")] public long AudioId { get; set; }

    [property: JsonPropertyName("album_id")] public string AlbumId { get; set; } = string.Empty;

    [property: JsonPropertyName("scid")] public string ScId { get; set; } = string.Empty;

    [property: JsonPropertyName("similar_scid")] public long? SimilarScId { get; set; }

    [property: JsonPropertyName("songname")] public string SongName { get; set; } = string.Empty;

    [property: JsonPropertyName("songNameSuffix")] public string SongNameSuffix { get; set; } = string.Empty;

    [property: JsonPropertyName("singername")] public string SingerName { get; set; } = string.Empty;

    [property: JsonPropertyName("remark")] public string Remark { get; set; } = string.Empty;

    [property: JsonPropertyName("str_song_type")] public string SongTypeText { get; set; } = string.Empty;

    [property: JsonPropertyName("source")] public string Source { get; set; } = string.Empty;

    [property: JsonPropertyName("union_cover")]
    public string UnionCover
    {
        get;
        set => field = value.Replace("{size}", "400");
    } = string.Empty;

    [property: JsonPropertyName("hash_128")] public string Hash128 { get; set; } = string.Empty;

    [property: JsonPropertyName("hash_320")] public string Hash320 { get; set; } = string.Empty;

    [property: JsonPropertyName("hash_flac")] public string HashFlac { get; set; } = string.Empty;

    [property: JsonPropertyName("dist")] public double? Distance { get; set; }

    [property: JsonPropertyName("dist_nomelody")] public double? DistanceNoMelody { get; set; }

    // 服务端对候选结果的偏移/时长字段类型不稳定，可能返回小数（如 12.48），统一按 double 解析避免 FormatInt32 异常。
    [property: JsonPropertyName("timeoffset")] public double? TimeOffset { get; set; }

    [property: JsonPropertyName("timelength_128")] public double? TimeLength128 { get; set; }

    [property: JsonPropertyName("timelength_320")] public double? TimeLength320 { get; set; }

    [property: JsonPropertyName("timelength_flac")] public double? TimeLengthFlac { get; set; }

    [property: JsonPropertyName("privilege")] public int? Privilege { get; set; }

    [property: JsonPropertyName("is_play_free")] public int? IsPlayFree { get; set; }

    [property: JsonPropertyName("is_original")] public string IsOriginal { get; set; } = string.Empty;

    [property: JsonPropertyName("lyric_id")] public long? LyricId { get; set; }

    [property: JsonPropertyName("authors")]
    [property: JsonConverter(typeof(AudioMatchAuthorListJsonConverter))]
    public List<AudioMatchAuthor> Authors { get; set; } = [];

    [property: JsonPropertyName("album")]
    [property: JsonConverter(typeof(AudioMatchAlbumListJsonConverter))]
    public List<AudioMatchAlbum> Album { get; set; } = [];

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extras { get; set; }
}

public record AudioMatchAuthor
{
    [property: JsonPropertyName("author_id")] public long AuthorId { get; set; }

    [property: JsonPropertyName("author_name")] public string AuthorName { get; set; } = string.Empty;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extras { get; set; }
}

public record AudioMatchAlbum
{
    [property: JsonPropertyName("albumid")] public string AlbumId { get; set; } = string.Empty;

    [property: JsonPropertyName("albumname")] public string AlbumName { get; set; } = string.Empty;

    [property: JsonPropertyName("publish_date")] public string PublishDate { get; set; } = string.Empty;

    [property: JsonPropertyName("img")] public string Image { get; set; } = string.Empty;

    [property: JsonPropertyName("scid")] public string ScId { get; set; } = string.Empty;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extras { get; set; }
}

/// <summary>
///     兼容 data 字段在未识别到歌曲时返回 "" / {} / null，或在命中时返回数组/单对象。
/// </summary>
public sealed class AudioMatchItemListJsonConverter : JsonConverter<List<AudioMatchItem>>
{
    public override List<AudioMatchItem> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
            case JsonTokenType.String:
                return [];
            case JsonTokenType.StartArray:
                return JsonSerializer.Deserialize(ref reader, AppJsonContext.Default.ListAudioMatchItem) ?? [];
            case JsonTokenType.StartObject:
            {
                using var document = JsonDocument.ParseValue(ref reader);
                var root = document.RootElement;
                if (!root.EnumerateObject().Any())
                    return [];

                var item = root.Deserialize(AppJsonContext.Default.AudioMatchItem);
                return item is null ? [] : [item];
            }
            default:
                throw new JsonException($"Unexpected token {reader.TokenType} when parsing audio match data list.");
        }
    }

    public override void Write(Utf8JsonWriter writer, List<AudioMatchItem> value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, AppJsonContext.Default.ListAudioMatchItem);
    }
}

/// <summary>
///     兼容 album 字段偶发返回 [] / {} / 单对象 三种形态。
/// </summary>
public sealed class AudioMatchAlbumListJsonConverter : JsonConverter<List<AudioMatchAlbum>>
{
    public override List<AudioMatchAlbum> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return [];
            case JsonTokenType.StartArray:
                return JsonSerializer.Deserialize(ref reader, AppJsonContext.Default.ListAudioMatchAlbum) ?? [];
            case JsonTokenType.StartObject:
            {
                using var document = JsonDocument.ParseValue(ref reader);
                var root = document.RootElement;
                if (!root.EnumerateObject().Any())
                    return [];

                var album = root.Deserialize(AppJsonContext.Default.AudioMatchAlbum);
                return album is null ? [] : [album];
            }
            default:
                throw new JsonException($"Unexpected token {reader.TokenType} when parsing audio match album list.");
        }
    }

    public override void Write(Utf8JsonWriter writer, List<AudioMatchAlbum> value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, AppJsonContext.Default.ListAudioMatchAlbum);
    }
}

/// <summary>
///     兼容 authors 的数组、单对象以及空字符串 / 空对象 / null，避免缺少作者信息导致整条识曲结果解析失败。
/// </summary>
public sealed class AudioMatchAuthorListJsonConverter : JsonConverter<List<AudioMatchAuthor>>
{
    public override bool HandleNull => true;

    public override List<AudioMatchAuthor> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return [];
            case JsonTokenType.String when reader.GetString() == string.Empty:
                return [];
            case JsonTokenType.StartArray:
                return JsonSerializer.Deserialize(ref reader, AppJsonContext.Default.ListAudioMatchAuthor) ?? [];
            case JsonTokenType.StartObject:
            {
                using var document = JsonDocument.ParseValue(ref reader);
                var root = document.RootElement;
                if (!root.EnumerateObject().Any())
                    return [];

                var author = root.Deserialize(AppJsonContext.Default.AudioMatchAuthor);
                return author is null ? [] : [author];
            }
            default:
                throw new JsonException($"Unexpected token {reader.TokenType} when parsing audio match author list.");
        }
    }

    public override void Write(Utf8JsonWriter writer, List<AudioMatchAuthor> value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, AppJsonContext.Default.ListAudioMatchAuthor);
    }
}
