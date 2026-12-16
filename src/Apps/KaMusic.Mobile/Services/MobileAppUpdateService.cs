using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Semver;
using Serilog;

namespace KaMusic.Mobile.Services;

public sealed partial class MobileAppUpdateService(
    IHttpClientFactory clients, IMobilePlatformServices platform, IKugouDialogManager dialogs, IKugouToastManager toasts)
    : ObservableObject, IAppUpdateService
{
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

            MobileRelease? release;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var client = clients.CreateClient(nameof(MobileAppUpdateService));
                using var feed = await GitHubReleaseService.GetReleaseFeedAsync(client, platform.AppVersion, 15, timeout.Token);
                release = MobileRelease.FindUpdate(feed.RootElement, current, platform.SupportedAbis);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "检查 GitHub Releases 失败");
                return silent
                    ? new(UpdateCheckState.Failed, "检查更新失败，请稍后重试或在浏览器中查看。")
                    : Report(UpdateCheckState.Failed, "检查更新失败，请稍后重试或在浏览器中查看。", showNoUpdateToast);
            }
            finally
            {
                if (!silent)
                    IsCheckingUpdate = false;
            }

            if (release is null)
                return silent
                    ? new(UpdateCheckState.Current, "暂无适用于此设备的 Android 更新。")
                    : Report(UpdateCheckState.Current, "暂无适用于此设备的 Android 更新。", showNoUpdateToast);

            CanOpenRelease = false;
            _releaseUrl = release.HtmlUrl;
            UpdateMessage = $"发现新版本 {release.TagName}";
            var choice = await PromptAsync(current, release);
            if (choice == UpdateAction.Browser)
                await OpenReleaseAsync();
            else if (choice == UpdateAction.Install)
                return await DownloadAndInstallAsync(release.Asset);
            return new(UpdateCheckState.Available, UpdateMessage);
        }
        finally
        {
            _operation.Release();
        }
    }

    private enum UpdateAction { Later, Browser, Install }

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

    private async Task<UpdateCheckResult> DownloadAndInstallAsync(ApkAsset asset)
    {
        PendingInstallApkPath = null;
        DownloadProgress = 0;
        IsDownloadingUpdate = true;
        UpdateMessage = $"正在下载 {asset.Name}…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            using var client = clients.CreateClient(nameof(MobileAppUpdateService));
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"KA-Music/{platform.AppVersion}");
            var directory = Path.Combine(platform.CacheDirectory, "updates");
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
