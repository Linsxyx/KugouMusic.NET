using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

// 酷狗云端播放历史分页模型与容错解析器（兼容 /playhistory/youth/v1/get_songs 与旧版 /playhistory/v1/get_songs）。

namespace KuGou.Net.Abstractions.Models;

/// <summary>
///     云端播放历史分页响应（data 节点）。
/// </summary>
public record CloudPlayHistoryResponse : KgBaseModel
{
    /// <summary>下一页游标。</summary>
    [property: JsonPropertyName("bp")]
    public string? Cursor { get; set; }

    /// <summary>服务端指示是否还有更多页。</summary>
    [property: JsonPropertyName("has_more")]
    public int? HasMoreFlag { get; set; }

    /// <summary>曲目列表。</summary>
    [property: JsonPropertyName("songs")]
    public List<CloudPlayHistoryItem>? Songs { get; set; }

    /// <summary>兼容 list 字段。</summary>
    [property: JsonPropertyName("list")]
    public List<CloudPlayHistoryItem>? List { get; set; }

    [JsonIgnore]
    public IReadOnlyList<CloudPlayHistoryItem> Items => Songs is { Count: > 0 } ? Songs : List ?? [];

    [JsonIgnore]
    public bool HasMore =>
        HasMoreFlag.HasValue
            ? HasMoreFlag.Value != 0 && !string.IsNullOrWhiteSpace(Cursor)
            : Items.Count > 0 && !string.IsNullOrWhiteSpace(Cursor);
}

/// <summary>
///     单条云端播放历史记录。
/// </summary>
public record CloudPlayHistoryItem : KgBaseModel
{
    /// <summary>歌曲 MixSongId。</summary>
    [property: JsonPropertyName("mxid")]
    public long MixSongId { get; set; }

    /// <summary>最近一次播放时间（Unix 秒）。</summary>
    [property: JsonPropertyName("ot")]
    public long PlayedAtUnixSeconds { get; set; }

    /// <summary>云端记录的播放次数。</summary>
    [property: JsonPropertyName("pc")]
    public int PlayCount { get; set; }

    /// <summary>操作类型：1=新增/播放记录（默认），0=墓碑（已删除）。</summary>
    [property: JsonPropertyName("op")]
    public int Operation { get; set; } = 1;

    /// <summary>记录标识。</summary>
    [property: JsonPropertyName("history_id")]
    public string? HistoryId { get; set; }

    /// <summary>解析后的歌曲基础信息。</summary>
    [property: JsonPropertyName("info")]
    public CloudPlayHistorySongInfo? Info { get; set; }

    [JsonIgnore]
    public bool IsTombstone => Operation == 0;
}

/// <summary>
///     云端播放历史中的歌曲信息（兼容数字/字符串混用字段，避免反序列化异常）。
/// </summary>
public record CloudPlayHistorySongInfo
{
    public string Name { get; set; } = "";
    public string SingerText { get; set; } = "";
    public List<SingerLite> Singers { get; set; } = [];
    public string Hash { get; set; } = "";
    public string AlbumId { get; set; } = "";
    public string AlbumName { get; set; } = "";
    public string? Cover { get; set; }
    public long DurationMs { get; set; }
    public long MixSongId { get; set; }
    public long AudioId { get; set; }
    public long FileId { get; set; }
}

/// <summary>
///     批量上传/删除云端播放历史时的单首曲目条目（ot 为秒级 Unix 时间戳；op: 1=新增，0=删除墓碑）。
/// </summary>
public readonly record struct PlayHistoryUploadEntry(
    long MixSongId,
    long PlayedAtUnixSeconds,
    int PlayCount = 1,
    int Operation = 1);

/// <summary>
///     针对 /playhistory/youth/v1/get_songs 与 /playhistory/v1/get_songs 的容错 JSON 解析器：
///     酷狗该接口中 album_id / bp / mxid / has_more / op 等字段经常在 Number 与 String 之间混用。
/// </summary>
public static class CloudPlayHistoryParser
{
    public static CloudPlayHistoryResponse Parse(JsonElement root)
    {
        var response = new CloudPlayHistoryResponse
        {
            Status = ReadNullableInt(root, "status"),
            ErrorCode = ReadNullableInt(root, "error_code") ?? ReadNullableInt(root, "err_code") ?? ReadNullableInt(root, "errcode")
        };

        var data = root;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("data", out var dataProp) &&
            dataProp.ValueKind == JsonValueKind.Object)
        {
            data = dataProp;
        }

        if (data.ValueKind != JsonValueKind.Object)
            return response;

        response.Cursor = ReadString(data, "bp");
        response.HasMoreFlag = ReadHasMoreFlag(data, "has_more");

        JsonElement listElement = default;
        if (data.TryGetProperty("songs", out var songsProp) && songsProp.ValueKind == JsonValueKind.Array)
            listElement = songsProp;
        else if (data.TryGetProperty("list", out var listProp) && listProp.ValueKind == JsonValueKind.Array)
            listElement = listProp;

        var items = new List<CloudPlayHistoryItem>();
        if (listElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in listElement.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    continue;

                var item = ParseItem(elem);
                if (item.MixSongId > 0 || item.Info is not null)
                    items.Add(item);
            }
        }

        response.Songs = items;
        return response;
    }

    private static CloudPlayHistoryItem ParseItem(JsonElement record)
    {
        var operation = ReadNullableInt(record, "op") ?? 1;
        var hasInfo = record.TryGetProperty("info", out var infoProp) && infoProp.ValueKind == JsonValueKind.Object;
        var infoElement = hasInfo ? infoProp : record;

        var info = operation == 0 && !hasInfo ? null : ParseSongInfo(infoElement);
        var mxid = ReadInt64(record, "mxid", "mixsongid", "album_audio_id");
        if (mxid <= 0 && info is not null)
            mxid = info.MixSongId;
        else if (mxid > 0 && info is not null && info.MixSongId <= 0)
            info.MixSongId = mxid;

        var playedAt = ReadInt64(record, "ot", "play_time", "played_time", "last_play_time", "listen_time", "time");
        var playCount = (int)Math.Clamp(ReadInt64(record, "pc", "play_count", "playcount", "count"), 0, int.MaxValue);
        var historyId = ReadString(record, "history_id", "id", "play_id", "pid");

        return new CloudPlayHistoryItem
        {
            MixSongId = mxid,
            PlayedAtUnixSeconds = playedAt,
            PlayCount = playCount,
            Operation = operation,
            HistoryId = historyId,
            Info = info
        };
    }

    private static CloudPlayHistorySongInfo ParseSongInfo(JsonElement info)
    {
        var audioInfo = GetObject(info, "audio_info");
        var albumInfo = GetObject(info, "albuminfo") ?? GetObject(info, "album_info");
        var transParam = GetObject(info, "trans_param");

        var singers = ParseSingers(info);
        if (singers.Count == 0 && audioInfo.HasValue)
            singers = ParseSingers(audioInfo.Value);

        var rawName = ReadString(info, "songname", "name", "filename", "audio_name", "ori_audio_name")
                      ?? (audioInfo.HasValue ? ReadString(audioInfo.Value, "songname", "name", "filename") : null)
                      ?? "";

        var singerText = singers.Count > 0
            ? string.Join("、", singers.Select(static s => s.Name).Where(static n => !string.IsNullOrWhiteSpace(n)))
            : ReadString(info, "author_name", "singername", "singer")
              ?? (audioInfo.HasValue ? ReadString(audioInfo.Value, "author_name", "singername") : null)
              ?? "";

        var dashIndex = rawName.IndexOf(" - ", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(singerText) && dashIndex > 0)
            singerText = rawName[..dashIndex].Trim();

        var songName = StripSingerPrefix(rawName, singers, singerText);
        if (singers.Count == 0 && !string.IsNullOrWhiteSpace(singerText))
            singers.Add(new SingerLite { Id = 0, Name = singerText });

        var hash = ReadString(info, "hash")
                   ?? (audioInfo.HasValue ? ReadString(audioInfo.Value, "hash_128", "hash") : null)
                   ?? "";

        var albumId = ReadString(info, "album_id")
                      ?? (albumInfo.HasValue ? ReadString(albumInfo.Value, "id", "album_id") : null)
                      ?? "";

        var albumName = (albumInfo.HasValue ? ReadString(albumInfo.Value, "name", "album_name") : null)
                        ?? ReadString(info, "album_name", "remark")
                        ?? "";

        var rawCover = ReadString(info, "cover", "pic", "img", "album_sizable_cover")
                       ?? (transParam.HasValue ? ReadString(transParam.Value, "union_cover") : null)
                       ?? (albumInfo.HasValue ? ReadString(albumInfo.Value, "cover", "sizable_cover") : null)
                       ?? (audioInfo.HasValue ? ReadString(audioInfo.Value, "img") : null);
        var cover = NormalizeCoverUrl(rawCover);

        var durationMs = ReadDurationMs(info, audioInfo);
        var mixSongId = ReadInt64(info, "mixsongid", "MixSongID", "album_audio_id", "mxid");
        var audioId = ReadInt64(info, "audio_id", "audioid");
        var fileId = ReadInt64(info, "fileid", "file_id");

        return new CloudPlayHistorySongInfo
        {
            Name = string.IsNullOrWhiteSpace(songName) ? "未知歌曲" : songName,
            SingerText = string.IsNullOrWhiteSpace(singerText) ? "未知歌手" : singerText,
            Singers = singers,
            Hash = hash,
            AlbumId = albumId,
            AlbumName = albumName,
            Cover = cover,
            DurationMs = durationMs,
            MixSongId = mixSongId,
            AudioId = audioId,
            FileId = fileId
        };
    }

    private static List<SingerLite> ParseSingers(JsonElement obj)
    {
        var result = new List<SingerLite>();
        JsonElement arr = default;
        if (obj.TryGetProperty("singerinfo", out var s1) && s1.ValueKind == JsonValueKind.Array)
            arr = s1;
        else if (obj.TryGetProperty("authors", out var s2) && s2.ValueKind == JsonValueKind.Array)
            arr = s2;

        if (arr.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var entry in arr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;

            var name = ReadString(entry, "name", "author_name");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var id = ReadInt64(entry, "id", "author_id", "singerid");
            var pic = ReadString(entry, "avatar", "sizable_avatar", "pic") ?? "";
            result.Add(new SingerLite
            {
                Id = id,
                Name = name,
                SingerPic = pic
            });
        }

        return result;
    }

    private static string StripSingerPrefix(string rawName, List<SingerLite> singers, string singerText)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "";

        var dashIndex = rawName.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIndex <= 0)
            return rawName.Trim();

        var prefix = rawName[..dashIndex].Trim();
        var title = rawName[(dashIndex + 3)..].Trim();
        if (string.IsNullOrWhiteSpace(title))
            return rawName.Trim();

        if (singers.Count > 0 && singers.All(s => prefix.Contains(s.Name, StringComparison.OrdinalIgnoreCase)))
            return title;

        if (!string.IsNullOrWhiteSpace(singerText) &&
            string.Equals(prefix, singerText, StringComparison.OrdinalIgnoreCase))
            return title;

        return rawName.Trim();
    }

    private static long ReadDurationMs(JsonElement info, JsonElement? audioInfo)
    {
        var ms = ReadInt64(info, "timelen", "timelength");
        if (ms <= 0 && audioInfo.HasValue)
            ms = ReadInt64(audioInfo.Value, "timelength_128", "timelength", "timelen");
        if (ms > 0)
            return ms;

        var sec = ReadInt64(info, "duration");
        if (sec <= 0 && audioInfo.HasValue)
            sec = ReadInt64(audioInfo.Value, "duration_128", "duration");
        return sec > 0 ? (sec > 10_000 ? sec : sec * 1000L) : 0;
    }

    private static JsonElement? GetObject(JsonElement parent, string name)
    {
        return parent.ValueKind == JsonValueKind.Object &&
               parent.TryGetProperty(name, out var prop) &&
               prop.ValueKind == JsonValueKind.Object
            ? prop
            : null;
    }

    private static string? ReadString(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var prop))
                continue;

            var value = prop.ValueKind switch
            {
                JsonValueKind.String => prop.GetString(),
                JsonValueKind.Number => prop.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }

    private static long ReadInt64(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return 0;

        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var prop))
                continue;

            if (prop.ValueKind == JsonValueKind.Number)
            {
                if (prop.TryGetInt64(out var l))
                    return l;
                if (prop.TryGetDouble(out var d) && double.IsFinite(d))
                    return (long)d;
            }
            else if (prop.ValueKind == JsonValueKind.String &&
                     long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static int? ReadNullableInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val))
            return val;
        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        return null;
    }

    private static int? ReadHasMoreFlag(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop))
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.Number when prop.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
            JsonValueKind.String when bool.TryParse(prop.GetString(), out var b) => b ? 1 : 0,
            _ => null
        };
    }

    private static string? NormalizeCoverUrl(string? rawCover)
    {
        if (string.IsNullOrWhiteSpace(rawCover))
            return null;

        var cover = rawCover.Trim();
        if (cover.StartsWith("//", StringComparison.Ordinal))
            cover = "https:" + cover;
        if (cover.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            cover = "https://" + cover["http://".Length..];
        cover = cover.Replace("{size}", "400", StringComparison.OrdinalIgnoreCase);
        return cover.Replace("c1.kgimg.com", "imge.kugou.com", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
///     概念版听歌历史上传/删除响应的逐条确认解析器（/playhistory/youth/v1/upload_songs）。
/// </summary>
public static class YouthPlayHistoryUploadParser
{
    public static YouthPlayHistoryUploadResult Parse(
        JsonElement root,
        IReadOnlyList<long> expectedMixSongIds,
        bool requirePerItemConfirmation = true)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return new YouthPlayHistoryUploadResult(false, null, [], expectedMixSongIds, "上游响应格式无效", root);

        var status = ReadNullableInt(root, "status");
        var errorCode = ReadNullableInt(root, "error_code") ?? ReadNullableInt(root, "err_code") ?? ReadNullableInt(root, "errcode");
        var errorMessage = PickMessage(root);
        if ((status.HasValue && status.Value != 1 && status.Value != 200) ||
            (errorCode.HasValue && errorCode.Value != 0))
        {
            return new YouthPlayHistoryUploadResult(
                false,
                null,
                [],
                expectedMixSongIds,
                errorMessage ?? $"上传失败 (status={status}, error_code={errorCode})",
                root);
        }

        var data = root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object
            ? dataProp
            : root;
        var nextCursor = ReadString(data, "bp");

        var requested = new List<long>(expectedMixSongIds.Count);
        var requestedSet = new HashSet<long>();
        foreach (var id in expectedMixSongIds)
        {
            if (id > 0 && requestedSet.Add(id))
                requested.Add(id);
        }

        if (requested.Count == 0)
            return new YouthPlayHistoryUploadResult(true, nextCursor, [], [], null, root);

        var hasUploadedList = data.TryGetProperty("uploaded_mix_ids", out var uploadedProp) &&
                              uploadedProp.ValueKind == JsonValueKind.Array;
        var hasResultList = data.TryGetProperty("upload_result", out var resultProp) &&
                            resultProp.ValueKind == JsonValueKind.Array;

        if (!hasUploadedList && !hasResultList)
        {
            return requirePerItemConfirmation
                ? new YouthPlayHistoryUploadResult(false, nextCursor, [], requested, errorMessage ?? "上游未返回逐条确认结果", root)
                : new YouthPlayHistoryUploadResult(true, nextCursor, requested, [], null, root);
        }

        var acceptedSet = new HashSet<long>();
        var failedMap = new Dictionary<long, string?>();

        if (hasUploadedList)
        {
            foreach (var elem in uploadedProp.EnumerateArray())
            {
                var id = ExtractMixSongId(elem);
                if (id > 0)
                    acceptedSet.Add(id);
            }
        }

        if (hasResultList)
        {
            foreach (var elem in resultProp.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                {
                    var id = ExtractMixSongId(elem);
                    if (id > 0)
                        acceptedSet.Add(id);
                    continue;
                }

                var idFromObj = ExtractMixSongId(elem);
                if (IsItemFailure(elem))
                {
                    if (idFromObj > 0)
                    {
                        failedMap[idFromObj] = PickMessage(elem);
                        acceptedSet.Remove(idFromObj);
                    }
                    continue;
                }

                if (idFromObj > 0 && !failedMap.ContainsKey(idFromObj))
                    acceptedSet.Add(idFromObj);
            }
        }

        var uploadedIds = new List<long>(requested.Count);
        var failedIds = new List<long>();
        string? firstFailureMsg = null;

        foreach (var id in requested)
        {
            if (acceptedSet.Contains(id) && !failedMap.ContainsKey(id))
            {
                uploadedIds.Add(id);
            }
            else
            {
                failedIds.Add(id);
                if (firstFailureMsg is null && failedMap.TryGetValue(id, out var msg) && !string.IsNullOrWhiteSpace(msg))
                    firstFailureMsg = msg;
            }
        }

        var allAccepted = failedIds.Count == 0;
        return new YouthPlayHistoryUploadResult(
            allAccepted,
            nextCursor,
            uploadedIds,
            failedIds,
            allAccepted ? null : firstFailureMsg ?? errorMessage ?? "部分曲目未获云端确认",
            root);
    }

    private static long ExtractMixSongId(JsonElement elem)
    {
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetInt64(out var n) && n > 0)
            return n;
        if (elem.ValueKind == JsonValueKind.String &&
            long.TryParse(elem.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0)
            return parsed;
        if (elem.ValueKind != JsonValueKind.Object)
            return 0;

        foreach (var key in new[] { "mxid", "mixid", "mix_song_id", "album_audio_id", "audio_id", "id" })
        {
            if (!elem.TryGetProperty(key, out var prop))
                continue;
            var nested = ExtractMixSongId(prop);
            if (nested > 0)
                return nested;
        }

        return 0;
    }

    private static bool IsItemFailure(JsonElement record)
    {
        foreach (var flagKey in new[] { "success", "ok", "accepted" })
        {
            if (!record.TryGetProperty(flagKey, out var flag))
                continue;
            if (flag.ValueKind == JsonValueKind.False)
                return true;
            if (flag.ValueKind == JsonValueKind.True)
                return false;
        }

        var code = ReadNullableInt(record, "error_code")
                   ?? ReadNullableInt(record, "err_code")
                   ?? ReadNullableInt(record, "errcode")
                   ?? ReadNullableInt(record, "code");
        if (code.HasValue && code.Value != 0)
            return true;

        foreach (var statusKey in new[] { "result", "status" })
        {
            var val = ReadNullableInt(record, statusKey);
            if (!val.HasValue)
                continue;
            if (val.Value == 0 || val.Value >= 400)
                return true;
            if (val.Value == 1 || val.Value == 200)
                return false;
        }

        var msg = PickMessage(record);
        return !string.IsNullOrWhiteSpace(msg) && !string.Equals(msg, "0", StringComparison.Ordinal);
    }

    private static string? PickMessage(JsonElement obj)
    {
        foreach (var key in new[] { "error_message", "err_message", "error", "message", "msg", "errmsg" })
        {
            var value = ReadString(obj, key);
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop))
            return null;

        return prop.ValueKind == JsonValueKind.String ? prop.GetString()?.Trim() : null;
    }

    private static int? ReadNullableInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var n))
            return n;
        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        return null;
    }
}
