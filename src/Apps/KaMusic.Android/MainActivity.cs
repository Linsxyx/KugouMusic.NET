using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media.Session;
using Android.OS;
using Android.Views;
using Avalonia.Android;
using KaMusic.Android.Services;
using KaMusic.Mobile;
using Serilog;
using AudioStream = Android.Media.Stream;
using SessionMediaController = Android.Media.Session.MediaController;

namespace KaMusic.Android;

[Activity(Label = "KaMusic", Theme = "@style/KaMusic.NoActionBar",
    Icon = "@mipmap/ic_kamusic_launcher", RoundIcon = "@mipmap/ic_kamusic_launcher_round",
    MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode |
                           ConfigChanges.KeyboardHidden | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize)]
public sealed class MainActivity : AvaloniaMainActivity
{
    private static AndroidPlatformServices Platform => AndroidPlatformServices.Instance;
    private SessionMediaController? _mediaController;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        VolumeControlStream = AudioStream.Music;
        RequestHighestRefreshRate();
    }

    protected override void OnResume()
    {
        base.OnResume();
        RequestHighestRefreshRate();
        Platform.UpdateScreenInteractive(true);
        Platform.Attach(this);
        AndroidFloatingLyricService.Instance.OnHostResumed();
        if (Avalonia.Application.Current is MobileApp mobileApp)
        {
            mobileApp.SetPlatformBackgroundState(false);
            mobileApp.SyncSystemBars();
        }
    }

    private void RequestHighestRefreshRate()
    {
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(23) || Window is not { Attributes: { } attrs } window)
                return;

            var display = OperatingSystem.IsAndroidVersionAtLeast(30) ? Display : WindowManager?.DefaultDisplay;
            if (display?.GetMode() is not { } current)
                return;

            var width = current.PhysicalWidth;
            var height = current.PhysicalHeight;
            var best = display.GetSupportedModes()?
                .Where(mode => mode.PhysicalWidth == width && mode.PhysicalHeight == height)
                .MaxBy(mode => mode.RefreshRate);
            if (best is null)
                return;

            attrs.PreferredDisplayModeId = best.ModeId;
            attrs.PreferredRefreshRate = best.RefreshRate;
            window.Attributes = attrs;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot request the highest display refresh rate");
        }
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        // The first inset dispatch can precede Avalonia's display scaling on
        // cold start. Re-read the system bars once the surface has focus.
        if (hasFocus)
            Window?.DecorView.RequestApplyInsets();
    }

    protected override void OnPause()
    {
        Platform.Detach(this);
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        AttachMediaSession(null);
        Platform.Detach(this);
        if (!IsChangingConfigurations && IsFinishing)
            Platform.CancelRequests(this);
        base.OnDestroy();
    }

    internal void AttachMediaSession(MediaSession.Token? token)
    {
        if (IsFinishing || IsDestroyed)
            token = null;
        var previous = _mediaController;
        if (token == null)
        {
            MediaController = null;
            _mediaController = null;
            previous?.Dispose();
            return;
        }
        if (previous != null && Equals(previous.SessionToken, token))
        {
            MediaController = previous;
            return;
        }
        var controller = new SessionMediaController(this, token);
        _mediaController = controller;
        MediaController = controller;
        previous?.Dispose();
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e != null && AndroidMediaButtonLogic.IsMediaKeyCode((int)e.KeyCode) &&
            AndroidSystemMediaSessionService.Current?.HandleMediaKeyEvent(e, isExplicitTarget: true) == true)
            return true;
        return base.DispatchKeyEvent(e);
    }

    internal void SetSystemBars(bool dark)
    {
        if (Window is not { } window)
            return;

        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
                window.SetDecorFitsSystemWindows(false);
            const int mask = (int)(WindowInsetsControllerAppearance.LightStatusBars |
                                   WindowInsetsControllerAppearance.LightNavigationBars);
            window.InsetsController?.SetSystemBarsAppearance(dark ? 0 : mask, mask);
        }
        else
        {
            var flags = SystemUiFlags.LayoutStable | SystemUiFlags.LayoutFullscreen |
                        SystemUiFlags.LayoutHideNavigation;
            if (!dark)
            {
                flags |= SystemUiFlags.LightStatusBar;
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    flags |= SystemUiFlags.LightNavigationBar;
            }
            window.DecorView.SystemUiFlags = flags;
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        Platform.CompletePermission(requestCode, grantResults is [Permission.Granted]);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        Platform.CompletePicker(requestCode, resultCode == Result.Ok ? data : null);
    }
}
