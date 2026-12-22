using System.Text.Json;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class SongClient
{
    private readonly RawSongApi _rawApi;

    public SongClient(IKgTransport transport, KgSessionManager sessionManager)
        : this(new RawSongApi(transport, sessionManager))
    {
    }

    internal SongClient(RawSongApi rawApi)
    {
        _rawApi = rawApi;
    }

    public async Task<AudioMatchResponse?> GetAudioMatchAsync(byte[] pcmData)
    {
        var json = await _rawApi.GetAudioMatchAsync(pcmData);
        return json.Deserialize(AppJsonContext.Default.AudioMatchResponse);
    }

    public async Task<AudioMvResponse?> GetKmrAudioMvAsync(string albumAudioIds, string? fields = null)
    {
        var json = await _rawApi.GetKmrAudioMvAsync(albumAudioIds, fields);
        return KgApiResponseParser.Parse<AudioMvResponse>(json, AppJsonContext.Default.AudioMvResponse);
    }

    public Task<JsonElement> GetSongClimaxAsync(string hash)
    {
        return _rawApi.GetSongClimaxAsync(hash);
    }

    public async Task<List<PrivilegeLiteData>?> GetPrivilegeLiteAsync(string hash, string? albumIds = null)
    {
        var json = await _rawApi.GetPrivilegeLiteAsync(hash, albumIds);
        return KgApiResponseParser.Parse<List<PrivilegeLiteData>>(
            json,
            AppJsonContext.Default.ListPrivilegeLiteData);
    }

    public Task<JsonElement> GetImagesAsync(string hash, string? albumIds = null, string? albumAudioIds = null,
        int count = 5)
    {
        return _rawApi.GetImagesAsync(hash, albumIds, albumAudioIds, count);
    }

    public async Task<AudioImageResponse?> GetAudioImagesAsync(string hash, string? audioIds = null,
        string? albumAudioIds = null, string? fileNames = null, int count = 5)
    {
        var json = await _rawApi.GetAudioImagesAsync(hash, audioIds, albumAudioIds, fileNames, count);
        return json.Deserialize(AppJsonContext.Default.AudioImageResponse);
    }

    public async Task<PlayUrlData?> GetPlayInfoAsync(
        string hash,
        string? quality = null,
        string? albumId = null,
        string? albumAudioId = null,
        bool freePart = false,
        string ppageId = "356753938")
    {
        var json = await _rawApi.GetUrlAsync(hash, quality, albumId, albumAudioId, freePart, ppageId);
        var result = json.Deserialize(AppJsonContext.Default.PlayUrlData);
        return result ?? new PlayUrlData { Status = 0 };
    }
}
