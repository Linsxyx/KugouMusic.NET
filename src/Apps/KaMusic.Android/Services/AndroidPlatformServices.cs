using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Views;
using Avalonia.Threading;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using SimpleAudio;

namespace KaMusic.Android.Services;

internal sealed class AndroidPlatformServices : IMobilePlatformServices
{
    internal static AndroidPlatformServices Instance { get; } = new();
    private AndroidPlatformServices() { }

    // Android can recreate the activity while a system picker is open. Keep the
    // result in the process scope and resolve the resumed activity only on the UI thread.
    private const int PermissionCode = 4601, PickerCode = 4602;
    private MainActivity? _activity;
    private WeakReference<MainActivity>? _requestOwner;
    private TaskCompletionSource<bool>? _permission;
    private TaskCompletionSource<Intent?>? _picker;
    private AlertDialog? _sourceDialog;
    private bool _notificationsRequested;

    public string DataDirectory => Path.Combine(Application.Context.FilesDir!.AbsolutePath, "kugou");
    public string CacheDirectory => Path.Combine(Application.Context.CacheDir!.AbsolutePath, "kugou");
    public void InitializeAudioEngine() => SimpleAudioPlayer.Initialize();
    public ISystemMediaSessionService CreateSystemMediaSessionService() => new AndroidSystemMediaSessionService();
    public ILocalMusicScanner CreateLocalMusicScanner() => new AndroidLocalMusicScanner();
    public IFolderPickerService CreateFolderPickerService() => new AndroidFolderPickerService(this);
    public ISessionProtector CreateSessionProtector() => new PassThroughSessionProtector();

    internal void Attach(MainActivity activity)
    {
        _activity = activity;
        if (_picker != null || _permission != null)
            _requestOwner = new(activity);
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
