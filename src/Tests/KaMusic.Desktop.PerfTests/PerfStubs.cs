using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Avalonia.Controls;
using KaMusic.Core.Library;
using KaMusic.Core.Playback;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.ExternalPlaylists;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.GlobalShortcutService;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using SimpleAudio;
using SkiaSharp;

namespace KaMusic.Desktop.PerfTests;

/// <summary>
///     Deterministic offline cover image provider backed by pre-generated 256x256 procedural PNGs.
///     Exercises the real BoundedDiskCachedWebImageLoader -> Skia decode -> LRU pipeline with zero external network I/O.
/// </summary>
internal sealed class SyntheticCoverStore
{
    public const int CoverCount = 48;
    public const string CoverUrlPrefix = "https://perf.local/cover/";

    private readonly byte[][] _pngBlobs;
    private readonly string[] _diskPaths;

    public SyntheticCoverStore(string diskCoverDir)
    {
        Directory.CreateDirectory(diskCoverDir);
        _pngBlobs = new byte[CoverCount][];
        _diskPaths = new string[CoverCount];

        for (var i = 0; i < CoverCount; i++)
        {
            var bytes = GenerateCoverPng(i);
            _pngBlobs[i] = bytes;
            var path = Path.Combine(diskCoverDir, $"cover_{i:00}.png");
            File.WriteAllBytes(path, bytes);
            _diskPaths[i] = path;
        }
    }

    public string GetRemoteCoverUrl(int index) => $"{CoverUrlPrefix}{Math.Abs(index) % CoverCount:00}.png";

    public string GetLocalCoverPath(int index) => _diskPaths[Math.Abs(index) % CoverCount];

    public bool TryGetPng(Uri? uri, out byte[] bytes)
    {
        if (uri is not null &&
            uri.Host.Equals("perf.local", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith("/cover/", StringComparison.OrdinalIgnoreCase))
        {
            var fileName = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
            if (int.TryParse(fileName, out var index) && index >= 0 && index < _pngBlobs.Length)
            {
                bytes = _pngBlobs[index];
                return true;
            }
        }

        bytes = [];
        return false;
    }

    private static byte[] GenerateCoverPng(int seed)
    {
        const int size = 256;
        using var bitmap = new SKBitmap(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);

        var hue1 = (seed * 37) % 360;
        var hue2 = (hue1 + 75 + (seed % 45)) % 360;
        var hue3 = (hue1 + 190) % 360;

        var c1 = SKColor.FromHsl(hue1, 68, 34);
        var c2 = SKColor.FromHsl(hue2, 74, 52);
        var c3 = SKColor.FromHsl(hue3, 80, 68, 180);

        using (var bgPaint = new SKPaint
        {
            IsAntialias = true,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(size, size),
                [c1, c2],
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(0, 0, size, size, bgPaint);
        }

        using (var orbPaint = new SKPaint { IsAntialias = true, Color = c3 })
        {
            canvas.DrawCircle(64 + (seed * 19) % 128, 64 + (seed * 29) % 128, 52 + (seed % 32), orbPaint);
        }

        using (var ringPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 6,
            Color = new SKColor(255, 255, 255, 110)
        })
        {
            canvas.DrawCircle(size * 0.5f, size * 0.5f, 78, ringPaint);
            canvas.DrawRoundRect(new SKRect(28, 184, 228, 224), 12, 12, ringPaint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }
}

internal sealed class SyntheticCoverHttpHandler(SyntheticCoverStore covers) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (covers.TryGetPng(request.RequestUri, out var png))
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(png)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(response);
        }

        // Match DesktopNetworkAccess.OnlineHandler offline short-circuit so KgHttpTransport
        // does not enter HTTP 5xx retry/backoff delays during headless runs.
        return Task.FromException<HttpResponseMessage>(
            new OperationCanceledException("Offline headless perf mode."));
    }
}

internal sealed class OfflineHttpClientFactory(SyntheticCoverStore covers) : IHttpClientFactory, IDisposable
{
    private readonly SyntheticCoverHttpHandler _handler = new(covers);

    public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);

    public void Dispose() => _handler.Dispose();
}

internal sealed class OfflineNetworkConnectivityService : INetworkConnectivityService
{
    public Task<NetworkProbeResult> CheckAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new NetworkProbeResult(IsAvailable: false));
}

internal sealed class NoOpNetworkChangeMonitor : INetworkChangeMonitor
{
    public event Action<bool>? NetworkChanged { add { } remove { } }
    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
}

internal sealed class NoOpPlaybackCoordinator : IPlaybackCoordinator
{
    public DualTrackAudioPlayer Player { get; } = new();

    public Task<bool> LoadAsync(
        string source,
        string songName,
        float normalizationGain,
        TimeSpan timeout,
        CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<bool> PrepareNextAsync(
        string source,
        string songName,
        float normalizationGain,
        TimeSpan timeout,
        CancellationToken cancellationToken) => Task.FromResult(false);

    public void InvalidatePendingLoads() { }

    public void Dispose() => Player.Dispose();
}

internal sealed class StubMainWindowService : IDesktopMainWindowService
{
    public Window? MainWindow { get; set; }
    public void ShowMainWindow() { }
    public void Minimize() { }
    public void ToggleFullScreen() { }
    public void ToggleMaximize() { }
    public void Close() { }
    public void ApplyLinuxWindowDecorations(bool useFullDecorations) { }
    public void ApplyUiScale() { }
}

internal sealed class StubAppUpdateService : IAppUpdateService
{
    public Task<UpdateCheckResult> CheckForUpdatesAsync(bool showNoUpdateToast = false) =>
        Task.FromResult(new UpdateCheckResult(UpdateCheckState.Current, "已是最新版本"));
}

internal sealed class StubAudioMatchDialogService : IAudioMatchDialogService
{
    public void ShowAudioMatchDialog() { }
}

internal sealed class StubDesktopLyricWindowService : IDesktopLyricWindowService
{
    public bool IsOpen => false;
    public event Action<bool>? IsOpenChanged { add { } remove { } }
    public void Toggle() { }
    public void Close() { }
    public void Unlock() { }
    public void RefreshBackend() { }
}

internal sealed class StubTaskbarLyricsService : ITaskbarLyricsService
{
    public bool IsSupported => false;
    public bool IsEnabled => false;
    public event Action<bool>? IsEnabledChanged { add { } remove { } }
    public void SetEnabled(bool enabled) { }
    public void Refresh() { }
    public void Dispose() { }
}

internal sealed class StubLoginDialogService : ILoginDialogService
{
    public void ShowLoginDialog(LoginViewModel loginViewModel) { }
    public void ShowSessionExpiredDialog() { }
}

internal sealed class StubLoginInitializationService : ILoginInitializationService
{
    public Task<LoginInitializationResult> InitializeLocalSessionAsync() =>
        Task.FromResult(new LoginInitializationResult(false, null, false));

    public Task<UserProfileLoadResult> LoadCurrentUserProfileAsync() =>
        Task.FromResult(new UserProfileLoadResult(null, false));
}

internal sealed class StubGlobalShortcutService : IGlobalShortcutService
{
    private static readonly IReadOnlyDictionary<GlobalShortcutAction, GlobalShortcutRegistrationResult> Empty =
        new Dictionary<GlobalShortcutAction, GlobalShortcutRegistrationResult>();

    public bool IsSupported => false;
    public IReadOnlyDictionary<GlobalShortcutAction, GlobalShortcutRegistrationResult> CurrentResults => Empty;
    public event Action<IReadOnlyDictionary<GlobalShortcutAction, GlobalShortcutRegistrationResult>>? RegistrationChanged
    {
        add { }
        remove { }
    }

    public void Initialize(Window mainWindow) { }
    public GlobalShortcutApplyResult LoadFromSettings(GlobalShortcutSettings settings) => new(true, Empty);
    public GlobalShortcutApplyResult TryApplySettings(GlobalShortcutSettings settings) => new(true, Empty);
    public void UnregisterAll() { }
}

internal sealed class StubFolderPickerService : IFolderPickerService
{
    public Task<string?> PickSingleFolderAsync(string title) => Task.FromResult<string?>(null);
    public Task<string?> PickSingleImageFileAsync(string title) => Task.FromResult<string?>(null);
    public Task<IReadOnlyList<string>> PickAudioFilesAsync(string title) => Task.FromResult<IReadOnlyList<string>>([]);
}

internal sealed class StubGitHubReleaseService : IGitHubReleaseService
{
    public Task<IReadOnlyList<GitHubReleaseInfo>> GetRecentReleasesAsync(int count, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<GitHubReleaseInfo>>([]);
}

internal sealed class StubAsioOutputService : IAsioOutputService
{
    public bool IsSupported => false;
    public string? ActiveDeviceKey => null;
    public IReadOnlyList<AsioOutputDevice> GetDevices(out string? error)
    {
        error = null;
        return [];
    }

    public Task<string?> ChangeOutputAsync(PlayerViewModel player, string? deviceKey) => Task.FromResult<string?>(null);
    public Task<string?> OpenControlPanelAsync() => Task.FromResult<string?>(null);
}

internal sealed class StubCreatePlaylistDialogService : ICreatePlaylistDialogService
{
    public Task<string?> PromptPlaylistNameAsync(string? defaultValue = null) => Task.FromResult<string?>(null);
    public Task<string?> PromptTextAsync(string title, string watermark, string? defaultValue = null, string confirmText = "确定") =>
        Task.FromResult<string?>(null);
    public Task<LocalPlaylistEditResult?> PromptLocalPlaylistEditAsync(string currentName, string? currentCoverPath) =>
        Task.FromResult<LocalPlaylistEditResult?>(null);
    public Task<JellyfinConnectionOptions?> PromptJellyfinConnectionAsync(JellyfinServerSettings? currentSettings) =>
        Task.FromResult<JellyfinConnectionOptions?>(null);
    public Task<JellyfinLibrary?> PromptJellyfinLibraryAsync(IReadOnlyList<JellyfinLibrary> libraries) =>
        Task.FromResult<JellyfinLibrary?>(null);
    public Task<PlaylistItem?> PromptSelectLocalPlaylistAsync(
        IReadOnlyList<PlaylistItem> manualPlaylists,
        Func<string, Task<PlaylistItem?>>? createPlaylistAsync = null) => Task.FromResult<PlaylistItem?>(null);
}

internal sealed class StubLocalMusicSearchDialogService : ILocalMusicSearchDialogService
{
    public void Show(Func<LocalTrackSearchResult, Task> openResultAction) { }
}

internal sealed class StubTrackPlaylistSearchDialogService : ITrackPlaylistSearchDialogService
{
    public void Show(SongItem song, Func<LocalTrackSearchResult, Task> openResultAction) { }
}

internal sealed class StubLocalSingerMatchService : ILocalSingerMatchService
{
    public Task<SingerLite?> MatchSingerAsync(SingerLite localSinger, List<SearchAuthorItem> candidates) =>
        Task.FromResult<SingerLite?>(null);
}

internal sealed class StubLocalLyricMatchService : ILocalLyricMatchService
{
    public Task<LocalLyricMatchResult?> MatchLyricAsync(SongItem localSong, List<SongInfo> candidates) =>
        Task.FromResult<LocalLyricMatchResult?>(null);
}

internal sealed class StubSystemMediaSessionService : ISystemMediaSessionService
{
    public bool IsSupported => false;
    public void Initialize(object? platformHost, PlayerViewModel playerViewModel) { }
    public Task UpdateSongAsync(SongItem? song) => Task.CompletedTask;
    public void UpdatePlaybackState(bool isPlaying) { }
    public void UpdateTimeline(double positionSeconds, double durationSeconds) { }
    public void Shutdown() { }
    public void Dispose() { }
}

internal sealed class StubExternalPlaylistImportService : IExternalPlaylistImportService
{
    public Task<ExternalPlaylistParseResult> ParseAndLoadAsync(string sourceText, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ExternalPlaylistParseResult { Success = false, ErrorMessage = "offline" });

    public Task<ExternalPlaylistImportResult> ImportToKugouAsync(
        ExternalPlaylistParseResult parseResult,
        string targetPlaylistName,
        IProgress<ExternalPlaylistImportProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ExternalPlaylistImportResult { ErrorMessage = "offline" });
}

internal sealed class StubLocalMusicScanner : ILocalMusicScanner
{
    public bool FolderExists(string folderPath) => true;
    public string NormalizeFolderPath(string folderPath) => folderPath;
    public IEnumerable<string> EnumerateFiles(string folderPath, CancellationToken cancellationToken) => [];
}
