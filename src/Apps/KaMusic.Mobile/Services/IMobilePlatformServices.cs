using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using KaMusic.Core.Auth;
using KaMusic.Core.Library;

namespace KaMusic.Mobile.Services;

public enum ApkInstallResult { Launched, PermissionRequired, Failed, Unsupported }

/// <summary>Process services. Implementations must resolve the current Activity on demand.</summary>
public interface IMobilePlatformServices
{
    string DataDirectory { get; }
    string CacheDirectory { get; }
    string AppVersion => typeof(MobileApp).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    IReadOnlyList<string> SupportedAbis => [];
    bool CanInstallUpdates => false;
    Task<ApkInstallResult> InstallApkAsync(string apkPath, CancellationToken cancellationToken = default) =>
        Task.FromResult(ApkInstallResult.Unsupported);
    Task<bool> OpenUrlAsync(string url) => Task.FromResult(false);
    bool IsHeadlessTest => false;
    bool IsAudioEnabled => true;
    void InitializeAudioEngine();
    ISystemMediaSessionService CreateSystemMediaSessionService();
    ILocalMusicScanner CreateLocalMusicScanner();
    IFolderPickerService CreateFolderPickerService();
    ISessionProtector CreateSessionProtector();
    void SyncSystemBars(bool isDarkTheme);
    void TriggerHaptic();
    bool SupportsFloatingLyrics => false;
    bool IsFloatingLyricsEnabled => false;
    bool IsFloatingLyricsOverlayActive => false;
    bool IsFloatingLyricsLocked => false;
    bool IsFloatingLyricsTranslationVisible => true;
    float FloatingLyricsFontSizeSp => 20f;
    bool IsScreenInteractive => true;
    bool IsForegroundHostActive => true;
    bool IsHomeScreenWidgetActive => false;
    event Action? FloatingLyricsStateChanged { add { } remove { } }
    event Action<bool>? ScreenInteractiveChanged { add { } remove { } }
    event Action? HomeScreenWidgetStateChanged { add { } remove { } }
    void OnAppBackgroundStateChanged(bool isInBackground) { }
    bool SetFloatingLyricsEnabled(bool enabled) => false;
    void SetFloatingLyricsLocked(bool locked) { }
    void SetFloatingLyricsTranslationVisible(bool visible) { }
    void SetFloatingLyricsFontSizeSp(float fontSizeSp) { }
}

public class DefaultMobilePlatformServices : IMobilePlatformServices
{
    public virtual string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KaMusic.Mobile");
    public virtual string CacheDirectory => Path.Combine(DataDirectory, "Cache");
    public virtual bool IsHeadlessTest => false;
    public virtual bool IsAudioEnabled => false;
    public virtual void InitializeAudioEngine() { }
    public virtual ISystemMediaSessionService CreateSystemMediaSessionService() => new NullMediaSession();
    public virtual ILocalMusicScanner CreateLocalMusicScanner() => new FileSystemMusicScanner();
    public virtual IFolderPickerService CreateFolderPickerService() => new NullFolderPicker();
    public virtual ISessionProtector CreateSessionProtector() => new PassThroughSessionProtector();
    public virtual void SyncSystemBars(bool isDarkTheme) { }
    public virtual void TriggerHaptic() { }

    private sealed class NullFolderPicker : IFolderPickerService
    {
        public Task<string?> PickSingleFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<string?> PickSingleImageFileAsync(string title) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickAudioFilesAsync(string title) => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class NullMediaSession : ISystemMediaSessionService
    {
        public bool IsSupported => false;
        public void Initialize(object? platformHost, PlayerViewModel playerViewModel) { }
        public Task UpdateSongAsync(SongItem? song) => Task.CompletedTask;
        public void UpdatePlaybackState(bool isPlaying) { }
        public void UpdateTimeline(double positionSeconds, double durationSeconds) { }
        public void Shutdown() { }
        public void Dispose() { }
    }
}

// NowPlayingViewModel also exposes desktop window commands. Mobile does not present them.
internal sealed class MobileWindowService : IMainWindowService
{
    public void ShowMainWindow() { }
    public void Minimize() { }
    public void ToggleFullScreen() { }
    public void ToggleMaximize() { }
    public void Close() { }
}
