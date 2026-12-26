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

    private (string Mid, string Uuid, string Dfid, string DeviceModel) ResolveDeviceIdentity()
    {
        var session = _sessionManager.Session;
        var dfid = string.IsNullOrWhiteSpace(session.Dfid) ? "-" : session.Dfid;
        var mid = string.IsNullOrWhiteSpace(session.Mid) || session.Mid == "-"
            ? KgUtils.CalcNewMid(dfid)
            : session.Mid;
        var uuid = RawReportApi.NormalizeCsccUuid(session.Uuid)
                   ?? RawReportApi.NormalizeCsccUuid(session.InstallGuid)
                   ?? (!string.IsNullOrWhiteSpace(session.Uuid) && session.Uuid != "-"
                       ? session.Uuid
                       : !string.IsNullOrWhiteSpace(session.InstallGuid)
                           ? session.InstallGuid
                           : "-");
        var deviceModel = !string.IsNullOrWhiteSpace(session.InstallDev) ? session.InstallDev : "KuGouMusicApi";
        return (mid, uuid, dfid, deviceModel);
    }

    public async Task<JsonElement?> UploadPlayHistoryAsync(long mixSongId, long? timestamp = null, int playCount = 1)
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        return await _rawApi.UploadPlayHistoryAsync(session.UserId, session.Token, mixSongId, timestamp, playCount);
    }

    /// <summary>批量上传本地播放历史到酷狗云端（旧版 /playhistory/v1/upload_songs）。</summary>
    public async Task<JsonElement?> UploadPlayHistoryBatchAsync(IReadOnlyList<PlayHistoryUploadEntry> entries)
    {
        if (!IsLoggedIn() || entries.Count == 0) return null;
        var session = _sessionManager.Session;
        return await _rawApi.UploadPlayHistoryBatchAsync(session.UserId, session.Token, entries);
    }

    /// <summary>概念版云端播放历史单条上传（起播即报，POST /playhistory/youth/v1/upload_songs）。</summary>
    public async Task<YouthPlayHistoryUploadResult> UploadYouthPlayHistoryAsync(
        long mixSongId,
        long? playedAtUnixSeconds = null,
        int playCount = 1,
        int operation = 1,
        bool requirePerItemConfirmation = true)
    {
        if (!IsLoggedIn() || mixSongId <= 0)
            return new YouthPlayHistoryUploadResult(false, null, [], mixSongId > 0 ? [mixSongId] : [], "未登录或曲目 ID 无效。");

        var ot = playedAtUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return await UploadYouthPlayHistoryBatchAsync(
            [new PlayHistoryUploadEntry(mixSongId, ot, Math.Max(0, playCount), operation)],
            requirePerItemConfirmation: requirePerItemConfirmation);
    }

    /// <summary>概念版云端播放历史批量上传（每批最多 100 首，POST /playhistory/youth/v1/upload_songs）。</summary>
    public async Task<YouthPlayHistoryUploadResult> UploadYouthPlayHistoryBatchAsync(
        IReadOnlyList<PlayHistoryUploadEntry> entries,
        int deviceType = 1,
        bool requirePerItemConfirmation = true)
    {
        if (!IsLoggedIn() || entries.Count == 0)
            return new YouthPlayHistoryUploadResult(false, null, [], [], "未登录或没有可上传的曲目。");

        var session = _sessionManager.Session;
        var (mid, _, dfid, _) = ResolveDeviceIdentity();
        return await _rawApi.UploadYouthPlayHistoryAsync(
            session.UserId, session.Token, mid, dfid, entries, deviceType, requirePerItemConfirmation);
    }

    /// <summary>概念版云端播放历史墓碑删除（op=0，逐条确认，POST /playhistory/youth/v1/upload_songs）。</summary>
    public Task<YouthPlayHistoryUploadResult> RemoveYouthPlayHistoryAsync(
        IReadOnlyList<long> mixSongIds,
        long? operatedAtUnixSeconds = null,
        int deviceType = 1)
    {
        var ot = operatedAtUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var entries = new List<PlayHistoryUploadEntry>(mixSongIds.Count);
        foreach (var id in mixSongIds)
        {
            if (id > 0)
                entries.Add(new PlayHistoryUploadEntry(id, ot, PlayCount: 1, Operation: 0));
        }

        return UploadYouthPlayHistoryBatchAsync(entries, deviceType, requirePerItemConfirmation: true);
    }

    /// <summary>CSCC lite 真实播放事件上报（start/end，d.kugou.com）。</summary>
    public async Task<CsccListenReportResult> ReportListenEventAsync(
        string eventType,
        long mixSongId,
        long? durationMs = null,
        string state = "完整播放")
    {
        if (!IsLoggedIn())
            return new CsccListenReportResult(false, "auth", 401, 401, "未登录。");

        var session = _sessionManager.Session;
        var (mid, uuid, _, deviceModel) = ResolveDeviceIdentity();
        return await _rawApi.ReportListenEventAsync(
            session.UserId,
            session.Token,
            mid,
            uuid,
            mixSongId,
            eventType,
            durationMs,
            state,
            deviceModel).ConfigureAwait(false);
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
        var (mid, uuid, dfid, _) = ResolveDeviceIdentity();
        var json = await _rawApi.GetGradeInfoAsync(session.UserId, mid, uuid, dfid);
        return KgApiResponseParser.Parse(json, AppJsonContext.Default.GradeInfoModel);
    }

    /// <summary>上报本次新增听歌秒数（dSec 为服务端基线，diffSec 为新增秒数）。</summary>
    public async Task<GradeProgressReportResult> ReportGradeProgressAsync(long dSec, int diffSec)
    {
        if (!IsLoggedIn())
            return new GradeProgressReportResult(false, null, null);

        var session = _sessionManager.Session;
        var (mid, uuid, dfid, _) = ResolveDeviceIdentity();
        var json = await _rawApi.ReportGradeProgressAsync(session.UserId, session.Token, mid, uuid, dfid, dSec, diffSec);

        int? status = json.TryGetProperty("status", out var statusProp) && statusProp.TryGetInt32(out var s) ? s : null;
        int? errCode = null;
        if (json.TryGetProperty("error_code", out var errProp) && errProp.TryGetInt32(out var ec))
            errCode = ec;
        else if (json.TryGetProperty("errcode", out var ecProp) && ecProp.TryGetInt32(out var ec2))
            errCode = ec2;

        var accepted = status is not 0 && (status is null || status < 400) && (!errCode.HasValue || errCode.Value == 0);
        var parsed = KgApiResponseParser.Parse(json, AppJsonContext.Default.GradeInfoModel);
        return new GradeProgressReportResult(
            accepted,
            status,
            errCode,
            json,
            ServerTotalSeconds: parsed?.TotalListenSeconds,
            ServerDurationMinutes: parsed?.DurationSeconds,
            ServerGrade: parsed?.Grade,
            ServerCurrentPoint: parsed?.CurrentPoint);
    }

    public async Task<JsonElement?> AddListenTimeAsync(long? dSec = null, int? diffSec = null)
    {
        if (!IsLoggedIn()) return null;
        var session = _sessionManager.Session;
        var (mid, uuid, dfid, _) = ResolveDeviceIdentity();
        return await _rawApi.AddListenTimeAsync(session.UserId, session.Token, mid, uuid, dfid, dSec, diffSec);
    }
}
