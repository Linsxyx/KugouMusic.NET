using System.Reflection;
using System.Text.Json;
using Semver;

namespace KaMusic.Cli.Services;

internal enum CliInstallSource
{
    NpmWrapper,
    NpmDirect,
    Standalone
}

// 检测 npm 仓库 (@linsxyx/kamusic) 最新版本，并提供版本比对与状态文案。

internal sealed class TerminalUpdateService
{
    public const int UpdateExitCode = 42;
    public const string ReleasesUrl = "https://github.com/Linsxyx/KugouMusic.NET/releases";

    private static readonly string[] RegistryUrls =
    [
        "https://registry.npmjs.org/@linsxyx%2fkamusic/latest",
        "https://registry.npmmirror.com/@linsxyx/kamusic/latest"
    ];

    private static readonly HttpClient SharedHttp = CreateSharedHttpClient();

    private readonly HttpClient _http;
    private readonly CliInstallSource _installSource;

    public TerminalUpdateService()
        : this(SharedHttp, DetectInstallSource())
    {
    }

    internal TerminalUpdateService(HttpClient httpClient, CliInstallSource installSource)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _installSource = installSource;
        CurrentVersion = ResolveCurrentVersion();
    }

    public string CurrentVersion { get; }
    public string? LatestVersion { get; private set; }
    public bool HasUpdate { get; private set; }
    public bool IsChecking { get; private set; }
    public CliInstallSource InstallSource => _installSource;
    public bool SupportsInPlaceNpmUpdate => _installSource is CliInstallSource.NpmWrapper or CliInstallSource.NpmDirect;

    public string DisplayValue =>
        IsChecking
            ? $"v{CurrentVersion} (正在检查...)"
            : HasUpdate && !string.IsNullOrEmpty(LatestVersion)
                ? $"v{CurrentVersion} -> v{LatestVersion} 可更新"
                : !string.IsNullOrEmpty(LatestVersion)
                    ? $"v{CurrentVersion} (已是最新)"
                    : $"v{CurrentVersion}";

    public string HintText =>
        HasUpdate && !string.IsNullOrEmpty(LatestVersion)
            ? SupportsInPlaceNpmUpdate
                ? $"按 Enter 或快捷键 U 立即更新至 v{LatestVersion} 并重启"
                : $"独立二进制模式：请前往 {ReleasesUrl} 下载 v{LatestVersion}"
            : SupportsInPlaceNpmUpdate
                ? "按 Enter 或快捷键 U 检查 npm 最新版本（命令行可执行 kamusic update）"
                : $"按 Enter 或快捷键 U 检查最新版本（独立二进制请从 {ReleasesUrl} 更新）";

    // 异步请求 npm 官方源与镜像源获取最新发布的版本号，并与当前版本进行语义化版本比对。
    public async Task<(bool HasUpdate, string Message)> CheckForUpdateAsync(CancellationToken ct = default)
    {
        if (IsChecking)
        {
            return (HasUpdate, "正在检查更新...");
        }

        IsChecking = true;
        try
        {
            foreach (var url in RegistryUrls)
            {
                try
                {
                    using var resp = await _http.GetAsync(url, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        CliLog.Warn("Updater", $"检查更新源返回非成功状态 url={url} status={(int)resp.StatusCode}");
                        continue;
                    }

                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                    if (!doc.RootElement.TryGetProperty("version", out var verProp))
                    {
                        continue;
                    }

                    var latest = verProp.GetString()?.Trim();
                    if (string.IsNullOrWhiteSpace(latest))
                    {
                        continue;
                    }

                    LatestVersion = latest;
                    HasUpdate = CompareSemVer(latest, CurrentVersion) > 0;
                    if (!HasUpdate)
                    {
                        return (false, $"当前已是最新版本 v{CurrentVersion}");
                    }

                    return SupportsInPlaceNpmUpdate
                        ? (true, $"发现新版本 v{latest}（当前 v{CurrentVersion}），按 U 一键更新")
                        : (true, $"发现新版本 v{latest}（当前 v{CurrentVersion}），独立二进制请前往 {ReleasesUrl} 下载");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    CliLog.Warn("Updater", $"检查更新源失败 url={url}", ex);
                }
            }

            return (false, "检查更新失败：无法连接 npm 源");
        }
        finally
        {
            IsChecking = false;
        }
    }

    internal static CliInstallSource DetectInstallSource(
        string? npmWrapperEnv = null,
        string? processPath = null,
        string? baseDirectory = null)
    {
        var wrapperFlag = npmWrapperEnv ?? Environment.GetEnvironmentVariable("KAMUSIC_NPM_WRAPPER");
        if (string.Equals(wrapperFlag, "1", StringComparison.Ordinal))
        {
            return CliInstallSource.NpmWrapper;
        }

        var path = processPath ?? Environment.ProcessPath ?? baseDirectory ?? AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var normalized = path.Replace('\\', '/');
            if (normalized.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase) &&
                normalized.Contains("@linsxyx/kamusic", StringComparison.OrdinalIgnoreCase))
            {
                return CliInstallSource.NpmDirect;
            }
        }

        return CliInstallSource.Standalone;
    }

    private static HttpClient CreateSharedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 KaMusic.Cli/1.0");
        return client;
    }

    private static string ResolveCurrentVersion()
    {
        var envVer = Environment.GetEnvironmentVariable("KAMUSIC_VERSION")?.Trim();
        if (!string.IsNullOrWhiteSpace(envVer))
        {
            return NormalizeVersion(envVer);
        }

        var infoVer = typeof(TerminalUpdateService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            return NormalizeVersion(infoVer);
        }

        var asmVer = typeof(TerminalUpdateService).Assembly.GetName().Version;
        return asmVer != null ? $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}" : "0.1.0";
    }

    private static string NormalizeVersion(string raw)
    {
        var clean = raw.Trim().TrimStart('v', 'V');
        var plusIdx = clean.IndexOf('+');
        if (plusIdx > 0)
        {
            clean = clean[..plusIdx];
        }

        return clean;
    }

    // 使用 SemVer 2.0 语义化版本比对（正确区分预发布标签优先级），a > b 返回正数，a < b 返回负数，相等返回 0。
    internal static int CompareSemVer(string a, string b)
    {
        if (TryParseSemVersion(a, out var va) && TryParseSemVersion(b, out var vb))
        {
            return Math.Sign(va.ComparePrecedenceTo(vb));
        }

        var pa = NormalizeVersion(a).Split('-', 2)[0].Split('.');
        var pb = NormalizeVersion(b).Split('-', 2)[0].Split('.');
        var len = Math.Max(pa.Length, pb.Length);
        for (var i = 0; i < len; i++)
        {
            var vaNum = i < pa.Length && int.TryParse(pa[i], out var na) ? na : 0;
            var vbNum = i < pb.Length && int.TryParse(pb[i], out var nb) ? nb : 0;
            if (vaNum != vbNum)
            {
                return vaNum.CompareTo(vbNum);
            }
        }

        return 0;
    }

    private static bool TryParseSemVersion(string? raw, out SemVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (SemVersion.TryParse(trimmed, SemVersionStyles.AllowLowerV, out var parsed) && parsed is not null)
        {
            version = parsed;
            return true;
        }

        return false;
    }
}
