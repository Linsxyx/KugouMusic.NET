using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Transport;
using KuGou.Net.util;

namespace KuGou.Net.Protocol.Raw;

public class RawCommentApi(IKgTransport transport)
{
    public const string SongCommentCode = "fc4be23b4e972707f36b8a828a93ba8a";
    public const string PlaylistCommentCode = "ca53b96fe5a1d9c22d71c8f522ef7c4f";
    public const string AlbumCommentCode = "94f1792ced1df89aa68a7939eaf2efca";
    private const string CommentServiceHost = "m.comment.service.kugou.com";
    private const string CommentRankBaseUrl = "http://m.comment.service.kugou.com";

    /// <summary>歌曲新版主评论列表（/commentmain/v1/cmtlist，返回全部评论、热评与歌手说）。</summary>
    public Task<JsonElement> GetMusicMainCommentsAsync(
        string mixSongId,
        string? hash = null,
        int page = 1,
        int pageSize = 20,
        string? userId = null,
        string? token = null,
        int showClassify = 1,
        int showHotwordList = 1,
        string code = SongCommentCode)
    {
        var parameters = new Dictionary<string, string>
        {
            ["code"] = string.IsNullOrWhiteSpace(code) ? SongCommentCode : code,
            ["mixsongid"] = mixSongId,
            ["tag"] = "5",
            ["p"] = Math.Max(1, page).ToString(CultureInfo.InvariantCulture),
            ["pagesize"] = Math.Clamp(pageSize, 1, 50).ToString(CultureInfo.InvariantCulture),
            ["ver"] = "10",
            ["reply_version"] = "3",
            ["hidden_cmt"] = "1",
            ["ret_images"] = "1",
            ["ret_relativity_label"] = "1",
            ["ret_cmt_card_media_info"] = "1",
            ["show_star_cmts"] = "1",
            ["show_diversion"] = "1",
            ["empty_local_cache"] = "1",
            ["page_source"] = "1",
            ["area_code"] = "1",
            ["config_version"] = "1",
            ["is_show_hot_word"] = showHotwordList.ToString(CultureInfo.InvariantCulture),
            ["show_classify"] = showClassify.ToString(CultureInfo.InvariantCulture),
            ["show_subject"] = "1",
            ["gitversion"] = "d7fd3be",
            ["fakem"] = "47f1cb11c3d74985969f48b7100013916b04"
        };

        if (!string.IsNullOrWhiteSpace(hash))
            parameters["extdata"] = hash.Trim();
        if (!string.IsNullOrWhiteSpace(token))
            parameters["clienttoken"] = token.Trim();
        if (!string.IsNullOrWhiteSpace(userId) && userId != "0")
            parameters["kugouid"] = userId.Trim();

        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Get,
            Path = "/commentmain/v1/cmtlist",
            Params = parameters,
            SignatureType = SignatureType.Default
        });
    }

    /// <summary>歌曲评论点赞排行（热度）。</summary>
    public Task<JsonElement> GetMusicTopLikedCommentsAsync(
        string mixSongId,
        string? hash = null,
        int page = 1,
        int pageSize = 20,
        string? userId = null,
        string? token = null,
        string code = SongCommentCode)
    {
        return SendMusicCommentRankAsync("/r/v1/rank/topliked", mixSongId, hash, page, pageSize, userId, token, code);
    }

    /// <summary>歌曲最新评论（时间排序）。</summary>
    public Task<JsonElement> GetMusicNewestCommentsAsync(
        string mixSongId,
        string? hash = null,
        int page = 1,
        int pageSize = 20,
        string? userId = null,
        string? token = null,
        string code = SongCommentCode)
    {
        return SendMusicCommentRankAsync("/r/v1/rank/newest", mixSongId, hash, page, pageSize, userId, token, code);
    }

    public Task<JsonElement> GetMusicCommentsAsync(string mixSongId, int page = 1, int pageSize = 30,
        int showClassify = 1, int showHotwordList = 1)
    {
        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            Path = "/mcomment/v1/cmtlist",
            Params = new Dictionary<string, string>
            {
                ["ver"] = "6",
                ["mixsongid"] = mixSongId,
                ["need_show_image"] = "1",
                ["p"] = Math.Max(1, page).ToString(CultureInfo.InvariantCulture),
                ["pagesize"] = Math.Clamp(pageSize, 1, 50).ToString(CultureInfo.InvariantCulture),
                ["show_classify"] = showClassify.ToString(CultureInfo.InvariantCulture),
                ["show_hotword_list"] = showHotwordList.ToString(CultureInfo.InvariantCulture),
                ["extdata"] = "0",
                ["code"] = SongCommentCode
            },
            SignatureType = SignatureType.Default
        });
    }

    public Task<JsonElement> GetPlaylistCommentsAsync(string id, int page = 1, int pageSize = 30,
        int showClassify = 1, int showHotwordList = 1)
    {
        return SendCommentListAsync("/m.comment.service/v1/cmtlist", new Dictionary<string, string>
        {
            ["childrenid"] = id,
            ["need_show_image"] = "1",
            ["p"] = page.ToString(CultureInfo.InvariantCulture),
            ["pagesize"] = pageSize.ToString(CultureInfo.InvariantCulture),
            ["show_classify"] = showClassify.ToString(CultureInfo.InvariantCulture),
            ["show_hotword_list"] = showHotwordList.ToString(CultureInfo.InvariantCulture),
            ["code"] = PlaylistCommentCode,
            ["content_type"] = "0",
            ["tag"] = "5"
        });
    }

    public Task<JsonElement> GetAlbumCommentsAsync(string id, int page = 1, int pageSize = 30,
        int showClassify = 1, int showHotwordList = 1)
    {
        return SendCommentListAsync("/m.comment.service/v1/cmtlist", new Dictionary<string, string>
        {
            ["childrenid"] = id,
            ["need_show_image"] = "1",
            ["p"] = page.ToString(CultureInfo.InvariantCulture),
            ["pagesize"] = pageSize.ToString(CultureInfo.InvariantCulture),
            ["show_classify"] = showClassify.ToString(CultureInfo.InvariantCulture),
            ["show_hotword_list"] = showHotwordList.ToString(CultureInfo.InvariantCulture),
            ["code"] = AlbumCommentCode
        });
    }

    public Task<JsonElement> GetCommentCountAsync(string? hash = null, string? specialId = null)
    {
        var parameters = new Dictionary<string, string>
        {
            ["appid"] = KuGouConfig.OfficialAppId,
            ["clientver"] = KuGouConfig.OfficialClientVer,
            ["r"] = "comments/getcommentsnum",
            ["code"] = SongCommentCode
        };

        if (!string.IsNullOrWhiteSpace(hash))
            parameters["hash"] = hash.Trim();
        else if (!string.IsNullOrWhiteSpace(specialId))
            parameters["childrenid"] = specialId.Trim();

        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Get,
            Path = "/index.php",
            Params = parameters,
            SpecificRouter = "sum.comment.service.kugou.com",
            SignatureType = SignatureType.Web
        });
    }

    public Task<JsonElement> GetFloorCommentsAsync(
        string? specialId,
        string tid,
        string? mixSongId = null,
        string resourceType = "song",
        int page = 1,
        int pageSize = 30,
        int showClassify = 1,
        int showHotwordList = 1,
        string? code = null)
    {
        var normalizedType = resourceType.ToLowerInvariant();
        var resolvedCode = !string.IsNullOrWhiteSpace(code)
            ? code
            : normalizedType switch
            {
                "playlist" => PlaylistCommentCode,
                "album" => AlbumCommentCode,
                _ => SongCommentCode
            };

        var useServiceEndpoint = normalizedType is "playlist" or "album" ||
                                 resolvedCode is PlaylistCommentCode or AlbumCommentCode;

        var parameters = new Dictionary<string, string>
        {
            ["childrenid"] = specialId ?? "",
            ["need_show_image"] = "1",
            ["p"] = Math.Max(1, page).ToString(CultureInfo.InvariantCulture),
            ["pagesize"] = Math.Clamp(pageSize, 1, 50).ToString(CultureInfo.InvariantCulture),
            ["show_classify"] = showClassify.ToString(CultureInfo.InvariantCulture),
            ["show_hotword_list"] = showHotwordList.ToString(CultureInfo.InvariantCulture),
            ["code"] = resolvedCode,
            ["tid"] = tid
        };

        if (!string.IsNullOrWhiteSpace(mixSongId))
            parameters["mixsongid"] = mixSongId;

        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            Path = useServiceEndpoint ? "/m.comment.service/v1/hot_replylist" : "/mcomment/v1/hot_replylist",
            Params = UseOfficialApp(parameters),
            SignatureType = SignatureType.OfficialAndroid
        });
    }

    /// <summary>发送歌曲评论（commentsv3/add，按客户端协议构造签名与 JSON 请求体）。</summary>
    public Task<JsonElement> SendMusicCommentAsync(
        string specialId,
        string content,
        string? mixSongId,
        string? name,
        string userId,
        string token,
        string mid,
        string dfid,
        string uuid,
        string code = SongCommentCode,
        long? clientTime = null)
    {
        var ct = (clientTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString(CultureInfo.InvariantCulture);
        var resolvedMid = mid?.Trim() ?? "";
        var resolvedDfid = string.IsNullOrWhiteSpace(dfid) ? "-" : dfid.Trim();
        var resolvedUuid = string.IsNullOrWhiteSpace(uuid) ? "-" : uuid.Trim();
        var rawBody = BuildSendCommentPayload(content, mixSongId);
        var key = KgSigner.CalcParamsKey($"{ct}{resolvedMid}{rawBody}");

        var query = new Dictionary<string, string>
        {
            ["r"] = "commentsv3/add",
            ["code"] = string.IsNullOrWhiteSpace(code) ? SongCommentCode : code,
            ["childrenid"] = specialId,
            ["kugouid"] = userId,
            ["ver"] = "6",
            ["clienttoken"] = token,
            ["appid"] = KuGouConfig.AppId,
            ["clientver"] = KuGouConfig.ClientVer,
            ["mid"] = resolvedMid,
            ["clienttime"] = ct,
            ["key"] = key,
            ["uuid"] = resolvedUuid,
            ["dfid"] = resolvedDfid
        };

        if (!string.IsNullOrWhiteSpace(name))
            query["childrenname"] = name.Trim();

        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            Path = "/index.php",
            Params = query,
            RawBody = rawBody,
            ContentType = "application/json; charset=UTF-8",
            SpecificRouter = CommentServiceHost,
            CustomHeaders = BuildIdentityHeaders(resolvedDfid, resolvedMid, ct),
            ClearDefaultParams = true,
            NotSignature = true,
            SignatureType = SignatureType.None
        });
    }

    /// <summary>发送楼层回复（commentsv2/reply，支持回复主评与楼中楼引用 //@user:content）。</summary>
    public Task<JsonElement> SendFloorReplyAsync(
        string specialId,
        string tid,
        string content,
        string? pid,
        string? replyUserName,
        string? replyContent,
        string? name,
        string userId,
        string token,
        string mid,
        string dfid,
        string uuid,
        string code = SongCommentCode,
        long? clientTime = null)
    {
        var ct = (clientTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString(CultureInfo.InvariantCulture);
        var resolvedMid = mid?.Trim() ?? "";
        var resolvedDfid = string.IsNullOrWhiteSpace(dfid) ? "-" : dfid.Trim();
        var resolvedUuid = string.IsNullOrWhiteSpace(uuid) ? "-" : uuid.Trim();
        var resolvedPid = string.IsNullOrWhiteSpace(pid) ? "0" : pid.Trim();
        var isTopLevel = resolvedPid == "0" ? "1" : "0";
        var finalContent = content;
        if (!string.IsNullOrWhiteSpace(replyUserName) &&
            !string.IsNullOrWhiteSpace(replyContent) &&
            !finalContent.Contains("//@", StringComparison.Ordinal))
        {
            finalContent = $"{finalContent}//@{replyUserName.Trim()}:{replyContent.Trim()}";
        }

        var query = new Dictionary<string, string>
        {
            ["r"] = "commentsv2/reply",
            ["code"] = string.IsNullOrWhiteSpace(code) ? SongCommentCode : code,
            ["childrenid"] = specialId,
            ["kugouid"] = userId,
            ["ver"] = "6",
            ["clienttoken"] = token,
            ["appid"] = KuGouConfig.AppId,
            ["clientver"] = KuGouConfig.ClientVer,
            ["mid"] = resolvedMid,
            ["clienttime"] = ct,
            ["key"] = KgSigner.CalcParamsKey($"{ct}{resolvedMid}"),
            ["uuid"] = resolvedUuid,
            ["dfid"] = resolvedDfid,
            ["content"] = finalContent,
            ["tid"] = tid,
            ["is_t"] = isTopLevel,
            ["pid"] = resolvedPid
        };

        if (!string.IsNullOrWhiteSpace(name))
            query["childrenname"] = name.Trim();

        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            Path = "/index.php",
            Params = query,
            SpecificRouter = CommentServiceHost,
            CustomHeaders = BuildIdentityHeaders(resolvedDfid, resolvedMid, ct),
            ClearDefaultParams = true,
            NotSignature = true,
            SignatureType = SignatureType.None
        });
    }

    /// <summary>删除本人评论或楼层回复（commentsv2/delcomment）。</summary>
    public Task<JsonElement> DeleteCommentAsync(
        string specialId,
        string commentId,
        string? tid,
        string userId,
        string token,
        string mid,
        string dfid,
        string uuid,
        string code = SongCommentCode,
        long? clientTime = null)
    {
        var ct = (clientTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString(CultureInfo.InvariantCulture);
        var resolvedMid = mid?.Trim() ?? "";
        var resolvedDfid = string.IsNullOrWhiteSpace(dfid) ? "-" : dfid.Trim();
        var resolvedUuid = string.IsNullOrWhiteSpace(uuid) ? "-" : uuid.Trim();

        var query = new Dictionary<string, string>
        {
            ["r"] = "commentsv2/delcomment",
            ["code"] = string.IsNullOrWhiteSpace(code) ? SongCommentCode : code,
            ["childrenid"] = specialId,
            ["cid"] = commentId,
            ["kugouid"] = userId,
            ["ver"] = "6",
            ["clienttoken"] = token,
            ["appid"] = KuGouConfig.AppId,
            ["clientver"] = KuGouConfig.ClientVer,
            ["mid"] = resolvedMid,
            ["clienttime"] = ct,
            ["key"] = KgSigner.CalcParamsKey($"{ct}{resolvedMid}"),
            ["uuid"] = resolvedUuid,
            ["dfid"] = resolvedDfid
        };

        if (!string.IsNullOrWhiteSpace(tid))
            query["tid"] = tid.Trim();

        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Get,
            Path = "/index.php",
            Params = query,
            SpecificRouter = CommentServiceHost,
            CustomHeaders = BuildIdentityHeaders(resolvedDfid, resolvedMid, ct),
            ClearDefaultParams = true,
            NotSignature = true,
            SignatureType = SignatureType.None
        });
    }

    public Task<JsonElement> GetMusicCommentClassifyAsync(string mixSongId, string typeId, int page = 1,
        int pageSize = 30, int sort = 1)
    {
        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            Path = "/mcomment/v1/cmt_classify_list",
            Params = UseOfficialApp(new Dictionary<string, string>
            {
                ["mixsongid"] = mixSongId,
                ["need_show_image"] = "1",
                ["page"] = page.ToString(CultureInfo.InvariantCulture),
                ["pagesize"] = pageSize.ToString(CultureInfo.InvariantCulture),
                ["type_id"] = typeId,
                ["extdata"] = "0",
                ["code"] = SongCommentCode,
                ["sort_method"] = sort == 2 ? "2" : "1"
            }),
            SignatureType = SignatureType.OfficialAndroid
        });
    }

    public Task<JsonElement> GetMusicCommentHotwordAsync(string mixSongId, string hotWord, int page = 1,
        int pageSize = 30)
    {
        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            Path = "/mcomment/v1/get_hot_word",
            Params = UseOfficialApp(new Dictionary<string, string>
            {
                ["mixsongid"] = mixSongId,
                ["need_show_image"] = "1",
                ["p"] = page.ToString(CultureInfo.InvariantCulture),
                ["pagesize"] = pageSize.ToString(CultureInfo.InvariantCulture),
                ["hot_word"] = hotWord,
                ["extdata"] = "0",
                ["code"] = SongCommentCode
            }),
            SignatureType = SignatureType.OfficialAndroid
        });
    }

    private Task<JsonElement> SendMusicCommentRankAsync(
        string path,
        string mixSongId,
        string? hash,
        int page,
        int pageSize,
        string? userId,
        string? token,
        string code)
    {
        var parameters = new Dictionary<string, string>
        {
            ["ver"] = "10",
            ["code"] = string.IsNullOrWhiteSpace(code) ? SongCommentCode : code,
            ["mixsongid"] = mixSongId,
            ["p"] = Math.Max(1, page).ToString(CultureInfo.InvariantCulture),
            ["pagesize"] = Math.Clamp(pageSize, 1, 50).ToString(CultureInfo.InvariantCulture),
            ["ret_relativity_label"] = "1",
            ["ret_images"] = "1",
            ["hidden_cmt"] = "1",
            ["reply_version"] = "3"
        };

        if (!string.IsNullOrWhiteSpace(hash))
        {
            var trimmedHash = hash.Trim();
            parameters["extdata"] = trimmedHash;
            parameters["schash"] = trimmedHash;
        }

        if (!string.IsNullOrWhiteSpace(token))
            parameters["clienttoken"] = token.Trim();
        if (!string.IsNullOrWhiteSpace(userId) && userId != "0")
            parameters["kugouid"] = userId.Trim();

        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Get,
            BaseUrl = CommentRankBaseUrl,
            Path = path,
            Params = parameters,
            SignatureType = SignatureType.Default
        });
    }

    private Task<JsonElement> SendCommentListAsync(string path, Dictionary<string, string> parameters)
    {
        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            Path = path,
            Params = UseOfficialApp(parameters),
            SignatureType = SignatureType.OfficialAndroid
        });
    }

    private static Dictionary<string, string> UseOfficialApp(Dictionary<string, string> parameters)
    {
        parameters["appid"] = KuGouConfig.OfficialAppId;
        parameters["clientver"] = KuGouConfig.OfficialClientVer;
        return parameters;
    }

    private static Dictionary<string, string> BuildIdentityHeaders(string dfid, string mid, string clientTime)
    {
        return new Dictionary<string, string>
        {
            ["dfid"] = dfid,
            ["mid"] = mid,
            ["clienttime"] = clientTime
        };
    }

    private static string BuildSendCommentPayload(string content, string? mixSongId)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
               {
                   Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
               }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("data");
            writer.WriteString("content", content);
            if (!string.IsNullOrWhiteSpace(mixSongId))
                writer.WriteString("album_audio_id", mixSongId.Trim());
            writer.WriteStartArray("images");
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
