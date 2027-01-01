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
    ///     获取单张专辑的基础详情（名称、封面、艺人、发行日期等）；接口失败或无有效数据时返回 null。
    /// </summary>
    public async Task<AlbumDetailInfo?> GetDetailAsync(string albumId)
    {
        if (string.IsNullOrWhiteSpace(albumId))
            return null;

        var root = await _rawApi.GetAlbumInfoAsync(albumId);
        if (!IsSuccessRoot(root))
            return null;

        if (!root.TryGetProperty("data", out var data) || data.ValueKind == JsonValueKind.Null)
            return null;

        AlbumDetailInfo? info = null;
        if (data.ValueKind == JsonValueKind.Array)
        {
            info = data.Deserialize(AppJsonContext.Default.ListAlbumDetailInfo)?.FirstOrDefault();
        }
        else if (data.ValueKind == JsonValueKind.Object)
        {
            if (TryExtractFirstArrayItem(data, out var firstItem))
                info = firstItem.Deserialize(AppJsonContext.Default.AlbumDetailInfo);
            else
                info = data.Deserialize(AppJsonContext.Default.AlbumDetailInfo);
        }

        if (info is null || (info.AlbumId <= 0 && string.IsNullOrWhiteSpace(info.AlbumName)))
            return null;

        return info;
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

    private static bool IsSuccessRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (!root.TryGetProperty("status", out var statusElement) ||
            statusElement.ValueKind != JsonValueKind.Number ||
            statusElement.GetInt32() != 1)
            return false;

        if (root.TryGetProperty("error_code", out var errorCode) &&
            errorCode.ValueKind == JsonValueKind.Number &&
            errorCode.GetInt32() != 0)
            return false;

        if (root.TryGetProperty("errcode", out var errCode) &&
            errCode.ValueKind == JsonValueKind.Number &&
            errCode.GetInt32() != 0)
            return false;

        return true;
    }

    private static bool TryExtractFirstArrayItem(JsonElement data, out JsonElement firstItem)
    {
        foreach (var propertyName in new[] { "list", "info" })
        {
            if (data.TryGetProperty(propertyName, out var listElement) &&
                listElement.ValueKind == JsonValueKind.Array &&
                listElement.GetArrayLength() > 0)
            {
                firstItem = listElement[0];
                return firstItem.ValueKind == JsonValueKind.Object;
            }
        }

        firstItem = default;
        return false;
    }
}
