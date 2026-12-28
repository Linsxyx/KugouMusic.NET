using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KuGou.Net.Abstractions.Models;

/// <summary>歌曲评论排序模式：全部评论（新版主列表）/ 热度（点赞排行）/ 最新（时间排序）。</summary>
public enum MusicCommentOrder
{
    All = 0,
    Hot = 1,
    New = 2
}

/// <summary>评论写操作（发评 / 回复楼层 / 删除）结果。</summary>
public sealed record CommentOperationResult(
    bool Accepted,
    string? CommentId,
    int? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// 音乐评论列表响应数据（兼容旧版 /mcomment/v1/cmtlist、新版 /commentmain/v1/cmtlist、排行与楼层回复）。
/// </summary>
public record MusicCommentResponse : KgBaseModel
{
    [property: JsonPropertyName("msg")]
    public string Msg { get; set; } = string.Empty;

    [property: JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [property: JsonPropertyName("childrenid")]
    public string ChildrenId { get; set; } = string.Empty;

    [property: JsonPropertyName("count")]
    public int Count { get; set; }

    [property: JsonPropertyName("combine_count")]
    public int CombineCount { get; set; }

    [property: JsonPropertyName("current_page")]
    public int CurrentPage { get; set; }

    [property: JsonPropertyName("maxPage")]
    public int MaxPage { get; set; }

    [property: JsonPropertyName("list")]
    public List<MusicCommentItem> Comments { get; set; } = new();

    [JsonIgnore]
    public List<MusicCommentItem> StarComments { get; set; } = new();

    [JsonIgnore]
    public List<MusicCommentItem> HotComments { get; set; } = new();

    [JsonIgnore]
    public string SpecialName { get; set; } = string.Empty;

    [property: JsonPropertyName("hot_word_list")]
    public List<CommentHotWord>? HotWordList { get; set; }

    [property: JsonPropertyName("classify_list")]
    public List<CommentClassifyItem>? ClassifyList { get; set; }

    [property: JsonPropertyName("tag")]
    public List<CommentTag>? Tags { get; set; }

    [property: JsonPropertyName("config")]
    public CommentConfig? Config { get; set; }

    [property: JsonPropertyName("song_score")]
    public CommentSongScore? SongScore { get; set; }

    [JsonIgnore]
    public bool IsSuccess => Status == 1 && ErrorCode == 0;
}

/// <summary>
/// 单条评论内容
/// </summary>
public record MusicCommentItem
{
    [property: JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonIgnore]
    public string CommentIdText { get; set; } = string.Empty;

    [JsonIgnore]
    public string ResolvedId => !string.IsNullOrWhiteSpace(CommentIdText)
        ? CommentIdText
        : Id > 0
            ? Id.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

    [property: JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [property: JsonPropertyName("addtime")]
    public string AddTime { get; set; } = string.Empty;

    [property: JsonPropertyName("reply_num")]
    public int ReplyNum { get; set; }

    [property: JsonPropertyName("user_id")]
    public long UserId { get; set; }

    [property: JsonPropertyName("user_name")]
    public string UserName { get; set; } = string.Empty;

    [property: JsonPropertyName("user_pic")]
    public string? UserPic
    {
        get;
        set => field = NormalizeImageUrl(value, "150");
    }

    [property: JsonPropertyName("user_sex")]
    public int UserSex { get; set; }

    [property: JsonPropertyName("like")]
    public CommentLikeInfo? Like { get; set; }

    [JsonIgnore]
    public int LikeCount { get; set; }

    [property: JsonPropertyName("images")]
    public List<CommentImage>? Images { get; set; }

    [property: JsonPropertyName("location")]
    public string? Location { get; set; }

    [property: JsonPropertyName("hash")]
    public string Hash { get; set; } = string.Empty;

    [property: JsonPropertyName("score")]
    public long Score { get; set; }

    [property: JsonPropertyName("vipinfo")]
    public CommentVipInfo? VipInfo { get; set; }

    [property: JsonPropertyName("udetail")]
    public CommentUserDetail? UserDetail { get; set; }

    [property: JsonPropertyName("machine_tail")]
    public string? MachineTail { get; set; }

    [property: JsonPropertyName("tail")]
    public CommentTailInfo? Tail { get; set; }

    [JsonIgnore]
    public string Tid { get; set; } = string.Empty;

    [JsonIgnore]
    public string Pid { get; set; } = string.Empty;

    [JsonIgnore]
    public string OriginalCommentId { get; set; } = string.Empty;

    [JsonIgnore]
    public string SpecialChildId { get; set; } = string.Empty;

    [JsonIgnore]
    public string SpecialChildName { get; set; } = string.Empty;

    [JsonIgnore]
    public string PoolCode { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsStar { get; set; }

    [JsonIgnore]
    public bool IsHot { get; set; }

    [JsonIgnore]
    public bool IsReply { get; set; }

    internal static string? NormalizeImageUrl(string? url, string size)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var trimmed = url.Trim().Replace("{size}", size, StringComparison.OrdinalIgnoreCase);
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            trimmed = "https://" + trimmed["http://".Length..];
        return trimmed;
    }
}

public record CommentLikeInfo
{
    [property: JsonPropertyName("count")]
    public int Count { get; set; }

    [property: JsonPropertyName("haslike")]
    public bool HasLike { get; set; }

    [property: JsonPropertyName("likenum")]
    public int LikeNum { get; set; }
}

public record CommentImage
{
    [property: JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [property: JsonPropertyName("width")]
    public int Width { get; set; }

    [property: JsonPropertyName("height")]
    public int Height { get; set; }
}

public record CommentVipInfo
{
    [property: JsonPropertyName("vip_type")]
    public int VipType { get; set; }

    [property: JsonPropertyName("m_type")]
    public int MType { get; set; }

    [property: JsonPropertyName("user_type")]
    public int UserType { get; set; }
}

public record CommentUserDetail
{
    [property: JsonPropertyName("medal_type")]
    public string? MedalType { get; set; }

    [property: JsonPropertyName("medal_roll_word")]
    public string? MedalRollWord { get; set; }

    [property: JsonPropertyName("word_v3")]
    public string? WordV3 { get; set; }

    [property: JsonPropertyName("pendant_name")]
    public string? PendantName { get; set; }

    [property: JsonPropertyName("pendant_url")]
    public string? PendantUrl { get; set; }
}

public record CommentTailInfo
{
    [property: JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [property: JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

public record CommentHotWord
{
    [property: JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [property: JsonPropertyName("count")]
    public int Count { get; set; }
}

public record CommentClassifyItem
{
    [property: JsonPropertyName("id")]
    public int Id { get; set; }

    [property: JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [property: JsonPropertyName("icon")]
    public string Icon { get; set; } = string.Empty;

    [property: JsonPropertyName("cnt")]
    public int Count { get; set; }
}

public record CommentTag
{
    [property: JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [property: JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [property: JsonPropertyName("count")]
    public int Count { get; set; }
}

public record CommentConfig
{
    [property: JsonPropertyName("emptyTip")]
    public string EmptyTip { get; set; } = string.Empty;

    [property: JsonPropertyName("input_hint")]
    public string InputHint { get; set; } = string.Empty;
}

public record CommentSongScore
{
    [property: JsonPropertyName("score_user_count")]
    public int ScoreUserCount { get; set; }

    [property: JsonPropertyName("song_score")]
    public double SongScore { get; set; }
}

/// <summary>
///     NativeAOT 安全的评论响应容错解析器，兼容酷狗多个评论接口的数字/字符串混用字段。
/// </summary>
public static class MusicCommentParser
{
    public static MusicCommentResponse ParseList(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return new MusicCommentResponse { Status = 0, ErrorCode = -1, Msg = "响应格式无效" };

        var payload = root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object
            ? dataEl
            : root;

        var status = ReadInt(root, "status") ?? ReadInt(payload, "status") ?? 1;
        var errCode = ReadInt(root, "err_code")
                      ?? ReadInt(root, "error_code")
                      ?? ReadInt(root, "errcode")
                      ?? ReadInt(payload, "err_code")
                      ?? ReadInt(payload, "error_code")
                      ?? 0;
        var msg = FirstNonEmpty(ReadString(root, "msg"), ReadString(root, "message"), ReadString(payload, "msg"), ReadString(payload, "message")) ?? "";

        var comments = ParseCommentArray(payload, "list", "comments");
        var starComments = ParseNestedOrArray(payload, "star_cmts", "star_comment");
        foreach (var star in starComments)
            star.IsStar = true;

        var hotComments = ParseNestedOrArray(payload, "weight_list", "hot_list");
        foreach (var hot in hotComments)
            hot.IsHot = true;

        var childrenId = FirstNonEmptyId(
            ReadString(payload, "childrenid"),
            ReadString(root, "childrenid"),
            comments.FirstOrDefault(static c => !string.IsNullOrWhiteSpace(c.SpecialChildId))?.SpecialChildId,
            starComments.FirstOrDefault(static c => !string.IsNullOrWhiteSpace(c.SpecialChildId))?.SpecialChildId,
            hotComments.FirstOrDefault(static c => !string.IsNullOrWhiteSpace(c.SpecialChildId))?.SpecialChildId) ?? "";

        var specialName = FirstNonEmpty(
            ReadString(payload, "childrenname"),
            comments.FirstOrDefault(static c => !string.IsNullOrWhiteSpace(c.SpecialChildName))?.SpecialChildName,
            starComments.FirstOrDefault(static c => !string.IsNullOrWhiteSpace(c.SpecialChildName))?.SpecialChildName) ?? "";

        var count = ReadInt(payload, "count")
                    ?? ReadInt(payload, "total")
                    ?? ReadInt(root, "count")
                    ?? ReadInt(root, "total")
                    ?? ReadInt(payload, "combine_count")
                    ?? 0;
        var combineCount = ReadInt(payload, "combine_count") ?? count;
        var currentPage = ReadInt(payload, "current_page") ?? ReadInt(payload, "p") ?? 1;
        var maxPage = ReadInt(payload, "maxPage") ?? ReadInt(payload, "max_page") ?? 0;

        return new MusicCommentResponse
        {
            Status = status,
            ErrorCode = errCode,
            Msg = msg,
            Message = msg,
            ChildrenId = childrenId,
            SpecialName = specialName,
            Count = count,
            CombineCount = combineCount,
            CurrentPage = currentPage,
            MaxPage = maxPage,
            Comments = comments,
            StarComments = starComments,
            HotComments = hotComments
        };
    }

    public static CommentOperationResult ParseOperation(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return new CommentOperationResult(false, null, -1, "服务端未返回有效结果。");

        var status = ReadInt(root, "status");
        var errCode = ReadInt(root, "err_code") ?? ReadInt(root, "error_code") ?? ReadInt(root, "errcode");
        var msg = FirstNonEmpty(ReadString(root, "msg"), ReadString(root, "message"), ReadString(root, "error"));

        var accepted = status == 1 && (errCode is null or 0);
        string? commentId = null;
        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
        {
            commentId = FirstNonEmptyId(
                ReadString(dataEl, "id"),
                ReadString(dataEl, "comment_id"),
                ReadString(dataEl, "cid"));
        }

        commentId ??= FirstNonEmptyId(ReadString(root, "id"), ReadString(root, "comment_id"), ReadString(root, "cid"));
        string? errorMessage = null;
        if (!accepted)
        {
            errorMessage = errCode is 20028 or 34139
                ? (!string.IsNullOrWhiteSpace(msg)
                    ? $"触发酷狗安全验证（{errCode}：{msg}），请稍后再试或在酷狗客户端完成验证。"
                    : $"触发酷狗安全验证（{errCode}），请稍后再试或在酷狗客户端完成验证。")
                : errCode == 20018
                    ? "登录状态已过期，请重新登录酷狗账号。"
                    : (msg ?? "操作失败，请稍后重试。");
        }

        return new CommentOperationResult(accepted, commentId, errCode, errorMessage);
    }

    public static int? ParseSingleCommentCount(JsonElement root, string? preferredKey = null)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (!string.IsNullOrWhiteSpace(preferredKey))
        {
            foreach (var prop in root.EnumerateObject())
            {
                if (string.Equals(prop.Name, preferredKey, StringComparison.OrdinalIgnoreCase))
                    return ReadIntElement(prop.Value);
            }
        }

        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name is "status" or "err_code" or "error_code" or "errcode")
                continue;
            var value = ReadIntElement(prop.Value);
            if (value.HasValue)
                return value.Value;
        }

        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            return ParseSingleCommentCount(dataEl, preferredKey);

        return null;
    }

    private static List<MusicCommentItem> ParseNestedOrArray(JsonElement container, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!container.TryGetProperty(key, out var el))
                continue;

            if (el.ValueKind == JsonValueKind.Array)
                return ParseItems(el);

            if (el.ValueKind == JsonValueKind.Object &&
                el.TryGetProperty("list", out var nested) &&
                nested.ValueKind == JsonValueKind.Array)
            {
                return ParseItems(nested);
            }
        }

        return [];
    }

    private static List<MusicCommentItem> ParseCommentArray(JsonElement container, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (container.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.Array)
                return ParseItems(el);
        }

        return [];
    }

    private static List<MusicCommentItem> ParseItems(JsonElement array)
    {
        var result = new List<MusicCommentItem>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var parsed = ParseItem(item);
            if (parsed is not null)
                result.Add(parsed);
        }

        return result;
    }

    private static MusicCommentItem? ParseItem(JsonElement el)
    {
        var idText = FirstNonEmpty(ReadString(el, "comment_id"), ReadString(el, "id")) ?? "";
        long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId);

        JsonElement? userEl = el.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object ? u : null;
        var userName = FirstNonEmpty(
            ReadString(el, "user_name"),
            ReadString(el, "nickname"),
            userEl.HasValue ? ReadString(userEl.Value, "name") : null,
            userEl.HasValue ? ReadString(userEl.Value, "nickname") : null) ?? "匿名用户";

        var userIdText = FirstNonEmpty(
            ReadString(el, "user_id"),
            ReadString(el, "userid"),
            ReadString(el, "uid"),
            userEl.HasValue ? ReadString(userEl.Value, "userid") : null,
            userEl.HasValue ? ReadString(userEl.Value, "id") : null) ?? "0";
        long.TryParse(userIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId);

        var avatar = FirstNonEmpty(
            ReadString(el, "user_pic"),
            ReadString(el, "user_img"),
            ReadString(el, "avatar"),
            userEl.HasValue ? ReadString(userEl.Value, "avatar") : null,
            userEl.HasValue ? ReadString(userEl.Value, "pic") : null);

        var content = ReadString(el, "content") ?? "";
        var addTime = FirstNonEmpty(ReadString(el, "addtime"), ReadString(el, "add_time"), ReadString(el, "time")) ?? "";

        JsonElement? likeEl = el.TryGetProperty("like", out var l) && l.ValueKind == JsonValueKind.Object ? l : null;
        var likeCount = (likeEl.HasValue ? ReadInt(likeEl.Value, "count") ?? ReadInt(likeEl.Value, "likenum") : null)
                        ?? ReadInt(el, "like_count")
                        ?? ReadInt(el, "likeCount")
                        ?? ReadInt(el, "like_num")
                        ?? ReadInt(el, "reply_like_count")
                        ?? 0;
        var hasLike = likeEl.HasValue && ReadBool(likeEl.Value, "haslike");

        var replyNum = ReadInt(el, "reply_num") ?? ReadInt(el, "reply_count") ?? ReadInt(el, "replyCount") ?? 0;
        var location = FirstNonEmpty(ReadString(el, "location"), ReadString(el, "ip_location"), ReadString(el, "ipLocation"));

        var specialChildId = FirstNonEmptyId(
            ReadString(el, "special_child_id"),
            ReadString(el, "special_id"),
            ReadString(el, "specialId"),
            ReadString(el, "childrenid")) ?? "";
        var specialChildName = FirstNonEmpty(
            ReadString(el, "special_child_name"),
            ReadString(el, "song_show_text")) ?? "";
        var tid = FirstNonEmptyId(ReadString(el, "tid"), idText) ?? "";
        var pid = ReadString(el, "pid") ?? "";
        var oriCmtId = ReadString(el, "ori_cmt_id") ?? "";
        var poolCode = ReadString(el, "code") ?? "";

        var isHot = ReadBool(el, "isHot") || ReadBool(el, "is_hot") || ReadBool(el, "hot");
        var isStar = ReadBool(el, "isStar") || ReadBool(el, "is_star") || ReadBool(el, "star");
        var isReply = ReadBool(el, "is_reply");

        var images = ParseImages(el);

        if (string.IsNullOrWhiteSpace(idText) && string.IsNullOrWhiteSpace(content) && (images is null || images.Count == 0))
            return null;

        return new MusicCommentItem
        {
            Id = numericId,
            CommentIdText = idText,
            Content = content,
            AddTime = addTime,
            ReplyNum = Math.Max(0, replyNum),
            UserId = userId,
            UserName = userName,
            UserPic = avatar,
            Like = new CommentLikeInfo { Count = Math.Max(0, likeCount), LikeNum = Math.Max(0, likeCount), HasLike = hasLike },
            LikeCount = Math.Max(0, likeCount),
            Images = images,
            Location = location,
            Hash = ReadString(el, "hash") ?? "",
            Tid = tid,
            Pid = pid,
            OriginalCommentId = oriCmtId,
            SpecialChildId = specialChildId,
            SpecialChildName = specialChildName,
            PoolCode = poolCode,
            IsHot = isHot,
            IsStar = isStar,
            IsReply = isReply
        };
    }

    private static List<CommentImage>? ParseImages(JsonElement el)
    {
        if (!el.TryGetProperty("images", out var imagesEl) || imagesEl.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<CommentImage>();
        foreach (var img in imagesEl.EnumerateArray())
        {
            if (img.ValueKind == JsonValueKind.String)
            {
                var normalized = MusicCommentItem.NormalizeImageUrl(img.GetString(), "480");
                if (!string.IsNullOrWhiteSpace(normalized))
                    list.Add(new CommentImage { Url = normalized });
                continue;
            }

            if (img.ValueKind != JsonValueKind.Object)
                continue;

            var url = FirstNonEmpty(
                ReadString(img, "url"),
                ReadString(img, "img_url"),
                ReadString(img, "thumbnail_url"),
                ReadString(img, "src"));
            var normalizedUrl = MusicCommentItem.NormalizeImageUrl(url, "480");
            if (string.IsNullOrWhiteSpace(normalizedUrl))
                continue;

            list.Add(new CommentImage
            {
                Url = normalizedUrl,
                Width = ReadInt(img, "width") ?? 0,
                Height = ReadInt(img, "height") ?? 0
            });
        }

        return list.Count > 0 ? list : null;
    }

    private static string? ReadString(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop))
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }

    private static int? ReadInt(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop))
            return null;
        return ReadIntElement(prop);
    }

    private static int? ReadIntElement(JsonElement prop)
    {
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num))
            return num;
        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static bool ReadBool(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop))
            return false;

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => prop.TryGetInt32(out var n) && n != 0,
            JsonValueKind.String => prop.GetString() is "1" or "true" or "True",
            _ => false
        };
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) &&
                !string.Equals(candidate, "null", StringComparison.OrdinalIgnoreCase))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static string? FirstNonEmptyId(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                var trimmed = candidate.Trim();
                if (trimmed != "0" &&
                    !string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed;
                }
            }
        }

        return null;
    }
}
