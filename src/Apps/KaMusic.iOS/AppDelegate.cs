using Avalonia;
using Avalonia.Controls;
using Avalonia.iOS;
using Avalonia.Media;
using Foundation;
using KaMusic.iOS.Services;
using KaMusic.Mobile;
using KaMusic.Mobile.Views;
using UIKit;

namespace KaMusic.iOS;

[Register("AppDelegate")]
public sealed class AppDelegate : AvaloniaAppDelegate<MobileApp>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        SQLitePCL.Batteries_V2.Init();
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

    [Export("applicationWillTerminate:")]
    public void WillTerminate(UIApplication application)
    {
        (Application.Current as MobileApp)?.Shutdown();
    }
}
