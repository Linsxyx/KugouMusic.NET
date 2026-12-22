using System.Text.Json;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class FmClient
{
    private readonly RawFmApi _rawApi;

    public FmClient(IKgTransport transport, KgSessionManager sessionManager)
        : this(new RawFmApi(transport, sessionManager))
    {
    }

    internal FmClient(RawFmApi rawApi)
    {
        _rawApi = rawApi;
    }

    public async Task<FmRecommendResponse?> GetRecommendAsync()
    {
        var json = await _rawApi.GetRecommendAsync();
        return json.Deserialize(AppJsonContext.Default.FmRecommendResponse);
    }

    public async Task<FmSongResponse?> GetSongsAsync(string fmIds, int type = 2, int offset = -1, int size = 20)
    {
        var json = await _rawApi.GetSongsAsync(fmIds, type, offset, size);
        return json.Deserialize(AppJsonContext.Default.FmSongResponse);
    }

    public Task<JsonElement> GetClassSongAsync()
    {
        return _rawApi.GetClassSongAsync();
    }

    public async Task<FmImageResponse?> GetImagesAsync(string fmIds)
    {
        var json = await _rawApi.GetImagesAsync(fmIds);
        return json.Deserialize(AppJsonContext.Default.FmImageResponse);
    }
}
