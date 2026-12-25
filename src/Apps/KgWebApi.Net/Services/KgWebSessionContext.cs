namespace KgWebApi.Net.Services;

public interface IKgWebSessionContext
{
    string SessionKey { get; set; }
    bool IsExistingSession { get; set; }
}

public sealed class KgWebSessionContext : IKgWebSessionContext
{
    public string SessionKey { get; set; } = string.Empty;
    public bool IsExistingSession { get; set; }
}

public static class KgWebSessionDefaults
{
    public const string HeaderName = "X-Kg-Session-Id";
    public const string CookieName = "kg_sid";
    internal const string ForbiddenLegacyFallbackKey = "default";

    internal static bool IsForbiddenSessionKey(string? value)
    {
        return string.Equals(value, ForbiddenLegacyFallbackKey, StringComparison.OrdinalIgnoreCase);
    }
}
