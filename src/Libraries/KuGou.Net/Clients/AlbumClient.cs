using System.Text.Json;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class AlbumClient
{
    private readonly RawAlbumApi _rawApi;

    public AlbumClient(IKgTransport transport)
        : this(new RawAlbumApi(transport))
    {
    }

    internal AlbumClient(RawAlbumApi rawApi)
    {
        _rawApi = rawApi;
    }

    public Task<JsonElement> GetAlbumShopAsync()
    {
        return _rawApi.GetAlbumShopAsync();
    }

    public async Task<List<AlbumSongItem>?> GetSongsAsync(string albumId, int page = 1, int pageSize = 30)
    {
        var response = await GetAlbumSongsPageAsync(albumId, page, pageSize);
        return response.Songs;
    }

    /// <summary>
    ///     拉取专辑的一页歌曲，并保留服务端声明的总歌曲数（用于判断是否还有下一页）。
    /// </summary>
    public async Task<AlbumSongResponse> GetAlbumSongsPageAsync(string albumId, int page = 1, int pageSize = 30)
    {
        var json = await _rawApi.GetAlbumSongAsync(albumId, page, pageSize);

        return KgApiResponseParser.Parse<AlbumSongResponse>(json, AppJsonContext.Default.AlbumSongResponse)
               ?? new AlbumSongResponse();
    }
}
