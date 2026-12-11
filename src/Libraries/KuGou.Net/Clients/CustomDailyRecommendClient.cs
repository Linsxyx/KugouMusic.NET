using System.Net.Http.Headers;
using System.Text.Json;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

/// <summary>
///     自定义每日推荐源请求配置。
/// </summary>
public sealed record CustomDailyRecommendOptions(
    string Url,
    string? BearerToken = null,
    string? Source = null,
    TimeSpan? Timeout = null);

/// <summary>
///     自定义每日推荐源拉取客户端（兼容酷狗 <see cref="DailyRecommendResponse" /> 结构及 AOT 源生成 JSON）。
/// </summary>
public sealed class CustomDailyRecommendClient
{
    public const string DefaultPath = "/api/v1/daily-recommend";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    private readonly Func<HttpClient> _httpClientFactory;
    private readonly bool _disposeClient;

    public CustomDailyRecommendClient(IHttpClientFactory httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _httpClientFactory = () => httpClientFactory.CreateClient(nameof(CustomDailyRecommendClient));
        _disposeClient = true;
    }

    public CustomDailyRecommendClient(HttpClient httpClient, bool disposeClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClientFactory = () => httpClient;
        _disposeClient = disposeClient;
    }

    public static string NormalizeSource(string? source)
    {
        return (source ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "ytmusic" => "ytmusic",
            "netease" => "netease",
            "kugou" => "kugou",
            _ => "all"
        };
    }

    /// <summary>
    ///     构造最终请求地址：若仅填写主机根地址（如 http://host:port），自动补全 /api/v1/daily-recommend；
    ///     若显式传入 source（all / ytmusic / netease），则写入或覆盖 source 查询参数。
    /// </summary>
    public static Uri BuildRequestUri(string rawUrl, string? source = null)
    {
        var trimmed = (rawUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("自定义每日推荐源地址不能为空。", nameof(rawUrl));

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("自定义每日推荐源地址必须是有效的 http/https URL。", nameof(rawUrl));
        }

        var builder = new UriBuilder(parsed);
        if (string.IsNullOrEmpty(builder.Path) || builder.Path == "/")
            builder.Path = DefaultPath;

        var normalizedSource = string.IsNullOrWhiteSpace(source) ? null : NormalizeSource(source);
        if (!string.IsNullOrEmpty(normalizedSource) && normalizedSource != "kugou")
        {
            var pairs = ParseQueryPairs(builder.Query);
            var updated = false;
            for (var i = 0; i < pairs.Count; i++)
            {
                if (string.Equals(pairs[i].Key, "source", StringComparison.OrdinalIgnoreCase))
                {
                    pairs[i] = ("source", normalizedSource);
                    updated = true;
                    break;
                }
            }

            if (!updated)
                pairs.Add(("source", normalizedSource));

            builder.Query = string.Join("&",
                pairs.Select(static p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        }

        return builder.Uri;
    }

    public async Task<DailyRecommendResponse?> FetchAsync(
        CustomDailyRecommendOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var uri = BuildRequestUri(options.Url, options.Source);
        var timeout = options.Timeout is { TotalMilliseconds: > 0 } customTimeout
            ? customTimeout
            : DefaultTimeout;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var client = _httpClientFactory();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var token = options.BearerToken?.Trim();
            if (!string.IsNullOrWhiteSpace(token))
            {
                if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    token = token[7..].Trim();

                if (!string.IsNullOrWhiteSpace(token))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                throw new HttpRequestException(
                    statusCode == 401
                        ? "鉴权失败（HTTP 401），请检查 Bearer Token 是否正确。"
                        : $"自定义日推源返回异常状态码 HTTP {statusCode}。",
                    null,
                    response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
            var parsed = KgApiResponseParser.Parse<DailyRecommendResponse>(
                doc.RootElement,
                AppJsonContext.Default.DailyRecommendResponse);

            if (parsed == null)
                return null;

            parsed.Songs = parsed.Songs
                .Where(static song => !string.IsNullOrWhiteSpace(song.Hash))
                .ToList();

            return parsed;
        }
        finally
        {
            if (_disposeClient)
                client.Dispose();
        }
    }

    private static List<(string Key, string Value)> ParseQueryPairs(string query)
    {
        var list = new List<(string Key, string Value)>();
        var trimmed = query.TrimStart('?');
        if (string.IsNullOrWhiteSpace(trimmed))
            return list;

        foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=', StringComparison.Ordinal);
            if (idx < 0)
            {
                list.Add((Uri.UnescapeDataString(part), string.Empty));
            }
            else
            {
                var key = Uri.UnescapeDataString(part[..idx]);
                var val = Uri.UnescapeDataString(part[(idx + 1)..]);
                if (!string.IsNullOrEmpty(key))
                    list.Add((key, val));
            }
        }

        return list;
    }
}
