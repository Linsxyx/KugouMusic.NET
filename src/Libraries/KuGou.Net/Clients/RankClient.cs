using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class RankClient
{
    private readonly RawRankApi _rawApi;

    public RankClient(IKgTransport transport)
        : this(new RawRankApi(transport))
    {
    }

    internal RankClient(RawRankApi rawApi)
    {
        _rawApi = rawApi;
    }

    /// <summary>
    ///     获取所有排行榜列表 (飙升榜、Top500、分类榜等)
    /// </summary>
    /// <param name="withSong">是否返回榜单下的前几首歌曲预览 (1:返回, 0:不返回)</param>
    public async Task<RankListResponse?> GetAllRanksAsync(int withSong = 1)
    {
        var json = await _rawApi.GetRankListAsync(withSong);
        return KgApiResponseParser.Parse<RankListResponse>(json, AppJsonContext.Default.RankListResponse);
    }

    /// <summary>
    ///     获取推荐榜单
    /// </summary>
    public async Task<RankLTopResponse?> GetRecommendedRanksAsync()
    {
        var json = await _rawApi.GetRankTopAsync();
        return KgApiResponseParser.Parse<RankLTopResponse>(json, AppJsonContext.Default.RankLTopResponse);
    }

    /// <summary>
    ///     获取某个榜单的具体歌曲列表
    /// </summary>
    /// <param name="rankId">榜单 ID</param>
    /// <param name="page">页码</param>
    /// <param name="pageSize">每页数量</param>
    /// <param name="rankCid">榜单 CID (可选，部分往期榜单需要)</param>
    public async Task<RankSongResponse?> GetRankSongsAsync(int rankId, int page = 1, int pageSize = 30,
        int? rankCid = null)
    {
        var json = await _rawApi.GetRankAudioAsync(rankId, rankCid, page, pageSize);
        return KgApiResponseParser.Parse<RankSongResponse>(json, AppJsonContext.Default.RankSongResponse);
    }
}
