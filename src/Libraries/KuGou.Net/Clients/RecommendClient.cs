using System.Text.Json;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class RecommendClient
{
    private readonly RawDiscoveryApi _rawApi;
    private readonly KgSessionManager _sessionManager;

    public RecommendClient(IKgTransport transport, KgSessionManager sessionManager)
        : this(new RawDiscoveryApi(transport), sessionManager)
    {
    }

    internal RecommendClient(RawDiscoveryApi rawApi, KgSessionManager sessionManager)
    {
        _rawApi = rawApi;
        _sessionManager = sessionManager;
    }

    private string GetUserId()
    {
        return _sessionManager.Session.UserId == "0" ? "0" : _sessionManager.Session.UserId;
    }

    private string GetDfid()
    {
        return _sessionManager.Session.Dfid;
    }

    /// <summary>
    ///     获取推荐歌单
    /// </summary>
    /// <param name="categoryId">tag，0：推荐，11292：HI-RES，其他可以从 playlist/tags 接口中获取（接口下的 tag_id 为 category_id的值）</param>
    /// <param name="page">页数</param>
    /// <param name="pageSize">每页多少首歌</param>
    public async Task<RecommendPlaylistResponse?> GetRecommendedPlaylistsAsync(int categoryId = 0, int page = 1,
        int pageSize = 30)
    {
        var uid = GetUserId();
        var dfid = GetDfid();
        var json = await _rawApi.GetRecommendedPlaylistsAsync(uid, dfid, categoryId, page, pageSize);

        return KgApiResponseParser.Parse<RecommendPlaylistResponse>(json,
            AppJsonContext.Default.RecommendPlaylistResponse);
    }

    /// <summary>
    ///     获取新歌速递
    /// </summary>
    /// <param name="type">榜单类型，默认 21608</param>
    /// <param name="page">页数</param>
    /// <param name="pageSize">每页多少首歌</param>
    public async Task<JsonElement> GetNewSongsAsync(int type = 21608, int page = 1, int pageSize = 30)
    {
        var uid = GetUserId();
        return await _rawApi.GetNewSongsAsync(uid, type, page, pageSize);
    }

    /// <summary>
    ///     获取每日推荐歌曲
    /// </summary>
    public async Task<DailyRecommendResponse?> GetRecommendedSongsAsync()
    {
        var uid = GetUserId();
        var json = await _rawApi.GetRecommendSongAsync(uid);

        return KgApiResponseParser.Parse<DailyRecommendResponse>(
            json,
            AppJsonContext.Default.DailyRecommendResponse);
    }

    public async Task<JsonElement> GetAiRecommendAsync(string? albumAudioIds = null)
    {
        var session = _sessionManager.Session;
        return await _rawApi.GetAiRecommendAsync(GetUserId(), session.Mid, albumAudioIds);
    }

    public async Task<JsonElement> GetYuekuBannerAsync()
    {
        return await _rawApi.GetYuekuBannerAsync(GetUserId());
    }

    public async Task<JsonElement> GetTopAlbumsAsync(int page = 1, int pageSize = 30)
    {
        return await _rawApi.GetTopAlbumsAsync(_sessionManager.Session.Token, page, pageSize);
    }

    public async Task<TopCardResponse?> GetTopCardAsync(int cardId = 1)
    {
        var json = await _rawApi.GetTopCardAsync(GetUserId(), _sessionManager.Session.Mid, cardId);

        return KgApiResponseParser.Parse<TopCardResponse>(
            json,
            AppJsonContext.Default.TopCardResponse);
    }

    public async Task<JsonElement> GetPcDiantaiAsync()
    {
        return await _rawApi.GetPcDiantaiAsync(GetUserId());
    }

    public Task<JsonElement> GetBrushAsync(int songPoolId = 0, string mode = "normal")
    {
        var session = _sessionManager.Session;
        return _rawApi.GetBrushAsync(GetUserId(), session.VipType, session.Mid, songPoolId, mode);
    }

    /// <summary>
    ///     获取私人推荐音乐 (私人电台) / 听歌行为上报
    /// </summary>
    public async Task<PersonalFmResponse?> GetPersonalRecommendFMAsync(
        string? hash = null,
        string? songid = null,
        int? playtime = null,
        string action = "play",
        string mode = "normal",
        int songPoolId = 0,
        bool isOverplay = false,
        int remainSongCount = 0)
    {
        var session = _sessionManager.Session;

        var json = await _rawApi.GetPersonalRecommendAsync(
            session.UserId,
            session.Token,
            session.VipType,
            session.Mid,
            hash, songid, playtime, action, songPoolId, remainSongCount, isOverplay, mode);

        return KgApiResponseParser.Parse<PersonalFmResponse>(
            json,
            AppJsonContext.Default.PersonalFmResponse);
    }
}
