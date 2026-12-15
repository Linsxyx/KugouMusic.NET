using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia.Android;
using KaMusic.Android.Services;
using KaMusic.Mobile;

namespace KaMusic.Android;

[Activity(Label = "KaMusic", Theme = "@style/KaMusic.NoActionBar", Icon = "@drawable/ic_kamusic_launcher",
    MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode |
                           ConfigChanges.KeyboardHidden | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize)]
public sealed class MainActivity : AvaloniaMainActivity
{
    private static AndroidPlatformServices Platform => AndroidPlatformServices.Instance;

    protected override void OnResume()
    {
        base.OnResume();
        Platform.Attach(this);
        (Avalonia.Application.Current as MobileApp)?.SyncSystemBars();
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
        Platform.Detach(this);
        if (!IsChangingConfigurations && IsFinishing)
            Platform.CancelRequests(this);
        base.OnDestroy();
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
