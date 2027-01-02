using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace KaMusic.Core.Ipc;

/// <summary>
///     本机 IPC 实例注册表：按角色与 PID 隔离端点、自动校验存活并清理僵尸文件，支持「正在播放 > 最近活跃」智能路由。
/// </summary>
public static class IpcEndpointRegistry
{
    public const string EnvDirOverride = "KAMUSIC_IPC_DIR";
    private const string InstancesSubdir = "instances";

    public static string ResolveBaseDirectory(string? overrideDir = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return Path.GetFullPath(overrideDir);

        var env = Environment.GetEnvironmentVariable(EnvDirOverride);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env);

        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "kugou",
                "ipc");
        }

        if (OperatingSystem.IsLinux())
        {
            var xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (!string.IsNullOrWhiteSpace(xdgRuntime) && Directory.Exists(xdgRuntime))
                return Path.Combine(xdgRuntime, "kamusic");

            return Path.Combine(Path.GetTempPath(), $"kamusic-{Environment.UserName}");
        }

        // macOS: keep path compact to stay well under sockaddr_un.sun_path (104 bytes).
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var macDir = Path.Combine(home, "Library", "Caches", "kugou", "ipc");
        return macDir.Length <= 76 ? macDir : Path.Combine("/tmp", $"kamusic-{Environment.UserName}");
    }

    public static string BuildEndpoint(string baseDir, string role, int pid, string? instanceTag = null)
    {
        var normalizedRole = NormalizeRole(role);
        var suffix = string.IsNullOrWhiteSpace(instanceTag)
            ? pid.ToString(CultureInfo.InvariantCulture)
            : $"{pid}-{instanceTag}";

        if (OperatingSystem.IsWindows())
            return $"kamusic-{normalizedRole}-{suffix}";

        EnsurePrivateDirectory(baseDir);
        var candidate = Path.Combine(baseDir, $"{normalizedRole}-{suffix}.sock");
        if (candidate.Length <= 96)
            return candidate;

        var shortDir = Path.Combine("/tmp", "kamusic-ipc");
        EnsurePrivateDirectory(shortDir);
        return Path.Combine(shortDir, $"{normalizedRole}-{suffix}.sock");
    }

    public static void Register(string baseDir, IpcInstanceDescriptor descriptor, string? instanceTag = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        EnsurePrivateDirectory(baseDir);
        var instancesDir = Path.Combine(baseDir, InstancesSubdir);
        EnsurePrivateDirectory(instancesDir);

        var filePath = GetDescriptorPath(instancesDir, descriptor.Role, descriptor.Pid, instanceTag);
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(descriptor, IpcJsonContext.Default.IpcInstanceDescriptor);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, filePath, overwrite: true);
    }

    public static void Unregister(string baseDir, string role, int pid, string? endpoint = null, string? instanceTag = null)
    {
        try
        {
            var instancesDir = Path.Combine(baseDir, InstancesSubdir);
            var filePath = GetDescriptorPath(instancesDir, role, pid, instanceTag);
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
        catch
        {
        }

        if (!OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(endpoint))
        {
            try
            {
                if (File.Exists(endpoint))
                    File.Delete(endpoint);
            }
            catch
            {
            }
        }
    }

    public static IReadOnlyList<IpcInstanceDescriptor> ListLiveInstances(
        string? overrideDir = null,
        int? excludePid = null,
        string? excludeEndpoint = null)
    {
        var baseDir = ResolveBaseDirectory(overrideDir);
        var instancesDir = Path.Combine(baseDir, InstancesSubdir);
        if (!Directory.Exists(instancesDir))
            return [];

        var live = new List<IpcInstanceDescriptor>();
        string[] files;
        try
        {
            files = Directory.GetFiles(instancesDir, "*.json");
        }
        catch
        {
            return [];
        }

        foreach (var file in files)
        {
            IpcInstanceDescriptor? desc = null;
            try
            {
                var json = File.ReadAllText(file);
                desc = JsonSerializer.Deserialize(json, IpcJsonContext.Default.IpcInstanceDescriptor);
            }
            catch
            {
                TryDeleteFile(file);
                continue;
            }

            if (desc == null || desc.Pid <= 0 || string.IsNullOrWhiteSpace(desc.Endpoint))
            {
                TryDeleteFile(file);
                continue;
            }

            var alive = IsProcessAlive(desc.Pid) &&
                        (OperatingSystem.IsWindows() || File.Exists(desc.Endpoint));
            if (!alive)
            {
                TryDeleteFile(file);
                if (!OperatingSystem.IsWindows())
                    TryDeleteFile(desc.Endpoint);
                continue;
            }

            if (excludePid.HasValue && desc.Pid == excludePid.Value &&
                (string.IsNullOrWhiteSpace(excludeEndpoint) ||
                 string.Equals(desc.Endpoint, excludeEndpoint, StringComparison.Ordinal)))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(excludeEndpoint) &&
                string.Equals(desc.Endpoint, excludeEndpoint, StringComparison.Ordinal))
            {
                continue;
            }

            live.Add(desc);
        }

        return live;
    }

    public static IpcInstanceDescriptor? SelectTarget(
        string? preferredRole = null,
        string? overrideDir = null,
        int? excludePid = null,
        string? excludeEndpoint = null)
    {
        var live = ListLiveInstances(overrideDir, excludePid, excludeEndpoint);
        if (live.Count == 0)
            return null;

        IEnumerable<IpcInstanceDescriptor> candidates = live;
        if (!string.IsNullOrWhiteSpace(preferredRole))
        {
            var normalized = NormalizeRole(preferredRole);
            candidates = live.Where(d => string.Equals(d.Role, normalized, StringComparison.OrdinalIgnoreCase));
        }

        return candidates
            .OrderByDescending(static d => d.IsPlaying)
            .ThenByDescending(static d => d.LastActiveUnixMs)
            .ThenByDescending(static d => string.Equals(d.Role, IpcRoles.Cli, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
    }

    public static string NormalizeRole(string? role) =>
        string.Equals(role?.Trim(), IpcRoles.Desktop, StringComparison.OrdinalIgnoreCase)
            ? IpcRoles.Desktop
            : IpcRoles.Cli;

    public static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
            return false;

        if (pid == Environment.ProcessId)
            return true;

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // Process exists but cannot be queried due to permissions.
            return true;
        }
    }

    internal static void EnsurePrivateDirectory(string path)
    {
        if (!Directory.Exists(path))
            Directory.CreateDirectory(path);

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
            }
        }
    }

    private static string GetDescriptorPath(string instancesDir, string role, int pid, string? instanceTag)
    {
        var normalizedRole = NormalizeRole(role);
        var suffix = string.IsNullOrWhiteSpace(instanceTag)
            ? pid.ToString(CultureInfo.InvariantCulture)
            : $"{pid}-{instanceTag}";
        return Path.Combine(instancesDir, $"{normalizedRole}-{suffix}.json");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
