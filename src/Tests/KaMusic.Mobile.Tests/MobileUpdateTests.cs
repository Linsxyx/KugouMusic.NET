using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.Models;
using Vela.Avalonia.Controls;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MobileUpdateTests
{
    private const string Releases = "https://github.com/Linsxyx/KugouMusic.NET/releases";
    private const string MirrorBase = "https://update.kamusic.org/android";
    private const string Arm64 = "KaMusic-android-arm64-v8a.apk";
    private const string Arm32 = "KaMusic-android-armeabi-v7a.apk";

    private static object Release(string tag, string[] names, long size = 1024, bool draft = false, bool prerelease = false) =>
        new
        {
            tag_name = tag, draft, prerelease,
            published_at = "2026-12-12T12:00:00Z",
            html_url = $"{Releases}/tag/{tag}",
            body = $"## 下载\n- Android 64位 (arm64-v8a): [{Arm64}](https://example.com)\n" +
                   $"- Android 32位 (armeabi-v7a): {Arm32}\n### {tag}\n- **改善播放体验**",
            assets = names.Select(name => new { name, size, browser_download_url = $"{Releases}/download/{tag}/{name}" })
        };

    private static object MirrorRelease(string tag, string[] names, long size = 1024, string? sha256 = null, string? customBase = null) =>
        new
        {
            tag_name = tag, draft = false, prerelease = false,
            published_at = "2026-12-12T12:00:00Z",
            html_url = $"{Releases}/tag/{tag}",
            body = $"### {tag}\n- **R2 镜像更新**",
            assets = names.Select(name => new
            {
                name,
                size,
                sha256,
                browser_download_url = $"{(customBase ?? MirrorBase)}/{tag}/{name}"
            })
        };

    [AvaloniaFact]
    public async Task DialogUsesNewestCompatibleStableTagAndDeviceAbiOrder()
    {
        using var host = new Host(
            Release("v5.0.4", [Arm64]), Release("cli-v10.0.0", [Arm64]),
            Release("v8.0.0", [Arm64], draft: true), Release("v7.0.0", [Arm64], prerelease: true),
            Release("v6.1.0-rc.1", [Arm64]), Release("v6.0.0", ["mac-arm64.zip"]),
            Release("v5.0.10", [Arm32, Arm64], 28101836), Release("v5.0.9", [Arm64]));
        var check = host.Service.CheckForUpdatesAsync();
        host.Layout();
        Assert.True(host.Dialog.IsDialogOpen);
        Assert.Contains("发现新版本 v5.0.10", host.Text);
        Assert.Contains("v5.0.3 → v5.0.10", host.Text);
        Assert.Contains("2026-12-", host.Text);
        Assert.Contains($"{Arm64} · 26.8 MB", host.Text);
        Assert.Contains("改善播放体验", host.Text);
        Assert.DoesNotContain("**", host.Text);
        Assert.DoesNotContain("Android 64位", host.Text);
        Assert.DoesNotContain(Arm32, host.Text);
        Assert.Contains("primary", host.Button("立即下载并安装").Classes);
        Assert.Contains("ghost", host.Button("稍后").Classes);
        using var frame = host.Window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        host.Click("浏览器打开");
        Assert.Equal(UpdateCheckState.Available, (await check).State);
        Assert.Equal($"{Releases}/tag/v5.0.10", host.Platform.OpenedUrl);
        Assert.Equal(0, host.Http.Downloads);
        Assert.Equal("KA-Music/5.0.3", host.Http.Agent);
        Assert.Equal("application/vnd.github+json", host.Http.Accept);
        Assert.Equal("https://api.github.com/repos/Linsxyx/KugouMusic.NET/releases?per_page=15", host.Http.Endpoint);
    }

    [AvaloniaTheory]
    [InlineData("5.0.3", "v5.0.4", true)]
    [InlineData("5.0.4", "v5.0.4", false)]
    [InlineData("5.0.4", "v5.0.3", false)]
    [InlineData("5.0.4-beta.2", "v5.0.4-beta.10", true)]
    [InlineData("5.0.4-beta.10", "v5.0.4-beta.2", false)]
    [InlineData("v5.0.4-rc.1", "v5.0.4", true)]
    [InlineData("5.0.3", "v5.0.4-beta.1", false)]
    [InlineData("5.0.3", "v5.0.4-beta.01", false)]
    [InlineData("5.0.3", "v05.0.4", false)]
    [InlineData("5.0.3", "5.0.4", false)]
    [InlineData("5.0.3", "v6.1", false)]
    [InlineData("5.0.3", "cli-v5.0.4", false)]
    public async Task StrictSemVerAndPrereleasePrecedence(string current, string tag, bool available)
    {
        using var host = new Host(Release(tag, [Arm64], prerelease: tag.Contains('-')));
        host.Platform.AppVersion = current;
        var check = host.Service.CheckForUpdatesAsync();
        host.Layout();
        Assert.Equal(available, host.Dialog.IsDialogOpen);
        if (available)
            host.Click("稍后");
        Assert.Equal(available ? UpdateCheckState.Available : UpdateCheckState.Current, (await check).State);
        Assert.Equal(0, host.Http.Downloads);
    }

    [AvaloniaTheory]
    [InlineData("arm64-v8a", Arm64)]
    [InlineData("arm64-v8a", "KaMusic-arm64.apk")]
    [InlineData("armeabi-v7a", Arm32)]
    [InlineData("armeabi-v7a", "KaMusic-arm32.apk")]
    [InlineData("armeabi-v7a", "KaMusic-arm.apk")]
    [InlineData("armeabi-v7a", null)]
    [InlineData("x86_64", null)]
    public async Task SelectsOnlyCompatibleApks(string abi, string? match)
    {
        var other = abi == "arm64-v8a" ? Arm32 : Arm64;
        using var host = new Host(Release("v5.0.4", [other, "../bad-arm32.apk", match ?? "desktop-arm64.zip"]));
        host.Platform.SupportedAbis = [abi];
        var check = host.Service.CheckForUpdatesAsync();
        host.Layout();
        if (match is null)
        {
            Assert.False(host.Dialog.IsDialogOpen);
            Assert.Equal(UpdateCheckState.Current, (await check).State);
            return;
        }
        Assert.Contains(match, host.Text);
        Assert.DoesNotContain(other, host.Text);
        host.Click("稍后");
        await check;
    }

    [AvaloniaFact]
    public async Task DesktopOnlyReleaseAndBrowserOnlyPlatformDoNotAttemptInstall()
    {
        using var desktop = new Host(Release("v5.0.4", ["KugouAvaloniaPlayer.exe"]));
        Assert.Equal(UpdateCheckState.Current, (await desktop.Service.CheckForUpdatesAsync()).State);
        Assert.False(desktop.Dialog.IsDialogOpen);

        using var host = new Host(Release("v5.0.4", [Arm64]));
        host.Platform.CanInstallUpdates = false;
        var check = host.Service.CheckForUpdatesAsync();
        host.Layout();
        host.Click("前往下载");
        await check;
        Assert.Equal($"{Releases}/tag/v5.0.4", host.Platform.OpenedUrl);
        Assert.Equal(0, host.Http.Downloads);
    }

    [AvaloniaFact]
    public async Task StreamsOnceThenResumesInstallationWithoutRedownloading()
    {
        var bytes = new byte[131072];
        Random.Shared.NextBytes(bytes);
        using var host = new Host(Release("v5.0.4", [Arm32, Arm64], bytes.Length));
        host.Platform.Result = ApkInstallResult.PermissionRequired;
        Directory.CreateDirectory(host.Directory);
        File.WriteAllText(Path.Combine(host.Directory, "old.apk"), "old");
        File.WriteAllText(Path.Combine(host.Directory, "stale.part"), "old");
        var stream = new PausedStream(bytes);
        host.Http.Content = new StreamContent(stream);
        var service = host.Service;
        var progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(service.UpdateMessage) && service.DownloadProgress == 50)
                progress.TrySetResult();
        };
        var check = service.CheckForUpdatesAsync();
        host.Layout();
        host.Click("立即下载并安装");
        await progress.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(service.IsDownloadingUpdate);
        Assert.Contains("50%", service.UpdateMessage);
        var path = Path.Combine(host.Directory, Arm64);
        Assert.Equal(path + ".part", Assert.Single(Directory.GetFiles(host.Directory)));
        Assert.Empty(host.Platform.Installs);
        await service.CheckForUpdatesAsync();
        Assert.Equal(1, host.Http.Checks);
        stream.Resume.SetResult();
        await check;
        Assert.False(service.IsDownloadingUpdate);
        Assert.Equal(100, service.DownloadProgress);
        Assert.Equal(path, service.PendingInstallApkPath);
        Assert.Contains("继续安装", service.UpdateMessage);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(host.Directory)));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(path, Assert.Single(host.Platform.Installs));
        host.Platform.Result = ApkInstallResult.Launched;
        await service.ContinueInstallAsync();
        Assert.Equal([path, path], host.Platform.Installs);
        Assert.Equal(1, host.Http.Downloads);
        Assert.False(service.HasPendingInstallApk);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(999)]
    [InlineData(1025)]
    public async Task SizeMismatchRemovesPartAndOffersBrowser(int length)
    {
        using var host = new Host(Release("v5.0.4", [Arm64]));
        host.Http.Content = new ByteArrayContent(new byte[length]);
        var check = host.Service.CheckForUpdatesAsync();
        host.Layout();
        host.Click("立即下载并安装");
        Assert.Equal(UpdateCheckState.Failed, (await check).State);
        Assert.Empty(Directory.GetFiles(host.Directory));
        Assert.Empty(host.Platform.Installs);
        Assert.True(host.Service.CanOpenRelease);
        Assert.False(host.Service.HasPendingInstallApk);
        Assert.False(host.Service.IsDownloadingUpdate);
        await host.Service.OpenReleaseAsync();
        Assert.Equal($"{Releases}/tag/v5.0.4", host.Platform.OpenedUrl);
    }

    [AvaloniaFact]
    public async Task FailedCheckResetsStateAndCanRetry()
    {
        using var host = new Host();
        host.Http.Status = HttpStatusCode.Forbidden;
        var states = new List<bool>();
        host.Service.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(host.Service.IsCheckingUpdate))
                states.Add(host.Service.IsCheckingUpdate);
        };
        Assert.Equal(UpdateCheckState.Failed, (await host.Service.CheckForUpdatesAsync(true)).State);
        Assert.Equal([true, false], states);
        Assert.True(host.Service.CanOpenRelease);
        host.Http.Status = HttpStatusCode.OK;
        Assert.Equal(UpdateCheckState.Current, (await host.Service.CheckForUpdatesAsync()).State);
        Assert.False(host.Service.CanOpenRelease);
    }

    [AvaloniaFact]
    public async Task SilentStartupCheckStaysQuietOnFailureOrCurrentAndPromptsWhenAvailable()
    {
        using var failed = new Host();
        failed.Http.Status = HttpStatusCode.ServiceUnavailable;
        Assert.Equal(UpdateCheckState.Failed, (await failed.Service.CheckForUpdatesSilentlyAsync()).State);
        Assert.Null(failed.Service.UpdateMessage);
        Assert.False(failed.Service.CanOpenRelease);
        Assert.False(failed.Service.IsCheckingUpdate);
        Assert.False(failed.Dialog.IsDialogOpen);

        using var current = new Host(Release("v5.0.3", [Arm64]));
        Assert.Equal(UpdateCheckState.Current, (await current.Service.CheckForUpdatesSilentlyAsync()).State);
        Assert.Null(current.Service.UpdateMessage);
        Assert.False(current.Service.CanOpenRelease);
        Assert.False(current.Dialog.IsDialogOpen);

        using var available = new Host(Release("v5.0.6", [Arm64]));
        var check = available.Service.CheckForUpdatesSilentlyAsync();
        available.Layout();
        Assert.True(available.Dialog.IsDialogOpen);
        Assert.Equal("发现新版本 v5.0.6", available.Service.UpdateMessage);
        available.Click("稍后");
        Assert.Equal(UpdateCheckState.Available, (await check).State);
    }

    [AvaloniaFact]
    public async Task PrefersCloudflareR2WhenBothSourcesHaveSameLatestVersion()
    {
        var bytes = new byte[4096];
        Random.Shared.NextBytes(bytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        using var host = new Host(Release("v5.0.10", [Arm64], bytes.Length));
        host.Http.MirrorReleases = [MirrorRelease("v5.0.10", [Arm64], bytes.Length, sha)];
        host.Http.ContentFactory = _ => new ByteArrayContent(bytes);

        var check = host.Service.CheckForUpdatesAsync();
        host.Layout();
        Assert.True(host.Dialog.IsDialogOpen);
        Assert.Contains("R2 镜像更新", host.Text);
        host.Click("立即下载并安装");
        Assert.Equal(UpdateCheckState.Available, (await check).State);
        Assert.Equal([$"{MirrorBase}/v5.0.10/{Arm64}"], host.Http.DownloadUrls);
        Assert.Equal(1, host.Http.MirrorChecks);
        Assert.Equal(1, host.Http.Checks);
        Assert.Single(host.Platform.Installs);
    }

    [AvaloniaFact]
    public async Task FallsBackToGitHubWhenR2DownloadFails()
    {
        var bytes = new byte[2048];
        Random.Shared.NextBytes(bytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        using var host = new Host(Release("v5.0.10", [Arm64], bytes.Length));
        host.Http.MirrorReleases = [MirrorRelease("v5.0.10", [Arm64], bytes.Length, sha)];
        host.Http.MirrorDownloadStatus = HttpStatusCode.ServiceUnavailable;
        host.Http.ContentFactory = _ => new ByteArrayContent(bytes);

        var check = host.Service.CheckForUpdatesAsync();
        host.Layout();
        host.Click("立即下载并安装");
        Assert.Equal(UpdateCheckState.Available, (await check).State);
        Assert.Equal(
            [$"{MirrorBase}/v5.0.10/{Arm64}", $"{Releases}/download/v5.0.10/{Arm64}"],
            host.Http.DownloadUrls);
        Assert.Single(host.Platform.Installs);
    }

    [AvaloniaFact]
    public async Task SucceedsWithR2WhenGitHubFeedFails()
    {
        var bytes = new byte[2048];
        Random.Shared.NextBytes(bytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        using var host = new Host();
        host.Http.Status = HttpStatusCode.Forbidden;
        host.Http.MirrorStatus = HttpStatusCode.OK;
        host.Http.MirrorReleases = [MirrorRelease("v5.0.10", [Arm64], bytes.Length, sha)];
        host.Http.ContentFactory = _ => new ByteArrayContent(bytes);

        var check = host.Service.CheckForUpdatesAsync();
        host.Layout();
        Assert.True(host.Dialog.IsDialogOpen);
        host.Click("立即下载并安装");
        Assert.Equal(UpdateCheckState.Available, (await check).State);
        Assert.Equal([$"{MirrorBase}/v5.0.10/{Arm64}"], host.Http.DownloadUrls);
        Assert.Single(host.Platform.Installs);
    }

    [AvaloniaFact]
    public async Task RejectsR2ReleaseWithoutSha256AndFallsBackToGitHubOrPromptsManualUpdate()
    {
        var bytes = new byte[2048];
        Random.Shared.NextBytes(bytes);

        // When GitHub is also available, an R2 entry missing SHA256 is rejected and GitHub is used directly.
        using (var withFallback = new Host(Release("v5.0.10", [Arm64], bytes.Length)))
        {
            withFallback.Http.MirrorReleases = [MirrorRelease("v5.0.10", [Arm64], bytes.Length, sha256: null)];
            withFallback.Http.ContentFactory = _ => new ByteArrayContent(bytes);

            var check = withFallback.Service.CheckForUpdatesAsync();
            withFallback.Layout();
            Assert.True(withFallback.Dialog.IsDialogOpen);
            withFallback.Click("立即下载并安装");
            Assert.Equal(UpdateCheckState.Available, (await check).State);
            Assert.Equal([$"{Releases}/download/v5.0.10/{Arm64}"], withFallback.Http.DownloadUrls);
            Assert.Single(withFallback.Platform.Installs);
        }

        // When only R2 is reachable and SHA256 is missing, installation is refused with a GitHub/manual prompt.
        using (var r2Only = new Host())
        {
            r2Only.Http.Status = HttpStatusCode.Forbidden;
            r2Only.Http.MirrorStatus = HttpStatusCode.OK;
            r2Only.Http.MirrorReleases = [MirrorRelease("v5.0.10", [Arm64], bytes.Length, sha256: null)];
            r2Only.Http.ContentFactory = _ => new ByteArrayContent(bytes);

            var result = await r2Only.Service.CheckForUpdatesAsync();
            Assert.Equal(UpdateCheckState.Failed, result.State);
            Assert.Contains("SHA256", result.Message);
            Assert.Contains("GitHub", result.Message);
            Assert.True(r2Only.Service.CanOpenRelease);
            Assert.False(r2Only.Dialog.IsDialogOpen);
            Assert.Empty(r2Only.Http.DownloadUrls);
            Assert.Empty(r2Only.Platform.Installs);
        }
    }

    [AvaloniaFact]
    public async Task SelectsHigherVersionFromGitHubWhenR2IsBehind()
    {
        var bytes = new byte[1024];
        using var host = new Host(Release("v5.0.10", [Arm64], bytes.Length));
        host.Http.MirrorReleases = [MirrorRelease("v5.0.9", [Arm64], bytes.Length)];
        host.Http.ContentFactory = _ => new ByteArrayContent(bytes);

        var check = host.Service.CheckForUpdatesAsync();
        host.Layout();
        Assert.Contains("发现新版本 v5.0.10", host.Text);
        host.Click("立即下载并安装");
        Assert.Equal(UpdateCheckState.Available, (await check).State);
        Assert.Equal([$"{Releases}/download/v5.0.10/{Arm64}"], host.Http.DownloadUrls);
    }

    [AvaloniaFact]
    public async Task RejectsUntrustedMirrorUrlAndSha256Mismatch()
    {
        using var untrusted = new Host();
        untrusted.Http.MirrorReleases = [MirrorRelease("v5.0.10", [Arm64], 1024, customBase: "https://evil.example/android")];
        Assert.Equal(UpdateCheckState.Current, (await untrusted.Service.CheckForUpdatesAsync()).State);
        Assert.False(untrusted.Dialog.IsDialogOpen);

        var bytes = new byte[1024];
        using var badHash = new Host();
        badHash.Http.MirrorReleases = [MirrorRelease("v5.0.10", [Arm64], bytes.Length, sha256: new string('0', 64))];
        badHash.Http.ContentFactory = _ => new ByteArrayContent(bytes);
        var check = badHash.Service.CheckForUpdatesAsync();
        badHash.Layout();
        badHash.Click("立即下载并安装");
        Assert.Equal(UpdateCheckState.Failed, (await check).State);
        Assert.Empty(badHash.Platform.Installs);
    }

    private sealed class PausedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 0)
                await Resume.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class Device : DefaultMobilePlatformServices, IMobilePlatformServices
    {
        public override string CacheDirectory { get; } = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        public string AppVersion { get; set; } = "5.0.3";
        public IReadOnlyList<string> SupportedAbis { get; set; } = ["arm64-v8a", "armeabi-v7a"];
        public bool CanInstallUpdates { get; set; } = true;
        public ApkInstallResult Result { get; set; } = ApkInstallResult.Launched;
        public List<string> Installs { get; } = [];
        public string? OpenedUrl { get; private set; }

        public Task<ApkInstallResult> InstallApkAsync(string apkPath, CancellationToken cancellationToken = default)
        {
            Installs.Add(apkPath);
            return Task.FromResult(Result);
        }

        public Task<bool> OpenUrlAsync(string url)
        {
            OpenedUrl = url;
            return Task.FromResult(true);
        }
    }

    private sealed class ClientFactory(object[] releases) : HttpMessageHandler, IHttpClientFactory
    {
        public int Checks { get; private set; }
        public int MirrorChecks { get; private set; }
        public int Downloads { get; private set; }
        public List<string> DownloadUrls { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode? MirrorStatus { get; set; }
        public HttpStatusCode MirrorDownloadStatus { get; set; } = HttpStatusCode.OK;
        public object[] MirrorReleases { get; set; } = [];
        public HttpContent? Content { get; set; }
        public Func<HttpRequestMessage, HttpContent>? ContentFactory { get; set; }
        public string? Agent { get; private set; }
        public string? Accept { get; private set; }
        public string? Endpoint { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                Checks++;
                Agent = request.Headers.UserAgent.ToString();
                Accept = request.Headers.Accept.ToString();
                Endpoint = request.RequestUri.AbsoluteUri;
                return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(JsonSerializer.Serialize(releases)) });
            }
            if (string.Equals(request.RequestUri.AbsoluteUri, MobileRelease.MirrorFeedUrl, StringComparison.OrdinalIgnoreCase))
            {
                MirrorChecks++;
                var status = MirrorStatus ?? Status;
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(MirrorReleases)) });
            }
            Downloads++;
            DownloadUrls.Add(request.RequestUri.AbsoluteUri);
            if (request.RequestUri.Host == "update.kamusic.org" && MirrorDownloadStatus != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(MirrorDownloadStatus));
            var content = ContentFactory is not null ? ContentFactory(request) : Content;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class Host : IDisposable
    {
        public Window Window { get; } = new() { Width = 393, Height = 852 };
        public VelaDialogHost Dialog { get; } = new() { Content = new Panel() };
        public Device Platform { get; } = new();
        public string Directory => Path.Combine(Platform.CacheDirectory, "updates");
        public ClientFactory Http { get; }
        public MobileAppUpdateService Service { get; }
        public string Text => string.Join("\n", Dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));

        public Host(params object[] releases)
        {
            Http = new ClientFactory(releases);
            var dialogs = new MobileDialogManager(new MobileActionSheetService());
            dialogs.AttachHost(Dialog);
            Service = new MobileAppUpdateService(Http, Platform, dialogs, new MobileToastManager());
            Window.Content = Dialog;
            Window.Show();
            Layout();
        }

        public Button Button(string label) => Assert.Single(Dialog.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && Equals(b.Content, label));

        public void Click(string label) => Button(label).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        public void Dispose()
        {
            Window.Close();
            Http.Dispose();
            if (System.IO.Directory.Exists(Platform.CacheDirectory))
                System.IO.Directory.Delete(Platform.CacheDirectory, true);
        }
    }
}
