using System.Text;
using System.Text.Json;
using KuGou.Net.Adapters.Lyrics;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.util;
using JsonElement = System.Text.Json.JsonElement;

namespace KuGou.Net.Clients;

public class LyricClient
{
    private readonly RawLyricApi _rawApi;

    public LyricClient(IKgTransport transport)
        : this(new RawLyricApi(transport))
    {
    }

    internal LyricClient(RawLyricApi rawApi)
    {
        _rawApi = rawApi;
    }

    /// <summary>
    ///     搜索歌词
    /// </summary>
    public async Task<JsonElement> SearchLyricAsync(string? hash, string? albumAudioId, string? keyword, string? man)
    {
        return await _rawApi.SearchLyricAsync(hash, albumAudioId, keyword, man);
    }

    /// <summary>
    ///     获取并解密歌词
    /// </summary>
    /// <param name="decode">是否自动解密 Base64/KRC 内容</param>
    public async Task<LyricResult> GetLyricAsync(
        string id,
        string accessKey,
        string fmt = "krc",
        bool decode = true)
    {
        var json = await _rawApi.DownloadLyricAsync(id, accessKey, fmt);
        if (json.ValueKind != JsonValueKind.Object)
            return new LyricResult(null, null, null, json);

        string? rawContent = json.TryGetProperty("content", out var contentElem)
                             && contentElem.ValueKind == JsonValueKind.String
            ? contentElem.GetString()
            : null;
        string? decodedContent = null;
        string? decodedTrans = null;

        if (!decode)
            return new LyricResult(
                rawContent,
                decodedContent,
                decodedTrans,
                json);

        if (!string.IsNullOrEmpty(rawContent))
        {
            var contentType = GetContentType(json);

            decodedContent =
                string.Equals(fmt, "lrc", StringComparison.OrdinalIgnoreCase) || contentType != 0
                    ? TryDecodeUtf8Base64(rawContent)
                    : KgCrypto.DecodeLyrics(rawContent);

            // 去除可能附带的 UTF-8 BOM，避免下游解析器首行匹配失败或残留不可见字符。
            if (!string.IsNullOrEmpty(decodedContent))
                decodedContent = decodedContent.TrimStart('\uFEFF');
        }

        if (json.TryGetProperty("trans", out var transElem)
            && transElem.ValueKind == JsonValueKind.String)
            decodedTrans = TryDecodeUtf8Base64(transElem.GetString())?.TrimStart('\uFEFF');

        return new LyricResult(
            rawContent,
            decodedContent,
            decodedTrans,
            json);
    }

    /// <summary>
    ///     安全读取酷狗歌词下载响应中的 contenttype 字段（0=KRC，1=LRC，2=纯文本）。
    /// </summary>
    public static int GetContentType(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("contenttype", out var value))
            return 0;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var number) => number,
            _ => 0
        };
    }

    private static string? TryDecodeUtf8Base64(string? base64)
    {
        if (string.IsNullOrEmpty(base64))
            return null;

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
