using Avalonia;
using Avalonia.Headless;
using KaMusic.Mobile.Services;
using Vela.Avalonia.Motion;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(KaMusic.Mobile.Tests.MobileTestApp))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace KaMusic.Mobile.Tests;

public sealed class MobileTestApp : MobileApp
{
    public static AppBuilder BuildAvaloniaApp()
    {
        ConfigurePlatform(new TestPlatform());
        return AppBuilder.Configure<MobileTestApp>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    public override void Initialize()
    {
        VelaMotionOptions.ReducedMotion = true;
        base.Initialize();
    }

    private sealed class TestPlatform : DefaultMobilePlatformServices
    {
        public override string DataDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        public override bool IsHeadlessTest => true;
        public override bool IsAudioEnabled => true;
        public override void InitializeAudioEngine() => throw new InvalidOperationException("BASS initialized in Headless");
    }
}
