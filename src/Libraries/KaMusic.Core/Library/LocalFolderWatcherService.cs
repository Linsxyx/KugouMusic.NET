using KaMusic.Core.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.Library;

/// <summary>
///     可选的桌面端本地目录实时监听服务（默认关闭）。
///     使用 1000ms 防抖合并写盘抖动，触发单源增量扫描；在 Linux 触发 inotify 上限时优雅降级而不抛出异常。
/// </summary>
public sealed class LocalFolderWatcherService(
    ILocalMusicLibraryService libraryService,
    ILogger<LocalFolderWatcherService>? logger = null) : IDisposable
{
    private const int DebounceMilliseconds = 1000;

    private readonly ILocalMusicLibraryService _libraryService = libraryService;
    private readonly ILogger<LocalFolderWatcherService> _logger = logger ?? NullLogger<LocalFolderWatcherService>.Instance;
    private readonly object _gate = new();
    private readonly Dictionary<long, FileSystemWatcher> _watchers = new();
    private readonly Dictionary<long, CancellationTokenSource> _pendingDebounces = new();
    private bool _enabled;
    private bool _disposed;

    public bool IsEnabled
    {
        get
        {
            lock (_gate)
                return _enabled;
        }
    }

    public event EventHandler<long>? SourceRefreshed;

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _enabled = enabled;
            if (!enabled)
            {
                StopAllWatchersLocked();
                return;
            }
        }

        await SyncWatchedSourcesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SyncWatchedSourcesAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_disposed || !_enabled)
                return;
        }

        IReadOnlyList<LocalLibrarySourceSummary> sources;
        try
        {
            sources = await _libraryService.GetSourcesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取本地目录源以同步监听失败。");
            return;
        }

        var localSources = sources
            .Where(s => s.IsEnabled &&
                        string.Equals(s.Kind, LocalMusicLibraryService.SourceKindLocalFolder, StringComparison.Ordinal) &&
                        !LocalMediaAccess.IsContentUri(s.RootRef) &&
                        Directory.Exists(s.RootRef))
            .ToDictionary(s => s.Id);

        lock (_gate)
        {
            if (_disposed || !_enabled)
                return;

            // 移除已失效/已删除的监听
            foreach (var existingId in _watchers.Keys.ToList())
            {
                if (!localSources.ContainsKey(existingId))
                    RemoveWatcherLocked(existingId);
            }

            // 为新增源挂接监听
            foreach (var (sourceId, source) in localSources)
            {
                if (_watchers.ContainsKey(sourceId))
                    continue;

                TryAttachWatcherLocked(sourceId, source.RootRef);
            }
        }
    }

    private void TryAttachWatcherLocked(long sourceId, string rootPath)
    {
        try
        {
            var watcher = new FileSystemWatcher(rootPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };

            watcher.Created += (_, e) => OnFileSystemChanged(sourceId, e.FullPath);
            watcher.Deleted += (_, e) => OnFileSystemChanged(sourceId, e.FullPath);
            watcher.Changed += (_, e) => OnFileSystemChanged(sourceId, e.FullPath);
            watcher.Renamed += (_, e) => OnFileSystemChanged(sourceId, e.FullPath);
            watcher.Error += (_, e) =>
            {
                var ex = e.GetException();
                _logger.LogWarning(ex, "目录监听异常，自动降级为手动刷新。 sourceId={SourceId} path={Path}", sourceId, rootPath);
                lock (_gate)
                    RemoveWatcherLocked(sourceId);
            };

            watcher.EnableRaisingEvents = true;
            _watchers[sourceId] = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Linux inotify user_instances/watches 耗尽时会抛出 IOException；优雅降级绝不崩溃。
            _logger.LogWarning(ex, "无法开启目录实时监听（可能是系统 inotify 上限或权限不足），将保持手动/启动扫描。 path={Path}", rootPath);
        }
    }

    private void OnFileSystemChanged(long sourceId, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) &&
            !Directory.Exists(path) &&
            !LocalMusicLibraryService.IsSupportedAudioFile(path, null) &&
            !IsPotentialCoverFile(path))
        {
            // 忽略明显无关的非音频/非封面文件改动（但无法判断已删除目录时仍放行防抖）
            var ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext))
                return;
        }

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed || !_enabled)
                return;

            if (_pendingDebounces.TryGetValue(sourceId, out var existing))
            {
                existing.Cancel();
                existing.Dispose();
            }

            cts = new CancellationTokenSource();
            _pendingDebounces[sourceId] = cts;
        }

        _ = TriggerDebouncedRefreshAsync(sourceId, cts);
    }

    private async Task TriggerDebouncedRefreshAsync(long sourceId, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(DebounceMilliseconds, cts.Token).ConfigureAwait(false);
            await _libraryService.RefreshSourceAsync(sourceId, cancellationToken: cts.Token).ConfigureAwait(false);
            SourceRefreshed?.Invoke(this, sourceId);
        }
        catch (OperationCanceledException)
        {
            // 被后续事件防抖合并或服务停止
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "目录变更触发增量扫描失败。 sourceId={SourceId}", sourceId);
        }
        finally
        {
            lock (_gate)
            {
                if (_pendingDebounces.TryGetValue(sourceId, out var current) && ReferenceEquals(current, cts))
                    _pendingDebounces.Remove(sourceId);
            }

            cts.Dispose();
        }
    }

    private static bool IsPotentialCoverFile(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
    }

    private void RemoveWatcherLocked(long sourceId)
    {
        if (_watchers.Remove(sourceId, out var watcher))
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // Best-effort cleanup
            }
        }

        if (_pendingDebounces.Remove(sourceId, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    private void StopAllWatchersLocked()
    {
        foreach (var id in _watchers.Keys.ToList())
            RemoveWatcherLocked(id);

        foreach (var cts in _pendingDebounces.Values)
        {
            cts.Cancel();
            cts.Dispose();
        }

        _pendingDebounces.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _enabled = false;
            StopAllWatchersLocked();
        }
    }
}
