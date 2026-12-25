using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media.Session;
using Android.OS;
using Android.Provider;
using Android.Views;
using AndroidX.Core.Content;
using Avalonia.Threading;
using KaMusic.Android.Widgets;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using Serilog;
using SimpleAudio;
using AndroidUri = Android.Net.Uri;
using KaMusic.Core.Contracts;
using KaMusic.Core.Auth;
using KaMusic.Core.Library;

namespace KaMusic.Android.Services;

internal sealed class AndroidPlatformServices : IMobilePlatformServices
{
    internal static AndroidPlatformServices Instance { get; } = new();
    private AndroidPlatformServices() { }

    // Android can recreate the activity while a system picker is open. Keep the
    // result in the process scope and resolve the resumed activity only on the UI thread.
    private const int PermissionCode = 4601, PickerCode = 4602;
    private MainActivity? _activity;
    private MediaSession.Token? _mediaSessionToken;
    private WeakReference<MainActivity>? _requestOwner;
    private TaskCompletionSource<bool>? _permission;
    private TaskCompletionSource<Intent?>? _picker;
    private AlertDialog? _sourceDialog;
    private bool _notificationsRequested;
    private volatile bool _isScreenInteractive = true;
    private readonly ISessionProtector _sessionProtector = new AndroidKeystoreSessionProtector();

    public string DataDirectory => Path.Combine(Application.Context.FilesDir!.AbsolutePath, "kugou");
    public string CacheDirectory => Path.Combine(Application.Context.CacheDir!.AbsolutePath, "kugou");
    public string AppVersion { get; } = ReadVersion();
    public IReadOnlyList<string> SupportedAbis => Build.SupportedAbis?.ToArray() ?? [];
    public bool CanInstallUpdates => true;
    public bool SupportsFloatingLyrics => true;
    public bool IsFloatingLyricsEnabled => AndroidFloatingLyricService.Instance.IsEnabled;
    public bool IsFloatingLyricsOverlayActive => AndroidFloatingLyricService.Instance.IsOverlayActive;
    public bool IsFloatingLyricsLocked => AndroidFloatingLyricService.Instance.IsLocked;
    public bool IsFloatingLyricsTranslationVisible => AndroidFloatingLyricService.Instance.ShowTranslation;
    public float FloatingLyricsFontSizeSp => AndroidFloatingLyricService.Instance.FontSizeSp;
    public bool IsScreenInteractive => _isScreenInteractive;
    public bool IsForegroundHostActive => _activity != null;
    public bool IsHomeScreenWidgetActive => AndroidMusicWidgetUpdater.HasActiveWidgets(Application.Context);
    public event Action? FloatingLyricsStateChanged
    {
        add => AndroidFloatingLyricService.Instance.StateChanged += value;
        remove => AndroidFloatingLyricService.Instance.StateChanged -= value;
    }
    public event Action<bool>? ScreenInteractiveChanged;
    public event Action? HomeScreenWidgetStateChanged;

    internal void NotifyHomeScreenWidgetStateChanged() => HomeScreenWidgetStateChanged?.Invoke();

    public void OnAppBackgroundStateChanged(bool isInBackground) =>
        AndroidMusicWidgetUpdater.SetAppInBackground(isInBackground);

    internal void UpdateScreenInteractive(bool interactive)
    {
        AndroidFloatingLyricService.Instance.SetScreenInteractive(interactive);
        AndroidMusicWidgetUpdater.SetScreenInteractive(interactive);
        if (_isScreenInteractive == interactive)
            return;
        _isScreenInteractive = interactive;
        ScreenInteractiveChanged?.Invoke(interactive);
    }

    internal MainActivity? CurrentActivity => _activity;

    public bool SetFloatingLyricsEnabled(bool enabled) => AndroidFloatingLyricService.Instance.SetEnabled(enabled);
    public void SetFloatingLyricsLocked(bool locked) => AndroidFloatingLyricService.Instance.SetLocked(locked);
    public void SetFloatingLyricsTranslationVisible(bool visible) => AndroidFloatingLyricService.Instance.SetShowTranslation(visible);
    public void SetFloatingLyricsFontSizeSp(float fontSizeSp) => AndroidFloatingLyricService.Instance.SetFontSizeSp(fontSizeSp);

    private static string ReadVersion()
    {
        var context = Application.Context;
        try
        {
            using var info = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? context.PackageManager?.GetPackageInfo(context.PackageName!, PackageManager.PackageInfoFlags.Of(0L))
                : context.PackageManager?.GetPackageInfo(context.PackageName!, 0);
            if (!string.IsNullOrWhiteSpace(info?.VersionName))
                return info.VersionName;
        }
        catch (PackageManager.NameNotFoundException ex)
        {
            Log.Warning(ex, "无法读取应用版本");
        }
        return typeof(AndroidPlatformServices).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }

    public async Task<ApkInstallResult> InstallApkAsync(string apkPath, CancellationToken cancellationToken = default) =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_activity is not { IsFinishing: false, IsDestroyed: false } activity || !File.Exists(apkPath))
                return ApkInstallResult.Failed;

            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(26) && !activity.PackageManager!.CanRequestPackageInstalls())
                {
                    using var settings = new Intent(Settings.ActionManageUnknownAppSources,
                        AndroidUri.Parse($"package:{activity.PackageName}"));
                    activity.StartActivity(settings);
                    return ApkInstallResult.PermissionRequired;
                }

                using var file = new Java.IO.File(apkPath);
                using var uri = FileProvider.GetUriForFile(activity, $"{activity.PackageName}.fileprovider", file);
                using var intent = new Intent(Intent.ActionView);
                intent.SetDataAndType(uri, "application/vnd.android.package-archive");
                intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
                activity.StartActivity(intent);
                return ApkInstallResult.Launched;
            }
            catch (Java.Lang.RuntimeException ex)
            {
                Log.Warning(ex, "无法打开 Android 安装程序");
                return ApkInstallResult.Failed;
            }
        });

    public async Task<bool> OpenUrlAsync(string url) => await Dispatcher.UIThread.InvokeAsync(() =>
    {
        if (_activity is not { IsFinishing: false, IsDestroyed: false } activity ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return false;
        try
        {
            using var intent = new Intent(Intent.ActionView, AndroidUri.Parse(url));
            intent.AddFlags(ActivityFlags.NewTask);
            activity.StartActivity(intent);
            return true;
        }
        catch (Java.Lang.RuntimeException ex)
        {
            Log.Warning(ex, "无法打开浏览器");
            return false;
        }
    });

    public void InitializeAudioEngine()
    {
        LocalMediaAccess.Configure(new AndroidLocalMediaProvider());
        SimpleAudioPlayer.Initialize();
    }
    public ISystemMediaSessionService CreateSystemMediaSessionService() => new AndroidSystemMediaSessionService();
    public ILocalMusicScanner CreateLocalMusicScanner() => new AndroidLocalMusicScanner();
    public IFolderPickerService CreateFolderPickerService() => new AndroidFolderPickerService(this);
    public ISessionProtector CreateSessionProtector() => _sessionProtector;

    internal void Attach(MainActivity activity)
    {
        _activity = activity;
        activity.AttachMediaSession(_mediaSessionToken ?? AndroidSystemMediaSessionService.Current?.Token);
        if (_picker != null || _permission != null)
            _requestOwner = new(activity);
    }

    internal void AttachMediaSession(MediaSession.Token? token)
    {
        _mediaSessionToken = token;
        Dispatcher.UIThread.Post(() => _activity?.AttachMediaSession(token));
    }

    internal void Detach(MainActivity activity)
    {
        if (!ReferenceEquals(activity, _activity))
            return;
        _activity = null;
        _sourceDialog?.Dismiss();
    }

    public void SyncSystemBars(bool isDarkTheme) =>
        Dispatcher.UIThread.Post(() => _activity?.SetSystemBars(isDarkTheme));

    public void TriggerHaptic() =>
        Dispatcher.UIThread.Post(() => _activity?.Window?.DecorView.PerformHapticFeedback(FeedbackConstants.KeyboardTap));

    internal static string AudioPermission => OperatingSystem.IsAndroidVersionAtLeast(33)
        ? Manifest.Permission.ReadMediaAudio : Manifest.Permission.ReadExternalStorage;

    internal void RequestNotifications()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !_notificationsRequested &&
            _activity != null && _permission == null)
        {
            _notificationsRequested = true;
            _ = RequestPermissionAsync(Manifest.Permission.PostNotifications);
        }
    }

    internal Task<bool> RequestPermissionAsync(string permission)
    {
        if (Application.Context.CheckSelfPermission(permission) == Permission.Granted)
            return Task.FromResult(true);
        if (_activity == null || _permission != null || _picker != null)
            return Task.FromResult(false);

        _requestOwner = new(_activity);
        var result = _permission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _activity.RequestPermissions([permission], PermissionCode);
        return result.Task;
    }

    internal Task<Intent?> PickAsync(Intent intent)
    {
        if (_activity == null || _picker != null || _permission != null)
            return Task.FromResult<Intent?>(null);

        _requestOwner = new(_activity);
        var result = _picker = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _activity.StartActivityForResult(intent, PickerCode);
        }
        catch (ActivityNotFoundException)
        {
            CompletePicker(PickerCode, null);
        }
        return result.Task;
    }

    internal void CompletePermission(int code, bool granted)
    {
        if (code != PermissionCode)
            return;
        _permission?.TrySetResult(granted);
        _permission = null;
    }

    internal void CompletePicker(int code, Intent? result)
    {
        if (code != PickerCode)
            return;
        _picker?.TrySetResult(result);
        _picker = null;
    }

    internal void CancelRequests(MainActivity activity)
    {
        if (_requestOwner?.TryGetTarget(out var owner) == true && owner == activity)
        {
            CompletePermission(PermissionCode, false);
            CompletePicker(PickerCode, null);
        }
    }

    internal async Task<int> ChooseMusicSourceAsync(string title)
    {
        if (_activity == null || _sourceDialog != null)
            return -1;
        var selection = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var dialog = new AlertDialog.Builder(_activity)
            .SetTitle(title)!
            .SetItems(["扫描设备音乐", "选择文件夹…"], (_, args) => selection.TrySetResult(args.Which))!
            .Create()!;
        dialog.DismissEvent += (_, _) => selection.TrySetResult(-1);
        _sourceDialog = dialog;
        try
        {
            dialog.Show();
            return await selection.Task;
        }
        finally
        {
            _sourceDialog = null;
        }
    }
}
