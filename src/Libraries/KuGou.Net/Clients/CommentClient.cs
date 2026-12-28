using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class CommentClient
{
    public const int MaxCommentLength = 200;

    private readonly RawCommentApi _rawApi;
    private readonly KgSessionManager? _sessionManager;

    public CommentClient(IKgTransport transport, KgSessionManager? sessionManager = null)
        : this(new RawCommentApi(transport), sessionManager)
    {
    }

    internal CommentClient(RawCommentApi rawApi, KgSessionManager? sessionManager = null)
    {
        _rawApi = rawApi;
        _sessionManager = sessionManager;
    }

    public async Task<MusicCommentResponse?> GetMusicCommentsAsync(string mixSongId, int page = 1, int pageSize = 30)
    {
        var json = await _rawApi.GetMusicCommentsAsync(mixSongId, page, pageSize).ConfigureAwait(false);
        return MusicCommentParser.ParseList(json);
    }

    /// <summary>按排序模式（全部 / 热度 / 最新）读取歌曲评论；全部模式走新版 /commentmain/v1/cmtlist，失败时回退旧版。</summary>
    public async Task<MusicCommentResponse> GetMusicCommentsAsync(
        string mixSongId,
        MusicCommentOrder order,
        string? hash = null,
        int page = 1,
        int pageSize = 20)
    {
        var (userId, token, _, _, _) = ResolveIdentity();

        if (order == MusicCommentOrder.Hot)
        {
            var json = await _rawApi.GetMusicTopLikedCommentsAsync(mixSongId, hash, page, pageSize, userId, token)
                .ConfigureAwait(false);
            return MusicCommentParser.ParseList(json);
        }

        if (order == MusicCommentOrder.New)
        {
            var json = await _rawApi.GetMusicNewestCommentsAsync(mixSongId, hash, page, pageSize, userId, token)
                .ConfigureAwait(false);
            return MusicCommentParser.ParseList(json);
        }

        var mainJson = await _rawApi.GetMusicMainCommentsAsync(mixSongId, hash, page, pageSize, userId, token)
            .ConfigureAwait(false);
        var main = MusicCommentParser.ParseList(mainJson);
        if (main.IsSuccess)
            return main;

        var fallbackJson = await _rawApi.GetMusicCommentsAsync(mixSongId, page, pageSize).ConfigureAwait(false);
        return MusicCommentParser.ParseList(fallbackJson);
    }

    public async Task<MusicCommentResponse> GetFloorCommentsAsync(
        string specialId,
        string tid,
        string? mixSongId = null,
        string resourceType = "song",
        int page = 1,
        int pageSize = 20,
        string? code = null)
    {
        var json = await _rawApi.GetFloorCommentsAsync(
            specialId,
            tid,
            mixSongId,
            resourceType,
            page,
            pageSize,
            showClassify: 0,
            showHotwordList: 0,
            code: code).ConfigureAwait(false);
        return MusicCommentParser.ParseList(json);
    }

    public async Task<MusicCommentResponse?> GetPlaylistCommentsAsync(string id, int page = 1, int pageSize = 30)
    {
        var json = await _rawApi.GetPlaylistCommentsAsync(id, page, pageSize).ConfigureAwait(false);
        return MusicCommentParser.ParseList(json);
    }

    public async Task<MusicCommentResponse?> GetAlbumCommentsAsync(string id, int page = 1, int pageSize = 30)
    {
        var json = await _rawApi.GetAlbumCommentsAsync(id, page, pageSize).ConfigureAwait(false);
        return MusicCommentParser.ParseList(json);
    }

    public async Task<Dictionary<string, int>?> GetCommentCountAsync(string? hash = null, string? specialId = null)
    {
        var json = await _rawApi.GetCommentCountAsync(hash, specialId).ConfigureAwait(false);
        return KgApiResponseParser.Parse<Dictionary<string, int>>(
            json,
            AppJsonContext.Default.DictionaryStringInt32);
    }

    public async Task<int?> GetSongCommentCountAsync(string? hash, string? specialId = null)
    {
        if (string.IsNullOrWhiteSpace(hash) && string.IsNullOrWhiteSpace(specialId))
            return null;

        var json = await _rawApi.GetCommentCountAsync(hash, specialId).ConfigureAwait(false);
        return MusicCommentParser.ParseSingleCommentCount(json, hash ?? specialId);
    }

    /// <summary>发送歌曲主评论（自动按 mixSongId 解析 special_id，校验登录态与 200 字上限）。</summary>
    public async Task<CommentOperationResult> SendMusicCommentAsync(
        string mixSongId,
        string content,
        string? specialId = null,
        string? songName = null,
        string? code = null)
    {
        var trimmed = content?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            return new CommentOperationResult(false, null, 400, "评论内容不能为空。");
        if (CountCharacters(trimmed) > MaxCommentLength)
            return new CommentOperationResult(false, null, 400, $"评论最多 {MaxCommentLength} 字，请精简后再发送。");

        var (userId, token, mid, dfid, uuid) = ResolveIdentity();
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(token))
            return new CommentOperationResult(false, null, 401, "请先登录酷狗账号后再发表评论。");

        var resolvedSpecialId = NormalizeSpecialId(specialId);
        var resolvedName = songName?.Trim();
        if ((string.IsNullOrEmpty(resolvedSpecialId) || string.IsNullOrEmpty(resolvedName)) &&
            !string.IsNullOrWhiteSpace(mixSongId))
        {
            var lookup = await GetMusicCommentsAsync(mixSongId, page: 1, pageSize: 1).ConfigureAwait(false);
            if (string.IsNullOrEmpty(resolvedSpecialId))
                resolvedSpecialId = NormalizeSpecialId(lookup?.ChildrenId);
            if (string.IsNullOrEmpty(resolvedName))
                resolvedName = lookup?.SpecialName?.Trim();
        }

        if (string.IsNullOrWhiteSpace(resolvedSpecialId))
            return new CommentOperationResult(false, null, 400, "无法解析该歌曲的评论池标识，暂时无法发表评论。");

        var json = await _rawApi.SendMusicCommentAsync(
            resolvedSpecialId,
            trimmed,
            mixSongId,
            resolvedName,
            userId,
            token,
            mid,
            dfid,
            uuid,
            string.IsNullOrWhiteSpace(code) ? RawCommentApi.SongCommentCode : code).ConfigureAwait(false);
        return MusicCommentParser.ParseOperation(json);
    }

    /// <summary>发送楼层回复（支持回复主评或楼中楼二次回复）。</summary>
    public async Task<CommentOperationResult> SendFloorReplyAsync(
        string specialId,
        string tid,
        string content,
        string? pid = null,
        string? replyUserName = null,
        string? replyContent = null,
        string? songName = null,
        string? mixSongId = null,
        string? code = null)
    {
        var trimmed = content?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            return new CommentOperationResult(false, null, 400, "回复内容不能为空。");
        if (CountCharacters(trimmed) > MaxCommentLength)
            return new CommentOperationResult(false, null, 400, $"回复最多 {MaxCommentLength} 字，请精简后再发送。");

        var (userId, token, mid, dfid, uuid) = ResolveIdentity();
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(token))
            return new CommentOperationResult(false, null, 401, "请先登录酷狗账号后再回复评论。");

        var resolvedSpecialId = NormalizeSpecialId(specialId);
        var resolvedName = songName?.Trim();
        if ((string.IsNullOrEmpty(resolvedSpecialId) || string.IsNullOrEmpty(resolvedName)) &&
            !string.IsNullOrWhiteSpace(mixSongId))
        {
            var lookup = await GetMusicCommentsAsync(mixSongId, page: 1, pageSize: 1).ConfigureAwait(false);
            if (string.IsNullOrEmpty(resolvedSpecialId))
                resolvedSpecialId = NormalizeSpecialId(lookup?.ChildrenId);
            if (string.IsNullOrEmpty(resolvedName))
                resolvedName = lookup?.SpecialName?.Trim();
        }

        if (string.IsNullOrWhiteSpace(resolvedSpecialId) || string.IsNullOrWhiteSpace(tid))
            return new CommentOperationResult(false, null, 400, "缺少回复目标楼层信息，暂时无法回复。");

        if (string.IsNullOrEmpty(resolvedName))
        {
            try
            {
                var floorLookup = await GetFloorCommentsAsync(
                    resolvedSpecialId,
                    tid.Trim(),
                    mixSongId,
                    page: 1,
                    pageSize: 1,
                    code: code).ConfigureAwait(false);
                resolvedName = floorLookup.SpecialName?.Trim();
            }
            catch
            {
                // childrenname 为可选字段，楼层名称反查失败不阻断回复发送
            }
        }

        var json = await _rawApi.SendFloorReplyAsync(
            resolvedSpecialId,
            tid.Trim(),
            trimmed,
            pid,
            replyUserName,
            replyContent,
            resolvedName,
            userId,
            token,
            mid,
            dfid,
            uuid,
            string.IsNullOrWhiteSpace(code) ? RawCommentApi.SongCommentCode : code).ConfigureAwait(false);
        return MusicCommentParser.ParseOperation(json);
    }

    /// <summary>删除本人评论或楼层回复。</summary>
    public async Task<CommentOperationResult> DeleteCommentAsync(
        string commentId,
        string? specialId = null,
        string? mixSongId = null,
        string? tid = null,
        string? code = null)
    {
        if (string.IsNullOrWhiteSpace(commentId))
            return new CommentOperationResult(false, null, 400, "缺少评论 ID。");

        var (userId, token, mid, dfid, uuid) = ResolveIdentity();
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(token))
            return new CommentOperationResult(false, null, 401, "请先登录酷狗账号后再删除评论。");

        var resolvedSpecialId = NormalizeSpecialId(specialId);
        if (string.IsNullOrEmpty(resolvedSpecialId) && !string.IsNullOrWhiteSpace(mixSongId))
        {
            var lookup = await GetMusicCommentsAsync(mixSongId, page: 1, pageSize: 1).ConfigureAwait(false);
            resolvedSpecialId = NormalizeSpecialId(lookup?.ChildrenId);
        }

        if (string.IsNullOrWhiteSpace(resolvedSpecialId))
            return new CommentOperationResult(false, null, 400, "无法解析该歌曲的评论池标识，暂时无法删除。");

        var json = await _rawApi.DeleteCommentAsync(
            resolvedSpecialId,
            commentId.Trim(),
            tid,
            userId,
            token,
            mid,
            dfid,
            uuid,
            string.IsNullOrWhiteSpace(code) ? RawCommentApi.SongCommentCode : code).ConfigureAwait(false);
        return MusicCommentParser.ParseOperation(json);
    }

    private (string UserId, string Token, string Mid, string Dfid, string Uuid) ResolveIdentity()
    {
        var session = _sessionManager?.Session;
        if (session is null)
            return ("", "", "", "-", "-");

        var userId = string.IsNullOrWhiteSpace(session.UserId) || session.UserId == "0"
            ? ""
            : session.UserId.Trim();
        var token = session.Token?.Trim() ?? "";
        var dfid = string.IsNullOrWhiteSpace(session.Dfid) ? "-" : session.Dfid.Trim();
        var mid = string.IsNullOrWhiteSpace(session.Mid) || session.Mid == "-"
            ? KgUtils.CalcNewMid(dfid)
            : session.Mid.Trim();
        var uuid = string.IsNullOrWhiteSpace(session.Uuid) ? "-" : session.Uuid.Trim();
        return (userId, token, mid, dfid, uuid);
    }

    /// <summary>按 Unicode 码点数统计评论字数。</summary>
    public static int CountCharacters(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var count = 0;
        foreach (var _ in text.EnumerateRunes())
            count++;
        return count;
    }

    private static string? NormalizeSpecialId(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed == "0" ||
            string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }
}
