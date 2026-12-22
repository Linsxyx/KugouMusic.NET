using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Transport;
using KuGou.Net.util;

namespace KuGou.Net.Protocol.Raw;

public class RawReportApi(IKgTransport transport)
{
    private const string GradeInfoClientVer = "10597";
    private const string CsccBaseUrl = "http://d.kugou.com";
    private const string CsccAppId = KuGouConfig.AppId;
    private const string CsccAppKey = KuGouConfig.LiteSalt;
    private const string CsccVersion = "10597";
    private const string CsccQryDidAppId = "and02";
    private const string CsccQryDidSalt = "pbKC7zn{4U*ydo2M1Rir";
    private const int CsccMaxCachedSessions = 256;
    private static readonly TimeSpan CsccSessionTtl = TimeSpan.FromMinutes(30);

    public const int YouthPlayHistoryMaxBatchSize = 100;

    private readonly Lock _csccSessionLock = new();
    private readonly Dictionary<string, CachedCsccSession> _csccSessions = new(StringComparer.Ordinal);
    private readonly Queue<string> _csccSessionOrder = new();

    internal Func<string>? CsccField2Factory { get; set; }

    public Task<JsonElement> UploadPlayHistoryAsync(string userid, string token, long mixSongId,
        long? timestamp = null, int playCount = 1)
    {
        var ot = timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return UploadPlayHistoryBatchAsync(userid, token, [new PlayHistoryUploadEntry(mixSongId, ot, Math.Max(1, playCount))]);
    }

    /// <summary>批量上传播放历史条目到酷狗云端（旧版 /playhistory/v1/upload_songs，保留兼容）。</summary>
    public Task<JsonElement> UploadPlayHistoryBatchAsync(
        string userid,
        string token,
        IReadOnlyList<PlayHistoryUploadEntry> entries)
    {
        var songs = new JsonArray();
        var fallbackNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var entry in entries)
        {
            if (entry.MixSongId <= 0)
                continue;

            songs.Add((JsonNode)new JsonObject
            {
                ["mxid"] = entry.MixSongId,
                ["op"] = entry.Operation == 0 ? 0 : 1,
                ["ot"] = entry.PlayedAtUnixSeconds > 0 ? entry.PlayedAtUnixSeconds : fallbackNow,
                ["pc"] = Math.Max(0, entry.PlayCount)
            });
        }

        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            Path = "/playhistory/v1/upload_songs",
            Params = new Dictionary<string, string> { ["plat"] = "3" },
            Body = new JsonObject
            {
                ["songs"] = songs,
                ["token"] = token,
                ["userid"] = userid
            },
            SignatureType = SignatureType.Default
        });
    }

    /// <summary>
    ///     概念版「听歌历史云同步」上传/删除（HistoryCloudUploadSongsProtocol，POST /playhistory/youth/v1/upload_songs）。
    ///     支持 op=1 新增与 op=0 墓碑删除，超过 100 首时自动按客户端行为分批串行发送。
    /// </summary>
    public async Task<YouthPlayHistoryUploadResult> UploadYouthPlayHistoryAsync(
        string userid,
        string token,
        string mid,
        string dfid,
        IReadOnlyList<PlayHistoryUploadEntry> entries,
        int deviceType = 1,
        bool requirePerItemConfirmation = true)
    {
        if (string.IsNullOrWhiteSpace(userid) || string.IsNullOrWhiteSpace(token) ||
            !long.TryParse(userid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) || uid <= 0)
        {
            return new YouthPlayHistoryUploadResult(false, null, [], [], "缺少有效的 userid / token。");
        }

        if (deviceType < 0)
            return new YouthPlayHistoryUploadResult(false, null, [], [], "deviceType 必须是非负整数。");

        var fallbackNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var normalized = new List<PlayHistoryUploadEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.MixSongId <= 0)
                continue;

            var op = entry.Operation is 0 or 1 ? entry.Operation : 1;
            var ot = entry.PlayedAtUnixSeconds > 0 ? entry.PlayedAtUnixSeconds : fallbackNow;
            var pc = Math.Max(0, entry.PlayCount);
            normalized.Add(new PlayHistoryUploadEntry(entry.MixSongId, ot, pc, op));
        }

        if (normalized.Count == 0)
            return new YouthPlayHistoryUploadResult(false, null, [], [], "缺少有效的听歌记录（mxid 必须为正整数）。");

        var resolvedMid = string.IsNullOrWhiteSpace(mid) ? "-" : mid;
        var resolvedDfid = string.IsNullOrWhiteSpace(dfid) ? "-" : dfid;
        var uploadedIds = new List<long>(normalized.Count);
        var failedIds = new List<long>();
        string? nextCursor = null;
        string? firstError = null;
        JsonElement? lastRaw = null;

        for (var offset = 0; offset < normalized.Count; offset += YouthPlayHistoryMaxBatchSize)
        {
            var count = Math.Min(YouthPlayHistoryMaxBatchSize, normalized.Count - offset);
            var songs = new JsonArray();
            var batchExpectedIds = new List<long>(count);

            for (var i = 0; i < count; i++)
            {
                var item = normalized[offset + i];
                batchExpectedIds.Add(item.MixSongId);
                songs.Add((JsonNode)new JsonObject
                {
                    ["mxid"] = item.MixSongId,
                    ["ot"] = item.PlayedAtUnixSeconds,
                    ["pc"] = item.PlayCount,
                    ["op"] = item.Operation
                });
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var body = new JsonObject
            {
                ["songs"] = songs,
                ["userid"] = uid,
                ["token"] = token,
                ["type"] = deviceType
            };

            var response = await transport.SendAsync(new KgRequest
            {
                Method = HttpMethod.Post,
                BaseUrl = "https://gateway.kugou.com",
                Path = "/playhistory/youth/v1/upload_songs",
                Params = new Dictionary<string, string>
                {
                    ["dfid"] = resolvedDfid,
                    ["appid"] = KuGouConfig.AppId,
                    ["mid"] = resolvedMid,
                    ["clientver"] = KuGouConfig.ConceptClientVer,
                    ["clienttime"] = now.ToString(CultureInfo.InvariantCulture),
                    ["uuid"] = "-"
                },
                Body = body,
                ClearDefaultParams = true,
                SignatureType = SignatureType.Default,
                ContentType = "application/json; charset=utf-8",
                CustomHeaders = new Dictionary<string, string>
                {
                    ["User-Agent"] = $"Android16-1070-{KuGouConfig.ConceptClientVer}-130-0-HistoryCloudUploadSongsProtocol",
                    ["mid"] = resolvedMid,
                    ["dfid"] = resolvedDfid
                }
            }).ConfigureAwait(false);

            lastRaw = response;
            var batchResult = YouthPlayHistoryUploadParser.Parse(response, batchExpectedIds, requirePerItemConfirmation);
            if (!string.IsNullOrWhiteSpace(batchResult.NextCursor))
                nextCursor = batchResult.NextCursor;

            uploadedIds.AddRange(batchResult.UploadedMixSongIds);
            failedIds.AddRange(batchResult.FailedMixSongIds);
            if (!batchResult.Accepted && firstError is null)
                firstError = batchResult.ErrorMessage;

            // 若整批业务被上游拒绝，后续批次停止发送以免断点乱序。
            if (!batchResult.Accepted && batchResult.UploadedMixSongIds.Count == 0)
            {
                for (var rest = offset + count; rest < normalized.Count; rest++)
                    failedIds.Add(normalized[rest].MixSongId);
                break;
            }
        }

        var allAccepted = failedIds.Count == 0 && uploadedIds.Count > 0;
        return new YouthPlayHistoryUploadResult(allAccepted, nextCursor, uploadedIds, failedIds, firstError, lastRaw);
    }

    /// <summary>
    ///     CSCC lite 真实播放事件上报（d.kugou.com /v3/qrydid -> /v2/gen -> /v2/post）。
    ///     由播放器在真实播放开始（start）与结束/切歌/停止（end）时调用；不自动重试以避免重复记账。
    /// </summary>
    public async Task<CsccListenReportResult> ReportListenEventAsync(
        string userid,
        string token,
        string mid,
        string uuid,
        long mixSongId,
        string eventType,
        long? durationMs = null,
        string state = "完整播放",
        string? deviceModel = null,
        string systemVersion = "9",
        int screenWidth = 1920,
        int screenHeight = 1080,
        string localIp = "0.0.0.0")
    {
        var normalizedUuid = NormalizeCsccUuid(uuid);
        var resolvedModel = string.IsNullOrWhiteSpace(deviceModel) ? "KuGouMusicApi" : deviceModel.Trim();
        var resolvedState = string.IsNullOrWhiteSpace(state) ? "完整播放" : state.Trim();
        var resolvedSystemVersion = string.IsNullOrWhiteSpace(systemVersion) ? "9" : systemVersion.Trim();
        var resolvedLocalIp = string.IsNullOrWhiteSpace(localIp) ? "0.0.0.0" : localIp.Trim();

        if (!IsCleanCsccDeviceModel(resolvedModel) ||
            !IsValidSystemVersion(resolvedSystemVersion) ||
            screenWidth is < 1 or > 65535 ||
            screenHeight is < 1 or > 65535 ||
            !IPAddress.TryParse(resolvedLocalIp, out _))
        {
            return new CsccListenReportResult(false, "validate", 400, 400, "CSCC 设备参数无效。");
        }

        if (normalizedUuid is null ||
            !IsCleanCsccField(mid) ||
            !long.TryParse(userid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) || uid <= 0 ||
            string.IsNullOrWhiteSpace(token))
        {
            return new CsccListenReportResult(false, "validate", 400, 400, "CSCC 需要有效的 token、userid、mid 和 32 位 uuid。");
        }

        if (mixSongId <= 0 || (eventType != "start" && eventType != "end"))
            return new CsccListenReportResult(false, "validate", 400, 400, "CSCC 需要有效的 mixSongId 与 event=start|end。");

        if (eventType == "end" && (durationMs is null or < 0 || !IsCleanCsccField(resolvedState)))
            return new CsccListenReportResult(false, "validate", 400, 400, "CSCC end 事件需要非负整数 durationMs 与有效 state。");

        var cacheKey = BuildCsccCacheKey(
            normalizedUuid, mid, userid, token, resolvedModel, resolvedSystemVersion, screenWidth, screenHeight);

        try
        {
            var session = await GetOrCreateCsccSessionAsync(
                cacheKey, normalizedUuid, mid, resolvedModel, resolvedSystemVersion, screenWidth, screenHeight)
                .ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;
            var nowMs = now.ToUnixTimeMilliseconds();
            var nowSec = now.ToUnixTimeSeconds();

            var (query, encrypted) = BuildCsccPostPacket(
                session,
                normalizedUuid,
                mid,
                userid,
                mixSongId,
                eventType,
                durationMs,
                resolvedState,
                resolvedModel,
                resolvedSystemVersion,
                resolvedLocalIp,
                nowMs,
                nowSec);

            var response = await SendCsccRequestAsync(
                "/v2/post",
                HttpMethod.Post,
                query,
                encrypted,
                resolvedSystemVersion,
                kind: "Post").ConfigureAwait(false);

            if (!response.Accepted)
                InvalidateCsccSession(cacheKey);

            return response;
        }
        catch (CsccStageException ex)
        {
            InvalidateCsccSession(cacheKey);
            return ex.Result;
        }
        catch (Exception ex)
        {
            InvalidateCsccSession(cacheKey);
            return new CsccListenReportResult(false, "/v2/post", 502, null, ex.Message);
        }
    }

    internal static (Dictionary<string, string> Query, byte[] EncryptedBody) BuildCsccPostPacket(
        CsccSession session,
        string uuid,
        string mid,
        string userid,
        long mixSongId,
        string eventType,
        long? durationMs,
        string state,
        string deviceModel,
        string systemVersion,
        string localIp,
        long nowMs,
        long nowSec,
        string? ss3Override = null)
    {
        var fields = eventType == "start"
            ? new List<string>(24)
            {
                "type_id=20431",
                "action=play",
                "fo3=3878,4320,4326,5747,5749,7229,7289,7863",
                "spt=0",
                "sty=手动",
                $"mixsongid={mixSongId.ToString(CultureInfo.InvariantCulture)}",
                "source=46",
                "ivar1=1",
                "fo=/专辑播放页"
            }
            : new List<string>(30)
            {
                "type_id=4",
                "action=play",
                "fo3=3878,4320,4326,5747,5749,7229,7289,7863",
                $"duration={(durationMs ?? 0).ToString(CultureInfo.InvariantCulture)}",
                "svar3=0",
                "svar2=0",
                "fo=我的音乐/主态/自建歌单/RU",
                "sty=手动",
                $"state={state}",
                $"mixsongid={mixSongId.ToString(CultureInfo.InvariantCulture)}",
                "source=46",
                "ivar3=0",
                "type=1",
                "fs=1.0",
                "ivar1=1"
            };

        var ss3 = ss3Override ?? KgUtils.Md5(Guid.NewGuid().ToString("D"));
        fields.Add($"mid={mid}");
        fields.Add($"uuid={uuid}");
        fields.Add("ss1=1");
        fields.Add("ss2=1");
        fields.Add($"sys={systemVersion}");
        fields.Add($"mod={deviceModel}");
        fields.Add("channelid=18");
        fields.Add($"ip={localIp}");
        fields.Add("net=1");
        fields.Add($"ver={CsccVersion}");
        fields.Add("gitversion=7aa8a76");
        fields.Add($"time={nowMs.ToString(CultureInfo.InvariantCulture)}");
        fields.Add($"userid={userid}");
        fields.Add($"ss3={ss3}");

        var eventBuffer = Encoding.UTF8.GetBytes(string.Join('&', fields));
        var line1 = string.Join('\t',
            "4", "1", uuid, "0", CsccAppId, CsccVersion, "18", systemVersion, deviceModel, uuid, mid, "0",
            "000000000000000000000000000000000000");
        var line2 = string.Join('\t',
            eventBuffer.Length.ToString(CultureInfo.InvariantCulture),
            "10048", "0", nowSec.ToString(CultureInfo.InvariantCulture), "1", userid, "0", "0");

        var headerBytes = Encoding.UTF8.GetBytes($"{line1}\r\n{line2}\r\n");
        var compressedEvent = KgCrypto.ZlibCompress(eventBuffer);
        var plain = new byte[headerBytes.Length + compressedEvent.Length];
        Buffer.BlockCopy(headerBytes, 0, plain, 0, headerBytes.Length);
        Buffer.BlockCopy(compressedEvent, 0, plain, headerBytes.Length, compressedEvent.Length);

        var keyHex = KgUtils.Md5(uuid + session.ClientTime + session.Field2 + session.ServerStr);
        var compressedPlain = KgCrypto.ZlibCompress(plain);
        var encrypted = KgCrypto.Aes256CbcEncryptBytes(
            compressedPlain,
            Encoding.UTF8.GetBytes(keyHex),
            Encoding.UTF8.GetBytes(uuid[..16]));

        var query = new Dictionary<string, string>
        {
            ["cookie"] = session.Cookie,
            ["length"] = plain.Length.ToString(CultureInfo.InvariantCulture),
            ["appid"] = CsccAppId,
            ["_t"] = nowSec.ToString(CultureInfo.InvariantCulture)
        };

        var sortedPrefix = new StringBuilder();
        foreach (var kv in query.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            sortedPrefix.Append(kv.Key);
            sortedPrefix.Append(kv.Value);
        }
        sortedPrefix.Append(CsccAppKey);

        var prefixBytes = Encoding.UTF8.GetBytes(sortedPrefix.ToString());
        var signBuffer = new byte[prefixBytes.Length + encrypted.Length];
        Buffer.BlockCopy(prefixBytes, 0, signBuffer, 0, prefixBytes.Length);
        Buffer.BlockCopy(encrypted, 0, signBuffer, prefixBytes.Length, encrypted.Length);
        query["sign"] = KgUtils.Md5(signBuffer);

        return (query, encrypted);
    }

    internal static string? NormalizeCsccUuid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var cleaned = raw.Trim().Replace("-", "", StringComparison.Ordinal);
        if (cleaned.Length != 32)
            return null;

        foreach (var ch in cleaned)
        {
            if (!char.IsAsciiLetterOrDigit(ch))
                return null;
        }

        return cleaned;
    }

    private Task<CsccSession> GetOrCreateCsccSessionAsync(
        string cacheKey,
        string uuid,
        string mid,
        string deviceModel,
        string systemVersion,
        int screenWidth,
        int screenHeight)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_csccSessionLock)
        {
            PruneExpiredSessionsLocked(now);
            if (_csccSessions.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
                return cached.Pending;

            while (_csccSessions.Count >= CsccMaxCachedSessions && _csccSessionOrder.Count > 0)
            {
                var oldestKey = _csccSessionOrder.Dequeue();
                _csccSessions.Remove(oldestKey);
            }

            var pending = CreateCsccSessionAsync(uuid, mid, deviceModel, systemVersion, screenWidth, screenHeight);
            _csccSessions[cacheKey] = new CachedCsccSession(pending, now + CsccSessionTtl);
            _csccSessionOrder.Enqueue(cacheKey);
            return pending;
        }
    }

    private void PruneExpiredSessionsLocked(DateTimeOffset now)
    {
        if (_csccSessions.Count == 0)
            return;

        List<string>? expired = null;
        foreach (var (key, entry) in _csccSessions)
        {
            if (entry.ExpiresAt <= now)
            {
                expired ??= [];
                expired.Add(key);
            }
        }

        if (expired is null)
            return;

        foreach (var key in expired)
            _csccSessions.Remove(key);
    }

    private void InvalidateCsccSession(string cacheKey)
    {
        lock (_csccSessionLock)
            _csccSessions.Remove(cacheKey);
    }

    private async Task<CsccSession> CreateCsccSessionAsync(
        string uuid,
        string mid,
        string deviceModel,
        string systemVersion,
        int screenWidth,
        int screenHeight)
    {
        var t1 = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var qryBodyObj = new JsonObject
        {
            ["machine"] = deviceModel,
            ["mid"] = mid,
            ["uuid"] = uuid,
            ["wh"] = new JsonArray(screenWidth, screenHeight)
        };
        var qryBodyJson = JsonSerializer.Serialize(qryBodyObj, AppJsonContext.Default.JsonObject);
        var qrySign = KgUtils.Md5($"_t{t1}appid{CsccQryDidAppId}{CsccQryDidSalt}{qryBodyJson}");

        var deviceResult = await SendCsccRequestAsync(
            "/v3/qrydid",
            HttpMethod.Post,
            new Dictionary<string, string>
            {
                ["appid"] = CsccQryDidAppId,
                ["_t"] = t1,
                ["sign"] = qrySign
            },
            Encoding.UTF8.GetBytes(qryBodyJson),
            systemVersion,
            kind: "Gen").ConfigureAwait(false);

        if (!deviceResult.Accepted)
            throw new CsccStageException(deviceResult);

        var deviceId = ExtractDeviceId(deviceResult.Raw);
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new CsccStageException(new CsccListenReportResult(false, "/v3/qrydid", 502, null, "CSCC 未返回 deviceid。", deviceResult.Raw));

        var field2 = CsccField2Factory?.Invoke() ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sPlain = Encoding.UTF8.GetBytes($"{uuid}\t{field2}\t{nowMs.ToString(CultureInfo.InvariantCulture)}\t{deviceId}");
        var s = KgCrypto.RsaEncryptPkcs1Base64(sPlain, isLite: true);
        var t2 = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var genSign = KgUtils.Md5($"_t{t2}appid{CsccAppId}s{s}{CsccAppKey}");

        var genResult = await SendCsccRequestAsync(
            "/v2/gen",
            HttpMethod.Get,
            new Dictionary<string, string>
            {
                ["s"] = s,
                ["appid"] = CsccAppId,
                ["_t"] = t2,
                ["sign"] = genSign
            },
            binaryBody: null,
            systemVersion,
            kind: "Gen").ConfigureAwait(false);

        if (!genResult.Accepted)
            throw new CsccStageException(genResult);

        var encryptedSessionBase64 = ExtractStringData(genResult.Raw);
        if (string.IsNullOrWhiteSpace(encryptedSessionBase64))
            throw new CsccStageException(new CsccListenReportResult(false, "/v2/gen", 502, null, "CSCC 会话响应缺少密文 data。", genResult.Raw));

        try
        {
            var decryptedBytes = KgCrypto.Aes256CbcDecryptBytes(
                Convert.FromBase64String(encryptedSessionBase64),
                Encoding.UTF8.GetBytes(field2),
                Encoding.UTF8.GetBytes(uuid[..16]));
            var sessionJson = JsonElement.Parse(decryptedBytes);
            var cookie = ReadJsonStringOrNumber(sessionJson, "cookie");
            var clientTime = ReadJsonStringOrNumber(sessionJson, "clienttime");
            var serverStr = ReadJsonStringOrNumber(sessionJson, "serverstr");
            if (string.IsNullOrEmpty(cookie) || string.IsNullOrEmpty(clientTime) || string.IsNullOrEmpty(serverStr))
                throw new InvalidOperationException("CSCC session missing required fields.");

            return new CsccSession(cookie, clientTime, serverStr, field2);
        }
        catch (Exception ex)
        {
            throw new CsccStageException(new CsccListenReportResult(false, "/v2/gen", 502, null, $"CSCC 会话响应无效: {ex.Message}", genResult.Raw));
        }
    }

    private async Task<CsccListenReportResult> SendCsccRequestAsync(
        string path,
        HttpMethod method,
        Dictionary<string, string> query,
        byte[]? binaryBody,
        string systemVersion,
        string kind)
    {
        var headers = new Dictionary<string, string>();
        if (!string.Equals(path, "/v3/qrydid", StringComparison.Ordinal))
        {
            headers["KG-Rec"] = "1";
            headers["User-Agent"] = $"Android{systemVersion}-1070-{CsccVersion}-18-0-Cscc{kind}-wifi";
        }

        var responseBytes = await transport.SendBytesAsync(new KgRequest
        {
            Method = method,
            BaseUrl = CsccBaseUrl,
            Path = path,
            Params = query,
            BinaryBody = binaryBody,
            ContentType = "application/octet-stream",
            ClearDefaultParams = true,
            ClearDefaultHeaders = true,
            NotSignature = true,
            SignatureType = SignatureType.None,
            CustomHeaders = headers
        }).ConfigureAwait(false);

        if (responseBytes.Length == 0)
            return new CsccListenReportResult(true, path, 200, 0);

        JsonElement body;
        try
        {
            body = JsonElement.Parse(responseBytes);
        }
        catch (JsonException)
        {
            // 非 JSON 明文且 HTTP 200（参考 request.js 兜底语义）
            return new CsccListenReportResult(true, path, 200, 0);
        }

        if (body.ValueKind != JsonValueKind.Object)
            return new CsccListenReportResult(true, path, 200, 0, Raw: body);

        var status = ReadNullableInt(body, "status");
        var errCode = ReadNullableInt(body, "error_code") ?? ReadNullableInt(body, "errcode");
        var rejected = status is 0 || (errCode.HasValue && errCode.Value != 0);
        var message = rejected ? PickErrorMessage(body) : null;
        return new CsccListenReportResult(!rejected, path, rejected ? 502 : (status ?? 200), errCode ?? 0, message, body);
    }

    private static string BuildCsccCacheKey(
        string uuid,
        string mid,
        string userid,
        string token,
        string deviceModel,
        string systemVersion,
        int screenWidth,
        int screenHeight)
    {
        var arr = new JsonArray(uuid, mid, userid, token, deviceModel, systemVersion, screenWidth, screenHeight);
        return KgUtils.Md5(JsonSerializer.Serialize(arr, AppJsonContext.Default.JsonArray));
    }

    private static bool IsCleanCsccField(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        foreach (var ch in value)
        {
            if (ch is '&' or '\t' or '\r' or '\n')
                return false;
        }

        return true;
    }

    private static bool IsCleanCsccDeviceModel(string value)
    {
        if (!IsCleanCsccField(value) || value.Length > 128)
            return false;

        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7f)
                return false;
        }

        return true;
    }

    private static bool IsValidSystemVersion(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 16)
            return false;

        var prevDot = true;
        foreach (var ch in value)
        {
            if (ch == '.')
            {
                if (prevDot)
                    return false;
                prevDot = true;
                continue;
            }

            if (!char.IsAsciiDigit(ch))
                return false;
            prevDot = false;
        }

        return !prevDot;
    }

    private static string? ExtractDeviceId(JsonElement? root)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj)
            return null;

        if (obj.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
            return ReadJsonStringOrNumber(dataProp, "deviceid");

        return null;
    }

    private static string? ExtractStringData(JsonElement? root)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj)
            return null;

        if (obj.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.String)
            return dataProp.GetString();

        return null;
    }

    private static string? ReadJsonStringOrNumber(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop))
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }

    private static int? ReadNullableInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val))
            return val;
        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        return null;
    }

    private static string? PickErrorMessage(JsonElement obj)
    {
        foreach (var key in new[] { "msg", "message", "errmsg", "error", "reason" })
        {
            var value = ReadJsonStringOrNumber(obj, key);
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    internal readonly record struct CsccSession(string Cookie, string ClientTime, string ServerStr, string Field2);

    private readonly record struct CachedCsccSession(Task<CsccSession> Pending, DateTimeOffset ExpiresAt);

    private sealed class CsccStageException(CsccListenReportResult result) : Exception(result.Message)
    {
        public CsccListenReportResult Result { get; } = result;
    }

    public Task<JsonElement> GetLatestSongsAsync(string userid, string token, int pageSize = 30)
    {
        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            Path = "/playque/devque/v1/get_latest_songs",
            Body = new JsonObject
            {
                ["area_code"] = "1",
                ["sources"] = new JsonArray("pc", "mobile", "tv", "car"),
                ["userid"] = long.TryParse(userid, out var uid) ? uid : 0,
                ["ret_info"] = 1,
                ["token"] = token,
                ["pagesize"] = pageSize
            },
            SignatureType = SignatureType.Default
        });
    }

    /// <summary>查询用户听歌等级与服务端累计听歌秒数（Lite v2 协议）。</summary>
    public Task<JsonElement> GetGradeInfoAsync(string userid, string mid, string uuid, string dfid)
    {
        return SendGradeInfoRequestAsync(userid, token: null, mid, uuid, dfid, dSec: null, diffSec: null);
    }

    /// <summary>上报新增听歌秒数以同步听歌等级（dSec 为服务端基线，diffSec 为本次新增秒数）。</summary>
    public Task<JsonElement> ReportGradeProgressAsync(
        string userid,
        string token,
        string mid,
        string uuid,
        string dfid,
        long dSec,
        int diffSec,
        int yType = 0,
        int mType = 0)
    {
        return SendGradeInfoRequestAsync(userid, token, mid, uuid, dfid, dSec, diffSec, yType, mType);
    }

    public Task<JsonElement> AddListenTimeAsync(string userid, string token, string mid, string uuid = "-",
        string dfid = "-", long? dSec = null, int? diffSec = null)
    {
        return SendGradeInfoRequestAsync(userid, token, mid, uuid, dfid, dSec, diffSec);
    }

    private Task<JsonElement> SendGradeInfoRequestAsync(
        string userid,
        string? token,
        string mid,
        string uuid,
        string dfid,
        long? dSec,
        int? diffSec,
        int yType = 0,
        int mType = 0)
    {
        var clientTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var uid = long.TryParse(userid, out var parsedUid) ? parsedUid : 0;
        var resolvedUuid = string.IsNullOrWhiteSpace(uuid) ? "-" : uuid;
        var resolvedDfid = string.IsNullOrWhiteSpace(dfid) ? "-" : dfid;
        var isReport = dSec.HasValue && diffSec.HasValue;

        var body = new JsonObject
        {
            ["mid"] = mid,
            ["type"] = 1,
            ["uuid"] = resolvedUuid,
            ["userid"] = uid
        };

        string p;
        if (isReport)
        {
            var baselineSec = dSec!.Value;
            var deltaSec = diffSec!.Value;
            var md5 = KgUtils.Md5($"{baselineSec}{deltaSec}{yType}{mType}");
            var pPayload = new JsonObject
            {
                ["token"] = token ?? "",
                ["md5"] = md5
            };
            p = KgCrypto.RsaEncryptNoPadding(JsonSerializer.Serialize(pPayload, AppJsonContext.Default.JsonObject))
                .ToUpperInvariant();
            body["d_sec"] = baselineSec;
            body["diff_sec"] = deltaSec;
            body["y_type"] = yType;
            body["m_type"] = mType;
        }
        else
        {
            var pPayload = new JsonObject
            {
                ["clienttime"] = clientTime,
                ["userid"] = uid
            };
            p = KgCrypto.RsaEncryptNoPadding(JsonSerializer.Serialize(pPayload, AppJsonContext.Default.JsonObject))
                .ToUpperInvariant();
        }

        body["p"] = p;
        body["appid"] = KuGouConfig.AppId;
        body["clientver"] = GradeInfoClientVer;
        body["clienttime"] = clientTime;
        body["key"] = KgSigner.CalcLoginKey(clientTime, GradeInfoClientVer);

        var tHash = Random.Shared.Next(0, 0x10000000).ToString("x7");

        return transport.SendAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            BaseUrl = "http://userinfo.user.kugou.com",
            Path = "/v2/get_grade_info",
            Params = new Dictionary<string, string> { ["dfid"] = resolvedDfid },
            Body = body,
            ClearDefaultParams = true,
            NotSignature = true,
            SignatureType = SignatureType.None,
            ContentType = "text/plain; charset=ISO-8859-1",
            CustomHeaders = new Dictionary<string, string>
            {
                ["User-Agent"] = $"Android15-1070-{GradeInfoClientVer}-201-0-get_user_grade_info-wifi",
                ["mid"] = mid,
                ["dfid"] = resolvedDfid,
                ["KG-THash"] = tHash,
                ["KG-Rec"] = "1",
                ["KG-RC"] = "1"
            }
        });
    }
}
