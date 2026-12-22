using System.Text.Json;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class ArtistClient
{
    private readonly RawArtistApi _rawApi;
    private readonly RawSearchApi _rawSearchApi;
    private readonly KgSessionManager _sessionManager;

    public ArtistClient(IKgTransport transport, KgSessionManager sessionManager)
        : this(new RawArtistApi(transport, sessionManager), new RawSearchApi(transport), sessionManager)
    {
    }

    internal ArtistClient(RawArtistApi rawApi, RawSearchApi rawSearchApi, KgSessionManager sessionManager)
    {
        _rawApi = rawApi;
        _rawSearchApi = rawSearchApi;
        _sessionManager = sessionManager;
    }

    public Task<JsonElement> FollowAsync(string id)
    {
        var session = _sessionManager.Session;
        return _rawApi.FollowAsync(id, session.UserId, session.Token);
    }

    public Task<JsonElement> UnfollowAsync(string id)
    {
        var session = _sessionManager.Session;
        return _rawApi.UnfollowAsync(id, session.UserId, session.Token);
    }

    public async Task<ArtistVideoResponse?> GetVideosAsync(string id, int page = 1, int pageSize = 30,
        string tag = "all")
    {
        var json = await _rawApi.GetVideosAsync(id, page, pageSize, tag);
        return KgApiResponseParser.Parse<ArtistVideoResponse>(
            json,
            AppJsonContext.Default.ArtistVideoResponse);
    }

    public async Task<SingerDetailResponse?> GetDetailAsync(string id)
    {
        var json = await _rawSearchApi.GetSingerDetailAsync(id);
        return KgApiResponseParser.Parse<SingerDetailResponse>(
            json,
            AppJsonContext.Default.SingerDetailResponse);
    }

    public async Task<SingerAudioResponse?> GetAudiosAsync(string id, int page = 1, int pageSize = 30,
        string sort = "new")
    {
        var json = await _rawSearchApi.GetSingerSongsAsync(_sessionManager.Session.Dfid, id, page, pageSize, sort);
        return json.Deserialize(AppJsonContext.Default.SingerAudioResponse);
    }

    public async Task<ArtistAlbumResponse?> GetAlbumsAsync(string id, int page = 1, int pageSize = 30,
        string sort = "new")
    {
        var json = await _rawApi.GetAlbumsAsync(id, page, pageSize, sort);
        return json.Deserialize(AppJsonContext.Default.ArtistAlbumResponse);
    }

    /// <summary>
    ///     获取歌手写真（对应 /kmr/v1/author/extend）。
    /// </summary>
    /// <param name="authorId">歌手 ID。</param>
    /// <returns>写真列表，无写真或请求失败时返回 null。</returns>
    public async Task<List<AuthorExtendItem>?> GetExtendImagesAsync(string authorId)
    {
        var json = await _rawApi.GetExtendImagesAsync(authorId);
        if (json.ValueKind != JsonValueKind.Object)
            return null;

        if (!json.TryGetProperty("status", out var status) || status.GetInt32() != 1)
            return null;

        if (!json.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return null;

        return data.Deserialize(AppJsonContext.Default.ListAuthorExtendItem);
    }
}
