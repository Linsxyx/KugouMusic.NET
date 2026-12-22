using System.Text.Json;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Adapters.Common;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.util;

namespace KuGou.Net.Clients;

public class ReportClient
{
    private readonly RawReportApi _rawApi;
    private readonly KgSessionManager _sessionManager;

    public ReportClient(IKgTransport transport, KgSessionManager sessionManager)
        : this(new RawReportApi(transport), sessionManager)
    {
    }

    internal ReportClient(RawReportApi rawApi, KgSessionManager sessionManager)
    {
        _rawApi = rawApi;
        _sessionManager = sessionManager;
    }

    private bool IsLoggedIn()
    {
        var session = _sessionManager.Session;
        return !string.IsNullOrWhiteSpace(session.Token) && session.UserId != "0";
    }

    private (string Mid, string Uuid, string Dfid) ResolveDeviceIdentity()
    {
        var session = _sessionManager.Session;
        var dfid = string.IsNullOrWhiteSpace(session.Dfid) ? "-" : session.Dfid;
        var mid = string.IsNullOrWhiteSpace(session.Mid) || session.Mid == "-"
            ? KgUtils.CalcNewMid(dfid)
            : session.Mid;
        var uuid = !string.IsNullOrWhiteSpace(session.Uuid) && session.Uuid != "-"
            ? session.Uuid
            : !string.IsNullOrWhiteSpace(session.InstallGuid)
                ? session.InstallGuid
                : "-";
        return (mid, uuid, dfid);
    }

    public async Task<JsonElement?> UploadPlayHistoryAsync(long mixSongId, long? timestamp = null, int playCount = 1)
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        return await _rawApi.UploadPlayHistoryAsync(session.UserId, session.Token, mixSongId, timestamp, playCount);
    }

    /// <summary>批量上传本地播放历史到酷狗云端。</summary>
    public async Task<JsonElement?> UploadPlayHistoryBatchAsync(IReadOnlyList<PlayHistoryUploadEntry> entries)
    {
        if (!IsLoggedIn() || entries.Count == 0) return null;
        var session = _sessionManager.Session;
        return await _rawApi.UploadPlayHistoryBatchAsync(session.UserId, session.Token, entries);
    }

    public async Task<JsonElement?> GetLatestSongsAsync(int pageSize = 30)
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        return await _rawApi.GetLatestSongsAsync(session.UserId, session.Token, pageSize);
    }

    /// <summary>查询当前登录账号的听歌等级与服务端累计听歌秒数。</summary>
    public async Task<GradeInfoModel?> GetGradeInfoAsync()
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        var (mid, uuid, dfid) = ResolveDeviceIdentity();
        var json = await _rawApi.GetGradeInfoAsync(session.UserId, mid, uuid, dfid);
        return KgApiResponseParser.Parse(json, AppJsonContext.Default.GradeInfoModel);
    }

    /// <summary>上报本次新增听歌秒数（dSec 为服务端基线，diffSec 为新增秒数）。</summary>
    public async Task<GradeProgressReportResult> ReportGradeProgressAsync(long dSec, int diffSec)
    {
        if (!IsLoggedIn())
            return new GradeProgressReportResult(false, null, null);

        var session = _sessionManager.Session;
        var (mid, uuid, dfid) = ResolveDeviceIdentity();
        var json = await _rawApi.ReportGradeProgressAsync(session.UserId, session.Token, mid, uuid, dfid, dSec, diffSec);

        int? status = json.TryGetProperty("status", out var statusProp) && statusProp.TryGetInt32(out var s) ? s : null;
        int? errCode = null;
        if (json.TryGetProperty("error_code", out var errProp) && errProp.TryGetInt32(out var ec))
            errCode = ec;
        else if (json.TryGetProperty("errcode", out var ecProp) && ecProp.TryGetInt32(out var ec2))
            errCode = ec2;

        var accepted = status is not 0 && (status is null || status < 400) && (!errCode.HasValue || errCode.Value == 0);
        return new GradeProgressReportResult(accepted, status, errCode, json);
    }

    public async Task<JsonElement?> AddListenTimeAsync(long? dSec = null, int? diffSec = null)
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        var (mid, uuid, dfid) = ResolveDeviceIdentity();
        return await _rawApi.AddListenTimeAsync(session.UserId, session.Token, mid, uuid, dfid, dSec, diffSec);
    }
}
