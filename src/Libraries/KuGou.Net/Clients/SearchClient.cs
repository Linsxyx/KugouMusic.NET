using System.Text.Json;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class SearchClient
{
    private readonly RawSearchApi _rawApi;
    private readonly KgSessionManager _sessionManager;

    public SearchClient(IKgTransport transport, KgSessionManager sessionManager)
        : this(new RawSearchApi(transport), sessionManager)
    {
    }

    internal SearchClient(RawSearchApi rawApi, KgSessionManager sessionManager)
    {
        _rawApi = rawApi;
        _sessionManager = sessionManager;
    }

    public async Task<List<SongInfo>> SearchAsync(string keyword, int page = 1, string type = "song", int pageSize = 30)
    {
        var json = await _rawApi.SearchAsync(keyword, page, pageSize, type);
        var data = KgApiResponseParser.Parse<SearchResultData>(json, AppJsonContext.Default.SearchResultData);
        return data?.Songs ?? [];
    }

    public async Task<SearchHotResponse?> GetSearchHotAsync()
    {
        var json = await _rawApi.SearchHotAsync();
        return KgApiResponseParser.Parse<SearchHotResponse>(json, AppJsonContext.Default.SearchHotResponse);
    }

    public async Task<List<SearchPlaylistItem>?> SearchSpecialAsync(string keyword, int page = 1,
        string type = "special", int pageSize = 30)
    {
        var json = await _rawApi.SearchAsync(keyword, page, pageSize, type);
        var data = KgApiResponseParser.Parse<SearchPlaylistResponse>(
            json,
            AppJsonContext.Default.SearchPlaylistResponse);
        return data?.Playlists;
    }

    public async Task<List<SearchAlbumItem>?> SearchAlbumAsync(string keyword, int page = 1, string type = "album",
        int pageSize = 30)
    {
        var json = await _rawApi.SearchAsync(keyword, page, pageSize, type);
        var data = KgApiResponseParser.Parse<SearchAlbumResponse>(
            json,
            AppJsonContext.Default.SearchAlbumResponse);
        return data?.Albums;
    }

    public async Task<List<SearchAuthorItem>?> SearchAuthorAsync(string keyword, int page = 1, string type = "author",
        int pageSize = 30)
    {
        var json = await _rawApi.SearchAsync(keyword, page, pageSize, type);
        var data = KgApiResponseParser.Parse<SearchAuthorResponse>(
            json,
            AppJsonContext.Default.SearchAuthorResponse);
        return data?.Author;
    }

    public Task<JsonElement> SearchRawAsync(string keyword, int page = 1, int pageSize = 30, string type = "song")
    {
        return _rawApi.SearchAsync(keyword, page, pageSize, type);
    }

    public Task<JsonElement> SearchDefaultRawAsync()
    {
        var session = _sessionManager.Session;
        return _rawApi.SearchDefaultAsync(session.UserId);
    }

    public Task<JsonElement> SearchSuggestRawAsync(string keyword, int albumTipCount = 10, int correctTipCount = 10,
        int mvTipCount = 10, int musicTipCount = 10)
    {
        return _rawApi.SearchSuggestAsync(keyword, albumTipCount, correctTipCount, mvTipCount, musicTipCount);
    }
}
