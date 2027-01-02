using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using KugouAvaloniaPlayer;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(KaMusic.Desktop.PerfTests.DesktopPerfTestApp))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace KaMusic.Desktop.PerfTests;

/// <summary>
///     Headless Skia desktop application host for KA Music performance benchmarking.
///     Loads the production App.axaml (VelaTheme, VelaGlassTheme, ViewLocator, styles, and converters)
///     without running real-world startup side effects (BASS audio, global hotkeys, tray, network probes).
/// </summary>
public sealed class DesktopPerfTestApp : App
{
    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<DesktopPerfTestApp>()
            .UseSkia()
            .WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            });
    }

    public override void Initialize()
    {
        // Call base.Initialize() so Avalonia XamlIL populates this instance from production App.axaml
        // (VelaTheme, VelaGlassTheme, ViewLocator, styles, and converters).
        base.Initialize();
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Intentionally skip App.OnFrameworkInitializationCompleted() so each test
        // configures isolated storage, synthetic offline image loading, and controlled MainWindow lifetime.
    }
}
