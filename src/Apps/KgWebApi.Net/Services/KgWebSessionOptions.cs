using System.Buffers.Text;
using System.Security.Cryptography;

namespace KgWebApi.Net.Services;

public sealed class KgWebSessionOptions
{
    public const string SectionName = "Session";

    public int TtlDays { get; set; } = 30;
    public int CleanupIntervalHours { get; set; } = 6;

    public TimeSpan GetTtl() => TimeSpan.FromDays(TtlDays > 0 ? TtlDays : 30);

    public TimeSpan GetCleanupInterval() => TimeSpan.FromHours(CleanupIntervalHours > 0 ? CleanupIntervalHours : 6);
}

public sealed class KgWebRateLimitOptions
{
    public const string SectionName = "RateLimiting";

    public const string AuthStrictPolicy = "auth-strict";
    public const string HeavyIoPolicy = "heavy-io";

    public int GlobalPermitLimit { get; set; } = 300;
    public int GlobalWindowSeconds { get; set; } = 60;

    public int AuthStrictPermitLimit { get; set; } = 10;
    public int AuthStrictWindowSeconds { get; set; } = 60;

    public int HeavyIoPermitLimit { get; set; } = 20;
    public int HeavyIoWindowSeconds { get; set; } = 60;
}

public sealed class KgWebReverseProxyOptions
{
    public const string SectionName = "ReverseProxy";

    public bool TrustAllProxies { get; set; }
    public int? ForwardLimit { get; set; } = 1;
    public List<string> KnownProxies { get; set; } = [];
    public List<string> KnownNetworks { get; set; } = [];
}

public static class KgWebSessionKeyGenerator
{
    public const int EntropyBytes = 32;

    public static string Generate()
    {
        Span<byte> randomBytes = stackalloc byte[EntropyBytes];
        RandomNumberGenerator.Fill(randomBytes);
        return Base64Url.EncodeToString(randomBytes);
    }
}
