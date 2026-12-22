using System.Text.Json;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class UserClient
{
    private readonly RawUserApi _rawApi;
    private readonly KgSessionManager _sessionManager;

    public UserClient(IKgTransport transport, KgSessionManager sessionManager)
        : this(new RawUserApi(transport), sessionManager)
    {
    }

    internal UserClient(RawUserApi rawApi, KgSessionManager sessionManager)
    {
        _rawApi = rawApi;
        _sessionManager = sessionManager;
    }

    private (string UserId, string Token) GetAuth()
    {
        var s = _sessionManager.Session;
        return (s.UserId, s.Token);
    }

    public bool IsLoggedIn()
    {
        var s = _sessionManager.Session;
        return !string.IsNullOrEmpty(s.Token) && s.UserId != "0";
    }

    /// <summary>
    ///     获取用户详细信息
    /// </summary>
    public async Task<UserDetailModel?> GetUserInfoAsync()
    {
        if (!IsLoggedIn()) return null;
        var (uid, token) = GetAuth();
        var json = await _rawApi.GetUserDetailAsync(uid, token);
        return KgApiResponseParser.Parse<UserDetailModel>(json, AppJsonContext.Default.UserDetailModel);
    }

    /// <summary>
    ///     获取用户 VIP 状态
    /// </summary>
    public async Task<UserVipResponse?> GetVipInfoAsync()
    {
        var json = await _rawApi.GetUserVipDetailAsync();
        return KgApiResponseParser.Parse<UserVipResponse>(json, AppJsonContext.Default.UserVipResponse);
    }

    /// <summary>
    ///     获取当月已领取 VIP 天数
    /// </summary>
    public async Task<VipReceiveHistoryResponse?> GetVipRecordAsync()
    {
        var json = await _rawApi.GetVipRecordAsync();
        return KgApiResponseParser.Parse<VipReceiveHistoryResponse>(
            json,
            AppJsonContext.Default.VipReceiveHistoryResponse);
    }

    /// <summary>
    ///     获取用户歌单
    /// </summary>
    public async Task<UserPlaylistResponse?> GetPlaylistsAsync(int page = 1, int pageSize = 30)
    {
        if (!IsLoggedIn()) return null;
        var (uid, token) = GetAuth();
        var jsonElement = await _rawApi.GetAllListAsync(uid, token, page, pageSize);
        return KgApiResponseParser.Parse<UserPlaylistResponse>(jsonElement,
            AppJsonContext.Default.UserPlaylistResponse);
    }

    /// <summary>
    ///     获取听歌历史（旧版 /playhistory/v1/get_songs）
    /// </summary>
    public async Task<JsonElement?> GetPlayHistoryAsync(string? bp = null)
    {
        if (!IsLoggedIn()) return null;
        var (uid, token) = GetAuth();
        return await _rawApi.GetPlayHistoryAsync(uid, token, bp);
    }

    /// <summary>
    ///     获取概念版云端听歌历史原始 JSON（/playhistory/youth/v1/get_songs）。
    /// </summary>
    public async Task<JsonElement?> GetYouthPlayHistoryAsync(string? bp = null, int deviceType = 1)
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        var dfid = string.IsNullOrWhiteSpace(session.Dfid) ? "-" : session.Dfid;
        var mid = string.IsNullOrWhiteSpace(session.Mid) || session.Mid == "-"
            ? KgUtils.CalcNewMid(dfid)
            : session.Mid;
        return await _rawApi.GetYouthPlayHistoryAsync(session.UserId, session.Token, mid, dfid, bp, deviceType);
    }

    /// <summary>
    ///     获取云端播放历史分页数据（概念版 /playhistory/youth/v1/get_songs，含 op=0 墓碑解析）。
    /// </summary>
    public async Task<CloudPlayHistoryResponse?> GetPlayHistoryPageAsync(string? bp = null, int deviceType = 1)
    {
        var json = await GetYouthPlayHistoryAsync(bp, deviceType);
        if (!json.HasValue) return null;
        return CloudPlayHistoryParser.Parse(json.Value);
    }

    /// <summary>
    ///     获取听歌排行（旧版 v2）
    /// </summary>
    public async Task<JsonElement?> GetListenRankAsync(int type = 0)
    {
        if (!IsLoggedIn()) return null;
        var (uid, token) = GetAuth();
        return await _rawApi.GetListenListAsync(uid, token, type);
    }

    /// <summary>
    ///     获取概念版听歌排行（v3：0=最近一周榜，1=累计总榜）。
    /// </summary>
    public async Task<JsonElement?> GetYouthListenRankAsync(int type = 0)
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        var dfid = string.IsNullOrWhiteSpace(session.Dfid) ? "-" : session.Dfid;
        var mid = string.IsNullOrWhiteSpace(session.Mid) || session.Mid == "-"
            ? KgUtils.CalcNewMid(dfid)
            : session.Mid;
        return await _rawApi.GetYouthListenRankAsync(session.UserId, session.Token, mid, dfid, type);
    }

    /// <summary>
    ///     获取概念版听歌排行总数与封面（v3）。
    /// </summary>
    public async Task<JsonElement?> GetYouthListenRankTotalAsync()
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        var dfid = string.IsNullOrWhiteSpace(session.Dfid) ? "-" : session.Dfid;
        var mid = string.IsNullOrWhiteSpace(session.Mid) || session.Mid == "-"
            ? KgUtils.CalcNewMid(dfid)
            : session.Mid;
        return await _rawApi.GetYouthListenRankTotalAsync(session.UserId, session.Token, mid, dfid);
    }

    /// <summary>
    ///     获取关注的歌手
    /// </summary>
    public async Task<JsonElement?> GetFollowedSingersAsync()
    {
        if (!IsLoggedIn()) return null;
        var (uid, token) = GetAuth();
        return await _rawApi.GetFollowSingerListAsync(uid, token);
    }

    public async Task<UserCloudResponse?> GetCloudAsync(int page = 1, int pageSize = 30)
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        var mid = string.IsNullOrWhiteSpace(session.Mid) || session.Mid == "-"
            ? KgUtils.CalcNewMid(session.Dfid)
            : session.Mid;
        var json = await _rawApi.GetCloudAsync(session.UserId, session.Token, mid, page, pageSize);
        return KgApiResponseParser.Parse<UserCloudResponse>(json, AppJsonContext.Default.UserCloudResponse);
    }

    public async Task<UserCloudUrlResponse?> GetCloudUrlAsync(string hash, string? albumAudioId = null,
        string? audioId = null, string? name = null)
    {
        var json = await _rawApi.GetCloudUrlAsync(hash, albumAudioId, audioId, name);
        return KgApiResponseParser.Parse<UserCloudUrlResponse>(json, AppJsonContext.Default.UserCloudUrlResponse);
    }

    public async Task<JsonElement?> GetFollowMessagesAsync(string artistId, int pageSize = 30)
    {
        if (!IsLoggedIn()) return null;
        return await _rawApi.GetFollowMessagesAsync(_sessionManager.Session.UserId, artistId, pageSize);
    }

    public async Task<JsonElement?> GetCollectedVideosAsync(int page = 1, int pageSize = 30)
    {
        if (!IsLoggedIn()) return null;
        var (uid, token) = GetAuth();
        return await _rawApi.GetCollectedVideosAsync(uid, token, page, pageSize);
    }

    public async Task<JsonElement?> GetLikedVideosAsync(int pageSize = 30)
    {
        if (!IsLoggedIn()) return null;
        return await _rawApi.GetLikedVideosAsync(_sessionManager.Session.UserId, pageSize);
    }

    // --- VIP 领取相关 ---

    public async Task<OneDayVipModel?> ReceiveOneDayVipAsync()
    {
        if (!IsLoggedIn()) return null;
        var json = await _rawApi.GetOneDayVipAsync();
        return KgApiResponseParser.Parse<OneDayVipModel>(json, AppJsonContext.Default.OneDayVipModel);
    }

    public async Task<UpgradeVipModel?> UpgradeVipRewardAsync()
    {
        if (!IsLoggedIn()) return null;
        var (uid, _) = GetAuth();
        var json = await _rawApi.UpgradeVipAsync(uid);
        return KgApiResponseParser.Parse<UpgradeVipModel>(json, AppJsonContext.Default.UpgradeVipModel);
    }

    public Task<JsonElement> GetYouthChannelSimilarAsync(string channelId)
    {
        return _rawApi.GetYouthChannelSimilarAsync(channelId, _sessionManager.Session.VipType);
    }

    public async Task<JsonElement?> SetYouthChannelSubscriptionAsync(string globalCollectionId, bool subscribe)
    {
        if (!IsLoggedIn()) return null;
        return await _rawApi.SetYouthChannelSubscriptionAsync(globalCollectionId, subscribe);
    }

    public async Task<JsonElement?> GetYouthDynamicAsync()
    {
        if (!IsLoggedIn()) return null;
        return await _rawApi.GetYouthDynamicAsync();
    }

    public async Task<JsonElement?> GetYouthRecentDynamicAsync()
    {
        if (!IsLoggedIn()) return null;
        return await _rawApi.GetYouthRecentDynamicAsync();
    }

    public async Task<JsonElement?> ReportYouthListenSongAsync(long mixSongId = 666075191)
    {
        if (!IsLoggedIn()) return null;
        return await _rawApi.ReportYouthListenSongAsync(mixSongId);
    }

    public Task<JsonElement> GetYouthUserSongsAsync(string? userid = null, int page = 1, int pageSize = 30, int type = 0)
    {
        var targetUserId = string.IsNullOrWhiteSpace(userid) ? _sessionManager.Session.UserId : userid;
        return _rawApi.GetYouthUserSongsAsync(targetUserId, page, pageSize, type);
    }

    public async Task<JsonElement?> ReportYouthVipAdPlayAsync()
    {
        if (!IsLoggedIn()) return null;
        return await _rawApi.ReportYouthVipAdPlayAsync();
    }

    public Task<JsonElement> GetServerNowAsync()
    {
        var session = _sessionManager.Session;
        return _rawApi.GetServerNowAsync(session.UserId, session.Token);
    }
}
