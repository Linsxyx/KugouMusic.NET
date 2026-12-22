using System;
using System.Security.Cryptography;
using KaMusic.Core.Auth;

namespace KugouAvaloniaPlayer.Services;

internal sealed class WindowsDpapiSessionProtector : ISessionProtector
{
    private const string ProtectedSessionPrefix = "KGSESSION:v1:";

    public string Protect(string json)
    {
        if (!OperatingSystem.IsWindows()) return json;

        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        return ProtectedSessionPrefix + Convert.ToBase64String(protectedBytes);
    }

    public string Unprotect(string content)
    {
        if (!content.StartsWith(ProtectedSessionPrefix, StringComparison.Ordinal)) return content;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Protected session file is Windows-only.");

        var protectedBytes = Convert.FromBase64String(content[ProtectedSessionPrefix.Length..]);
        var bytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }
}
