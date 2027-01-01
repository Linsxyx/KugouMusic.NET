using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AsyncImageLoader.Loaders;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using KaMusic.Core.Contracts;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Models;
using SkiaSharp;
using KaMusic.Core.Playback;

namespace KugouAvaloniaPlayer.Services;

public sealed class BoundedDiskCachedWebImageLoader(
    string cacheFolder,
    TimeSpan diskCacheLifetime,
    HttpClient? httpClient = null,
    int maxMemoryEntries = BoundedDiskCachedWebImageLoader.DefaultMaxMemoryEntries,
    long maxMemoryBytes = BoundedDiskCachedWebImageLoader.DefaultMaxMemoryBytes,
    long maxDiskBytes = BoundedDiskCachedWebImageLoader.DefaultMaxDiskBytes,
    int maxDecodedCoverEntries = BoundedDiskCachedWebImageLoader.DefaultDecodedCoverMaxEntries,
    long maxDecodedCoverBytes = BoundedDiskCachedWebImageLoader.DefaultDecodedCoverCacheBytes,
    Func<bool>? canDownload = null)
    : BaseWebImageLoader(httpClient ?? new HttpClient(), disposeHttpClient: httpClient == null)
{
    public static string DefaultCacheDirectory => Path.Combine(AppStoragePaths.CacheDirectory, "image-cache");

    private const int DefaultMaxMemoryEntries = 200;
    private const long DefaultMaxMemoryBytes = 32L * 1024 * 1024;
    private const long DefaultDecodedBitmapCacheBytes = 32L * 1024 * 1024;
    private const int DefaultDecodedCoverMaxEntries = 128;
    private const long DefaultDecodedCoverCacheBytes = 32L * 1024 * 1024;
    private const int MaxPortraitDecodeWidth = 1920;
    private const long DefaultMaxDiskBytes = 256L * 1024 * 1024;
    private const int EmbeddedCoverDecodeWidth = 128;
    private const int DefaultThumbnailDecodeWidth = 192;
    private const int PlaybackCoverDecodeWidth = 1080;
    private const string ThumbnailDecodePrefix = "kg-thumb:";
    private const int DiskMaintenanceWriteThreshold = 64;
    private const long DiskMaintenanceByteThreshold = 16L * 1024 * 1024;
    private static readonly TimeSpan DiskMaintenanceMinInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DiskMaintenanceMaxInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DiskCacheTouchInterval = TimeSpan.FromHours(1);

    private readonly int _maxMemoryEntries = Math.Max(1, maxMemoryEntries);
    private readonly long _maxMemoryBytes = Math.Max(1, maxMemoryBytes);
    private readonly long _maxDiskBytes = Math.Max(1, maxDiskBytes);
    private readonly int _maxDecodedCoverEntries = Math.Max(1, maxDecodedCoverEntries);
    private readonly long _maxDecodedCoverBytes = Math.Max(1, maxDecodedCoverBytes);
    private readonly Lock _sync = new();
    private readonly Dictionary<string, CacheEntry> _memoryCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WeakReference<Bitmap>> _embeddedBitmapCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<Bitmap?>> _pendingEmbeddedLoads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<byte[]?>> _pendingLoads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DecodedBitmapEntry> _decodedBitmaps = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _decodedBitmapLru = new();
    private readonly Dictionary<string, CoverBitmapEntry> _coverBitmaps = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _coverBitmapLru = new();
    private readonly Dictionary<string, Task<Bitmap?>> _pendingCoverDecodes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _decodeGate = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
    private readonly LinkedList<string> _leastRecentlyUsed = new();
    private readonly CancellationTokenSource _diskMaintenanceCancellation = new();

    private bool _disposed;
    private long _memoryBytes;
    private long _decodedBitmapBytes;
    private long _coverBitmapBytes;
    private int _diskWritesSinceMaintenance;
    private long _diskBytesWrittenSinceMaintenance;
    private long _lastDiskMaintenanceTick;
    private int _diskMaintenanceHasRun;
    private int _diskMaintenanceRunning;
    private int _diskMaintenanceStopped;


    public override async Task<Bitmap?> ProvideImageAsync(string url)
    {
        return await ProvideImageAsync(url, (IStorageProvider?)null).ConfigureAwait(false);
    }

    public override async Task<Bitmap?> ProvideImageAsync(string url, IStorageProvider? storageProvider = null)
    {
        url = CoverAssets.NormalizeLegacyUri(url);
        if (TryUnwrapThumbnailSource(url, out var innerUrl, out var decodeWidth))
            return await ProvideImageWithDecodeWidthAsync(CoverAssets.NormalizeLegacyUri(innerUrl), decodeWidth, BitmapInterpolationMode.MediumQuality)
                .ConfigureAwait(false);

        return await ProvideImageWithDecodeWidthAsync(url, null, BitmapInterpolationMode.HighQuality)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     获取远程图片，并可在解码阶段限制宽度，用于控制大图的解码内存；
    ///     decodePixelWidth 非正时保持原始尺寸。
    ///     返回的 Bitmap 可能来自共享解码缓存，调用方不得手动 Dispose。
    /// </summary>
    public async Task<Bitmap?> ProvideImageAsync(string url, int? decodePixelWidth)
    {
        return await ProvideImageWithDecodeWidthAsync(url, decodePixelWidth, BitmapInterpolationMode.HighQuality)
            .ConfigureAwait(false);
    }

    /// <summary>Returns a shared cached portrait bitmap. Callers must release it with ReleasePortraitBitmap.</summary>
    public async Task<Bitmap?> ProvidePortraitImageAsync(string url, int decodePixelWidth)
    {
        decodePixelWidth = Math.Clamp(decodePixelWidth, 1, MaxPortraitDecodeWidth);
        var key = $"{url}\n{decodePixelWidth}";
        lock (_sync)
        {
            if (_decodedBitmaps.TryGetValue(key, out var cached))
            {
                _decodedBitmapLru.Remove(cached.Node);
                _decodedBitmapLru.AddFirst(cached.Node);
                cached.RefCount++;
                return cached.Bitmap;
            }
        }

        var bytes = await GetExternalImageBytesAsync(url).ConfigureAwait(false);
        if (bytes is not { Length: > 0 }) return null;
        // GetExternalImageBytesAsync may return synchronously when the encoded bytes
        // are already cached. Keep high quality decoding off the UI thread in both
        // the cache-hit and network paths.
        var decoded = await Task.Run(() =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return Bitmap.DecodeToWidth(stream, decodePixelWidth, BitmapInterpolationMode.HighQuality);
        }).ConfigureAwait(false);

        List<Bitmap>? bitmapsToDispose = null;
        Bitmap? result;
        lock (_sync)
        {
            if (_disposed)
            {
                result = null;
                bitmapsToDispose = [decoded];
            }
            else if (_decodedBitmaps.TryGetValue(key, out var raced))
            {
                raced.RefCount++;
                _decodedBitmapLru.Remove(raced.Node);
                _decodedBitmapLru.AddFirst(raced.Node);
                result = raced.Bitmap;
                bitmapsToDispose = [decoded];
            }
            else
            {
                var size = (long)decoded.PixelSize.Width * decoded.PixelSize.Height * 4;
                var node = new LinkedListNode<string>(key);
                var entry = new DecodedBitmapEntry(decoded, size, node) { RefCount = 1 };
                _decodedBitmaps[key] = entry;
                _decodedBitmapLru.AddFirst(node);
                _decodedBitmapBytes += size;
                bitmapsToDispose = TrimDecodedBitmapCache();
                result = decoded;
            }
        }

        DisposeBitmapsInBackground(bitmapsToDispose);
        return result;
    }

    public void ReleasePortraitBitmap(Bitmap bitmap)
    {
        List<Bitmap>? bitmapsToDispose = null;
        lock (_sync)
        {
            foreach (var entry in _decodedBitmaps.Values)
            {
                if (ReferenceEquals(entry.Bitmap, bitmap))
                {
                    entry.RefCount = Math.Max(0, entry.RefCount - 1);
                    bitmapsToDispose = TrimDecodedBitmapCache();
                    break;
                }
            }
        }

        DisposeBitmapsInBackground(bitmapsToDispose);
    }

    public long MemoryCacheBytes
    {
        get { lock (_sync) return _memoryBytes; }
    }

    public long DecodedCoverCacheBytes
    {
        get { lock (_sync) return _coverBitmapBytes; }
    }

    public long DecodedBitmapCacheBytes
    {
        get { lock (_sync) return _decodedBitmapBytes; }
    }

    /// <summary>
    /// Trims in-memory image caches according to OS lifecycle/memory pressure without disposing
    /// shared cover bitmaps that may still be referenced by live Image controls.
    /// </summary>
    public void TrimMemory(MemoryTrimSeverity severity)
    {
        List<Bitmap>? bitmapsToDispose = null;
        lock (_sync)
        {
            if (_disposed)
                return;

            // Encoded image bytes are backed by disk cache and can always be dropped safely.
            _memoryCache.Clear();
            _leastRecentlyUsed.Clear();
            _memoryBytes = 0;

            // Release all portrait bitmaps with zero active references.
            bitmapsToDispose = TrimDecodedBitmapCache(targetBytes: 0);

            // Drop strong cover-cache references: keep a modest warm subset on UiHidden,
            // and drop the entire index under Moderate/Critical pressure. Live Image controls
            // keep their own Bitmap references, so never synchronously Dispose here.
            if (severity >= MemoryTrimSeverity.Moderate)
            {
                _coverBitmaps.Clear();
                _coverBitmapLru.Clear();
                _coverBitmapBytes = 0;
            }
            else
            {
                var retainedEntries = Math.Max(1, _maxDecodedCoverEntries / 4);
                var retainedBytes = Math.Max(1, _maxDecodedCoverBytes / 4);
                TrimCoverBitmapCache(retainedEntries, retainedBytes);
            }

            if (_embeddedBitmapCache.Count > 0)
            {
                List<string>? deadKeys = null;
                foreach (var (key, weakRef) in _embeddedBitmapCache)
                {
                    if (!weakRef.TryGetTarget(out _))
                        (deadKeys ??= []).Add(key);
                }

                if (deadKeys is not null)
                {
                    foreach (var key in deadKeys)
                        _embeddedBitmapCache.Remove(key);
                }
            }
        }

        DisposeBitmapsInBackground(bitmapsToDispose);
    }

    private List<Bitmap>? TrimDecodedBitmapCache(long targetBytes = DefaultDecodedBitmapCacheBytes)
    {
        List<Bitmap>? bitmapsToDispose = null;
        var node = _decodedBitmapLru.Last;
        while (_decodedBitmapBytes > targetBytes && node != null)
        {
            var previous = node.Previous;
            var entry = _decodedBitmaps[node.Value];
            if (entry.RefCount == 0)
            {
                _decodedBitmaps.Remove(node.Value);
                _decodedBitmapLru.Remove(node);
                _decodedBitmapBytes -= entry.Size;
                (bitmapsToDispose ??= []).Add(entry.Bitmap);
            }
            node = previous;
        }

        return bitmapsToDispose;
    }

    private static void DisposeBitmapsInBackground(List<Bitmap>? bitmaps)
    {
        if (bitmaps is not { Count: > 0 }) return;

        _ = Task.Run(() =>
        {
            foreach (var bitmap in bitmaps)
            {
                try { bitmap.Dispose(); }
                catch { /* Bitmap disposal is best effort during cache eviction. */ }
            }
        });
    }

    private async Task<Bitmap?> ProvideImageWithDecodeWidthAsync(
        string url,
        int? decodePixelWidth,
        BitmapInterpolationMode interpolationMode)
    {
        if (LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(url, out var embeddedTrackPath))
            return await GetEmbeddedCoverBitmapAsync(url, embeddedTrackPath!).ConfigureAwait(false);

        if (TryNormalizeRemoteUrl(url) is not { } remoteUrl)
            return await base.ProvideImageAsync(url, storageProvider: null).ConfigureAwait(false);

        var coverKey = BuildCoverCacheKey(remoteUrl, decodePixelWidth, interpolationMode);
        if (TryGetCoverBitmapFromCache(coverKey, out var cachedCover))
            return cachedCover;

        var decodeTask = GetOrCreateCoverDecodeTask(coverKey, remoteUrl, decodePixelWidth, interpolationMode);
        try
        {
            return await decodeTask.ConfigureAwait(false);
        }
        finally
        {
            RemovePendingCoverDecode(coverKey, decodeTask);
        }
    }

    private static string BuildCoverCacheKey(string remoteUrl, int? decodePixelWidth, BitmapInterpolationMode interpolationMode) =>
        $"{remoteUrl}\n{(decodePixelWidth is > 0 ? decodePixelWidth.Value : 0)}\n{(int)interpolationMode}";

    private bool TryGetCoverBitmapFromCache(string key, out Bitmap? bitmap)
    {
        lock (_sync)
        {
            if (_coverBitmaps.TryGetValue(key, out var entry))
            {
                _coverBitmapLru.Remove(entry.Node);
                _coverBitmapLru.AddFirst(entry.Node);
                bitmap = entry.Bitmap;
                return true;
            }
        }

        bitmap = null;
        return false;
    }

    private Task<Bitmap?> GetOrCreateCoverDecodeTask(
        string key,
        string remoteUrl,
        int? decodePixelWidth,
        BitmapInterpolationMode interpolationMode)
    {
        lock (_sync)
        {
            if (_coverBitmaps.TryGetValue(key, out var existing))
            {
                _coverBitmapLru.Remove(existing.Node);
                _coverBitmapLru.AddFirst(existing.Node);
                return Task.FromResult<Bitmap?>(existing.Bitmap);
            }

            if (_pendingCoverDecodes.TryGetValue(key, out var pending))
                return pending;

            var task = LoadAndCacheCoverBitmapAsync(key, remoteUrl, decodePixelWidth, interpolationMode);
            _pendingCoverDecodes[key] = task;
            return task;
        }
    }

    private async Task<Bitmap?> LoadAndCacheCoverBitmapAsync(
        string key,
        string remoteUrl,
        int? decodePixelWidth,
        BitmapInterpolationMode interpolationMode)
    {
        var bytes = await GetExternalImageBytesAsync(remoteUrl).ConfigureAwait(false);
        if (bytes is not { Length: > 0 } || Volatile.Read(ref _disposed))
            return null;

        // Keep bitmap decoding off the UI thread and cap concurrent decodes during fast scroll.
        Bitmap? decoded;
        await _decodeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed))
                return null;
            if (TryGetCoverBitmapFromCache(key, out var racedCached))
                return racedCached;

            decoded = await Task.Run(() => DecodeBitmap(bytes, decodePixelWidth, interpolationMode)).ConfigureAwait(false);
        }
        finally
        {
            _decodeGate.Release();
        }

        if (decoded is null)
            return null;

        // Share decoded cover bitmaps across recycled list containers and duplicate views.
        // Never synchronously dispose evicted entries here: live Image controls may still
        // reference them without a release callback; let GC/finalizer collect unreferenced bitmaps.
        Bitmap? result;
        Bitmap? unsharedToDispose = null;
        lock (_sync)
        {
            if (_disposed)
            {
                result = null;
                unsharedToDispose = decoded;
            }
            else if (_coverBitmaps.TryGetValue(key, out var existing))
            {
                _coverBitmapLru.Remove(existing.Node);
                _coverBitmapLru.AddFirst(existing.Node);
                result = existing.Bitmap;
                unsharedToDispose = decoded;
            }
            else
            {
                var size = (long)decoded.PixelSize.Width * decoded.PixelSize.Height * 4;
                if (size <= _maxDecodedCoverBytes)
                {
                    var node = new LinkedListNode<string>(key);
                    _coverBitmaps[key] = new CoverBitmapEntry(decoded, size, node);
                    _coverBitmapLru.AddFirst(node);
                    _coverBitmapBytes += size;
                    TrimCoverBitmapCache(_maxDecodedCoverEntries, _maxDecodedCoverBytes);
                }

                result = decoded;
            }
        }

        if (unsharedToDispose is not null)
            DisposeBitmapsInBackground([unsharedToDispose]);

        return result;
    }

    private void TrimCoverBitmapCache(int maxEntries, long maxBytes)
    {
        while (_coverBitmaps.Count > maxEntries || _coverBitmapBytes > maxBytes)
        {
            var node = _coverBitmapLru.Last;
            if (node is null)
                return;

            if (_coverBitmaps.Remove(node.Value, out var removed))
                _coverBitmapBytes -= removed.Size;

            _coverBitmapLru.RemoveLast();
        }
    }

    private void RemovePendingCoverDecode(string key, Task<Bitmap?> decodeTask)
    {
        lock (_sync)
        {
            if (_pendingCoverDecodes.TryGetValue(key, out var current) && ReferenceEquals(current, decodeTask))
                _pendingCoverDecodes.Remove(key);
        }
    }

    private static Bitmap DecodeBitmap(byte[] bytes, int? decodePixelWidth, BitmapInterpolationMode interpolationMode)
    {
        if (decodePixelWidth is > 0)
        {
            var targetWidth = decodePixelWidth.Value;
            using var headerStream = new MemoryStream(bytes, writable: false);
            using var codec = SKCodec.Create(headerStream);
            if (codec is not null && codec.Info.Width > targetWidth)
            {
                using var decodeStream = new MemoryStream(bytes, writable: false);
                return Bitmap.DecodeToWidth(decodeStream, targetWidth, interpolationMode);
            }
        }

        using var stream = new MemoryStream(bytes, writable: false);
        return new Bitmap(stream);
    }

    private async Task<Bitmap?> GetEmbeddedCoverBitmapAsync(string sourceKey, string trackPath)
    {
        if (TryGetEmbeddedBitmapFromMemory(sourceKey, out var cachedBitmap))
            return cachedBitmap;

        var loadTask = GetOrCreateEmbeddedLoadTask(sourceKey, trackPath);
        try
        {
            return await loadTask.ConfigureAwait(false);
        }
        finally
        {
            RemovePendingEmbeddedLoad(sourceKey, loadTask);
        }
    }

    private bool TryGetEmbeddedBitmapFromMemory(string sourceKey, out Bitmap? bitmap)
    {
        lock (_sync)
        {
            if (_embeddedBitmapCache.TryGetValue(sourceKey, out var weakReference) &&
                weakReference.TryGetTarget(out bitmap))
            {
                return true;
            }

            bitmap = null;
            return false;
        }
    }

    private Task<Bitmap?> GetOrCreateEmbeddedLoadTask(string sourceKey, string trackPath)
    {
        lock (_sync)
        {
            if (_pendingEmbeddedLoads.TryGetValue(sourceKey, out var existingTask))
                return existingTask;

            var loadTask = LoadEmbeddedCoverBitmapAsync(sourceKey, trackPath);
            _pendingEmbeddedLoads[sourceKey] = loadTask;
            return loadTask;
        }
    }

    private async Task<Bitmap?> LoadEmbeddedCoverBitmapAsync(string sourceKey, string trackPath)
    {
        if (TryGetEmbeddedBitmapFromMemory(sourceKey, out var cachedBitmap))
            return cachedBitmap;

        var bitmap = await Task.Run(() =>
        {
            try
            {
                var picture = LocalMediaAccess.ReadEmbeddedCover(trackPath);
                if (picture == null)
                    return null;

                using var stream = new MemoryStream(picture, writable: false);
                return sourceKey.EndsWith(LocalImageSourceHelper.PlaybackVariant, StringComparison.Ordinal)
                    ? Bitmap.DecodeToWidth(stream, PlaybackCoverDecodeWidth, BitmapInterpolationMode.HighQuality)
                    : Bitmap.DecodeToWidth(stream, EmbeddedCoverDecodeWidth, BitmapInterpolationMode.LowQuality);
            }
            catch
            {
                return null;
            }
        }).ConfigureAwait(false);

        if (bitmap == null)
            return null;

        lock (_sync)
        {
            _embeddedBitmapCache[sourceKey] = new WeakReference<Bitmap>(bitmap);
        }

        return bitmap;
    }

    /// <summary>
    /// Returns shared encoded bytes for a normalized HTTP(S) URL. Treat the result as read-only.
    /// Native artwork and the UI share memory, disk and in-flight requests. Only the first
    /// caller's client is used on a cache miss.
    /// </summary>
    public async Task<byte[]?> GetExternalImageBytesAsync(string url, HttpClient? downloadClient = null)
    {
        if (TryGetFromMemory(url, out var cachedBytes))
            return cachedBytes;

        var loadTask = GetOrCreateLoadTask(url, downloadClient);

        try
        {
            return await loadTask.ConfigureAwait(false);
        }
        finally
        {
            RemovePendingLoad(url, loadTask);
        }
    }

    private Task<byte[]?> GetOrCreateLoadTask(string url, HttpClient? downloadClient)
    {
        lock (_sync)
        {
            if (_pendingLoads.TryGetValue(url, out var existingTask))
                return existingTask;

            var loadTask = LoadAndCacheExternalBytesAsync(url, downloadClient);
            _pendingLoads[url] = loadTask;
            return loadTask;
        }
    }

    private async Task<byte[]?> LoadAndCacheExternalBytesAsync(string url, HttpClient? downloadClient)
    {
        if (TryGetFromMemory(url, out var cachedBytes))
            return cachedBytes;

        var maxBytes = downloadClient?.MaxResponseContentBufferSize ?? int.MaxValue;
        var diskBytes = await TryReadDiskCacheAsync(url, maxBytes).ConfigureAwait(false);
        if (diskBytes is { Length: > 0 })
        {
            AddToMemoryCache(url, diskBytes);
            return diskBytes;
        }

        if (canDownload?.Invoke() == false)
            return null;

        async Task<byte[]?> DownloadAsync(string source) => downloadClient == null
            ? await LoadDataFromExternalAsync(source).ConfigureAwait(false)
            : await downloadClient.GetByteArrayAsync(source).ConfigureAwait(false);

        var fallback = ResizeKugouCover(url, fallback: true);
        byte[]? downloadedBytes;
        try
        {
            downloadedBytes = await DownloadAsync(url).ConfigureAwait(false);
        }
        catch (HttpRequestException) when (fallback != null)
        {
            downloadedBytes = null;
        }

        // Cache successful fallback bytes under the requested key to avoid repeated 1080 misses.
        if (downloadedBytes is not { Length: > 0 } && fallback != null)
            downloadedBytes = await DownloadAsync(fallback).ConfigureAwait(false);
        if (downloadedBytes is not { Length: > 0 })
            return null;

        await TryWriteDiskCacheAsync(url, downloadedBytes).ConfigureAwait(false);
        AddToMemoryCache(url, downloadedBytes);
        return downloadedBytes;
    }

    private bool TryGetFromMemory(string url, out byte[]? bytes)
    {
        lock (_sync)
        {
            if (!_memoryCache.TryGetValue(url, out var entry))
            {
                bytes = null;
                return false;
            }

            _leastRecentlyUsed.Remove(entry.Node);
            _leastRecentlyUsed.AddFirst(entry.Node);
            bytes = entry.Bytes;
            return true;
        }
    }

    private void AddToMemoryCache(string url, byte[] bytes)
    {
        if (bytes.LongLength > _maxMemoryBytes)
            return;

        lock (_sync)
        {
            if (_disposed)
                return;

            if (_memoryCache.TryGetValue(url, out var existing))
            {
                _memoryBytes -= existing.Size;
                _leastRecentlyUsed.Remove(existing.Node);
            }

            var node = new LinkedListNode<string>(url);
            _leastRecentlyUsed.AddFirst(node);
            _memoryCache[url] = new CacheEntry(bytes, bytes.LongLength, node);
            _memoryBytes += bytes.LongLength;

            TrimMemoryCache();
        }
    }

    private void TrimMemoryCache()
    {
        while (_memoryCache.Count > _maxMemoryEntries || _memoryBytes > _maxMemoryBytes)
        {
            var node = _leastRecentlyUsed.Last;
            if (node is null)
                return;

            if (_memoryCache.Remove(node.Value, out var removed))
                _memoryBytes -= removed.Size;

            _leastRecentlyUsed.RemoveLast();
        }
    }

    private async Task<byte[]?> TryReadDiskCacheAsync(string url, long maxBytes)
    {
        try
        {
            var cachePath = GetCachePath(url);
            var fileInfo = new FileInfo(cachePath);
            if (!fileInfo.Exists || fileInfo.Length > maxBytes)
                return null;

            if (DateTimeOffset.UtcNow - fileInfo.LastWriteTimeUtc > diskCacheLifetime)
            {
                TryDelete(fileInfo.FullName);
                return null;
            }

            TouchCacheFile(fileInfo);
            return await File.ReadAllBytesAsync(fileInfo.FullName).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task TryWriteDiskCacheAsync(string url, byte[] bytes)
    {
        try
        {
            if (bytes.LongLength > _maxDiskBytes)
                return;

            Directory.CreateDirectory(cacheFolder);
            await File.WriteAllBytesAsync(GetCachePath(url), bytes).ConfigureAwait(false);
            RecordDiskCacheWrite(bytes.LongLength);
        }
        catch
        {
            // Disk cache is an optimization; image display should not depend on it.
        }
    }

    private string GetCachePath(string url)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Path.Combine(cacheFolder, Convert.ToHexString(hash).ToLowerInvariant());
    }

    private void RemovePendingLoad(string url, Task<byte[]?> loadTask)
    {
        lock (_sync)
        {
            if (_pendingLoads.TryGetValue(url, out var currentTask) && ReferenceEquals(currentTask, loadTask))
                _pendingLoads.Remove(url);
        }
    }

    private void RemovePendingEmbeddedLoad(string sourceKey, Task<Bitmap?> loadTask)
    {
        lock (_sync)
        {
            if (_pendingEmbeddedLoads.TryGetValue(sourceKey, out var currentTask) && ReferenceEquals(currentTask, loadTask))
                _pendingEmbeddedLoads.Remove(sourceKey);
        }
    }

    public static string? ForPlaybackCover(string? source)
    {
        var playback = LocalImageSourceHelper.ForPlayback(source);
        return ResizeKugouCover(playback, fallback: false) ?? playback;
    }

    /// <summary>
    /// Attaches a local decode-width hint for remote list/card thumbnails without changing
    /// the underlying remote URL or memory/disk cache key.
    /// </summary>
    public static string? ForThumbnailCover(string? source, int decodePixelWidth = DefaultThumbnailDecodeWidth)
    {
        if (string.IsNullOrWhiteSpace(source))
            return source;

        var trimmed = source.Trim();
        if (trimmed.StartsWith(ThumbnailDecodePrefix, StringComparison.Ordinal))
            return trimmed;

        if (TryNormalizeRemoteUrl(trimmed) is null)
            return source;

        var clamped = Math.Clamp(decodePixelWidth, 32, MaxPortraitDecodeWidth);
        return $"{ThumbnailDecodePrefix}{clamped}|{trimmed}";
    }

    private static bool TryUnwrapThumbnailSource(string? source, out string innerUrl, out int decodePixelWidth)
    {
        innerUrl = string.Empty;
        decodePixelWidth = 0;
        if (string.IsNullOrEmpty(source) || !source.StartsWith(ThumbnailDecodePrefix, StringComparison.Ordinal))
            return false;

        var separator = source.IndexOf('|', ThumbnailDecodePrefix.Length);
        if (separator <= ThumbnailDecodePrefix.Length || separator + 1 >= source.Length)
            return false;

        if (!int.TryParse(source.AsSpan(ThumbnailDecodePrefix.Length, separator - ThumbnailDecodePrefix.Length),
                out var width) || width <= 0)
            return false;

        innerUrl = source[(separator + 1)..];
        decodePixelWidth = Math.Clamp(width, 32, MaxPortraitDecodeWidth);
        return true;
    }

    private static string? ResizeKugouCover(string? source, bool fallback)
    {
        const string prefix = "/stdmusic/";
        if (source == null)
            return null;

        // Change only the size segment, preserving escaped paths and signed queries verbatim.
        var index = source.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (index < 0 || source.AsSpan(0, index).IndexOfAny('?', '#') >= 0)
            return null;

        var start = index + prefix.Length;
        var slash = source.IndexOf('/', start);
        if (slash < 0)
            return null;

        var size = source.AsSpan(start, slash - start);
        var eligible = fallback
            ? size is "1080"
            : size is "100" or "150" or "240" or "400" or "480" || size.Equals("{size}", StringComparison.OrdinalIgnoreCase);
        if (!eligible || !Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            !uri.Host.EndsWith(".kugou.com", StringComparison.OrdinalIgnoreCase))
            return null;

        return string.Concat(source.AsSpan(0, start), fallback ? "400" : "1080", source.AsSpan(slash));
    }

    // The UI and native media session must use the same key for a templated KuGou cover.
    public static string? TryNormalizeRemoteUrl(string? source)
    {
        var url = source?.Trim().Replace("{size}", "400", StringComparison.OrdinalIgnoreCase);
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.AbsoluteUri
            : null;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch
        {
            // Best effort cleanup only.
            return false;
        }
    }

    private void RecordDiskCacheWrite(long byteCount)
    {
        Interlocked.Increment(ref _diskWritesSinceMaintenance);
        Interlocked.Add(ref _diskBytesWrittenSinceMaintenance, byteCount);
        TryScheduleDiskMaintenance();
    }

    private void TryScheduleDiskMaintenance()
    {
        if (Volatile.Read(ref _diskMaintenanceStopped) != 0)
            return;

        var hasRun = Volatile.Read(ref _diskMaintenanceHasRun) != 0;
        var writeCount = Volatile.Read(ref _diskWritesSinceMaintenance);
        if (hasRun && writeCount == 0)
            return;

        var now = Environment.TickCount64;
        var elapsedMilliseconds = hasRun
            ? Math.Max(0, now - Volatile.Read(ref _lastDiskMaintenanceTick))
            : long.MaxValue;
        var thresholdReached = writeCount >= DiskMaintenanceWriteThreshold ||
                               Interlocked.Read(ref _diskBytesWrittenSinceMaintenance) >= DiskMaintenanceByteThreshold;
        var maximumIntervalReached = hasRun &&
                                     elapsedMilliseconds >= (long)DiskMaintenanceMaxInterval.TotalMilliseconds;

        if (hasRun && !thresholdReached && !maximumIntervalReached)
            return;

        var delayMilliseconds = hasRun
            ? Math.Max(0, (long)DiskMaintenanceMinInterval.TotalMilliseconds - elapsedMilliseconds)
            : 0;

        if (Interlocked.CompareExchange(ref _diskMaintenanceRunning, 1, 0) != 0)
            return;

        _ = Task.Run(() => RunScheduledDiskMaintenanceAsync(delayMilliseconds));
    }

    private async Task RunScheduledDiskMaintenanceAsync(long delayMilliseconds)
    {
        try
        {
            var cancellationToken = _diskMaintenanceCancellation.Token;
            if (delayMilliseconds > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(delayMilliseconds), cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref _diskWritesSinceMaintenance, 0);
            Interlocked.Exchange(ref _diskBytesWrittenSinceMaintenance, 0);
            TrimDiskCache(cancellationToken);
            Volatile.Write(ref _lastDiskMaintenanceTick, Environment.TickCount64);
            Volatile.Write(ref _diskMaintenanceHasRun, 1);
        }
        catch (OperationCanceledException)
        {
            // Loader disposal cancels pending maintenance.
        }
        catch
        {
            // Disk cache maintenance is best effort only.
        }
        finally
        {
            Volatile.Write(ref _diskMaintenanceRunning, 0);
            TryScheduleDiskMaintenance();
        }
    }

    private void TrimDiskCache(CancellationToken cancellationToken)
    {
        try
        {
            if (!Directory.Exists(cacheFolder))
                return;

            var totalBytes = MeasureDiskCacheAndDeleteExpiredFiles(cancellationToken);
            if (totalBytes <= _maxDiskBytes)
                return;

            var files = CollectDiskCacheFiles(cancellationToken, out totalBytes);
            if (totalBytes <= _maxDiskBytes)
                return;

            files.Sort(static (left, right) => left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));
            var lowWatermarkBytes = _maxDiskBytes - Math.Max(1, _maxDiskBytes / 10);

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (totalBytes <= lowWatermarkBytes)
                    break;

                if (TryDelete(Path.Combine(cacheFolder, file.FileName)))
                    totalBytes -= file.Length;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Best effort cleanup only.
        }
    }

    private long MeasureDiskCacheAndDeleteExpiredFiles(CancellationToken cancellationToken)
    {
        var totalBytes = 0L;
        var expirationThresholdUtc = DateTime.UtcNow - diskCacheLifetime;

        foreach (var file in EnumerateDiskCacheFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.LastWriteTimeUtc < expirationThresholdUtc &&
                TryDelete(Path.Combine(cacheFolder, file.FileName)))
                continue;

            totalBytes += file.Length;
        }

        return totalBytes;
    }

    private List<DiskCacheFile> CollectDiskCacheFiles(
        CancellationToken cancellationToken,
        out long totalBytes)
    {
        var files = new List<DiskCacheFile>();
        totalBytes = 0;

        foreach (var file in EnumerateDiskCacheFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            files.Add(file);
            totalBytes += file.Length;
        }

        return files;
    }

    private FileSystemEnumerable<DiskCacheFile> EnumerateDiskCacheFiles()
    {
        var files = new FileSystemEnumerable<DiskCacheFile>(
            cacheFolder,
            static (ref entry) => new DiskCacheFile(
                entry.FileName.ToString(),
                entry.Length,
                entry.LastWriteTimeUtc.UtcDateTime))
        {
            ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory
        };
        return files;
    }

    private static void TouchCacheFile(FileInfo fileInfo)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now - fileInfo.LastWriteTimeUtc >= DiskCacheTouchInterval)
                fileInfo.LastWriteTimeUtc = now;
        }
        catch
        {
            // Best effort recency update only.
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Volatile.Write(ref _diskMaintenanceStopped, 1);
            _diskMaintenanceCancellation.Cancel();

            List<Bitmap> bitmapsToDispose;
            lock (_sync)
            {
                _disposed = true;
                _memoryCache.Clear();
                bitmapsToDispose = new List<Bitmap>(_decodedBitmaps.Count);
                foreach (var entry in _decodedBitmaps.Values) bitmapsToDispose.Add(entry.Bitmap);
                _decodedBitmaps.Clear();
                _decodedBitmapLru.Clear();
                _decodedBitmapBytes = 0;
                _coverBitmaps.Clear();
                _coverBitmapLru.Clear();
                _coverBitmapBytes = 0;
                _pendingCoverDecodes.Clear();
                _pendingLoads.Clear();
                _leastRecentlyUsed.Clear();
                _memoryBytes = 0;
            }

            DisposeBitmapsInBackground(bitmapsToDispose);
        }

        base.Dispose(disposing);
    }

    private sealed record CacheEntry(byte[] Bytes, long Size, LinkedListNode<string> Node);

    private sealed record CoverBitmapEntry(Bitmap Bitmap, long Size, LinkedListNode<string> Node);

    private sealed class DecodedBitmapEntry(Bitmap bitmap, long size, LinkedListNode<string> node)
    {
        public Bitmap Bitmap { get; } = bitmap;
        public long Size { get; } = size;
        public LinkedListNode<string> Node { get; } = node;
        public int RefCount { get; set; }
    }

    private readonly record struct DiskCacheFile(string FileName, long Length, DateTime LastWriteTimeUtc);
}
