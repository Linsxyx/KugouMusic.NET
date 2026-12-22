using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.LocalRec.Models;
using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Recommendations;

namespace KugouAvaloniaPlayer.ViewModels;

public sealed partial class LocalQrBindingPanelViewModel : ObservableObject, IDisposable
{
    private readonly Func<Task> _refreshAction;
    private readonly Action _cancelAction;
    private readonly Action<string, NotificationType> _notify;
    private bool _disposed;

    public LocalQrBindingPanelViewModel(
        string platform,
        string loginMethod,
        string title,
        string qrUrl,
        byte[] imageBytes,
        Func<Task> refreshAction,
        Action cancelAction,
        Action<string, NotificationType> notify)
    {
        Platform = platform;
        LoginMethod = loginMethod;
        Title = title;
        QrUrl = qrUrl ?? string.Empty;
        ImageBytes = imageBytes;
        _refreshAction = refreshAction;
        _cancelAction = cancelAction;
        _notify = notify;
        StatusText = "请使用手机 App 扫码并确认登录...";
        QrBitmap = TryDecodeBitmap(imageBytes);
    }

    public string Platform { get; }
    public string LoginMethod { get; }
    public string Title { get; }
    public string QrUrl { get; }
    public byte[] ImageBytes { get; }
    public bool CanCopyQrUrl => !string.IsNullOrWhiteSpace(QrUrl)
                                && Platform == LocalRecPlatforms.Netease;

    [ObservableProperty] public partial Bitmap? QrBitmap { get; private set; }
    [ObservableProperty] public partial string StatusText { get; set; }
    [ObservableProperty] public partial bool IsExpired { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }

    public void UpdateSession(string qrUrl, byte[] imageBytes, string statusText)
    {
        var old = QrBitmap;
        QrBitmap = TryDecodeBitmap(imageBytes);
        old?.Dispose();
        StatusText = statusText;
        IsExpired = false;
    }

    [RelayCommand]
    private Task RefreshAsync() => _refreshAction();

    [RelayCommand]
    private void Cancel() => _cancelAction();

    [RelayCommand]
    private async Task CopyQrUrlAsync()
    {
        if (!CanCopyQrUrl)
            return;

        try
        {
            var clipboard = LocalDailyBindingController.ResolveClipboard();
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(QrUrl);
                StatusText = "已复制扫码链接，可在网易云 App 或浏览器中打开确认。";
                _notify("已复制网易云扫码链接", NotificationType.Success);
                return;
            }
            _notify("当前环境不支持剪贴板写入", NotificationType.Warning);
        }
        catch (Exception ex)
        {
            _notify($"复制失败：{ex.Message}", NotificationType.Warning);
        }
    }

    [RelayCommand]
    private void SaveQrImage()
    {
        if (ImageBytes.Length == 0)
            return;

        try
        {
            var ext = ImageBytes.Length >= 2 && ImageBytes[0] == 0xFF && ImageBytes[1] == 0xD8 ? "jpg" : "png";
            var fileName = $"kamusic-qr-{Platform}-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}";
            string targetDir;
            try
            {
                var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (!string.IsNullOrWhiteSpace(pictures))
                {
                    targetDir = Path.Combine(pictures, "KaMusic");
                    Directory.CreateDirectory(targetDir);
                }
                else
                {
                    targetDir = Path.Combine(AppStoragePaths.CacheDirectory, "qr-codes");
                    Directory.CreateDirectory(targetDir);
                }
            }
            catch
            {
                targetDir = Path.Combine(AppStoragePaths.CacheDirectory, "qr-codes");
                Directory.CreateDirectory(targetDir);
            }

            var path = Path.Combine(targetDir, fileName);
            File.WriteAllBytes(path, ImageBytes);
            StatusText = $"二维码已保存：{path}";
            _notify($"已保存二维码图片：{fileName}", NotificationType.Success);
        }
        catch (Exception ex)
        {
            _notify($"保存二维码失败：{ex.Message}", NotificationType.Warning);
        }
    }

    private static Bitmap? TryDecodeBitmap(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
            return null;

        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        var bmp = QrBitmap;
        QrBitmap = null;
        bmp?.Dispose();
    }
}

public sealed partial class LocalPasteBindingPanelViewModel : ObservableObject
{
    private readonly Func<string, string, Task<bool>> _submitAction;
    private readonly Action _cancelAction;

    public LocalPasteBindingPanelViewModel(
        string platform,
        string title,
        string hint,
        string placeholder,
        Func<string, string, Task<bool>> submitAction,
        Action cancelAction)
    {
        Platform = platform;
        Title = title;
        Hint = hint;
        Placeholder = placeholder;
        _submitAction = submitAction;
        _cancelAction = cancelAction;
    }

    public string Platform { get; }
    public string Title { get; }
    public string Hint { get; }
    public string Placeholder { get; }

    [ObservableProperty] public partial string RawInput { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsSubmitting { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    public partial string ErrorMessage { get; set; } = string.Empty;

    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);

    [RelayCommand]
    private async Task SubmitAsync()
    {
        if (IsSubmitting)
            return;

        if (string.IsNullOrWhiteSpace(RawInput))
        {
            ErrorMessage = "请先粘贴对应的 Cookie、请求头或 cURL 内容。";
            return;
        }

        IsSubmitting = true;
        ErrorMessage = string.Empty;
        try
        {
            await _submitAction(Platform, RawInput);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _cancelAction();
}

/// <summary>
///     Shared observable controller for local direct-connection platform binding (NetEase, QQ Music, YTMusic),
///     reused by both Desktop SettingsViewModel and Mobile MobileCustomDailySettingsViewModel.
/// </summary>
public sealed partial class LocalDailyBindingController : ObservableObject, IDisposable
{
    private readonly LocalDailyRecommendService _service;
    private readonly Action<string, NotificationType>? _notify;
    private readonly Action? _onBindingChanged;
    private CancellationTokenSource? _qrPollCts;
    private bool _disposed;

    public LocalDailyBindingController(
        LocalDailyRecommendService service,
        Action<string, NotificationType>? notify = null,
        Action? onBindingChanged = null)
    {
        _service = service;
        _notify = notify;
        _onBindingChanged = onBindingChanged;
        RefreshStatuses();
    }

    [ObservableProperty] public partial bool IsNeteaseBound { get; private set; }
    [ObservableProperty] public partial string NeteaseStatusText { get; private set; } = "未绑定";

    [ObservableProperty] public partial bool IsQqMusicBound { get; private set; }
    [ObservableProperty] public partial string QqMusicStatusText { get; private set; } = "未绑定";

    [ObservableProperty] public partial bool IsYtMusicBound { get; private set; }
    [ObservableProperty] public partial string YtMusicStatusText { get; private set; } = "未绑定";

    [ObservableProperty] public partial int BoundPlatformCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveQr))]
    public partial LocalQrBindingPanelViewModel? ActiveQr { get; private set; }

    public bool HasActiveQr => ActiveQr != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActivePaste))]
    public partial LocalPasteBindingPanelViewModel? ActivePaste { get; private set; }

    public bool HasActivePaste => ActivePaste != null;

    [ObservableProperty] public partial bool IsSyncingNow { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncStatusText))]
    public partial string SyncStatusText { get; private set; } = string.Empty;

    public bool HasSyncStatusText => !string.IsNullOrWhiteSpace(SyncStatusText);

    public void RefreshStatuses()
    {
        var statuses = _service.GetAllStatuses();
        var boundCount = 0;
        foreach (var st in statuses)
        {
            if (st.IsBound) boundCount++;
            var text = st.IsBound
                ? (string.IsNullOrWhiteSpace(st.AccountName) ? "已绑定" : $"已绑定 · {st.AccountName}")
                : "未绑定";

            switch (st.Platform)
            {
                case LocalRecPlatforms.Netease:
                    IsNeteaseBound = st.IsBound;
                    NeteaseStatusText = text;
                    break;
                case LocalRecPlatforms.QqMusic:
                    IsQqMusicBound = st.IsBound;
                    QqMusicStatusText = text;
                    break;
                case LocalRecPlatforms.YtMusic:
                    IsYtMusicBound = st.IsBound;
                    YtMusicStatusText = text;
                    break;
            }
        }
        BoundPlatformCount = boundCount;
    }

    [RelayCommand]
    private Task StartNeteaseQrAsync() => StartQrFlowAsync(LocalRecPlatforms.Netease, "netease_qr", "网易云音乐 · 扫码绑定");

    [RelayCommand]
    private Task StartQqWeChatQrAsync() => StartQrFlowAsync(LocalRecPlatforms.QqMusic, "wx", "QQ 音乐 · 微信扫码绑定");

    [RelayCommand]
    private Task StartQqQrAsync() => StartQrFlowAsync(LocalRecPlatforms.QqMusic, "qq", "QQ 音乐 · 手机 QQ 扫码绑定");

    [RelayCommand]
    private void OpenNeteasePaste() => OpenPastePanel(
        LocalRecPlatforms.Netease,
        "网易云音乐 · 粘贴 Cookie",
        "支持直接粘贴 MUSIC_U 值、Cookie 字符串或浏览器 Copy as cURL。",
        "MUSIC_U=... 或完整 Cookie / cURL");

    [RelayCommand]
    private void OpenQqMusicPaste() => OpenPastePanel(
        LocalRecPlatforms.QqMusic,
        "QQ 音乐 · 粘贴 Cookie / cURL",
        "支持粘贴登录后的 y.qq.com Cookie（含 uin/wxuin 与 qqmusic_key/qm_keyst）或 Copy as cURL。",
        "uin=...; qqmusic_key=... 或 Copy as cURL");

    [RelayCommand]
    private void OpenYtMusicPaste() => OpenPastePanel(
        LocalRecPlatforms.YtMusic,
        "YouTube Music · 粘贴请求头 / cURL",
        "在 music.youtube.com 抓包任意 browse 请求「以 cURL 格式复制」或复制请求头（需当前网络可访问 Google，无法访问时自动跳过）。",
        "curl 'https://music.youtube.com/youtubei/v1/browse...' -H 'cookie: ...' 或请求头");

    [RelayCommand]
    private void UnbindNetease() => Unbind(LocalRecPlatforms.Netease);

    [RelayCommand]
    private void UnbindQqMusic() => Unbind(LocalRecPlatforms.QqMusic);

    [RelayCommand]
    private void UnbindYtMusic() => Unbind(LocalRecPlatforms.YtMusic);

    public void Unbind(string platform)
    {
        if (ActiveQr?.Platform == platform)
            CancelQr();
        if (ActivePaste?.Platform == platform)
            ActivePaste = null;

        _service.UnbindPlatform(platform);
        RefreshStatuses();
        SyncStatusText = $"已解绑 {LocalRecPlatforms.GetDisplayName(platform)}。";
        Notify(SyncStatusText, NotificationType.Information);
        _onBindingChanged?.Invoke();
    }

    [RelayCommand]
    public async Task SyncLocalDailyNowAsync()
    {
        if (IsSyncingNow)
            return;

        if (!_service.HasAnyBoundPlatform())
        {
            SyncStatusText = "请先至少绑定一个音乐平台账号（网易云 / QQ 音乐 / YouTube Music）。";
            return;
        }

        IsSyncingNow = true;
        SyncStatusText = "正在拉取各平台今日推荐并匹配曲库...";
        try
        {
            var result = await _service.SyncAsync(
                onProgress: progress =>
                {
                    if (!progress.IsFinal)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            SyncStatusText = $"正在匹配曲库：{progress.MatchedCount}/{progress.TotalCount}...";
                        });
                    }
                },
                useMatchCache: true);

            var parts = new List<string>();
            foreach (var plat in result.ActivePlatforms)
            {
                if (result.Responses.TryGetValue(plat, out var resp))
                    parts.Add($"{LocalRecPlatforms.GetDisplayName(plat)} {resp.Songs.Count} 首");
            }

            if (parts.Count > 0)
            {
                var errSuffix = result.Errors.Count > 0
                    ? $"（跳过异常：{string.Join("、", result.Errors.Keys)}）"
                    : string.Empty;
                SyncStatusText = $"同步完成：{string.Join(" · ", parts)}，耗时 {result.ElapsedSeconds:0.#}s{errSuffix}";
                Notify("多平台每日推荐同步完成", NotificationType.Success);
                _onBindingChanged?.Invoke();
            }
            else
            {
                var errDetail = result.Errors.Count > 0
                    ? string.Join("；", result.Errors.Values)
                    : "未匹配到可用歌曲";
                SyncStatusText = $"同步未获取到歌曲：{errDetail}";
                Notify(SyncStatusText, NotificationType.Warning);
            }
        }
        catch (Exception ex)
        {
            SyncStatusText = $"同步失败：{ex.Message}";
            Notify(SyncStatusText, NotificationType.Warning);
        }
        finally
        {
            IsSyncingNow = false;
        }
    }

    public void CancelQr()
    {
        var cts = Interlocked.Exchange(ref _qrPollCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        var old = ActiveQr;
        ActiveQr = null;
        old?.Dispose();
    }

    public void CancelPaste()
    {
        ActivePaste = null;
    }

    private void OpenPastePanel(string platform, string title, string hint, string placeholder)
    {
        CancelQr();
        ActivePaste = new LocalPasteBindingPanelViewModel(
            platform,
            title,
            hint,
            placeholder,
            SubmitPasteAsync,
            CancelPaste);
    }

    private async Task<bool> SubmitPasteAsync(string platform, string rawInput)
    {
        var verify = await _service.BindByRawCredentialAsync(platform, rawInput);
        if (!verify.Ok)
        {
            if (ActivePaste != null && ActivePaste.Platform == platform)
                ActivePaste.ErrorMessage = verify.Message;
            return false;
        }

        ActivePaste = null;
        RefreshStatuses();
        SyncStatusText = verify.Message;
        Notify(verify.Message, NotificationType.Success);
        _onBindingChanged?.Invoke();
        return true;
    }

    private async Task StartQrFlowAsync(string platform, string loginMethod, string title)
    {
        CancelPaste();
        CancelQr();

        var cts = new CancellationTokenSource();
        _qrPollCts = cts;
        SyncStatusText = $"正在获取{title}二维码...";

        try
        {
            var session = (platform, loginMethod) switch
            {
                (LocalRecPlatforms.Netease, _) => await _service.StartNeteaseQrAsync(cts.Token),
                (LocalRecPlatforms.QqMusic, "wx") => await _service.StartQqWeChatQrAsync(cts.Token),
                (LocalRecPlatforms.QqMusic, "qq") => await _service.StartQqQrAsync(cts.Token),
                _ => throw new InvalidOperationException("不支持的扫码方式。")
            };

            if (cts.IsCancellationRequested || _disposed)
                return;

            var panel = new LocalQrBindingPanelViewModel(
                platform,
                loginMethod,
                title,
                session.QrUrl,
                session.QrImageBytes,
                refreshAction: () => StartQrFlowAsync(platform, loginMethod, title),
                cancelAction: CancelQr,
                notify: Notify);

            ActiveQr = panel;
            SyncStatusText = string.Empty;

            _ = PollQrLoopAsync(session, panel, cts);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SyncStatusText = $"获取二维码失败：{ex.Message}";
            Notify(SyncStatusText, NotificationType.Warning);
        }
    }

    private async Task PollQrLoopAsync(
        QrLoginSession session,
        LocalQrBindingPanelViewModel panel,
        CancellationTokenSource cts)
    {
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddMinutes(3);
            while (!cts.IsCancellationRequested && !_disposed && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(2000, cts.Token);

                QrPollResult poll;
                try
                {
                    poll = session.Platform == LocalRecPlatforms.Netease
                        ? await _service.PollNeteaseQrAsync(session, cts.Token)
                        : await _service.PollQqQrAsync(session, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ReferenceEquals(ActiveQr, panel))
                            panel.StatusText = $"轮询重试中：{ex.Message}";
                    });
                    continue;
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(ActiveQr, panel))
                        return;

                    switch (poll.State)
                    {
                        case QrPollState.Pending:
                        case QrPollState.Scanned:
                            panel.StatusText = poll.Message;
                            break;

                        case QrPollState.Expired:
                            panel.StatusText = poll.Message;
                            panel.IsExpired = true;
                            break;

                        case QrPollState.Confirmed:
                            CancelQr();
                            RefreshStatuses();
                            SyncStatusText = poll.Message;
                            Notify(poll.Message, NotificationType.Success);
                            _onBindingChanged?.Invoke();
                            break;

                        case QrPollState.Error:
                            panel.StatusText = poll.Message;
                            panel.IsExpired = true;
                            break;
                    }
                });

                if (poll.State is QrPollState.Confirmed or QrPollState.Expired or QrPollState.Error)
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Notify(string message, NotificationType type)
    {
        _notify?.Invoke(message, type);
    }

    internal static IClipboard? ResolveClipboard()
    {
        var lifetime = Application.Current?.ApplicationLifetime;
        if (lifetime is IClassicDesktopStyleApplicationLifetime desktop)
            return desktop.MainWindow?.Clipboard;
        if (lifetime is ISingleViewApplicationLifetime { MainView: Visual visual })
            return TopLevel.GetTopLevel(visual)?.Clipboard;
        return null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelQr();
    }
}
