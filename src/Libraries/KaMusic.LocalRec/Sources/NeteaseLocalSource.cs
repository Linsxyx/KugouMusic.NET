using System.Globalization;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Qr;
using Microsoft.Extensions.Logging;

namespace KaMusic.LocalRec.Sources;

public sealed record NeteaseHeartbeatTrack(SourceTrack Track, bool IsRecommended);

public sealed record NeteaseHeartbeatProfile(
    long UserId,
    long LikePlaylistId,
    List<string> LikedSongIds,
    HashSet<string> LikedSongIdSet);

public interface INeteaseHeartbeatClient
{
    Task<NeteaseHeartbeatProfile> FetchHeartbeatProfileAsync(PlatformCredential credential, CancellationToken ct = default);
    Task<List<NeteaseHeartbeatTrack>> FetchIntelligenceListAsync(PlatformCredential credential, long playlistId, string seedSongId, CancellationToken ct = default);
    Task<List<NeteaseHeartbeatTrack>> FetchPersonalRadioFallbackAsync(PlatformCredential credential, CancellationToken ct = default);
    Task<List<SourceTrack>> FetchSongDetailsByIdsAsync(PlatformCredential credential, IReadOnlyList<string> songIds, CancellationToken ct = default) =>
        Task.FromResult<List<SourceTrack>>([]);
}

/// <summary>
///     NetEase Cloud Music WEAPI/EAPI direct client (QR login, Cookie verification, daily recommendations, Heartbeat Mode).
///     Ported faithfully from kamusic-rec/src/sources/netease.rs with zero external dependencies and full AOT safety.
/// </summary>
public sealed partial class NeteaseLocalSource(
    Func<HttpClient> httpClientFactory,
    ILogger? logger = null) : ILocalRecommendSource, INeteaseHeartbeatClient
{
    private const string PresetKey = "0CoJUm6Qyw8W8jud";
    private const string IvText = "0102030405060708";
    private const string EapiKey = "e82ckenh8dichen8";
    private const string Base62Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private const string RsaModulusHex =
        "00e0b509f6259df8642dbc35662901477df22677ec152b5ff68ace615bb7b725152b3ab17a876aea8a5aa76d2e417629ec4ee341f56135fccf695280104e0312ecbda92557c93870114af6c9d05c4f7f0c3685b7a46bee255932575cce10b424d813cfe4875d3e82047b97ddef52741d546b8e289dc6935b3ece0462db0a22b8e7";

    private const string DefaultUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const string DesktopClientAppVer = "3.1.17.204416";
    private const string DesktopClientUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; WOW64) AppleWebKit/537.36 (KHTML, like Gecko) Safari/537.36 Chrome/91.0.4472.164 NeteaseMusicDesktop/3.1.17.204416";

    private static readonly byte[] PresetKeyBytes = Encoding.ASCII.GetBytes(PresetKey);
    private static readonly byte[] IvBytes = Encoding.ASCII.GetBytes(IvText);
    private static readonly byte[] EapiKeyBytes = Encoding.ASCII.GetBytes(EapiKey);
    private static readonly BigInteger RsaModulus = ParseUnsignedBigEndianHex(RsaModulusHex);
    private static readonly BigInteger RsaExponent = new(0x10001);

    public string Name => LocalRecPlatforms.Netease;
    public string DisplayName => LocalRecPlatforms.GetDisplayName(LocalRecPlatforms.Netease);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "MD5 is mandated by the upstream NetEase Cloud Music EAPI protocol.")]
    public static string EapiEncrypt(string apiPath, string payloadJson)
    {
        var digestInput = $"nobody{apiPath}use{payloadJson}md5forencrypt";
        var digestHex = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(digestInput)));
        var plain = $"{apiPath}-36cd479b6b5-{payloadJson}-36cd479b6b5-{digestHex}";

        using var aes = Aes.Create();
        aes.Key = EapiKeyBytes;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var enc = aes.CreateEncryptor();
        var plainBytes = Encoding.UTF8.GetBytes(plain);
        var cipher = enc.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
        return Convert.ToHexString(cipher); // uppercase hex
    }

    public static string EapiDecrypt(byte[] cipherBytes)
    {
        using var aes = Aes.Create();
        aes.Key = EapiKeyBytes;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var dec = aes.CreateDecryptor();
        var plain = dec.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
        return Encoding.UTF8.GetString(plain);
    }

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
            sb.Append("; appver=8.9.70");

        return sb.ToString();
    }

    public async Task<QrLoginSession> CreateQrSessionAsync(CancellationToken ct = default)
    {
        var deviceId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var (doc, _) = await EapiPostAsync(
            "/api/login/qrcode/unikey",
            "{\"type\":3}",
            deviceId,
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
                ExtraToken: deviceId,
                CreatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
    }

    public async Task<QrPollResult> PollQrSessionAsync(QrLoginSession session, CancellationToken ct = default)
    {
        var deviceId = string.IsNullOrWhiteSpace(session.ExtraToken)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16))
            : session.ExtraToken;
        var payload = $"{{\"key\":\"{EscapeJson(session.SessionId)}\",\"type\":3}}";
        var (doc, setCookies) = await EapiPostAsync(
            "/api/login/qrcode/client/login",
            payload,
            deviceId,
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
                _ => new QrPollResult(
                    QrPollState.Error,
                    string.IsNullOrWhiteSpace(msg)
                        ? $"扫码状态异常 (code={code})，可点击刷新重试或改用「粘贴 Cookie」绑定。"
                        : $"{msg}（若持续触发风控，可改用「粘贴 Cookie」绑定）")
            };
        }
    }

    private async Task<QrPollResult> FinalizeQrLoginAsync(
        IReadOnlyList<string> setCookies,
        string fallbackNickname,
        CancellationToken ct)
    {
        var cookieMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in setCookies)
        {
            var semi = raw.IndexOf(';');
            var kv = (semi >= 0 ? raw[..semi] : raw).Trim();
            var eq = kv.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = kv[..eq].Trim();
            var val = kv[(eq + 1)..].Trim();
            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(val))
                cookieMap[key] = val;
        }

        if (cookieMap.Count == 0)
        {
            logger?.LogWarning("网易云扫码登录确认(803)但响应未携带任何 Set-Cookie。");
            return new QrPollResult(QrPollState.Error, "登录成功但未收到 Cookie，请重试。");
        }

        var normalizedCookie = NormalizeCookieInput(string.Join("; ", cookieMap.Select(static kv => $"{kv.Key}={kv.Value}")));
        var verify = await VerifyCredentialAsync(normalizedCookie, ct);
        if (!verify.Ok)
        {
            logger?.LogWarning(
                "网易云扫码登录确认后二次校验未通过: message={Message}, hasMusicU={HasMusicU}, cookieKeys={CookieKeys}",
                verify.Message,
                cookieMap.ContainsKey("MUSIC_U"),
                string.Join(",", cookieMap.Keys));
        }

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
            var hasData = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object;
            var hasDailySongs = false;
            var hasRecommend = false;
            if (hasData
                && data.TryGetProperty("dailySongs", out var daily)
                && daily.ValueKind == JsonValueKind.Array)
            {
                songArray = daily;
                hasDailySongs = true;
                hasSongs = true;
            }
            else if (root.TryGetProperty("recommend", out var rec) && rec.ValueKind == JsonValueKind.Array)
            {
                songArray = rec;
                hasRecommend = true;
                hasSongs = true;
            }

            if (!hasSongs)
            {
                var note = BuildEmptyDailyDiagnostic(cookie, code, root, hasData, data, hasDailySongs, hasRecommend, rawCount: 0, parsedCount: 0);
                return new SourceFetchResult(Name, DisplayName, [], "daily_recommend", ["网易云每日推荐"], 0, note);
            }

            var rawCount = songArray.GetArrayLength();
            var fresh = new List<SourceTrack>();
            var stale = new List<SourceTrack>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var item in songArray.EnumerateArray())
            {
                var track = ParseNeteaseSongNode(item, "网易云每日推荐", "网易云每日推荐");
                if (track == null)
                    continue;
                if (!string.IsNullOrEmpty(track.ExternalId) && !seen.Add(track.ExternalId))
                    continue;

                if (!string.IsNullOrEmpty(track.ExternalId) && ctx.RecentSourceIds.Contains(track.ExternalId))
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

            string? diagNote = merged.Count == 0
                ? BuildEmptyDailyDiagnostic(cookie, code, root, hasData, data, hasDailySongs, hasRecommend, rawCount, fresh.Count + stale.Count)
                : null;
            return new SourceFetchResult(Name, DisplayName, merged, "daily_recommend", ["网易云每日推荐"], filteredRecent, diagNote);
        }
    }

    public async Task<NeteaseHeartbeatProfile> FetchHeartbeatProfileAsync(
        PlatformCredential credential,
        CancellationToken ct = default)
    {
        var cookie = NormalizeCookieInput(credential.RawSecret);
        if (string.IsNullOrWhiteSpace(cookie))
            throw new InvalidOperationException("网易云凭证无效，请重新绑定。");

        // 1. Account UID
        long uid = 0;
        var (accountDoc, _) = await WeapiPostAsync(
            "https://music.163.com/weapi/w/nuser/account/get",
            "{}",
            cookie,
            ct);
        using (accountDoc)
        {
            var root = accountDoc.RootElement;
            var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
            if (code == 301)
                throw new InvalidOperationException("网易云登录状态已过期，请重新扫码或粘贴 Cookie。");

            if (root.TryGetProperty("profile", out var prof) && prof.ValueKind == JsonValueKind.Object)
                uid = GetLong(prof, "userId");
            if (uid <= 0 && root.TryGetProperty("account", out var acc) && acc.ValueKind == JsonValueKind.Object)
                uid = GetLong(acc, "id");
        }

        if (uid <= 0)
            throw new InvalidOperationException("网易云登录状态已失效，请重新绑定账号。");

        // 2. "My Favorite Music" playlist ID (specialType == 5)
        long likePlaylistId = 0;
        var (plDoc, _) = await WeapiPostAsync(
            "https://music.163.com/weapi/user/playlist",
            $"{{\"uid\":{uid},\"limit\":30,\"offset\":0,\"includeVideo\":false}}",
            cookie,
            ct);
        using (plDoc)
        {
            var root = plDoc.RootElement;
            if (root.TryGetProperty("playlist", out var playlists) && playlists.ValueKind == JsonValueKind.Array)
            {
                long firstOwnedId = 0;
                foreach (var pl in playlists.EnumerateArray())
                {
                    var pid = GetLong(pl, "id");
                    if (pid <= 0)
                        continue;

                    if (firstOwnedId <= 0)
                        firstOwnedId = pid;

                    var specialType = GetLong(pl, "specialType");
                    if (specialType == 5)
                    {
                        likePlaylistId = pid;
                        break;
                    }
                }

                if (likePlaylistId <= 0)
                    likePlaylistId = firstOwnedId;
            }
        }

        // 3. Red-heart song IDs
        var likedIds = new List<string>();
        var likedSet = new HashSet<string>(StringComparer.Ordinal);
        var (likeDoc, _) = await WeapiPostAsync(
            "https://music.163.com/weapi/song/like/get",
            $"{{\"uid\":{uid}}}",
            cookie,
            ct);
        using (likeDoc)
        {
            var root = likeDoc.RootElement;
            if (root.TryGetProperty("ids", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var idEl in idsEl.EnumerateArray())
                {
                    var sid = idEl.ValueKind switch
                    {
                        JsonValueKind.Number => idEl.GetRawText(),
                        JsonValueKind.String => (idEl.GetString() ?? string.Empty).Trim(),
                        _ => string.Empty
                    };
                    if (!string.IsNullOrEmpty(sid) && likedSet.Add(sid))
                        likedIds.Add(sid);
                }
            }
        }

        return new NeteaseHeartbeatProfile(uid, likePlaylistId, likedIds, likedSet);
    }

    public async Task<List<NeteaseHeartbeatTrack>> FetchIntelligenceListAsync(
        PlatformCredential credential,
        long playlistId,
        string seedSongId,
        CancellationToken ct = default)
    {
        var cookie = NormalizeCookieInput(credential.RawSecret);
        if (string.IsNullOrWhiteSpace(cookie))
            throw new InvalidOperationException("网易云凭证无效，请重新绑定。");

        var sidEsc = EscapeJson(seedSongId);
        var payload =
            $"{{\"songId\":\"{sidEsc}\",\"type\":\"fromPlayOne\",\"playlistId\":\"{playlistId}\",\"startMusicId\":\"{sidEsc}\",\"count\":1}}";

        var (doc, _) = await WeapiPostAsync(
            "https://music.163.com/weapi/playmode/intelligence/list",
            payload,
            cookie,
            ct);

        using (doc)
        {
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
            if (code == 301)
                throw new InvalidOperationException("网易云登录状态已过期，请重新绑定。");
            if (code != 200)
                throw new InvalidOperationException($"网易云心动接口返回异常 (code={code})。");

            if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
                return [];

            var result = new List<NeteaseHeartbeatTrack>(dataEl.GetArrayLength());
            foreach (var entry in dataEl.EnumerateArray())
            {
                var isRecommended = entry.TryGetProperty("recommended", out var recEl)
                                    && recEl.ValueKind == JsonValueKind.True;
                var songNode = entry.TryGetProperty("songInfo", out var infoEl) && infoEl.ValueKind == JsonValueKind.Object
                    ? infoEl
                    : entry;

                var track = ParseNeteaseSongNode(
                    songNode,
                    feedName: "网易云心动模式",
                    defaultReason: isRecommended ? "网易云心动推荐" : "网易云红心歌单");
                if (track != null)
                    result.Add(new NeteaseHeartbeatTrack(track, isRecommended));
            }

            return result;
        }
    }

    public async Task<List<NeteaseHeartbeatTrack>> FetchPersonalRadioFallbackAsync(
        PlatformCredential credential,
        CancellationToken ct = default)
    {
        var cookie = NormalizeCookieInput(credential.RawSecret);
        if (string.IsNullOrWhiteSpace(cookie))
            throw new InvalidOperationException("网易云凭证无效，请重新绑定。");

        var (doc, _) = await WeapiPostAsync(
            "https://music.163.com/weapi/v1/radio/get",
            "{}",
            cookie,
            ct);

        using (doc)
        {
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
            if (code == 301)
                throw new InvalidOperationException("网易云登录状态已过期，请重新绑定。");
            if (code != 200)
                throw new InvalidOperationException($"网易云私人 FM 接口返回异常 (code={code})。");

            if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
                return [];

            var result = new List<NeteaseHeartbeatTrack>(dataEl.GetArrayLength());
            foreach (var item in dataEl.EnumerateArray())
            {
                var track = ParseNeteaseSongNode(item, "网易云心动兜底", "网易云私人 FM 推荐");
                if (track != null)
                    result.Add(new NeteaseHeartbeatTrack(track, IsRecommended: true));
            }

            return result;
        }
    }

    public async Task<List<SourceTrack>> FetchSongDetailsByIdsAsync(
        PlatformCredential credential,
        IReadOnlyList<string> songIds,
        CancellationToken ct = default)
    {
        var cookie = NormalizeCookieInput(credential.RawSecret);
        if (string.IsNullOrWhiteSpace(cookie) || songIds.Count == 0)
            return [];

        var validIds = new List<string>(songIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in songIds)
        {
            var trimmed = (raw ?? string.Empty).Trim();
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId)
                && numericId > 0
                && seen.Add(trimmed))
            {
                validIds.Add(trimmed);
            }
        }

        if (validIds.Count == 0)
            return [];

        const int chunkSize = 100;
        var byId = new Dictionary<string, SourceTrack>(validIds.Count, StringComparer.Ordinal);

        for (var offset = 0; offset < validIds.Count; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, validIds.Count - offset);
            var sb = new StringBuilder(count * 16 + 4);
            sb.Append('[');
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                    sb.Append(',');
                sb.Append("{\"id\":");
                sb.Append(validIds[offset + i]);
                sb.Append('}');
            }
            sb.Append(']');

            var payload = $"{{\"c\":\"{EscapeJson(sb.ToString())}\"}}";
            var (doc, _) = await WeapiPostAsync(
                "https://music.163.com/weapi/v3/song/detail",
                payload,
                cookie,
                ct);

            using (doc)
            {
                var root = doc.RootElement;
                var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
                if (code == 301)
                    throw new InvalidOperationException("网易云登录状态已过期，请重新绑定。");
                if (code != 200)
                {
                    logger?.LogWarning("网易云 song/detail 批量查询返回非 200: code={Code}, batchCount={BatchCount}", code, count);
                    continue;
                }

                if (!root.TryGetProperty("songs", out var songsEl) || songsEl.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in songsEl.EnumerateArray())
                {
                    var track = ParseNeteaseSongNode(item, "网易云红心歌单", "我喜欢的音乐");
                    if (track != null && !string.IsNullOrEmpty(track.ExternalId))
                        byId[track.ExternalId] = track;
                }
            }
        }

        var ordered = new List<SourceTrack>(byId.Count);
        foreach (var id in validIds)
        {
            if (byId.TryGetValue(id, out var track))
                ordered.Add(track);
        }

        return ordered;
    }

    private static SourceTrack? ParseNeteaseSongNode(JsonElement item, string feedName, string defaultReason)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return null;

        var id = GetIdString(item, "id");
        var title = GetString(item, "name");
        if (string.IsNullOrWhiteSpace(title))
            return null;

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
            reason = defaultReason;

        return new SourceTrack
        {
            Platform = LocalRecPlatforms.Netease,
            ExternalId = id,
            Title = title,
            Artists = artists,
            Album = album,
            DurationSec = durSec,
            CoverUrl = cover,
            Reason = reason,
            FeedName = feedName
        };
    }

    private async Task<(JsonDocument Doc, List<string> SetCookies)> EapiPostAsync(
        string apiPath,
        string innerJson,
        string deviceId,
        string? cookie,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var nowSec = now.ToUnixTimeSeconds();
        var nowMs = now.ToUnixTimeMilliseconds();
        var csrf = ExtractCsrfToken(cookie);
        var requestId = $"{nowMs}_{Random.Shared.Next(1000, 9999)}";

        var headerJson =
            $"{{\"osver\":\"Microsoft-Windows-10-Professional-build-19045-64bit\",\"deviceId\":\"{EscapeJson(deviceId)}\",\"os\":\"pc\",\"appver\":\"{DesktopClientAppVer}\",\"versioncode\":\"140\",\"mobilename\":\"\",\"buildver\":\"{nowSec}\",\"resolution\":\"1920x1080\",\"__csrf\":\"{EscapeJson(csrf)}\",\"channel\":\"netease\",\"requestId\":\"{requestId}\"}}";

        var trimmedInner = innerJson.Trim();
        var mergedBody = trimmedInner.Length >= 2 && trimmedInner[0] == '{' && trimmedInner[^1] == '}'
            ? (trimmedInner == "{}"
                ? $"{{\"header\":\"{EscapeJson(headerJson)}\",\"e_r\":false}}"
                : $"{trimmedInner[..^1]},\"header\":\"{EscapeJson(headerJson)}\",\"e_r\":false}}")
            : $"{{\"header\":\"{EscapeJson(headerJson)}\",\"e_r\":false}}";

        var encryptedParams = EapiEncrypt(apiPath, mergedBody);
        var eapiPath = apiPath.StartsWith("/api/", StringComparison.Ordinal)
            ? "/eapi/" + apiPath[5..]
            : apiPath;
        var fullUrl = $"https://interface.music.163.com{eapiPath}";

        var fullCookie = string.IsNullOrWhiteSpace(cookie)
            ? $"os=pc; appver={DesktopClientAppVer}; channel=netease; deviceId={deviceId}"
            : $"{cookie.TrimEnd(';', ' ')}; os=pc; appver={DesktopClientAppVer}; channel=netease; deviceId={deviceId}";

        using var req = new HttpRequestMessage(HttpMethod.Post, fullUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", DesktopClientUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
        req.Headers.TryAddWithoutValidation("Cookie", fullCookie);
        req.Content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("params", encryptedParams)
        ]);

        var client = httpClientFactory();
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var setCookies = resp.Headers.TryGetValues("Set-Cookie", out var vals)
            ? vals.ToList()
            : [];

        var rawBytes = await resp.Content.ReadAsByteArrayAsync(ct);
        var text = rawBytes.Length > 0 && rawBytes[0] == (byte)'{'
            ? Encoding.UTF8.GetString(rawBytes)
            : EapiDecrypt(rawBytes);

        return (JsonDocument.Parse(text), setCookies);
    }

    private async Task<(JsonDocument Doc, List<string> SetCookies)> WeapiPostAsync(
        string url,
        string payloadJson,
        string? cookie,
        CancellationToken ct)
    {
        var csrf = ExtractCsrfToken(cookie);
        var trimmed = payloadJson.Trim();
        var payloadWithCsrf = trimmed.Contains("\"csrf_token\"", StringComparison.Ordinal)
            ? trimmed
            : trimmed == "{}"
                ? $"{{\"csrf_token\":\"{EscapeJson(csrf)}\"}}"
                : $"{trimmed[..^1]},\"csrf_token\":\"{EscapeJson(csrf)}\"}}";

        var (paramsVal, encSecKey) = WeapiEncrypt(payloadWithCsrf);
        var fullUrl = $"{url}?csrf_token={Uri.EscapeDataString(csrf)}";

        var fullCookie = string.IsNullOrWhiteSpace(cookie)
            ? "os=pc; appver=8.9.70"
            : cookie.Contains("os=", StringComparison.OrdinalIgnoreCase)
                ? cookie
                : $"os=pc; appver=8.9.70; {cookie}";

        using var req = new HttpRequestMessage(HttpMethod.Post, fullUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com");
        req.Headers.TryAddWithoutValidation("Origin", "https://music.163.com");
        req.Headers.TryAddWithoutValidation("Cookie", fullCookie);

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

    private static string BuildEmptyDailyDiagnostic(
        string cookie,
        int code,
        JsonElement root,
        bool hasData,
        JsonElement data,
        bool hasDailySongs,
        bool hasRecommend,
        int rawCount,
        int parsedCount)
    {
        var hasMusicU = cookie.Contains("MUSIC_U=", StringComparison.OrdinalIgnoreCase);
        var hasCsrf = !string.IsNullOrEmpty(ExtractCsrfToken(cookie));
        var topKeys = CollectObjectKeys(root);
        var dataKeys = hasData ? CollectObjectKeys(data) : string.Empty;
        return $"code={code}, hasMusicU={hasMusicU}, hasCsrf={hasCsrf}, hasData={hasData}, hasDailySongs={hasDailySongs}, hasRecommend={hasRecommend}, rawCount={rawCount}, parsedCount={parsedCount}, topKeys=[{topKeys}], dataKeys=[{dataKeys}]";
    }

    private static string CollectObjectKeys(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return string.Empty;

        var keys = new List<string>(8);
        foreach (var prop in obj.EnumerateObject())
        {
            keys.Add(prop.Name);
            if (keys.Count >= 12)
                break;
        }
        return string.Join(",", keys);
    }

    private static string EscapeJson(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    [GeneratedRegex(@"(?im)(?:^cookie\s*:\s*|-b\s+['""]?|-H\s+['""]cookie:\s*)([^\r\n'""]+)", RegexOptions.CultureInvariant)]
    private static partial Regex CookieHeaderRegex();
}
