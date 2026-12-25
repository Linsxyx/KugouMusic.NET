using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Semver;
using Serilog;

namespace KaMusic.Mobile.Services;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
public sealed partial class MobileAppUpdateService(
    IHttpClientFactory clients, IMobilePlatformServices platform, IKugouDialogManager dialogs, IKugouToastManager toasts)
    : ObservableObject, IAppUpdateService
{
    private const int CloudflareR2Priority = 1;
    private const int GitHubPriority = 0;
    private static readonly TimeSpan SecondarySourceGracePeriod = TimeSpan.FromSeconds(4);
    internal const string MissingMirrorSha256Message = "R2 镜像安装包缺少有效的 SHA256 校验，已拒绝安装，请回退 GitHub Release 或手动更新。";

    private readonly SemaphoreSlim _operation = new(1, 1);
    private string _releaseUrl = MobileRelease.ReleasesUrl;

    [ObservableProperty] public partial bool IsCheckingUpdate { get; private set; }
    [ObservableProperty] public partial bool IsDownloadingUpdate { get; private set; }
    [ObservableProperty] public partial int DownloadProgress { get; private set; }
    [ObservableProperty] public partial string? UpdateMessage { get; private set; }
    [ObservableProperty] public partial bool CanOpenRelease { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingInstallApk))]
    public partial string? PendingInstallApkPath { get; private set; }
    public bool HasPendingInstallApk => PendingInstallApkPath is not null;

    public Task<UpdateCheckResult> CheckForUpdatesAsync(bool showNoUpdateToast = false) =>
        CheckForUpdatesCoreAsync(showNoUpdateToast, silent: false);

    public Task<UpdateCheckResult> CheckForUpdatesSilentlyAsync() =>
        CheckForUpdatesCoreAsync(showNoUpdateToast: false, silent: true);

    private async Task<UpdateCheckResult> CheckForUpdatesCoreAsync(bool showNoUpdateToast, bool silent)
    {
        if (!_operation.Wait(0))
            return new(UpdateCheckState.Failed, "更新正在进行中。");

        try
        {
            if (platform.SupportedAbis.Count == 0)
                return silent
                    ? new(UpdateCheckState.Unsupported, "当前平台不支持 Android 更新。")
                    : Report(UpdateCheckState.Unsupported, "当前平台不支持 Android 更新。", showNoUpdateToast);
            if (!SemVersion.TryParse(platform.AppVersion, SemVersionStyles.AllowLowerV, out var current))
                return silent
                    ? new(UpdateCheckState.Failed, "无法识别当前版本，请前往发布页查看。")
                    : Report(UpdateCheckState.Failed, "无法识别当前版本，请前往发布页查看。", showNoUpdateToast);

            if (!silent)
            {
                CanOpenRelease = false;
                IsCheckingUpdate = true;
                UpdateMessage = "正在检查更新…";
            }

            IReadOnlyList<MobileUpdateSource> candidates;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var client = clients.CreateClient(nameof(MobileAppUpdateService));
                candidates = await CheckAllSourcesAsync(client, current, timeout.Token);
            }
            catch (MissingMirrorChecksumException ex)
            {
                Log.Warning(ex, "R2 镜像更新源缺少合法 SHA256 校验和");
                return silent
                    ? new(UpdateCheckState.Failed, ex.Message)
                    : Report(UpdateCheckState.Failed, ex.Message, showNoUpdateToast);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "检查所有移动端更新源失败");
                return silent
                    ? new(UpdateCheckState.Failed, "检查更新失败，请稍后重试或在浏览器中查看。")
                    : Report(UpdateCheckState.Failed, "检查更新失败，请稍后重试或在浏览器中查看。", showNoUpdateToast);
            }
            finally
            {
                if (!silent)
                    IsCheckingUpdate = false;
            }

            if (candidates.Count == 0)
                return silent
                    ? new(UpdateCheckState.Current, "暂无适用于此设备的 Android 更新。")
                    : Report(UpdateCheckState.Current, "暂无适用于此设备的 Android 更新。", showNoUpdateToast);

            var primary = candidates[0].Release;
            CanOpenRelease = false;
            _releaseUrl = primary.HtmlUrl;
            UpdateMessage = $"发现新版本 {primary.TagName}";
            var choice = await PromptAsync(current, primary);
            if (choice == UpdateAction.Browser)
                await OpenReleaseAsync();
            else if (choice == UpdateAction.Install)
                return await DownloadAndInstallAsync(candidates);
            return new(UpdateCheckState.Available, UpdateMessage);
        }
        finally
        {
            _operation.Release();
        }
    }

    private async Task<IReadOnlyList<MobileUpdateSource>> CheckAllSourcesAsync(
        HttpClient client, SemVersion current, CancellationToken cancellationToken)
    {
        using var githubCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var r2Task = CheckSourceAsync(
            "Cloudflare R2",
            CloudflareR2Priority,
            ct => GetMirrorReleaseFeedAsync(client, platform.AppVersion, ct),
            current,
            cancellationToken);
        var githubTask = CheckSourceAsync(
            "GitHub",
            GitHubPriority,
            ct => GitHubReleaseService.GetReleaseFeedAsync(client, platform.AppVersion, 15, ct),
            current,
            githubCts.Token);

        // If Cloudflare R2 succeeds first, avoid blocking for the full 20s timeout when GitHub is blackholed.
        var firstFinished = await Task.WhenAny(r2Task, githubTask).ConfigureAwait(false);
        if (firstFinished == r2Task && (await r2Task.ConfigureAwait(false)).Succeeded && !githubTask.IsCompleted)
            githubCts.CancelAfter(SecondarySourceGracePeriod);

        var results = await Task.WhenAll(r2Task, githubTask).ConfigureAwait(false);
        var succeededCount = 0;
        var available = new List<MobileUpdateSource>(results.Length);
        Exception? lastError = null;

        foreach (var result in results)
        {
            if (result.Succeeded)
            {
                succeededCount++;
                if (result.Source is not null)
                    available.Add(result.Source);
            }
            else if (result.Error is not null && (lastError is null || result.Error is MissingMirrorChecksumException))
            {
                lastError = result.Error;
            }
        }

        if (succeededCount == 0)
            throw lastError ?? new InvalidOperationException("所有移动端更新源均不可达。");

        return SelectBestVersionSources(available);
    }

    private async Task<SourceCheckResult> CheckSourceAsync(
        string sourceName,
        int priority,
        Func<CancellationToken, Task<JsonDocument>> fetchFeed,
        SemVersion current,
        CancellationToken cancellationToken)
    {
        try
        {
            using var feed = await fetchFeed(cancellationToken).ConfigureAwait(false);
            var release = MobileRelease.FindUpdate(
                feed.RootElement,
                current,
                platform.SupportedAbis,
                out var rejectedMissingMirrorSha256);
            if (release is null && rejectedMissingMirrorSha256)
            {
                Log.Warning("{SourceName} 移动端更新源中的 APK 缺少合法 SHA256 校验和，已拒绝该镜像资产", sourceName);
                return new SourceCheckResult(
                    Succeeded: false,
                    Source: null,
                    Error: new MissingMirrorChecksumException(MissingMirrorSha256Message));
            }
            return new SourceCheckResult(
                Succeeded: true,
                Source: release is null ? null : new MobileUpdateSource(sourceName, release, priority),
                Error: null);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "检查 {SourceName} 移动端更新源失败", sourceName);
            return new SourceCheckResult(Succeeded: false, Source: null, Error: ex);
        }
    }

    private static IReadOnlyList<MobileUpdateSource> SelectBestVersionSources(List<MobileUpdateSource> sources)
    {
        if (sources.Count == 0)
            return [];

        sources.Sort((a, b) =>
        {
            var versionCmp = b.Release.Version.ComparePrecedenceTo(a.Release.Version);
            return versionCmp != 0 ? versionCmp : b.Priority.CompareTo(a.Priority);
        });

        var bestVersion = sources[0].Release.Version;
        var selected = new List<MobileUpdateSource>(sources.Count);
        foreach (var source in sources)
        {
            if (source.Release.Version.ComparePrecedenceTo(bestVersion) == 0)
                selected.Add(source);
        }
        return selected;
    }

    private static async Task<JsonDocument> GetMirrorReleaseFeedAsync(
        HttpClient client, string appVersion, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MobileRelease.MirrorFeedUrl);
        request.Headers.UserAgent.ParseAdd($"KA-Music/{appVersion}");
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private enum UpdateAction { Later, Browser, Install }

    private sealed record MobileUpdateSource(string SourceName, MobileRelease Release, int Priority);

    private sealed record SourceCheckResult(bool Succeeded, MobileUpdateSource? Source, Exception? Error);

    private sealed class MissingMirrorChecksumException(string message) : IOException(message);

    private Task<UpdateAction> PromptAsync(SemVersion current, MobileRelease release)
    {
        var asset = release.Asset;
        var size = asset.Size > 0 ? $" · {Megabytes(asset.Size)} MB" : "";
        var content = new ScrollViewer
        {
            MaxHeight = 250,
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = $"v{current} → {release.TagName} · {release.PublishedAt}\n{asset.Name}{size}\n\n{release.Summary}"
            }
        };
        var choice = new TaskCompletionSource<UpdateAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dialogs.CreateDialog().WithTitle($"发现新版本 {release.TagName}").WithContent(content)
                .WithActionButton("稍后", _ => choice.TrySetResult(UpdateAction.Later), true, "ghost")
                .WithActionButton("浏览器打开", _ => choice.TrySetResult(UpdateAction.Browser), true, "secondary")
                .WithActionButton(platform.CanInstallUpdates ? "立即下载并安装" : "前往下载",
                    _ => choice.TrySetResult(platform.CanInstallUpdates ? UpdateAction.Install : UpdateAction.Browser), true, "primary")
                .OnDismissed(_ => choice.TrySetResult(UpdateAction.Later)).TryShow())
        {
            CanOpenRelease = true;
            choice.TrySetResult(UpdateAction.Later);
        }
        return choice.Task;
    }

    private async Task<UpdateCheckResult> DownloadAndInstallAsync(IReadOnlyList<MobileUpdateSource> sources)
    {
        PendingInstallApkPath = null;
        DownloadProgress = 0;
        IsDownloadingUpdate = true;
        UpdateMessage = $"正在下载 {sources[0].Release.Asset.Name}…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            using var client = clients.CreateClient(nameof(MobileAppUpdateService));
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"KA-Music/{platform.AppVersion}");
            var directory = Path.Combine(platform.CacheDirectory, "updates");

            Exception? lastException = null;
            for (var i = 0; i < sources.Count; i++)
            {
                var source = sources[i];
                var asset = source.Release.Asset;
                try
                {
                    DownloadProgress = 0;
                    UpdateMessage = $"正在下载 {asset.Name}…";
                    var progress = new Progress<(long Bytes, long Total, int Percent)>(value =>
                    {
                        if (!IsDownloadingUpdate)
                            return;
                        DownloadProgress = value.Percent;
                        var amount = value.Total > 0
                            ? $"{value.Percent}% ({Megabytes(value.Bytes)} / {Megabytes(value.Total)} MB)"
                            : $"{Megabytes(value.Bytes)} MB";
                        UpdateMessage = $"正在下载 {asset.Name} · {amount}";
                    });
                    PendingInstallApkPath = await DownloadAsync(client, asset, directory, progress, timeout.Token);
                    DownloadProgress = 100;
                    lastException = null;
                    break;
                }
                catch (Exception ex) when (i < sources.Count - 1 && !timeout.IsCancellationRequested)
                {
                    lastException = ex;
                    Log.Warning(ex, "从 {SourceName} 下载 Android 安装包失败，尝试切换备用更新源", source.SourceName);
                    UpdateMessage = $"{source.SourceName} 下载失败，正在尝试其他更新源…";
                }
            }

            if (lastException is not null || PendingInstallApkPath is null)
                throw lastException ?? new InvalidOperationException("所有更新源下载均失败。");
        }
        catch (MissingMirrorChecksumException ex)
        {
            Log.Warning(ex, "拒绝安装缺少 SHA256 校验和的 R2 安装包");
            return Report(UpdateCheckState.Failed, ex.Message, true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "下载 Android 安装包失败");
            return Report(UpdateCheckState.Failed, "下载失败，请重试或在浏览器中下载。", true);
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
        return await InstallPendingAsync();
    }

    private static async Task<string> DownloadAsync(HttpClient client, ApkAsset asset, string directory,
        IProgress<(long Bytes, long Total, int Percent)> progress, CancellationToken token)
    {
        if (asset.RequiresSha256 && !MobileRelease.IsValidSha256(asset.Sha256))
            throw new MissingMirrorChecksumException(MissingMirrorSha256Message);

        Directory.CreateDirectory(directory);
        foreach (var file in Directory.EnumerateFiles(directory))
            if (Path.GetExtension(file) is ".apk" or ".part")
                File.Delete(file);

        var path = Path.Combine(directory, asset.Name);
        var part = path + ".part";
        using var response = await client.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = asset.Size > 0 ? asset.Size : response.Content.Headers.ContentLength.GetValueOrDefault();
        try
        {
            using var hasher = asset.Sha256 is not null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                long received = 0;
                var lastPercent = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    received += read;
                    if (total > 0 && received > total)
                        throw new InvalidDataException("安装包超过预期大小。");
                    hasher?.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    var percent = total > 0 ? (int)(received * 100 / total) : 0;
                    if (percent != lastPercent || total == 0)
                    {
                        progress.Report((received, total, percent));
                        lastPercent = percent;
                    }
                }
                if (received == 0 || (total > 0 && received != total))
                    throw new InvalidDataException("安装包下载不完整。");
            }

            if (hasher is not null)
            {
                var actualSha = Convert.ToHexString(hasher.GetHashAndReset());
                if (!string.Equals(actualSha, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装包校验和 (SHA256) 不匹配。");
            }

            File.Move(part, path);
            return path;
        }
        finally
        {
            File.Delete(part);
        }
    }

    public async Task ContinueInstallAsync()
    {
        if (!_operation.Wait(0))
            return;
        try
        {
            await InstallPendingAsync();
        }
        finally
        {
            _operation.Release();
        }
    }

    private async Task<UpdateCheckResult> InstallPendingAsync()
    {
        if (PendingInstallApkPath is not { } path || !File.Exists(path))
        {
            PendingInstallApkPath = null;
            return Report(UpdateCheckState.Failed, "安装包已被清理，请重新下载。", true);
        }

        try
        {
            switch (await platform.InstallApkAsync(path))
            {
                case ApkInstallResult.Launched:
                    PendingInstallApkPath = null;
                    return Report(UpdateCheckState.Available, "已打开系统安装程序。", false);
                case ApkInstallResult.PermissionRequired:
                    return Report(UpdateCheckState.Available, "请允许安装未知应用，返回后点击“继续安装”。", false);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "启动系统安装程序失败");
        }
        return Report(UpdateCheckState.Failed, "无法启动安装程序，请重试或在浏览器中下载。", true);
    }

    public async Task OpenReleaseAsync()
    {
        if (!await platform.OpenUrlAsync(_releaseUrl))
            Report(UpdateCheckState.Failed, $"无法打开浏览器，请访问 {_releaseUrl}", true);
    }

    private UpdateCheckResult Report(UpdateCheckState state, string message, bool notify)
    {
        UpdateMessage = message;
        CanOpenRelease = state == UpdateCheckState.Failed;
        if (notify)
            toasts.CreateToast().WithTitle(message)
                .OfType(CanOpenRelease ? NotificationType.Warning : NotificationType.Information)
                .Dismiss().After(TimeSpan.FromSeconds(3)).Queue();
        return new(state, message);
    }

    private static string Megabytes(long bytes) => (bytes / 1048576d).ToString("0.0");
}
