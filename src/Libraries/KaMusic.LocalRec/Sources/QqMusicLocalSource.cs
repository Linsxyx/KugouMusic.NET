using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using KaMusic.LocalRec.Json;
using KaMusic.LocalRec.Models;
using Microsoft.Extensions.Logging;

namespace KaMusic.LocalRec.Sources;

public sealed class QqMusicCredentialData
{
    [JsonPropertyName("musicid")] public string MusicId { get; set; } = string.Empty;
    [JsonPropertyName("musickey")] public string MusicKey { get; set; } = string.Empty;
    [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = string.Empty;
    [JsonPropertyName("refresh_key")] public string RefreshKey { get; set; } = string.Empty;
    [JsonPropertyName("openid")] public string OpenId { get; set; } = string.Empty;
    [JsonPropertyName("unionid")] public string UnionId { get; set; } = string.Empty;
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = string.Empty;
    [JsonPropertyName("login_type")] public int LoginType { get; set; } = 2; // 1 = WeChat, 2 = QQ
    [JsonPropertyName("cookie")] public string Cookie { get; set; } = string.Empty;
    [JsonPropertyName("nickname")] public string Nickname { get; set; } = string.Empty;
    [JsonPropertyName("avatar")] public string Avatar { get; set; } = string.Empty;
    [JsonPropertyName("refreshed_at")] public long RefreshedAt { get; set; }

    public long Gtk => QqMusicLocalSource.Hash33(MusicKey, 5381);

    public string BuildCookieHeader()
    {
        if (!string.IsNullOrWhiteSpace(Cookie) && !string.IsNullOrEmpty(MusicKey) && Cookie.Contains(MusicKey, StringComparison.Ordinal))
            return Cookie;

        var parts = new List<string>(16)
        {
            $"uin={MusicId}",
            $"qqmusic_uin={MusicId}",
            $"musicid={MusicId}",
            $"qm_str_musicid={MusicId}",
            $"qqmusic_key={MusicKey}",
            $"qm_keyst={MusicKey}",
            $"musickey={MusicKey}",
            $"tmeLoginType={LoginType}",
            $"login_type={(LoginType == 1 ? 2 : 1)}"
        };
        if (LoginType == 1) parts.Add($"wxuin={MusicId}");
        if (!string.IsNullOrEmpty(OpenId)) parts.Add($"psrf_qqopenid={OpenId}");
        if (!string.IsNullOrEmpty(UnionId)) parts.Add($"psrf_qqunionid={UnionId}");
        if (!string.IsNullOrEmpty(RefreshToken)) parts.Add($"psrf_qqrefresh_token={RefreshToken}");
        if (!string.IsNullOrEmpty(RefreshKey)) parts.Add($"qm_refresh_key={RefreshKey}");
        if (!string.IsNullOrEmpty(AccessToken)) parts.Add($"psrf_qqaccess_token={AccessToken}");
        return string.Join("; ", parts);
    }
}

/// <summary>
///     QQ Music direct client: WeChat QR & QQ QR login, Cookie/cURL verification, 12h proactive session refresh,
///     and Daily 30 + 私人雷达 + 猜你喜欢 recommendations.
/// </summary>
public sealed partial class QqMusicLocalSource : ILocalRecommendSource
{
    private const string QqUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string WxAppId = "wx48db31d50e334801";
    private const string RpcUrl = "https://u.y.qq.com/cgi-bin/musicu.fcg";
    private const string SignedRpcUrl = "https://u6.y.qq.com/cgi-bin/musics.fcg";

    private static readonly int[] Part1Indexes = [23, 14, 6, 36, 16, 40, 7, 19];
    private static readonly int[] Part2Indexes = [16, 1, 32, 12, 19, 27, 8, 5];
    private static readonly byte[] ScrambleValues =
    [
        89, 39, 179, 150, 218, 82, 58, 252, 177, 52, 186, 123, 120, 64, 242, 133, 143, 161, 121, 179
    ];

    private readonly Func<HttpClient> _httpClientFactory;
    private readonly Func<HttpClient> _noRedirectHttpClientFactory;
    private readonly Action<PlatformCredential>? _onCredentialRefreshed;
    private readonly ILogger? _logger;

    private static readonly SocketsHttpHandler SharedNoRedirectHandler = new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    };

    public QqMusicLocalSource(
        Func<HttpClient> httpClientFactory,
        Action<PlatformCredential>? onCredentialRefreshed = null,
        Func<HttpClient>? noRedirectHttpClientFactory = null,
        ILogger? logger = null)
    {
        _httpClientFactory = httpClientFactory;
        _onCredentialRefreshed = onCredentialRefreshed;
        _noRedirectHttpClientFactory = noRedirectHttpClientFactory ?? (() => new HttpClient(SharedNoRedirectHandler, disposeHandler: false));
        _logger = logger;
    }

    public string Name => LocalRecPlatforms.QqMusic;
    public string DisplayName => LocalRecPlatforms.GetDisplayName(LocalRecPlatforms.QqMusic);

    public static long Hash33(string s, long init = 5381)
    {
        long h = init;
        foreach (var b in Encoding.UTF8.GetBytes(s))
            h = unchecked(h + (h << 5) + b);
        return h & 0x7FFF_FFFF;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "SHA-1 is mandated by the upstream QQ Music zzcSign API protocol.")]
    public static string ZzcSign(string payload)
    {
        var digest = SHA1.HashData(Encoding.UTF8.GetBytes(payload));
        var sha1Hex = Convert.ToHexString(digest); // uppercase 40 chars

        var part1 = new StringBuilder(8);
        foreach (var idx in Part1Indexes)
        {
            if (idx < sha1Hex.Length)
                part1.Append(sha1Hex[idx]);
        }

        var part2 = new StringBuilder(8);
        foreach (var idx in Part2Indexes)
        {
            if (idx < sha1Hex.Length)
                part2.Append(sha1Hex[idx]);
        }

        var scrambled = new byte[20];
        for (var i = 0; i < 20; i++)
            scrambled[i] = (byte)(digest[i] ^ ScrambleValues[i]);

        var b64Raw = Convert.ToBase64String(scrambled);
        var b64Clean = new StringBuilder(b64Raw.Length);
        foreach (var ch in b64Raw)
        {
            if (ch is not '/' and not '+' and not '=')
                b64Clean.Append(ch);
        }

        return $"zzc{part1}{b64Clean}{part2}".ToLowerInvariant();
    }

    public static Dictionary<string, string> ParseCookieMap(string raw)
    {
        var text = (raw ?? string.Empty).Trim();
        var cookieStr = text;

        if (text.StartsWith("curl ", StringComparison.OrdinalIgnoreCase))
        {
            var bm = CurlCookieFlagRegex().Match(text);
            if (bm.Success)
            {
                cookieStr = bm.Groups[1].Success ? bm.Groups[1].Value : bm.Groups[2].Value;
            }
            else
            {
                var hm = CurlCookieHeaderRegex().Match(text);
                if (hm.Success)
                    cookieStr = hm.Groups[1].Success ? hm.Groups[1].Value : hm.Groups[2].Value;
            }
        }
        else if (text.Contains('\n'))
        {
            foreach (var line in text.Split('\n'))
            {
                var colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Trim().Equals("cookie", StringComparison.OrdinalIgnoreCase))
                {
                    cookieStr = line[(colon + 1)..].Trim();
                    break;
                }
            }
        }
        else if (text.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
        {
            cookieStr = text[7..].Trim();
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in cookieStr.Split(';'))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;
            var k = pair[..eq].Trim();
            var v = pair[(eq + 1)..].Trim().Trim('"');
            if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                map[k] = v;
        }

        return map;
    }

    public static string NormalizeUin(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim().TrimStart('o', 'O').TrimStart('0');
        return string.IsNullOrEmpty(trimmed) ? (raw ?? string.Empty).Trim() : trimmed;
    }

    public async Task<QrLoginSession> CreateWeChatQrSessionAsync(CancellationToken ct = default)
    {
        var client = _httpClientFactory();
        var pageUrl =
            $"https://open.weixin.qq.com/connect/qrconnect?appid={WxAppId}&redirect_uri={Uri.EscapeDataString("https://y.qq.com/portal/wx_redirect.html?login_type=2&surl=https://y.qq.com/")}&response_type=code&scope=snsapi_login&state=STATE";

        using var req = new HttpRequestMessage(HttpMethod.Get, pageUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", QqUa);
        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var html = await resp.Content.ReadAsStringAsync(ct);

        var match = WxUuidRegex().Match(html);
        if (!match.Success)
            throw new InvalidOperationException("获取微信登录二维码 uuid 失败。");

        var uuid = match.Groups[1].Value;
        using var imgReq = new HttpRequestMessage(HttpMethod.Get, $"https://open.weixin.qq.com/connect/qrcode/{uuid}");
        imgReq.Headers.TryAddWithoutValidation("User-Agent", QqUa);
        imgReq.Headers.TryAddWithoutValidation("Referer", "https://open.weixin.qq.com/connect/qrconnect");
        using var imgResp = await client.SendAsync(imgReq, ct);
        imgResp.EnsureSuccessStatusCode();
        var imgBytes = await imgResp.Content.ReadAsByteArrayAsync(ct);

        return new QrLoginSession(
            Platform: LocalRecPlatforms.QqMusic,
            LoginMethod: "wx",
            SessionId: uuid,
            QrUrl: $"https://open.weixin.qq.com/connect/qrcode/{uuid}",
            QrImageBytes: imgBytes,
            ExtraToken: uuid,
            CreatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    public async Task<QrLoginSession> CreateQqQrSessionAsync(CancellationToken ct = default)
    {
        var client = _httpClientFactory();
        var randT = Random.Shared.NextDouble().ToString("0.################", CultureInfo.InvariantCulture);
        var url =
            $"https://ssl.ptlogin2.qq.com/ptqrshow?appid=716027609&e=2&l=M&s=3&d=72&v=4&t={randT}&daid=383&pt_3rd_aid=100497308";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", QqUa);
        req.Headers.TryAddWithoutValidation("Referer", "https://xui.ptlogin2.qq.com/");
        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        string? qrsig = null;
        if (resp.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var sc in setCookies)
            {
                var first = sc.Split(';')[0].Trim();
                if (first.StartsWith("qrsig=", StringComparison.Ordinal))
                {
                    qrsig = first[6..];
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(qrsig))
            throw new InvalidOperationException("获取 QQ 登录二维码 qrsig 失败。");

        var imgBytes = await resp.Content.ReadAsByteArrayAsync(ct);
        return new QrLoginSession(
            Platform: LocalRecPlatforms.QqMusic,
            LoginMethod: "qq",
            SessionId: qrsig,
            QrUrl: string.Empty,
            QrImageBytes: imgBytes,
            ExtraToken: qrsig,
            CreatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    public async Task<QrPollResult> PollQrSessionAsync(QrLoginSession session, CancellationToken ct = default)
    {
        return string.Equals(session.LoginMethod, "wx", StringComparison.OrdinalIgnoreCase)
            ? await PollWeChatQrAsync(session.SessionId, ct)
            : await PollQqQrAsync(session.SessionId, ct);
    }

    private async Task<QrPollResult> PollWeChatQrAsync(string uuid, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));

        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var url = $"https://lp.open.weixin.qq.com/connect/l/qrconnect?uuid={Uri.EscapeDataString(uuid)}&_={ts}";
        var client = _httpClientFactory();

        string text;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", QqUa);
            req.Headers.TryAddWithoutValidation("Referer", "https://open.weixin.qq.com/");
            using var resp = await client.SendAsync(req, timeoutCts.Token);
            text = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new QrPollResult(QrPollState.Pending, "等待微信扫码...");
        }

        var match = WxPollRegex().Match(text);
        if (!match.Success)
            return new QrPollResult(QrPollState.Pending, "等待微信扫码...");

        var errCode = int.TryParse(match.Groups[1].Value, out var ec) ? ec : 408;
        var wxCode = match.Groups[2].Value;

        return errCode switch
        {
            408 => new QrPollResult(QrPollState.Pending, "等待微信扫码..."),
            404 => new QrPollResult(QrPollState.Scanned, "已扫码，请在微信点击确认登录..."),
            402 or 403 => new QrPollResult(QrPollState.Expired, "二维码已过期或被拒绝，请点击刷新。"),
            405 when !string.IsNullOrEmpty(wxCode) => await CompleteWeChatLoginAsync(wxCode, ct),
            _ => new QrPollResult(QrPollState.Pending, $"微信状态 {errCode}")
        };
    }

    private async Task<QrPollResult> CompleteWeChatLoginAsync(string wxCode, CancellationToken ct)
    {
        var param = new JsonObject
        {
            ["code"] = wxCode,
            ["strAppid"] = WxAppId
        };
        var extraComm = new JsonObject
        {
            ["tmeLoginType"] = 1,
            ["tmeAppID"] = "qqmusic"
        };
        using var dataDoc = await CallRpcAsync("music.login.LoginServer", "Login", param, null, extraComm, signed: false, ct);
        return await FinishRpcLoginAsync(dataDoc.RootElement, loginType: 1, ct);
    }

    private async Task<QrPollResult> PollQqQrAsync(string qrsig, CancellationToken ct)
    {
        var ptqrtoken = Hash33(qrsig, 0).ToString(CultureInfo.InvariantCulture);
        var action = $"0-0-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        var url =
            $"https://ssl.ptlogin2.qq.com/ptqrlogin?u1={Uri.EscapeDataString("https://graph.qq.com/oauth2.0/login_jump")}&ptqrtoken={ptqrtoken}&ptredirect=0&h=1&t=1&g=1&from_ui=1&ptlang=2052&action={action}&js_ver=20102616&js_type=1&pt_uistyle=40&aid=716027609&daid=383&pt_3rd_aid=100497308&has_onekey=1";

        var client = _httpClientFactory();
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", QqUa);
        req.Headers.TryAddWithoutValidation("Referer", "https://xui.ptlogin2.qq.com/");
        req.Headers.TryAddWithoutValidation("Cookie", $"qrsig={qrsig}");
        using var resp = await client.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);

        var cbMatch = PtuiCbRegex().Match(text);
        if (!cbMatch.Success)
            return new QrPollResult(QrPollState.Error, "无法解析 QQ 二维码响应。");

        var args = SingleQuotedArgRegex().Matches(cbMatch.Groups[1].Value)
            .Select(static m => m.Groups[1].Value)
            .ToArray();
        var code = args.Length > 0 && int.TryParse(args[0], out var c) ? c : -1;

        return code switch
        {
            66 => new QrPollResult(QrPollState.Pending, "等待手机 QQ 扫码..."),
            67 => new QrPollResult(QrPollState.Scanned, "已扫码，请在手机 QQ 点击确认登录..."),
            65 or 68 => new QrPollResult(QrPollState.Expired, "二维码已过期或已取消，请点击刷新。"),
            0 => await CompleteQqLoginAsync(args.Length > 2 ? args[2] : string.Empty, ct),
            _ => new QrPollResult(QrPollState.Pending, $"QQ 扫码状态 {code}")
        };
    }

    private async Task<QrPollResult> CompleteQqLoginAsync(string jumpUrl, CancellationToken ct)
    {
        var sigxMatch = PtSigxRegex().Match(jumpUrl);
        var uinMatch = UinParamRegex().Match(jumpUrl);
        if (!sigxMatch.Success || !uinMatch.Success)
            return new QrPollResult(QrPollState.Error, "QQ 扫码跳转缺少 ptsigx 或 uin 参数。");

        var sigx = sigxMatch.Groups[1].Value;
        var uin = uinMatch.Groups[1].Value;
        var noRedirectClient = _noRedirectHttpClientFactory();

        var checkUrl =
            $"https://ssl.ptlogin2.graph.qq.com/check_sig?uin={Uri.EscapeDataString(uin)}&pttype=1&service=ptqrlogin&nodirect=0&ptsigx={Uri.EscapeDataString(sigx)}&s_url={Uri.EscapeDataString("https://graph.qq.com/oauth2.0/login_jump")}&ptlang=2052&ptredirect=100&aid=716027609&daid=383&j_later=0&low_login_hour=0&regmaster=0&pt_login_type=3&pt_aid=0&pt_aaid=16&pt_light=0&pt_3rd_aid=100497308";
        using var checkReq = new HttpRequestMessage(HttpMethod.Get, checkUrl);
        checkReq.Headers.TryAddWithoutValidation("User-Agent", QqUa);
        checkReq.Headers.TryAddWithoutValidation("Referer", "https://xui.ptlogin2.qq.com/");
        using var checkResp = await noRedirectClient.SendAsync(checkReq, ct);

        var ckPairs = new List<string>();
        var pSkey = string.Empty;
        if (checkResp.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var raw in setCookies)
            {
                var semi = raw.IndexOf(';');
                var kv = (semi >= 0 ? raw[..semi] : raw).Trim();
                if (kv.StartsWith("p_skey=", StringComparison.Ordinal) && kv.Length > 7)
                    pSkey = kv[7..];
                if (kv.Contains('=') && !kv.EndsWith('='))
                    ckPairs.Add(kv);
            }
        }

        if (string.IsNullOrEmpty(pSkey))
            return new QrPollResult(QrPollState.Error, "QQ 登录换取 p_skey 失败。");

        var gtk = Hash33(pSkey, 5381).ToString(CultureInfo.InvariantCulture);
        var authTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var uiId = Guid.NewGuid().ToString("N");

        using var authReq = new HttpRequestMessage(HttpMethod.Post, "https://graph.qq.com/oauth2.0/authorize");
        authReq.Headers.TryAddWithoutValidation("User-Agent", QqUa);
        authReq.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", ckPairs));
        authReq.Content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("response_type", "code"),
            new KeyValuePair<string, string>("client_id", "100497308"),
            new KeyValuePair<string, string>("redirect_uri", "https://y.qq.com/portal/wx_redirect.html?login_type=1&surl=https://y.qq.com/"),
            new KeyValuePair<string, string>("scope", "get_user_info,get_app_friends"),
            new KeyValuePair<string, string>("state", "state"),
            new KeyValuePair<string, string>("switch", ""),
            new KeyValuePair<string, string>("from_ptlogin", "1"),
            new KeyValuePair<string, string>("src", "1"),
            new KeyValuePair<string, string>("update_auth", "1"),
            new KeyValuePair<string, string>("openapi", "1010_1030"),
            new KeyValuePair<string, string>("g_tk", gtk),
            new KeyValuePair<string, string>("auth_time", authTime),
            new KeyValuePair<string, string>("ui", uiId)
        ]);
        using var authResp = await noRedirectClient.SendAsync(authReq, ct);

        var location = authResp.Headers.Location?.ToString() ?? string.Empty;
        var codeMatch = OAuthCodeRegex().Match(location);
        if (!codeMatch.Success)
            return new QrPollResult(QrPollState.Error, "QQ OAuth 换取授权码失败。");

        var oauthCode = codeMatch.Groups[1].Value;
        var param = new JsonObject { ["code"] = oauthCode };
        var extraComm = new JsonObject { ["tmeLoginType"] = 2, ["tmeAppID"] = "qqmusic" };
        using var dataDoc = await CallRpcAsync("QQConnectLogin.LoginServer", "QQLogin", param, null, extraComm, signed: false, ct);
        return await FinishRpcLoginAsync(dataDoc.RootElement, loginType: 2, ct);
    }

    private async Task<QrPollResult> FinishRpcLoginAsync(JsonElement data, int loginType, CancellationToken ct)
    {
        var rawId = FirstStr(data, "str_musicid", "musicid", "uin");
        var key = FirstStr(data, "musickey", "qqmusic_key", "qm_keyst");
        if (string.IsNullOrEmpty(rawId) || string.IsNullOrEmpty(key))
            return new QrPollResult(QrPollState.Error, "QQ 音乐登录响应缺少 musicid 或 musickey。");

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var credData = new QqMusicCredentialData
        {
            MusicId = NormalizeUin(rawId),
            MusicKey = key,
            RefreshToken = FirstStr(data, "refresh_token", "refreshToken") ?? string.Empty,
            RefreshKey = FirstStr(data, "refresh_key", "refreshKey") ?? string.Empty,
            OpenId = FirstStr(data, "openid", "openId") ?? string.Empty,
            UnionId = FirstStr(data, "unionid", "unionId") ?? string.Empty,
            AccessToken = FirstStr(data, "access_token", "accessToken") ?? string.Empty,
            LoginType = loginType,
            Nickname = FirstStr(data, "nick") ?? string.Empty,
            Avatar = FirstStr(data, "headimgurl", "headpic") ?? string.Empty,
            RefreshedAt = now
        };
        credData.Cookie = credData.BuildCookieHeader();

        try
        {
            var (nick, avatar) = await FetchProfileAsync(credData, ct);
            if (!string.IsNullOrWhiteSpace(nick)) credData.Nickname = nick;
            if (!string.IsNullOrWhiteSpace(avatar)) credData.Avatar = avatar;
        }
        catch
        {
            // Keep nickname returned from login RPC if profile endpoint fails
        }

        var display = string.IsNullOrWhiteSpace(credData.Nickname) ? $"QQ用户 {credData.MusicId}" : credData.Nickname;
        var platformCred = WrapCredential(credData, display);
        return new QrPollResult(
            QrPollState.Confirmed,
            $"{(loginType == 1 ? "微信" : "QQ")}登录成功：{display}",
            Credential: platformCred,
            AccountName: display);
    }

    public async Task<CredentialVerifyResult> VerifyCredentialAsync(string rawInput, CancellationToken ct = default)
    {
        var map = ParseCookieMap(rawInput);
        var rawUin = FirstMapValue(map, "uin", "wxuin", "qqmusic_uin", "musicid", "qm_str_musicid");
        var musickey = FirstMapValue(map, "qqmusic_key", "qm_keyst", "musickey");

        if (string.IsNullOrEmpty(rawUin) || string.IsNullOrEmpty(musickey))
        {
            return new CredentialVerifyResult(
                false,
                string.Empty,
                "Cookie 中缺少 uin/wxuin 或 qqmusic_key/qm_keyst，请从登录后的 y.qq.com 复制完整 Cookie 或 cURL。",
                null);
        }

        var loginType = (map.TryGetValue("tmeLoginType", out var tlt) && tlt == "1")
                        || (map.TryGetValue("login_type", out var lt) && lt == "2")
                        || map.ContainsKey("wxuin")
            ? 1
            : 2;

        var credData = new QqMusicCredentialData
        {
            MusicId = NormalizeUin(rawUin),
            MusicKey = musickey,
            RefreshToken = FirstMapValue(map, "psrf_qqrefresh_token", "wxrefresh_token", "refresh_token"),
            RefreshKey = FirstMapValue(map, "qm_refresh_key", "refresh_key"),
            OpenId = FirstMapValue(map, "psrf_qqopenid", "wxopenid", "openid"),
            UnionId = FirstMapValue(map, "psrf_qqunionid", "unionid"),
            AccessToken = FirstMapValue(map, "psrf_qqaccess_token", "access_token"),
            LoginType = loginType,
            RefreshedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        credData.Cookie = credData.BuildCookieHeader();

        try
        {
            var (nick, avatar) = await FetchProfileAsync(credData, ct);
            credData.Nickname = nick;
            credData.Avatar = avatar;
            var wrapped = WrapCredential(credData, nick);
            return new CredentialVerifyResult(true, nick, $"已验证 QQ 音乐账号：{nick}", wrapped);
        }
        catch (Exception ex)
        {
            return new CredentialVerifyResult(false, string.Empty, ex.Message, null);
        }
    }

    public async Task<SourceFetchResult> FetchAsync(
        PlatformCredential credential,
        SourceFetchContext ctx,
        CancellationToken ct = default)
    {
        var credData = UnwrapCredential(credential);
        if (credData == null || string.IsNullOrWhiteSpace(credData.MusicId) || string.IsNullOrWhiteSpace(credData.MusicKey))
            throw new InvalidOperationException("QQ 音乐凭证无效，请重新绑定。");

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now - credData.RefreshedAt > 12 * 3600)
        {
            try
            {
                var refreshed = await TryRefreshSessionAsync(credData, ct);
                if (refreshed != null)
                {
                    credData = refreshed;
                    var wrapped = WrapCredential(credData, string.IsNullOrWhiteSpace(credData.Nickname) ? credential.AccountName : credData.Nickname);
                    _onCredentialRefreshed?.Invoke(wrapped);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "QQ 音乐会话主动续期失败，继续使用现有凭证重试。");
            }
        }

        var fresh = new List<SourceTrack>();
        var stale = new List<SourceTrack>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var feeds = new List<string>();
        var subErrors = new List<string>();
        var filteredRecent = 0;

        bool PushTrack(SourceTrack tr)
        {
            if (!seen.Add(tr.ExternalId))
                return false;
            if (ctx.RecentSourceIds.Contains(tr.ExternalId))
            {
                filteredRecent++;
                stale.Add(tr);
                return false;
            }
            fresh.Add(tr);
            return true;
        }

        // 1. Home Feed -> Daily 30 ("每日30首")
        try
        {
            var param = new JsonObject
            {
                ["direction"] = 0,
                ["page"] = 1,
                ["s_num"] = 0,
                ["v_cache"] = new JsonArray()
            };
            using var homeDoc = await CallRpcAsync("music.recommend.RecommendFeed", "get_recommend_feed", param, credData, null, signed: false, ct);
            var dailyId = FindDaily30PlaylistId(homeDoc.RootElement);
            if (!string.IsNullOrEmpty(dailyId))
            {
                var songs = await FetchPlaylistSongsAsync(credData, dailyId, "每日30首", ct);
                var added = 0;
                foreach (var tr in songs)
                {
                    if (PushTrack(tr)) added++;
                    if (added >= 25) break;
                }
                if (added > 0) feeds.Add("每日30首");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            subErrors.Add($"每日30首:{ex.Message}");
            _logger?.LogWarning(ex, "QQ 音乐拉取「每日30首」失败，继续尝试其他推荐源。");
        }

        // 2. Radar Recommend ("私人雷达")
        try
        {
            var param = new JsonObject
            {
                ["Page"] = 1,
                ["ReqType"] = 0,
                ["FavSongs"] = new JsonArray(),
                ["EntranceSongs"] = new JsonArray()
            };
            using var radarDoc = await CallRpcAsync("music.recommend.TrackRelationServer", "GetRadarSong", param, credData, null, signed: false, ct);
            var added = 0;
            if (radarDoc.RootElement.TryGetProperty("VecSongs", out var vecSongs) && vecSongs.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in vecSongs.EnumerateArray())
                {
                    var node = item.TryGetProperty("Track", out var tNode) ? tNode : item;
                    var tr = ParseQqSong(node, "私人雷达", "来自 QQ 音乐 · 私人雷达");
                    if (tr != null && PushTrack(tr))
                    {
                        added++;
                        if (added >= 15) break;
                    }
                }
            }
            if (added > 0) feeds.Add("私人雷达");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            subErrors.Add($"私人雷达:{ex.Message}");
            _logger?.LogWarning(ex, "QQ 音乐拉取「私人雷达」失败，继续尝试其他推荐源。");
        }

        // 3. Guess You Like ("猜你喜欢")
        try
        {
            var param = new JsonObject
            {
                ["id"] = 99,
                ["num"] = 20,
                ["from"] = 0,
                ["scene"] = 0,
                ["song_ids"] = new JsonArray()
            };
            using var radioDoc = await CallRpcAsync("music.radioProxy.MbTrackRadioSvr", "get_radio_track", param, credData, null, signed: false, ct);
            var added = 0;
            if (radioDoc.RootElement.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tracks.EnumerateArray())
                {
                    var tr = ParseQqSong(item, "猜你喜欢", "来自 QQ 音乐 · 猜你喜欢");
                    if (tr != null && PushTrack(tr))
                    {
                        added++;
                        if (added >= 15) break;
                    }
                }
            }
            if (added > 0) feeds.Add("猜你喜欢");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            subErrors.Add($"猜你喜欢:{ex.Message}");
            _logger?.LogWarning(ex, "QQ 音乐拉取「猜你喜欢」失败。");
        }

        var target = ctx.MaxTracks + 5;
        if (fresh.Count < target)
            fresh.AddRange(stale.Take(target - fresh.Count));
        if (fresh.Count > target)
            fresh.RemoveRange(target, fresh.Count - target);

        string? diagNote = null;
        if (fresh.Count == 0)
            diagNote = subErrors.Count > 0 ? $"subErrors=[{string.Join("; ", subErrors)}]" : "所有子推荐源均返回 0 首";

        return new SourceFetchResult(Name, DisplayName, fresh, "authenticated", feeds, filteredRecent, diagNote);
    }

    private async Task<QqMusicCredentialData?> TryRefreshSessionAsync(QqMusicCredentialData cred, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(cred.RefreshToken) && string.IsNullOrEmpty(cred.RefreshKey))
            return null;

        var param = new JsonObject
        {
            ["openid"] = cred.OpenId,
            ["refresh_token"] = cred.RefreshToken,
            ["musickey"] = cred.MusicKey,
            ["refresh_key"] = cred.RefreshKey,
            ["loginMode"] = 2
        };
        if (cred.LoginType == 1)
        {
            param["str_musicid"] = cred.MusicId;
            param["unionid"] = cred.UnionId;
        }
        else if (ulong.TryParse(cred.MusicId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uidNum))
        {
            param["musicid"] = uidNum;
            param["access_token"] = cred.AccessToken;
        }

        var extraComm = new JsonObject
        {
            ["tmeLoginType"] = cred.LoginType,
            ["tmeAppID"] = "qqmusic"
        };
        using var doc = await CallRpcAsync("music.login.LoginServer", "Login", param, cred, extraComm, signed: false, ct);
        var root = doc.RootElement;
        var newKey = FirstStr(root, "musickey", "qqmusic_key", "qm_keyst");
        if (string.IsNullOrEmpty(newKey))
            return null;

        var updated = new QqMusicCredentialData
        {
            MusicId = cred.MusicId,
            MusicKey = newKey,
            RefreshToken = FirstStr(root, "refresh_token", "refreshToken") ?? cred.RefreshToken,
            RefreshKey = FirstStr(root, "refresh_key", "refreshKey") ?? cred.RefreshKey,
            OpenId = cred.OpenId,
            UnionId = cred.UnionId,
            AccessToken = cred.AccessToken,
            LoginType = cred.LoginType,
            Nickname = cred.Nickname,
            Avatar = cred.Avatar,
            RefreshedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        updated.Cookie = updated.BuildCookieHeader();
        return updated;
    }

    private async Task<(string Nick, string Avatar)> FetchProfileAsync(QqMusicCredentialData cred, CancellationToken ct)
    {
        var uin = Uri.EscapeDataString(cred.MusicId);
        var url =
            $"https://c.y.qq.com/rsc/fcgi-bin/fcg_get_profile_homepage.fcg?loginUin={uin}&hostUin=0&format=json&inCharset=utf8&outCharset=utf-8&notice=0&platform=yqq&needNewCode=0&cid=205360838&ct=20&userid={uin}&g_tk={cred.Gtk}&reqfrom=1&reqtype=0";

        var client = _httpClientFactory();
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", QqUa);
        req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
        req.Headers.TryAddWithoutValidation("Cookie", cred.BuildCookieHeader());

        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var code = root.TryGetProperty("code", out var c) && c.TryGetInt64(out var ci) ? ci : -1;
        if (code != 0)
            throw new InvalidOperationException($"QQ 音乐 Cookie 校验失败 (code={code})。");

        var nick = string.Empty;
        var avatar = string.Empty;
        if (root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("creator", out var creator)
            && creator.ValueKind == JsonValueKind.Object)
        {
            nick = FirstStr(creator, "nick") ?? string.Empty;
            avatar = FirstStr(creator, "headpic") ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(nick))
            throw new InvalidOperationException("未获取到 QQ 音乐用户信息，Cookie 可能无效或已过期。");

        return (nick, avatar);
    }

    private async Task<List<SourceTrack>> FetchPlaylistSongsAsync(
        QqMusicCredentialData cred,
        string disstid,
        string feedName,
        CancellationToken ct)
    {
        var uin = Uri.EscapeDataString(cred.MusicId);
        var url =
            $"https://c.y.qq.com/qzone/fcg-bin/fcg_ucc_getcdinfo_byids_cp.fcg?type=1&json=1&utf8=1&onlysong=0&disstid={Uri.EscapeDataString(disstid)}&format=json&g_tk={cred.Gtk}&loginUin={uin}&hostUin=0&inCharset=utf8&outCharset=utf-8&notice=0&platform=yqq&needNewCode=0";

        try
        {
            var client = _httpClientFactory();
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", QqUa);
            req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
            req.Headers.TryAddWithoutValidation("Cookie", cred.BuildCookieHeader());
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger?.LogWarning("QQ 音乐歌单详情返回非成功状态码: disstid={DisstId}, status={StatusCode}", disstid, (int)resp.StatusCode);
                return [];
            }

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("cdlist", out var cdlist)
                || cdlist.ValueKind != JsonValueKind.Array
                || cdlist.GetArrayLength() == 0)
                return [];

            var first = cdlist[0];
            if (!first.TryGetProperty("songlist", out var songlist) || songlist.ValueKind != JsonValueKind.Array)
                return [];

            var list = new List<SourceTrack>();
            foreach (var item in songlist.EnumerateArray())
            {
                var tr = ParseQqSong(item, feedName, $"来自 QQ 音乐 · {feedName}");
                if (tr != null) list.Add(tr);
            }
            return list;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "QQ 音乐拉取歌单歌曲失败: disstid={DisstId}, feed={Feed}", disstid, feedName);
            return [];
        }
    }

    private async Task<JsonDocument> CallRpcAsync(
        string module,
        string method,
        JsonObject param,
        QqMusicCredentialData? cred,
        JsonObject? extraComm,
        bool signed,
        CancellationToken ct)
    {
        var comm = new JsonObject
        {
            ["ct"] = 24,
            ["cv"] = 0,
            ["platform"] = "yqq",
            ["format"] = "json",
            ["uin"] = cred?.MusicId ?? "0"
        };
        if (cred != null)
        {
            comm["g_tk"] = cred.Gtk;
            comm["authst"] = cred.MusicKey;
            comm["tmeAppID"] = "qqmusic";
            comm["tmeLoginType"] = cred.LoginType;
        }
        if (extraComm != null)
        {
            foreach (var kv in extraComm)
                comm[kv.Key] = kv.Value?.DeepClone();
        }

        var rootObj = new JsonObject
        {
            ["comm"] = comm,
            ["req"] = new JsonObject
            {
                ["module"] = module,
                ["method"] = method,
                ["param"] = param
            }
        };

        var payload = rootObj.ToJsonString();
        var url = signed
            ? $"{SignedRpcUrl}?_={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}&sign={ZzcSign(payload)}"
            : RpcUrl;

        var client = _httpClientFactory();
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("User-Agent", QqUa);
        req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
        req.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        if (cred != null)
            req.Headers.TryAddWithoutValidation("Cookie", cred.BuildCookieHeader());
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var rootCode = root.TryGetProperty("code", out var rc) && rc.TryGetInt64(out var rci) ? rci : 0;
        if (rootCode != 0)
            throw new InvalidOperationException($"QQ 音乐网关错误 (code={rootCode})。");

        if (!root.TryGetProperty("req", out var reqObj) || reqObj.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"QQ 音乐 RPC 缺少 req 节点 ({module}.{method})。");

        var reqCode = reqObj.TryGetProperty("code", out var rqc) && rqc.TryGetInt64(out var rqci) ? rqci : 0;
        if (reqCode != 0)
            throw new InvalidOperationException($"QQ 音乐 {module}.{method} 返回异常 (code={reqCode})。");

        var dataJson = reqObj.TryGetProperty("data", out var d) ? d.GetRawText() : "{}";
        return JsonDocument.Parse(dataJson);
    }

    private static PlatformCredential WrapCredential(QqMusicCredentialData data, string accountName)
    {
        var json = JsonSerializer.Serialize(data, LocalRecJsonContext.Default.QqMusicCredentialData);
        return new PlatformCredential
        {
            Platform = LocalRecPlatforms.QqMusic,
            RawSecret = json,
            AccountName = accountName,
            UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            LastRefreshUnix = data.RefreshedAt
        };
    }

    private static QqMusicCredentialData? UnwrapCredential(PlatformCredential cred)
    {
        var raw = (cred.RawSecret ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
            return null;

        if (raw.StartsWith('{'))
        {
            try
            {
                return JsonSerializer.Deserialize(raw, LocalRecJsonContext.Default.QqMusicCredentialData);
            }
            catch
            {
            }
        }

        var map = ParseCookieMap(raw);
        var rawUin = FirstMapValue(map, "uin", "wxuin", "qqmusic_uin", "musicid", "qm_str_musicid");
        var key = FirstMapValue(map, "qqmusic_key", "qm_keyst", "musickey");
        if (string.IsNullOrEmpty(rawUin) || string.IsNullOrEmpty(key))
            return null;

        var data = new QqMusicCredentialData
        {
            MusicId = NormalizeUin(rawUin),
            MusicKey = key,
            LoginType = map.ContainsKey("wxuin") ? 1 : 2,
            RefreshedAt = cred.LastRefreshUnix
        };
        data.Cookie = data.BuildCookieHeader();
        return data;
    }

    private static string? FindDaily30PlaylistId(JsonElement home)
    {
        if (!home.TryGetProperty("v_shelf", out var shelves) || shelves.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var shelf in shelves.EnumerateArray())
        {
            if (!shelf.TryGetProperty("v_niche", out var niches) || niches.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var niche in niches.EnumerateArray())
            {
                if (!niche.TryGetProperty("v_card", out var cards) || cards.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var card in cards.EnumerateArray())
                {
                    var title = FirstStr(card, "title", "rcmdcontent", "sub_title") ?? string.Empty;
                    if (title.Contains("每日30", StringComparison.Ordinal) || title.Contains("每日推荐", StringComparison.Ordinal))
                    {
                        var id = FirstStr(card, "id", "content_id", "tid");
                        if (!string.IsNullOrEmpty(id) && id.All(char.IsAsciiDigit))
                            return id;
                    }
                }
            }
        }

        return null;
    }

    private static SourceTrack? ParseQqSong(JsonElement node, string feedName, string reason)
    {
        var extId = FirstStr(node, "mid", "songmid") ?? FirstStr(node, "id", "songid");
        var title = FirstStr(node, "title", "name", "songname");
        if (string.IsNullOrWhiteSpace(extId) || string.IsNullOrWhiteSpace(title))
            return null;

        var artists = new List<string>();
        if (node.TryGetProperty("singer", out var singers) && singers.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in singers.EnumerateArray())
            {
                var name = FirstStr(s, "name");
                if (!string.IsNullOrWhiteSpace(name))
                    artists.Add(name);
            }
        }

        var album = string.Empty;
        var albumMid = string.Empty;
        if (node.TryGetProperty("album", out var al) && al.ValueKind == JsonValueKind.Object)
        {
            album = FirstStr(al, "name", "title") ?? string.Empty;
            albumMid = FirstStr(al, "mid") ?? string.Empty;
        }
        else
        {
            album = FirstStr(node, "albumname") ?? string.Empty;
            albumMid = FirstStr(node, "albummid") ?? string.Empty;
        }

        var dur = node.TryGetProperty("interval", out var iv) && iv.TryGetInt32(out var d) ? d : 0;
        var cover = string.IsNullOrEmpty(albumMid)
            ? string.Empty
            : $"https://y.gtimg.cn/music/photo_new/T002R500x500M000{albumMid}.jpg";

        return new SourceTrack
        {
            Platform = LocalRecPlatforms.QqMusic,
            ExternalId = extId,
            Title = title,
            Artists = artists,
            Album = album,
            DurationSec = dur,
            CoverUrl = cover,
            FeedName = feedName,
            Reason = reason
        };
    }

    private static string? FirstStr(JsonElement obj, params string[] keys)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var k in keys)
        {
            if (!obj.TryGetProperty(k, out var v))
                continue;
            if (v.ValueKind == JsonValueKind.String)
            {
                var s = (v.GetString() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(s))
                    return s;
            }
            else if (v.ValueKind == JsonValueKind.Number)
            {
                return v.GetRawText();
            }
        }

        return null;
    }

    private static string FirstMapValue(Dictionary<string, string> map, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (map.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
                return val;
        }
        return string.Empty;
    }

    [GeneratedRegex(@"(?s)(?:-b|--cookie)\s+(?:'([^']*)'|""([^""]*)"")", RegexOptions.CultureInvariant)]
    private static partial Regex CurlCookieFlagRegex();

    [GeneratedRegex(@"(?si)(?:-H|--header)\s+(?:'cookie:\s*([^']*)'|""cookie:\s*([^""]*)"")", RegexOptions.CultureInvariant)]
    private static partial Regex CurlCookieHeaderRegex();

    [GeneratedRegex(@"uuid=([^""&]+)", RegexOptions.CultureInvariant)]
    private static partial Regex WxUuidRegex();

    [GeneratedRegex(@"window\.wx_errcode=(\d+);window\.wx_code='([^']*)'", RegexOptions.CultureInvariant)]
    private static partial Regex WxPollRegex();

    [GeneratedRegex(@"ptuiCB\((.*?)\)", RegexOptions.CultureInvariant)]
    private static partial Regex PtuiCbRegex();

    [GeneratedRegex(@"'((?:\\.|[^'])*)'", RegexOptions.CultureInvariant)]
    private static partial Regex SingleQuotedArgRegex();

    [GeneratedRegex(@"(?:\?|&)ptsigx=([^&]+)", RegexOptions.CultureInvariant)]
    private static partial Regex PtSigxRegex();

    [GeneratedRegex(@"(?:\?|&)uin=([^&]+)", RegexOptions.CultureInvariant)]
    private static partial Regex UinParamRegex();

    [GeneratedRegex(@"(?:\?|&)code=([^&]+)", RegexOptions.CultureInvariant)]
    private static partial Regex OAuthCodeRegex();
}
