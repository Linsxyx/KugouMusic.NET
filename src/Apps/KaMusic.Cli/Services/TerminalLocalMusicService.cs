using KaMusic.Cli.Models;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KaMusic.Core.Storage;
using Microsoft.Data.Sqlite;

namespace KaMusic.Cli.Services;

/// <summary>
///     终端版与桌面端共享的本地音乐库适配层：核心 SQLite 读写与音频扫描委托至 <see cref="LocalMusicLibraryService" />，
///     并保留 Linux 系统 SQLite 加载器与异步线程池隔离以避免阻塞 TUI 主循环。
/// </summary>
internal sealed class TerminalLocalMusicService
{
    public const string PlaylistKindManual = LocalMusicLibraryService.PlaylistKindManual;
    public const string PlaylistKindImportedFolder = LocalMusicLibraryService.PlaylistKindImportedFolder;
    public const string PlaylistKindJellyfinLibrary = LocalMusicLibraryService.PlaylistKindJellyfinLibrary;
    public const string SourceTypeLocalFile = "LocalFile";
    public const string SourceTypeJellyfin = LocalMusicLibraryService.SourceTypeJellyfin;
    public const string EmbeddedCoverScheme = EmbeddedCoverUri.Scheme;

    private static readonly EnumerationOptions SafeFolderEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

#if KUGOU_SYSTEM_SQLITE
    static TerminalLocalMusicService()
    {
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(
            typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly,
            (name, assembly, searchPath) => name == "sqlite3"
                ? System.Runtime.InteropServices.NativeLibrary.Load("libsqlite3.so.0", assembly, searchPath)
                : IntPtr.Zero);
        SQLitePCL.Batteries_V2.Init();
    }
#endif

    public static readonly string DefaultDatabasePath = CoreStorageContext.Default.DatabasePath;

    private readonly ILocalMusicLibraryService _core;

    public TerminalLocalMusicService(ILocalMusicLibraryService core)
    {
        _core = core ?? throw new ArgumentNullException(nameof(core));
    }

    public TerminalLocalMusicService(string? databasePath = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            _core = CreateCoreService(CoreStorageContext.Default);
        }
        else
        {
            var fullPath = Path.GetFullPath(databasePath);
            var dataDir = Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory;
            var fileName = Path.GetFileName(fullPath);
            var storage = new CoreStorageContext(
                dataDir,
                Path.Combine(dataDir, "cache"),
                configureAudioCache: false,
                databaseFileName: fileName);
            _core = CreateCoreService(storage);
        }
    }

    // 同步打开共享 kugou-player.db 连接（供听歌记录等后台写入复用）；访问本静态成员会先触发上方的系统 SQLite 提供程序初始化。
    public static SqliteConnection OpenSharedConnection(string? databasePath = null)
    {
        var path = string.IsNullOrWhiteSpace(databasePath) ? DefaultDatabasePath : databasePath;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);

        var connection = new SqliteConnection($"Data Source={path};Default Timeout=5");
        try
        {
            connection.Open();
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
            pragma.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => _core.InitializeAsync(cancellationToken), cancellationToken);

    public Task<IReadOnlyList<TerminalPlaylistItem>> GetPlaylistsAsync(CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var summaries = await _core.GetPlaylistsAsync(cancellationToken).ConfigureAwait(false);
            return (IReadOnlyList<TerminalPlaylistItem>)summaries
                .Select(TerminalSongTrackMapper.FromLocalPlaylistSummary)
                .ToList();
        }, cancellationToken);

    public Task<IReadOnlyList<TerminalSongItem>> GetPlaylistTracksAsync(
        long playlistId,
        string? playlistName = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var sourceLabel = string.IsNullOrWhiteSpace(playlistName) ? "本地音乐" : $"本地 · {playlistName}";
            var tracks = await _core.GetPlaylistTracksAsync(playlistId, cancellationToken).ConfigureAwait(false);
            return (IReadOnlyList<TerminalSongItem>)tracks
                .Select(track => TerminalSongTrackMapper.FromLocalTrackItem(track, sourceLabel))
                .ToList();
        }, cancellationToken);

    public Task<IReadOnlyList<TerminalSongItem>> SearchTracksAsync(
        string keyword,
        CancellationToken cancellationToken = default)
    {
        var normalizedKeyword = keyword.Trim();
        if (normalizedKeyword.Length == 0)
            return Task.FromResult<IReadOnlyList<TerminalSongItem>>([]);

        return Task.Run(async () =>
        {
            var matches = await _core.SearchDistinctTracksAsync(normalizedKeyword, cancellationToken).ConfigureAwait(false);
            return (IReadOnlyList<TerminalSongItem>)matches
                .Take(100)
                .Select(match => TerminalSongTrackMapper.FromLocalTrackItem(match.Track, "本地搜索"))
                .ToList();
        }, cancellationToken);
    }

    public Task<TerminalPlaylistItem> CreatePlaylistAsync(string name, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var summary = await _core.CreatePlaylistAsync(name, cancellationToken).ConfigureAwait(false);
            return TerminalSongTrackMapper.FromLocalPlaylistSummary(summary);
        }, cancellationToken);

    public Task<TerminalPlaylistItem> ImportFolderAsync(string rawFolderPath, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var normalized = NormalizeInputPath(rawFolderPath);
            if (string.IsNullOrWhiteSpace(normalized) || !Directory.Exists(normalized))
                throw new DirectoryNotFoundException($"文件夹不存在：{rawFolderPath}");

            var summary = await _core.ImportFolderAsync(Path.GetFullPath(normalized), cancellationToken).ConfigureAwait(false);
            return TerminalSongTrackMapper.FromLocalPlaylistSummary(summary);
        }, cancellationToken);

    public Task<(TerminalPlaylistItem Playlist, int AddedCount)> ImportPathAsync(
        string rawPath,
        long? targetPlaylistId = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ImportPathCoreAsync(rawPath, targetPlaylistId, cancellationToken), cancellationToken);

    public Task<int> AddFilesToPlaylistAsync(
        long playlistId,
        IEnumerable<string> filePaths,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => AddFilesToPlaylistCoreAsync(playlistId, filePaths.ToList(), cancellationToken), cancellationToken);

    public Task<IReadOnlyList<TerminalPlaylistItem>> RefreshImportedFoldersAsync(CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var refreshed = await _core.RefreshImportedLibrariesAsync(cancellationToken).ConfigureAwait(false);
            return (IReadOnlyList<TerminalPlaylistItem>)refreshed
                .Select(TerminalSongTrackMapper.FromLocalPlaylistSummary)
                .ToList();
        }, cancellationToken);

    public Task DeletePlaylistAsync(long playlistId, CancellationToken cancellationToken = default) =>
        Task.Run(() => _core.DeletePlaylistAsync(playlistId, cancellationToken), cancellationToken);

    public Task RemoveTrackFromPlaylistAsync(long playlistId, long trackId, CancellationToken cancellationToken = default) =>
        Task.Run(() => _core.RemoveTrackFromPlaylistAsync(playlistId, trackId, cancellationToken), cancellationToken);

    // 规范化用户输入的路径：去除首尾空白与引号，并展开 ~ 主目录。
    public static string NormalizeInputPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return "";

        var path = rawPath.Trim();
        if ((path.StartsWith('"') && path.EndsWith('"') && path.Length >= 2) ||
            (path.StartsWith('\'') && path.EndsWith('\'') && path.Length >= 2))
        {
            path = path[1..^1].Trim();
        }

        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, path[2..]);
        }

        return path;
    }

    public static string BuildEmbeddedCoverSource(string audioFilePath) =>
        EmbeddedCoverUri.Build(audioFilePath);

    public static bool TryParseEmbeddedCoverSource(string? source, out string audioFilePath)
    {
        if (EmbeddedCoverUri.TryGetFilePath(source, out var parsed) && !string.IsNullOrWhiteSpace(parsed))
        {
            audioFilePath = parsed;
            return true;
        }

        audioFilePath = "";
        return false;
    }

    public static bool IsSupportedAudioFile(string? filePath) =>
        !string.IsNullOrWhiteSpace(filePath) &&
        LocalMusicLibraryService.IsSupportedAudioFile(filePath, null) &&
        File.Exists(filePath);

    private async Task<(TerminalPlaylistItem Playlist, int AddedCount)> ImportPathCoreAsync(
        string rawPath,
        long? targetPlaylistId,
        CancellationToken cancellationToken)
    {
        await _core.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var normalized = NormalizeInputPath(rawPath);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new ArgumentException("请输入有效的文件夹或音频文件路径。");

        if (Directory.Exists(normalized))
        {
            if (targetPlaylistId is null or <= 0)
            {
                var summary = await _core.ImportFolderAsync(Path.GetFullPath(normalized), cancellationToken).ConfigureAwait(false);
                var playlist = TerminalSongTrackMapper.FromLocalPlaylistSummary(summary);
                return (playlist, playlist.Count);
            }

            var folderFiles = Directory.EnumerateFiles(Path.GetFullPath(normalized), "*", SafeFolderEnumerationOptions)
                .Where(static file => LocalMusicLibraryService.IsSupportedAudioFile(file, null))
                .ToList();
            var added = await AddFilesToPlaylistCoreAsync(targetPlaylistId.Value, folderFiles, cancellationToken).ConfigureAwait(false);
            var targetSummary = await GetPlaylistSummaryOrThrowAsync(targetPlaylistId.Value, cancellationToken).ConfigureAwait(false);
            return (targetSummary, added);
        }

        if (File.Exists(normalized))
        {
            var fullFile = Path.GetFullPath(normalized);
            if (!IsSupportedAudioFile(fullFile))
                throw new InvalidOperationException($"不支持的音频格式：{Path.GetExtension(fullFile)}");

            long playlistId;
            if (targetPlaylistId is > 0)
            {
                playlistId = targetPlaylistId.Value;
            }
            else
            {
                var playlists = await _core.GetPlaylistsAsync(cancellationToken).ConfigureAwait(false);
                var defaultManual = playlists.FirstOrDefault(p =>
                    string.Equals(p.Kind, PlaylistKindManual, StringComparison.Ordinal) &&
                    string.Equals(p.Name, "本地导入单曲", StringComparison.OrdinalIgnoreCase));
                playlistId = defaultManual?.Id ?? (await _core.CreatePlaylistAsync("本地导入单曲", cancellationToken).ConfigureAwait(false)).Id;
            }

            var added = await AddFilesToPlaylistCoreAsync(playlistId, [fullFile], cancellationToken).ConfigureAwait(false);
            var summary = await GetPlaylistSummaryOrThrowAsync(playlistId, cancellationToken).ConfigureAwait(false);
            return (summary, added);
        }

        throw new FileNotFoundException($"路径不存在：{normalized}");
    }

    private async Task<int> AddFilesToPlaylistCoreAsync(
        long playlistId,
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken)
    {
        await _core.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var files = filePaths
            .Select(NormalizeInputPath)
            .Where(IsSupportedAudioFile)
            .Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0)
            return 0;

        var before = (await _core.GetPlaylistTracksAsync(playlistId, cancellationToken).ConfigureAwait(false)).Count;
        await _core.AddFilesToPlaylistAsync(playlistId, files, cancellationToken).ConfigureAwait(false);
        var after = (await _core.GetPlaylistTracksAsync(playlistId, cancellationToken).ConfigureAwait(false)).Count;
        return Math.Max(0, after - before);
    }

    private async Task<TerminalPlaylistItem> GetPlaylistSummaryOrThrowAsync(long playlistId, CancellationToken cancellationToken)
    {
        var playlists = await _core.GetPlaylistsAsync(cancellationToken).ConfigureAwait(false);
        var match = playlists.FirstOrDefault(p => p.Id == playlistId)
                    ?? throw new InvalidOperationException($"找不到本地歌单：{playlistId}");
        return TerminalSongTrackMapper.FromLocalPlaylistSummary(match);
    }

    private static LocalMusicLibraryService CreateCoreService(CoreStorageContext storage) =>
        new(
            new JellyfinClient(FallbackHttpClientFactory.Instance, NullCorePreferences.Instance),
            new FileSystemMusicScanner(),
            storage: storage,
            preferences: NullCorePreferences.Instance);

    private sealed class FallbackHttpClientFactory : IHttpClientFactory
    {
        public static readonly FallbackHttpClientFactory Instance = new();
        private static readonly HttpClient SharedClient = new();

        public HttpClient CreateClient(string name) => SharedClient;
    }
}
