using Avalonia.iOS;
using Avalonia.Threading;
using Foundation;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using ManagedBass;
using Serilog;
using SimpleAudio;
using UIKit;
using KaMusic.Core.Auth;
using KaMusic.Core.Library;

namespace KaMusic.iOS.Services;

internal sealed class IosPlatformServices : IMobilePlatformServices
{
    internal static IosPlatformServices Instance { get; } = new();
    private readonly IosAudioSessionManager _audio = new();

    private static string DirectoryFor(NSSearchPathDirectory directory) => Path.Combine(
        NSFileManager.DefaultManager.GetUrls(directory, NSSearchPathDomain.User)[0].Path!, "KaMusic");

    public string DataDirectory { get; } = DirectoryFor(NSSearchPathDirectory.ApplicationSupportDirectory);
    public string CacheDirectory { get; } = DirectoryFor(NSSearchPathDirectory.CachesDirectory);
    public string AppVersion => NSBundle.MainBundle.ObjectForInfoDictionary("CFBundleShortVersionString")?.ToString() ?? "1.0.0";
    public bool CanInstallUpdates => false;

    internal static UIWindow? Window => UIApplication.SharedApplication.ConnectedScenes
        .OfType<UIWindowScene>().SelectMany(scene => scene.Windows).FirstOrDefault(window => window.IsKeyWindow);

    public async Task<bool> OpenUrlAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return false;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var target = NSUrl.FromString(uri.AbsoluteUri);
            return target != null && await UIApplication.SharedApplication.OpenUrlAsync(target, new UIApplicationOpenUrlOptions());
        });
    }

    public void InitializeAudioEngine()
    {
        _audio.Activate();
        SimpleAudioPlayer.Initialize();
        Log.Information("BASS {Version} initialized={Ready}, device={Device}", Bass.Version, Bass.GetInfo(out _), Bass.CurrentDevice);
    }

    public ISystemMediaSessionService CreateSystemMediaSessionService() => new IosSystemMediaSessionService(_audio);
    public ILocalMusicScanner CreateLocalMusicScanner() => new IosLocalMusicScanner();
    public IFolderPickerService CreateFolderPickerService() => new IosFolderPickerService();

    // Re-signing can change Keychain access groups or remove the entitlement entirely.
    // Store the session in the private Application Support database under iOS Data Protection.
    public ISessionProtector CreateSessionProtector() => new PassThroughSessionProtector();

    public void SyncSystemBars(bool isDarkTheme) => Dispatcher.UIThread.Post(() =>
    {
        if (Window?.RootViewController is not { } root) return;
        if (root is IAvaloniaViewController controller)
            controller.PreferredStatusBarStyle = isDarkTheme ? UIStatusBarStyle.LightContent : UIStatusBarStyle.DarkContent;
        root.SetNeedsStatusBarAppearanceUpdate();
    });

    public void TriggerHaptic() => Dispatcher.UIThread.Post(() =>
    {
        if (Window is not { } window) return;
        using var generator = OperatingSystem.IsIOSVersionAtLeast(17, 5)
            ? UIImpactFeedbackGenerator.GetFeedbackGenerator(UIImpactFeedbackStyle.Light, window)
            : new UIImpactFeedbackGenerator(UIImpactFeedbackStyle.Light);
        generator.ImpactOccurred();
    });
}
