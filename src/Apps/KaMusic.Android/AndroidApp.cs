using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls;
using KaMusic.Android.Services;
using KaMusic.Mobile;
using KaMusic.Mobile.Views;

namespace KaMusic.Android;

[Application]
public sealed class AndroidApp(IntPtr handle, JniHandleOwnership ownership)
    : AvaloniaAndroidApplication<MobileApp>(handle, ownership)
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        SQLitePCL.Batteries_V2.Init();
        MobileApp.ConfigurePlatform(AndroidPlatformServices.Instance);
        // MobileMainView already applies insets to its header and bottom bar.
        TopLevel.AutoSafeAreaPaddingProperty.OverrideDefaultValue<MobileMainView>(false);
        return base.CustomizeAppBuilder(builder)
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 96L * 1024 * 1024 })
            .WithInterFont()
            .With(AndroidFontConfiguration.CreateOptions());
    }

    public override void OnTerminate()
    {
        (Avalonia.Application.Current as MobileApp)?.Shutdown();
        base.OnTerminate();
    }
}
