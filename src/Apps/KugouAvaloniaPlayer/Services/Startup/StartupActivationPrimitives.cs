using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Serialization;

namespace KugouAvaloniaPlayer.Services.Startup;

internal static class StartupActivationConstants
{
    public const string MutexName = "KugouAvaloniaPlayer.SingleInstance";
    public const string PipeName = "KugouAvaloniaPlayer.StartupActivation";
    public const string UnixDirectoryName = "kugou-player";
    public const string UnixLockFileName = "instance.lock";
    public const string UnixSocketFileName = "activate.sock";

    public const string ActivateKind = "activate";
    public const string EnforceSingleInstanceArg = "--enforce-single-instance";
    public const string XdgActivationTokenEnvVar = "XDG_ACTIVATION_TOKEN";

    public const int ForwardRetryCount = 20;
    public const int ConnectTimeoutMilliseconds = 250;
    public const int RetryDelayMilliseconds = 150;
    public const int ReadTimeoutMilliseconds = 2000;
    public const int MaxPayloadBytes = 64 * 1024;
    public const int MaxUnixSocketPathBytes = 100;
}

internal enum StartupInstanceLaunchResult
{
    LaunchAsPrimary,
    ForwardedToPrimary,
    LaunchAsPrimaryAfterForwardRetryFailure,
    PrimaryRunningWithoutAck,
    Bypassed
}

internal sealed record StartupActivationRequest(
    string Kind,
    string[] Args,
    string? ActivationToken = null)
{
    public static StartupActivationRequest CreateActivate(string[] args, string? activationToken = null)
    {
        return new StartupActivationRequest(
            StartupActivationConstants.ActivateKind,
            args ?? Array.Empty<string>(),
            string.IsNullOrWhiteSpace(activationToken) ? null : activationToken);
    }
}

[JsonSerializable(typeof(StartupActivationRequest))]
internal partial class StartupActivationJsonContext : JsonSerializerContext
{
}

internal sealed record StartupInstanceOptions(
    string MutexName,
    string PipeName,
    string? UnixEndpointDirectory = null,
    int ForwardRetryCount = StartupActivationConstants.ForwardRetryCount,
    int ConnectTimeoutMilliseconds = StartupActivationConstants.ConnectTimeoutMilliseconds,
    int RetryDelayMilliseconds = StartupActivationConstants.RetryDelayMilliseconds,
    bool IsDebugScope = false)
{
    public static StartupInstanceOptions Default { get; } =
#if DEBUG
        CreateDefault(isDebugScope: true);
#else
        CreateDefault(isDebugScope: false);
#endif

    public static StartupInstanceOptions CreateDefault(bool isDebugScope)
    {
        var suffix = isDebugScope ? ".Debug" : string.Empty;
        return new StartupInstanceOptions(
            MutexName: StartupActivationConstants.MutexName + suffix,
            PipeName: StartupActivationConstants.PipeName + suffix,
            UnixEndpointDirectory: null,
            IsDebugScope: isDebugScope);
    }

    public string ResolveUnixEndpointDirectory()
    {
        if (!string.IsNullOrWhiteSpace(UnixEndpointDirectory))
            return UnixEndpointDirectory;

        return StartupEndpointResolver.ResolveUnixEndpointDirectory(IsDebugScope);
    }

    public string ResolveUnixLockFilePath() =>
        Path.Combine(ResolveUnixEndpointDirectory(), StartupActivationConstants.UnixLockFileName);

    public string ResolveUnixSocketPath() =>
        Path.Combine(ResolveUnixEndpointDirectory(), StartupActivationConstants.UnixSocketFileName);
}

internal static partial class StartupEndpointResolver
{
    public static string ResolveUnixEndpointDirectory(bool isDebugScope)
    {
        var dirName = isDebugScope
            ? $"{StartupActivationConstants.UnixDirectoryName}-debug"
            : StartupActivationConstants.UnixDirectoryName;

        return ResolveUnixEndpointDirectory(
            dirName,
            OperatingSystem.IsLinux(),
            OperatingSystem.IsMacOS(),
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Path.GetTempPath(),
            GetUserScopeKey());
    }

    internal static string ResolveUnixEndpointDirectory(
        string directoryName,
        bool isLinux,
        bool isMacOS,
        string? xdgRuntimeDir,
        string? localAppData,
        string tempPath,
        string userScopeKey)
    {
        var candidates = BuildCandidates(directoryName, isLinux, isMacOS, xdgRuntimeDir, localAppData, tempPath, userScopeKey);

        foreach (var candidate in candidates)
        {
            if (TryValidateAndPrepareDirectory(candidate))
                return candidate;
        }

        // 兜底：返回最短的 /tmp 路径，避免启动期直接抛出异常。
        var fallback = Path.Combine("/tmp", $"{directoryName}-{userScopeKey}");
        try
        {
            EnsureDirectorySecure(fallback);
        }
        catch
        {
            // 后续拿锁失败会由调用方记录并处理。
        }

        return fallback;
    }

    private static List<string> BuildCandidates(
        string directoryName,
        bool isLinux,
        bool isMacOS,
        string? xdgRuntimeDir,
        string? localAppData,
        string tempPath,
        string userScopeKey)
    {
        var candidates = new List<string>(4);

        if (isLinux)
        {
            if (!string.IsNullOrWhiteSpace(xdgRuntimeDir) && Path.IsPathRooted(xdgRuntimeDir) && Directory.Exists(xdgRuntimeDir))
                candidates.Add(Path.Combine(xdgRuntimeDir, directoryName));

            candidates.Add(Path.Combine("/tmp", $"{directoryName}-{userScopeKey}"));

            if (!string.IsNullOrWhiteSpace(localAppData))
                candidates.Add(Path.Combine(localAppData, "kugou", directoryName == StartupActivationConstants.UnixDirectoryName ? "run" : "run-debug"));
        }
        else if (isMacOS)
        {
            if (!string.IsNullOrWhiteSpace(localAppData))
                candidates.Add(Path.Combine(localAppData, "kugou", directoryName == StartupActivationConstants.UnixDirectoryName ? "run" : "run-debug"));

            if (!string.IsNullOrWhiteSpace(tempPath))
                candidates.Add(Path.Combine(tempPath, directoryName));

            candidates.Add(Path.Combine("/tmp", $"{directoryName}-{userScopeKey}"));
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(tempPath))
                candidates.Add(Path.Combine(tempPath, directoryName));
        }

        return candidates;
    }

    internal static bool IsSocketPathWithinLimit(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return false;

        var socketPath = Path.Combine(directoryPath, StartupActivationConstants.UnixSocketFileName);
        return Encoding.UTF8.GetByteCount(socketPath) <= StartupActivationConstants.MaxUnixSocketPathBytes;
    }

    private static bool TryValidateAndPrepareDirectory(string directoryPath)
    {
        if (!IsSocketPathWithinLimit(directoryPath))
            return false;

        try
        {
            if (Directory.Exists(directoryPath))
            {
                var info = new DirectoryInfo(directoryPath);
                if (info.LinkTarget is not null)
                    return false;
            }
            else if (File.Exists(directoryPath))
            {
                return false;
            }

            EnsureDirectorySecure(directoryPath);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void EnsureDirectorySecure(string directoryPath)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            EnsureUnixDirectorySecure(directoryPath);
            return;
        }

        Directory.CreateDirectory(directoryPath);
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static void EnsureUnixDirectorySecure(string directoryPath)
    {
        const UnixFileMode OwnerOnlyDirMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        if (!Directory.Exists(directoryPath))
        {
            Directory.CreateDirectory(directoryPath, OwnerOnlyDirMode);
            return;
        }

        // 若目录落在共享 /tmp 下，确保权限仅当前用户可读写执行（若被他用户抢占则抛 UnauthorizedAccessException）。
        if (directoryPath.StartsWith("/tmp/", StringComparison.Ordinal))
            File.SetUnixFileMode(directoryPath, OwnerOnlyDirMode);
    }

    private static string GetUserScopeKey()
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                return GetUnixUid().ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                // 回退到用户名
            }
        }

        var raw = Environment.UserName;
        if (string.IsNullOrWhiteSpace(raw))
            return "user";

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
                sb.Append(ch);
        }

        return sb.Length > 0 ? sb.ToString() : "user";
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint GetUnixUid();
}
