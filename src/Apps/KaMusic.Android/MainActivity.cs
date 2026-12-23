using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media.Session;
using Android.OS;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using KaMusic.Android.Services;
using KaMusic.Android.Widgets;
using KaMusic.Mobile;
using Serilog;
using AndroidColor = Android.Graphics.Color;
using AvaloniaTopLevel = Avalonia.Controls.TopLevel;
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
        EnsureEdgeToEdgeWindow();
        RequestHighestRefreshRate();
        HandleWidgetLaunchIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleWidgetLaunchIntent(intent);
    }

    private static void HandleWidgetLaunchIntent(Intent? intent)
    {
        var raw = intent?.GetStringExtra(AndroidMusicWidgetProvider.ExtraWidgetCommand);
        if (string.IsNullOrWhiteSpace(raw) ||
            !Enum.TryParse<AndroidSystemMediaSessionService.Command>(raw, out var command))
            return;

        intent?.RemoveExtra(AndroidMusicWidgetProvider.ExtraWidgetCommand);
        if (AndroidSystemMediaSessionService.Current is { Song: not null } session)
            session.Execute(command);
        else
            AndroidMusicWidgetUpdater.QueueColdStartCommand(command);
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

    private bool EnsureEdgeToEdgeInsets()
    {
        if (Content is not Visual visual ||
            AvaloniaTopLevel.GetTopLevel(visual)?.InsetsManager is not { } insets ||
            insets.DisplayEdgeToEdgePreference)
            return false;

        insets.DisplayEdgeToEdgePreference = true;
        return true;
    }

    private void EnsureEdgeToEdgeWindow()
    {
        if (Window is not { } window)
            return;

        var changed = EnsureEdgeToEdgeInsets();
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
            ClearTranslucentSystemBarFlags(window);
        if (changed)
            window.DecorView.RequestApplyInsets();
    }

    private static void ClearTranslucentSystemBarFlags(Window window)
    {
        // Avalonia's AndroidInsetsManager adds translucent bar flags when enabling
        // DisplayEdgeToEdgePreference on API < 35, which paints a scrim over transparent bars.
#pragma warning disable CA1422
        window.ClearFlags(WindowManagerFlags.TranslucentStatus | WindowManagerFlags.TranslucentNavigation);
        window.AddFlags(WindowManagerFlags.DrawsSystemBarBackgrounds);
        window.SetStatusBarColor(AndroidColor.Transparent);
        window.SetNavigationBarColor(AndroidColor.Transparent);
#pragma warning restore CA1422
    }

    internal void SetSystemBars(bool dark)
    {
        if (Window is not { } window)
            return;

        var edgeToEdgeChanged = EnsureEdgeToEdgeInsets();

        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
            {
                ClearTranslucentSystemBarFlags(window);
                window.SetDecorFitsSystemWindows(false);
            }
            const int mask = (int)(WindowInsetsControllerAppearance.LightStatusBars |
                                   WindowInsetsControllerAppearance.LightNavigationBars);
            window.InsetsController?.SetSystemBarsAppearance(dark ? 0 : mask, mask);
        }
        else
        {
            ClearTranslucentSystemBarFlags(window);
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

        if (edgeToEdgeChanged)
            window.DecorView.RequestApplyInsets();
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
