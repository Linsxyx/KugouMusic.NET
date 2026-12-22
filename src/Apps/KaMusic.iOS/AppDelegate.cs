using Avalonia;
using Avalonia.Controls;
using Avalonia.iOS;
using Avalonia.Media;
using Foundation;
using KaMusic.iOS.Services;
using KaMusic.Mobile;
using KaMusic.Mobile.Views;
using KugouAvaloniaPlayer.Services;
using UIKit;
using KaMusic.Core.Playback;

namespace KaMusic.iOS;

[Register("AppDelegate")]
public sealed class AppDelegate : AvaloniaAppDelegate<MobileApp>
{
    private NSObject? _didEnterBackgroundObserver;
    private NSObject? _willEnterForegroundObserver;
    private NSObject? _memoryWarningObserver;

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        SQLitePCL.Batteries_V2.Init();
        RegisterLifecycleObservers();
        MobileApp.ConfigurePlatform(IosPlatformServices.Instance);
        TopLevel.AutoSafeAreaPaddingProperty.OverrideDefaultValue<MobileMainView>(false);
        return base.CustomizeAppBuilder(builder)
            .With(new iOSPlatformOptions { RenderingMode = [iOSRenderingMode.Metal, iOSRenderingMode.OpenGl] })
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 96L * 1024 * 1024 })
            .WithInterFont()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "fonts:Inter#Inter",
                FontFallbacks = [new FontFallback { FontFamily = new FontFamily("PingFang SC") }]
            });
    }

    private void RegisterLifecycleObservers()
    {
        if (_didEnterBackgroundObserver is not null)
            return;

        // Observe NSNotificationCenter instead of overriding [Export] delegate methods so
        // AvaloniaAppDelegate's own IActivatableLifetime plumbing remains intact.
        _didEnterBackgroundObserver = UIApplication.Notifications.ObserveDidEnterBackground((_, _) =>
            (Application.Current as MobileApp)?.SetPlatformBackgroundState(true));
        _willEnterForegroundObserver = UIApplication.Notifications.ObserveWillEnterForeground((_, _) =>
            (Application.Current as MobileApp)?.SetPlatformBackgroundState(false));
        _memoryWarningObserver = UIApplication.Notifications.ObserveDidReceiveMemoryWarning((_, _) =>
            (Application.Current as MobileApp)?.OnMemoryTrimRequested(MemoryTrimSeverity.Critical));
    }

    private void DisposeLifecycleObservers()
    {
        _didEnterBackgroundObserver?.Dispose();
        _didEnterBackgroundObserver = null;
        _willEnterForegroundObserver?.Dispose();
        _willEnterForegroundObserver = null;
        _memoryWarningObserver?.Dispose();
        _memoryWarningObserver = null;
    }

    [Export("applicationWillTerminate:")]
    public void WillTerminate(UIApplication application)
    {
        DisposeLifecycleObservers();
        (Application.Current as MobileApp)?.Shutdown();
    }
}
