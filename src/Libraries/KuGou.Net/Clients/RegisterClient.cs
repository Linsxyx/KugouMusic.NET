using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.util;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KuGou.Net.Clients;

public class RegisterClient
{
    private readonly RawDeviceApi _rawApi;
    private readonly KgSessionManager _sessionManager;
    private readonly ILogger<RegisterClient> _logger;

    public RegisterClient(
        IKgTransport transport,
        KgSessionManager sessionManager,
        ILogger<RegisterClient>? logger = null,
        ILogger<RawDeviceApi>? rawLogger = null)
        : this(
            new RawDeviceApi(transport, sessionManager, rawLogger ?? NullLogger<RawDeviceApi>.Instance),
            sessionManager,
            logger)
    {
    }

    internal RegisterClient(
        RawDeviceApi rawApi,
        KgSessionManager sessionManager,
        ILogger<RegisterClient>? logger = null)
    {
        _rawApi = rawApi;
        _sessionManager = sessionManager;
        _logger = logger ?? NullLogger<RegisterClient>.Instance;
    }

    public async Task<bool> InitDeviceAsync()
    {
        var session = _sessionManager.Session;

        // 检查本地是否已有有效设备信息
        if (!string.IsNullOrEmpty(session.Dfid) && session.Dfid != "-")
            return true;

        _logger.LogInformation("[Device] 检测到新设备，开始注册风控信息 (V2)...");
        return await RegisterDeviceAsync();
    }

    private async Task<bool> RegisterDeviceAsync()
    {
        var session = _sessionManager.Session;

        var json = await _rawApi.RegisterDevAsync(session.UserId, session.Token);

        // 解析结果
        if (json.TryGetProperty("status", out var s) && s.GetInt32() == 1 &&
            json.TryGetProperty("data", out var data))
            if (data.TryGetProperty("dfid", out var dfidElem))
            {
                var serverDfid = dfidElem.GetString();

                if (!string.IsNullOrEmpty(serverDfid))
                {
                    session.Dfid = serverDfid;
                    session.Mid = KgUtils.CalcNewMid(serverDfid);
                    session.Uuid = KgUtils.Md5(session.Dfid + session.Mid);

                    _sessionManager.Persist();
                    return true;
                }
            }

        _logger.LogError("[Device] 注册失败:{json}", json);
        return false;
    }
}
