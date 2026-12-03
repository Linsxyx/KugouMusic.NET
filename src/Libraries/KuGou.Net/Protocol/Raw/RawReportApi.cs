using System.Text.Json;
using System.Text.Json.Nodes;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Transport;
using KuGou.Net.util;

namespace KuGou.Net.Protocol.Raw;

public class RawReportApi(IKgTransport transport)
{
    public Task<JsonElement> UploadPlayHistoryAsync(string userid, string token, long mixSongId,
        long? timestamp = null, int playCount = 1)
    {
        var ot = timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return UploadPlayHistoryBatchAsync(userid, token, [new PlayHistoryUploadEntry(mixSongId, ot, Math.Max(1, playCount))]);
    }

    /// <summary>批量上传播放历史条目到酷狗云端（/playhistory/v1/upload_songs）。</summary>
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

            songs.Add(new JsonObject
            {
                ["mxid"] = entry.MixSongId,
                ["op"] = 1,
                ["ot"] = entry.PlayedAtUnixSeconds > 0 ? entry.PlayedAtUnixSeconds : fallbackNow,
                ["pc"] = Math.Max(1, entry.PlayCount)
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

    private const string GradeInfoClientVer = "10597";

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
                ["KG-THash"] = tHash,
                ["KG-Rec"] = "1",
                ["KG-RC"] = "1"
            }
        });
    }
}
