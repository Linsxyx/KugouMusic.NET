using Android.App;
using Android.Content;
using Android.OS;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls;
using KaMusic.Android.Services;
using KaMusic.Android.Widgets;
using KaMusic.Mobile;
using KaMusic.Mobile.Views;
using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Playback;

namespace KaMusic.Android;

[Application]
public sealed class AndroidApp(IntPtr handle, JniHandleOwnership ownership)
    : AvaloniaAndroidApplication<MobileApp>(handle, ownership)
{
    private ScreenStateReceiver? _screenStateReceiver;

    public override void OnCreate()
    {
        base.OnCreate();
        RegisterScreenStateReceiver();
    }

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

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (MapTrimMemorySeverity(level) is { } severity)
        {
            if (severity >= MemoryTrimSeverity.Moderate)
                AndroidMusicWidgetUpdater.ClearRenderCache();
            (Avalonia.Application.Current as MobileApp)?.OnMemoryTrimRequested(severity);
        }
    }

    public override void OnLowMemory()
    {
        base.OnLowMemory();
        AndroidMusicWidgetUpdater.ClearRenderCache();
        (Avalonia.Application.Current as MobileApp)?.OnMemoryTrimRequested(MemoryTrimSeverity.Critical);
    }

    public override void OnTerminate()
    {
        UnregisterScreenStateReceiver();
        AndroidMusicWidgetUpdater.ClearRenderCache();
        (Avalonia.Application.Current as MobileApp)?.Shutdown();
        base.OnTerminate();
    }

    private void RegisterScreenStateReceiver()
    {
        if (_screenStateReceiver is not null)
            return;

        var power = GetSystemService(PowerService) as PowerManager;
        AndroidPlatformServices.Instance.UpdateScreenInteractive(power?.IsInteractive ?? true);

        _screenStateReceiver = new ScreenStateReceiver();
        using var filter = new IntentFilter();
        filter.AddAction(Intent.ActionScreenOff);
        filter.AddAction(Intent.ActionScreenOn);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            RegisterReceiver(_screenStateReceiver, filter, ReceiverFlags.NotExported);
        else
            RegisterReceiver(_screenStateReceiver, filter);
    }

    private void UnregisterScreenStateReceiver()
    {
        if (_screenStateReceiver is null)
            return;

        try { UnregisterReceiver(_screenStateReceiver); }
        catch (Java.Lang.IllegalArgumentException) { }
        _screenStateReceiver.Dispose();
        _screenStateReceiver = null;
    }

#pragma warning disable CA1422
    internal static MemoryTrimSeverity? MapTrimMemorySeverity(TrimMemory level) => level switch
    {
        TrimMemory.Complete or TrimMemory.RunningCritical => MemoryTrimSeverity.Critical,
        TrimMemory.Background or TrimMemory.Moderate or TrimMemory.RunningModerate or TrimMemory.RunningLow => MemoryTrimSeverity.Moderate,
        TrimMemory.UiHidden => MemoryTrimSeverity.UiHidden,
        _ => null
    };
#pragma warning restore CA1422

    private sealed class ScreenStateReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == Intent.ActionScreenOff)
                AndroidPlatformServices.Instance.UpdateScreenInteractive(false);
            else if (intent?.Action == Intent.ActionScreenOn)
                AndroidPlatformServices.Instance.UpdateScreenInteractive(true);
        }
    }
}
