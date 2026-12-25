using System.Runtime.CompilerServices;
using KaMusic.Core.Storage;

namespace KaMusic.Core.Auth;

public interface ISessionProtector
{
    string Protect(string json);
    string Unprotect(string content);
}

/// <summary>
///     明文透传保护器：用于无稳定平台密钥环的宿主环境。
///     安全边界说明：
///     - Windows 使用 DPAPI（CurrentUser）；Android 使用 AndroidKeyStore AES-GCM；
///     - macOS 因采用 ad-hoc 签名（--sign -），二进制更新后 Keychain ACL 会失效；Linux 与 iOS 同样维持明文透传，
///       依赖本地数据库文件 0600 权限与系统沙箱隔离。
/// </summary>
public sealed class PassThroughSessionProtector : ISessionProtector
{
    public string Protect(string json) => json;
    public string Unprotect(string content) => content;
}

/// <summary>
///     通用敏感凭据编解码辅助（前缀 <c>enc:v1:</c>）：
///     避免重复加密，并对不带前缀的历史明文自动透明降级读取，实现无损平滑迁移。
/// </summary>
public static class ProtectedSecretCodec
{
    public const string Prefix = "enc:v1:";

    private static readonly ConditionalWeakTable<SqliteKvStore, ISessionProtector> StoreProtectors = new();

    public static bool IsProtected(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string ProtectIfNeeded(ISessionProtector? protector, string raw)
    {
        if (string.IsNullOrEmpty(raw) || IsProtected(raw))
            return raw;

        if (protector is null or PassThroughSessionProtector)
            return raw;

        var protectedValue = protector.Protect(raw);
        if (string.IsNullOrEmpty(protectedValue) || string.Equals(protectedValue, raw, StringComparison.Ordinal))
            return raw;

        return Prefix + protectedValue;
    }

    public static string UnprotectOrPlaintext(ISessionProtector? protector, string stored)
    {
        if (string.IsNullOrEmpty(stored) || !IsProtected(stored))
            return stored;

        var payload = stored[Prefix.Length..];
        if (protector is null)
            return payload;

        return protector.Unprotect(payload);
    }

    public static bool TryUnprotectOrPlaintext(
        ISessionProtector? protector,
        string? stored,
        out string value)
    {
        if (string.IsNullOrEmpty(stored))
        {
            value = stored ?? string.Empty;
            return true;
        }

        if (!IsProtected(stored))
        {
            value = stored;
            return true;
        }

        try
        {
            value = UnprotectOrPlaintext(protector, stored);
            return true;
        }
        catch
        {
            value = string.Empty;
            return false;
        }
    }

    internal static void BindStoreProtector(SqliteKvStore kvStore, ISessionProtector protector)
    {
        ArgumentNullException.ThrowIfNull(kvStore);
        ArgumentNullException.ThrowIfNull(protector);
        StoreProtectors.AddOrUpdate(kvStore, protector);
    }

    internal static ISessionProtector? TryGetStoreProtector(SqliteKvStore kvStore)
    {
        ArgumentNullException.ThrowIfNull(kvStore);
        return StoreProtectors.TryGetValue(kvStore, out var protector) ? protector : null;
    }
}
