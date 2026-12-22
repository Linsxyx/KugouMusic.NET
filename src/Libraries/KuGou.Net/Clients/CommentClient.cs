using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class CommentClient
{
    private readonly RawCommentApi _rawApi;

    public CommentClient(IKgTransport transport)
        : this(new RawCommentApi(transport))
    {
    }

    internal CommentClient(RawCommentApi rawApi)
    {
        _rawApi = rawApi;
    }

    public async Task<MusicCommentResponse?> GetMusicCommentsAsync(string mixSongId, int page = 1, int pageSize = 30)
    {
        var json = await _rawApi.GetMusicCommentsAsync(mixSongId, page, pageSize);
        return KgApiResponseParser.Parse<MusicCommentResponse>(json, AppJsonContext.Default.MusicCommentResponse);
    }

    public async Task<MusicCommentResponse?> GetPlaylistCommentsAsync(string id, int page = 1, int pageSize = 30)
    {
        var json = await _rawApi.GetPlaylistCommentsAsync(id, page, pageSize);
        return KgApiResponseParser.Parse<MusicCommentResponse>(json, AppJsonContext.Default.MusicCommentResponse);
    }

    public async Task<MusicCommentResponse?> GetAlbumCommentsAsync(string id, int page = 1, int pageSize = 30)
    {
        var json = await _rawApi.GetAlbumCommentsAsync(id, page, pageSize);
        return KgApiResponseParser.Parse<MusicCommentResponse>(json, AppJsonContext.Default.MusicCommentResponse);
    }

    public async Task<Dictionary<string, int>?> GetCommentCountAsync(string? hash = null, string? specialId = null)
    {
        var json = await _rawApi.GetCommentCountAsync(hash, specialId);

        return KgApiResponseParser.Parse<Dictionary<string, int>>(
            json,
            AppJsonContext.Default.DictionaryStringInt32);
    }
}
