using KuGou.Net.Infrastructure.Http;

namespace KaMusic.Core;

public static class NetworkError
{
    public static string? GetLocalProxyHint(Exception error) =>
        KgPrimaryHandler.GetRefusedLocalProxy(error) is { } endpoint
            ? $"本地代理 {endpoint} 拒绝连接。请启动代理软件或修正系统代理设置后重试。"
            : null;
}
