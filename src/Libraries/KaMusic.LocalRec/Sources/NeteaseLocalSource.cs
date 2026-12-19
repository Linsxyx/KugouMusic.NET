using System.Globalization;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Qr;

namespace KaMusic.LocalRec.Sources;

/// <summary>
///     NetEase Cloud Music WEAPI direct client (QR login, Cookie verification, daily recommendations).
///     Ported faithfully from kamusic-rec/src/sources/netease.rs with zero external dependencies and full AOT safety.
/// </summary>
public sealed partial class NeteaseLocalSource(Func<HttpClient> httpClientFactory) : ILocalRecommendSource
{
    private const string PresetKey = "0CoJUm6Qyw8W8jud";
    private const string IvText = "0102030405060708";
    private const string Base62Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private const string RsaModulusHex =
        "00e0b509f6259df8642dbc35662901477df22677ec152b5ff68ace615bb7b725152b3ab17a876aea8a5aa76d2e417629ec4ee341f56135fccf695280104e0312ecbda92557c93870114af6c9d05c4f7f0c3685b7a46bee255932575cce10b424d813cfe4875d3e82047b97ddef52741d546b8e289dc6935b3ece0462db0a22b8e7";

    private const string DefaultUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly byte[] PresetKeyBytes = Encoding.ASCII.GetBytes(PresetKey);
    private static readonly byte[] IvBytes = Encoding.ASCII.GetBytes(IvText);
    private static readonly BigInteger RsaModulus = ParseUnsignedBigEndianHex(RsaModulusHex);
    private static readonly BigInteger RsaExponent = new(0x10001);

    public string Name => LocalRecPlatforms.Netease;
    public string DisplayName => LocalRecPlatforms.GetDisplayName(LocalRecPlatforms.Netease);

    public static (string Params, string EncSecKey) WeapiEncrypt(string jsonText, string? fixedSecretKey = null)
    {
        var secretKey = fixedSecretKey ?? GenerateSecretKey16();
        var secretKeyBytes = Encoding.ASCII.GetBytes(secretKey);

        var firstEnc = AesCbcEncryptToBase64(Encoding.UTF8.GetBytes(jsonText), PresetKeyBytes, IvBytes);
        var paramsEnc = AesCbcEncryptToBase64(Encoding.UTF8.GetBytes(firstEnc), secretKeyBytes, IvBytes);

        var revBytes = new byte[secretKeyBytes.Length];
        for (var i = 0; i < secretKeyBytes.Length; i++)
            revBytes[i] = secretKeyBytes[secretKeyBytes.Length - 1 - i];

        var m = new BigInteger(revBytes, isUnsigned: true, isBigEndian: true);
        var c = BigInteger.ModPow(m, RsaExponent, RsaModulus);
        var hex = Convert.ToHexStringLower(c.ToByteArray(isUnsigned: true, isBigEndian: true));
        if (hex.Length < 256)
            hex = hex.PadLeft(256, '0');

        return (paramsEnc, hex);
    }

    public static string NormalizeCookieInput(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return string.Empty;

        // Handle Copy as cURL or raw Request Headers containing a Cookie line
        var cookieHeaderMatch = CookieHeaderRegex().Match(trimmed);
        if (cookieHeaderMatch.Success)
            trimmed = cookieHeaderMatch.Groups[1].Value.Trim().Trim('\'', '"');

        // Strip leading "Cookie:" if user pasted single header line
        if (trimmed.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[7..].Trim();

        // If user pasted bare MUSIC_U value without key=value syntax
        if (!trimmed.Contains('=') && trimmed.Length >= 32)
            trimmed = $"MUSIC_U={trimmed}";

        var hasOs = trimmed.Contains("os=", StringComparison.OrdinalIgnoreCase);
        var hasAppver = trimmed.Contains("appver=", StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder(trimmed.TrimEnd(';', ' '));
        if (!hasOs)
            sb.Append("; os=pc");
        if (!hasAppver)
            sb.Append("; appver=2.9.7");

        return sb.ToString();
    }

    public async Task<QrLoginSession> CreateQrSessionAsync(CancellationToken ct = default)
    {
        var (doc, _) = await WeapiPostAsync(
            "https://music.163.com/weapi/login/qrcode/unikey",
            "{\"type\":1}",
            cookie: null,
            ct);

        using (doc)
        {
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
            var unikey = root.TryGetProperty("unikey", out var u) ? u.GetString() : null;
            if (code != 200 || string.IsNullOrWhiteSpace(unikey))
                throw new InvalidOperationException($"获取网易云二维码失败 (code={code})");

            var qrUrl = $"https://music.163.com/login?codekey={unikey}";
            var pngBytes = QrPngEncoder.EncodeToPng(qrUrl, pixelsPerModule: 8, quietZoneModules: 4);
            return new QrLoginSession(
                Platform: LocalRecPlatforms.Netease,
                LoginMethod: "netease_qr",
                SessionId: unikey,
                QrUrl: qrUrl,
                QrImageBytes: pngBytes,
                ExtraToken: unikey,
                CreatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
    }

    public async Task<QrPollResult> PollQrSessionAsync(QrLoginSession session, CancellationToken ct = default)
    {
        var payload = $"{{\"key\":\"{EscapeJson(session.SessionId)}\",\"type\":1}}";
        var (doc, setCookies) = await WeapiPostAsync(
            "https://music.163.com/weapi/login/qrcode/client/login",
            payload,
            cookie: null,
            ct);

        using (doc)
        {
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
            var msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty : string.Empty;
            var nickname = root.TryGetProperty("nickname", out var n) ? n.GetString() ?? string.Empty : string.Empty;

            return code switch
            {
                800 => new QrPollResult(QrPollState.Expired, "二维码已过期，请点击刷新。"),
                801 => new QrPollResult(QrPollState.Pending, "等待网易云音乐 App 扫码..."),
                802 => new QrPollResult(
                    QrPollState.Scanned,
                    string.IsNullOrWhiteSpace(nickname)
                        ? "已扫码，请在手机上点击确认登录..."
                        : $"已扫码（{nickname}），请在手机上点击确认..."),
                803 => await FinalizeQrLoginAsync(setCookies, nickname, ct),
                _ => new QrPollResult(QrPollState.Error, string.IsNullOrWhiteSpace(msg) ? $"扫码状态异常 (code={code})" : msg)
            };
        }
    }

    private async Task<QrPollResult> FinalizeQrLoginAsync(
        IReadOnlyList<string> setCookies,
        string fallbackNickname,
        CancellationToken ct)
    {
        var parts = new List<string>();
        foreach (var raw in setCookies)
        {
            var semi = raw.IndexOf(';');
            var kv = (semi >= 0 ? raw[..semi] : raw).Trim();
            if (!string.IsNullOrEmpty(kv) && kv.Contains('='))
                parts.Add(kv);
        }

        if (parts.Count == 0)
            return new QrPollResult(QrPollState.Error, "登录成功但未收到 Cookie，请重试。");

        var normalizedCookie = NormalizeCookieInput(string.Join("; ", parts));
        var verify = await VerifyCredentialAsync(normalizedCookie, ct);
        var accountName = verify.Ok && !string.IsNullOrWhiteSpace(verify.AccountName)
            ? verify.AccountName
            : (string.IsNullOrWhiteSpace(fallbackNickname) ? "网易云用户" : fallbackNickname);

        var cred = new PlatformCredential
        {
            Platform = LocalRecPlatforms.Netease,
            RawSecret = normalizedCookie,
            AccountName = accountName,
            UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        return new QrPollResult(
            QrPollState.Confirmed,
            $"绑定成功：{accountName}",
            Credential: cred,
            AccountName: accountName);
    }

    public async Task<CredentialVerifyResult> VerifyCredentialAsync(string rawInput, CancellationToken ct = default)
    {
        var cookie = NormalizeCookieInput(rawInput);
        if (!cookie.Contains("MUSIC_U=", StringComparison.OrdinalIgnoreCase))
            return new CredentialVerifyResult(false, string.Empty, "Cookie 中缺少 MUSIC_U，请完整粘贴登录后的 Cookie。", null);

        try
        {
            var (doc, _) = await WeapiPostAsync(
                "https://music.163.com/weapi/w/nuser/account/get",
                "{}",
                cookie,
                ct);

            using (doc)
            {
                var root = doc.RootElement;
                var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
                if (code != 200)
                    return new CredentialVerifyResult(false, string.Empty, $"网易云鉴权失败 (code={code})。", null);

                var hasProfile = root.TryGetProperty("profile", out var profile) && profile.ValueKind == JsonValueKind.Object;
                var hasAccount = root.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.Object;
                if (!hasProfile && !hasAccount)
                    return new CredentialVerifyResult(false, string.Empty, "Cookie 已失效或未登录，请重新获取。", null);

                var nickname = hasProfile && profile.TryGetProperty("nickname", out var nn)
                    ? nn.GetString() ?? string.Empty
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(nickname) && hasAccount && account.TryGetProperty("userName", out var un))
                    nickname = un.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(nickname))
                    nickname = "网易云用户";

                var cred = new PlatformCredential
                {
                    Platform = LocalRecPlatforms.Netease,
                    RawSecret = cookie,
                    AccountName = nickname,
                    UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                };

                return new CredentialVerifyResult(true, nickname, $"已验证网易云账号：{nickname}", cred);
            }
        }
        catch (Exception ex)
        {
            return new CredentialVerifyResult(false, string.Empty, $"网易云验证请求失败：{ex.Message}", null);
        }
    }

    public async Task<SourceFetchResult> FetchAsync(
        PlatformCredential credential,
        SourceFetchContext ctx,
        CancellationToken ct = default)
    {
        var cookie = NormalizeCookieInput(credential.RawSecret);
        if (string.IsNullOrWhiteSpace(cookie))
            throw new InvalidOperationException("网易云 Cookie 为空。");

        var (doc, _) = await WeapiPostAsync(
            "https://music.163.com/weapi/v3/discovery/recommend/songs",
            "{\"total\":true}",
            cookie,
            ct);

        using (doc)
        {
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
            if (code == 301)
                throw new InvalidOperationException("网易云 Cookie 已过期，请重新扫码或粘贴 Cookie。");
            if (code != 200)
                throw new InvalidOperationException($"网易云日推接口返回异常 (code={code})。");

            JsonElement songArray = default;
            var hasSongs = false;
            if (root.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("dailySongs", out var daily)
                && daily.ValueKind == JsonValueKind.Array)
            {
                songArray = daily;
                hasSongs = true;
            }
            else if (root.TryGetProperty("recommend", out var rec) && rec.ValueKind == JsonValueKind.Array)
            {
                songArray = rec;
                hasSongs = true;
            }

            if (!hasSongs)
                return new SourceFetchResult(Name, DisplayName, [], "daily_recommend", ["网易云每日推荐"], 0);

            var fresh = new List<SourceTrack>();
            var stale = new List<SourceTrack>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var item in songArray.EnumerateArray())
            {
                var id = GetIdString(item, "id");
                var title = GetString(item, "name");
                if (string.IsNullOrWhiteSpace(title))
                    continue;
                if (!string.IsNullOrEmpty(id) && !seen.Add(id))
                    continue;

                var artists = new List<string>();
                if (item.TryGetProperty("ar", out var ar) && ar.ValueKind == JsonValueKind.Array)
                    CollectArtistNames(ar, artists);
                else if (item.TryGetProperty("artists", out var ar2) && ar2.ValueKind == JsonValueKind.Array)
                    CollectArtistNames(ar2, artists);

                var album = string.Empty;
                var cover = string.Empty;
                if (item.TryGetProperty("al", out var al) && al.ValueKind == JsonValueKind.Object)
                {
                    album = GetString(al, "name");
                    cover = GetString(al, "picUrl");
                }
                else if (item.TryGetProperty("album", out var al2) && al2.ValueKind == JsonValueKind.Object)
                {
                    album = GetString(al2, "name");
                    cover = GetString(al2, "picUrl");
                }

                var dtMs = GetLong(item, "dt");
                if (dtMs <= 0)
                    dtMs = GetLong(item, "duration");
                var durSec = (int)Math.Clamp(dtMs / 1000, 0, int.MaxValue);

                var reason = GetString(item, "reason");
                if (string.IsNullOrWhiteSpace(reason))
                    reason = "网易云每日推荐";

                var track = new SourceTrack
                {
                    Platform = LocalRecPlatforms.Netease,
                    ExternalId = id,
                    Title = title,
                    Artists = artists,
                    Album = album,
                    DurationSec = durSec,
                    CoverUrl = cover,
                    Reason = reason,
                    FeedName = "网易云每日推荐"
                };

                if (!string.IsNullOrEmpty(id) && ctx.RecentSourceIds.Contains(id))
                    stale.Add(track);
                else
                    fresh.Add(track);
            }

            var target = Math.Max(1, ctx.MaxTracks);
            var filteredRecent = stale.Count;
            var merged = new List<SourceTrack>(Math.Min(target, fresh.Count + stale.Count));
            merged.AddRange(fresh.Take(target));
            if (merged.Count < target)
            {
                var need = target - merged.Count;
                merged.AddRange(stale.Take(need));
                filteredRecent = Math.Max(0, stale.Count - need);
            }

            return new SourceFetchResult(Name, DisplayName, merged, "daily_recommend", ["网易云每日推荐"], filteredRecent);
        }
    }

    private async Task<(JsonDocument Doc, List<string> SetCookies)> WeapiPostAsync(
        string url,
        string payloadJson,
        string? cookie,
        CancellationToken ct)
    {
        var (paramsVal, encSecKey) = WeapiEncrypt(payloadJson);
        var csrf = ExtractCsrfToken(cookie);
        var fullUrl = string.IsNullOrEmpty(csrf) ? url : $"{url}?csrf_token={Uri.EscapeDataString(csrf)}";

        using var req = new HttpRequestMessage(HttpMethod.Post, fullUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
        req.Headers.TryAddWithoutValidation("Origin", "https://music.163.com");
        if (!string.IsNullOrWhiteSpace(cookie))
            req.Headers.TryAddWithoutValidation("Cookie", cookie);

        req.Content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("params", paramsVal),
            new KeyValuePair<string, string>("encSecKey", encSecKey)
        ]);

        var client = httpClientFactory();
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var setCookies = resp.Headers.TryGetValues("Set-Cookie", out var vals)
            ? vals.ToList()
            : [];

        var body = await resp.Content.ReadAsStringAsync(ct);
        return (JsonDocument.Parse(body), setCookies);
    }

    private static string ExtractCsrfToken(string? cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie))
            return string.Empty;

        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0)
                continue;
            var k = part[..idx].Trim();
            if (string.Equals(k, "__csrf", StringComparison.OrdinalIgnoreCase))
                return part[(idx + 1)..].Trim();
        }

        return string.Empty;
    }

    private static string GenerateSecretKey16()
    {
        Span<byte> rnd = stackalloc byte[16];
        RandomNumberGenerator.Fill(rnd);
        Span<char> chars = stackalloc char[16];
        for (var i = 0; i < 16; i++)
            chars[i] = Base62Alphabet[rnd[i] % Base62Alphabet.Length];
        return new string(chars);
    }

    private static string AesCbcEncryptToBase64(byte[] plaintext, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var enc = aes.CreateEncryptor();
        var cipher = enc.TransformFinalBlock(plaintext, 0, plaintext.Length);
        return Convert.ToBase64String(cipher);
    }

    private static BigInteger ParseUnsignedBigEndianHex(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        return new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
    }

    private static void CollectArtistNames(JsonElement array, List<string> target)
    {
        foreach (var a in array.EnumerateArray())
        {
            var name = GetString(a, "name");
            if (!string.IsNullOrWhiteSpace(name))
                target.Add(name);
        }
    }

    private static string GetString(JsonElement obj, string prop)
    {
        return obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? string.Empty).Trim()
            : string.Empty;
    }

    private static string GetIdString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var v))
            return string.Empty;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.String => (v.GetString() ?? string.Empty).Trim(),
            _ => string.Empty
        };
    }

    private static long GetLong(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var v))
            return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
            return s;
        return 0;
    }

    private static string EscapeJson(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    [GeneratedRegex(@"(?im)(?:^cookie\s*:\s*|-b\s+['""]?|-H\s+['""]cookie:\s*)([^\r\n'""]+)", RegexOptions.CultureInvariant)]
    private static partial Regex CookieHeaderRegex();
}
