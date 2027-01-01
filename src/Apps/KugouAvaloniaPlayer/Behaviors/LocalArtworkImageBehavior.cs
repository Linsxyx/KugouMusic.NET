using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using KugouAvaloniaPlayer.Converters;

namespace KugouAvaloniaPlayer.Behaviors;

/// <summary>
///     本地与内嵌音频封面高性能加载管线：
///     1. 统一经由 <see cref="LocalMediaAccess.ReadEmbeddedCover" /> 读取（优先 Front 封面并兼容 content://）；
///     2. L1 内存有界 LRU 共享缓存 + L2 SHA-256 磁盘缩略图缓存；
///     3. 列表/网格缩略图 80ms 快速滚动防抖 + 并发解码限流（SemaphoreSlim(2)）。
/// </summary>
public static class LocalArtworkImageBehavior
{
    private const string DefaultSongCover = "avares://KugouAvaloniaPlayer/Assets/default_song.webp";
    private const int DefaultDecodePixelWidth = 96;
    private const int ScrollDebounceMs = 80;
    private const int DebounceWidthThreshold = 300;
    private const int MaxMemoryCacheEntries = 192;

    private static readonly ConditionalWeakTable<Image, ImageState> States = new();
    private static readonly Lazy<Bitmap> SharedDefaultBitmap = new(CreateDefaultBitmap);
    private static readonly SemaphoreSlim DecodeGate = new(2, 2);

    // L1 有界共享内存 LRU（驱逐时不主动 Dispose，避免仍被其他可见 Image 引用时触发 Skia UAF，交由 GC 回收）
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, Bitmap Bitmap)>> MemoryCacheMap = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, Bitmap Bitmap)> MemoryCacheLru = new();

    public static readonly AttachedProperty<string?> SourceProperty =
        AvaloniaProperty.RegisterAttached<Image, string?>("Source", typeof(LocalArtworkImageBehavior));

    public static readonly AttachedProperty<int> DecodePixelWidthProperty =
        AvaloniaProperty.RegisterAttached<Image, int>(
            "DecodePixelWidth",
            typeof(LocalArtworkImageBehavior),
            defaultValue: DefaultDecodePixelWidth);

    public static readonly AttachedProperty<BitmapInterpolationMode> DecodeInterpolationModeProperty =
        AvaloniaProperty.RegisterAttached<Image, BitmapInterpolationMode>(
            "DecodeInterpolationMode",
            typeof(LocalArtworkImageBehavior),
            defaultValue: BitmapInterpolationMode.LowQuality);

    public static readonly AttachedProperty<bool> UseDefaultFallbackProperty =
        AvaloniaProperty.RegisterAttached<Image, bool>(
            "UseDefaultFallback",
            typeof(LocalArtworkImageBehavior),
            defaultValue: true);

    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Image, bool>(
            "IsEnabled",
            typeof(LocalArtworkImageBehavior),
            defaultValue: true);

    static LocalArtworkImageBehavior()
    {
        SourceProperty.Changed.AddClassHandler<Image>(OnLoadingPropertyChanged);
        DecodePixelWidthProperty.Changed.AddClassHandler<Image>(OnLoadingPropertyChanged);
        DecodeInterpolationModeProperty.Changed.AddClassHandler<Image>(OnLoadingPropertyChanged);
        UseDefaultFallbackProperty.Changed.AddClassHandler<Image>(OnLoadingPropertyChanged);
        IsEnabledProperty.Changed.AddClassHandler<Image>(OnLoadingPropertyChanged);
    }

    public static string? GetSource(AvaloniaObject element) => element.GetValue(SourceProperty);

    public static void SetSource(AvaloniaObject element, string? value) => element.SetValue(SourceProperty, value);

    public static int GetDecodePixelWidth(AvaloniaObject element) => element.GetValue(DecodePixelWidthProperty);

    public static void SetDecodePixelWidth(AvaloniaObject element, int value) =>
        element.SetValue(DecodePixelWidthProperty, value);

    public static BitmapInterpolationMode GetDecodeInterpolationMode(AvaloniaObject element) =>
        element.GetValue(DecodeInterpolationModeProperty);

    public static void SetDecodeInterpolationMode(AvaloniaObject element, BitmapInterpolationMode value) =>
        element.SetValue(DecodeInterpolationModeProperty, value);

    public static bool GetUseDefaultFallback(AvaloniaObject element) =>
        element.GetValue(UseDefaultFallbackProperty);

    public static void SetUseDefaultFallback(AvaloniaObject element, bool value) =>
        element.SetValue(UseDefaultFallbackProperty, value);

    public static bool GetIsEnabled(AvaloniaObject element) => element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(AvaloniaObject element, bool value) =>
        element.SetValue(IsEnabledProperty, value);

    private static void OnLoadingPropertyChanged(Image image, AvaloniaPropertyChangedEventArgs args)
    {
        States.GetValue(image, static owner => new ImageState(owner)).Reload();
    }

    private static Bitmap CreateDefaultBitmap()
    {
        using var stream = AssetLoader.Open(new Uri(DefaultSongCover));
        return new Bitmap(stream);
    }

    private static bool TryGetMemoryCached(string cacheKey, out Bitmap bitmap)
    {
        lock (CacheLock)
        {
            if (MemoryCacheMap.TryGetValue(cacheKey, out var node))
            {
                MemoryCacheLru.Remove(node);
                MemoryCacheLru.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }

        bitmap = null!;
        return false;
    }

    private static Bitmap PutMemoryCached(string cacheKey, Bitmap bitmap)
    {
        lock (CacheLock)
        {
            if (MemoryCacheMap.TryGetValue(cacheKey, out var existing))
            {
                MemoryCacheLru.Remove(existing);
                MemoryCacheLru.AddFirst(existing);
                return existing.Value.Bitmap;
            }

            var node = MemoryCacheLru.AddFirst((cacheKey, bitmap));
            MemoryCacheMap[cacheKey] = node;

            while (MemoryCacheLru.Count > MaxMemoryCacheEntries && MemoryCacheLru.Last is { } tail)
            {
                MemoryCacheMap.Remove(tail.Value.Key);
                MemoryCacheLru.RemoveLast();
            }

            return bitmap;
        }
    }

    private static string BuildCacheKey(string source, int decodePixelWidth)
    {
        return $"{source}@{decodePixelWidth}";
    }

    private static string GetDiskThumbnailPath(string cacheKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)))[..24].ToLowerInvariant();
        return Path.Combine(CoreStorageContext.Default.LocalCoverCacheDirectory, hash + ".png");
    }

    private static Bitmap? DecodeOrLoadLocalBitmap(
        string source,
        string cacheKey,
        int decodePixelWidth,
        BitmapInterpolationMode interpolationMode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // L2：SHA-256 磁盘缩略图缓存（对缩略图尺寸 <= 320px 启用，避免大尺寸播放页背景占磁盘）
        var useDiskCache = decodePixelWidth <= 320;
        string? diskCachePath = null;
        if (useDiskCache)
        {
            diskCachePath = GetDiskThumbnailPath(cacheKey);
            if (File.Exists(diskCachePath))
            {
                try
                {
                    using var cachedStream = File.OpenRead(diskCachePath);
                    return new Bitmap(cachedStream);
                }
                catch
                {
                    // 缓存文件损坏时忽略并重新解码
                }
            }
        }

        Bitmap? decoded = null;
        if (LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(source, out var embeddedTrackPath) &&
            !string.IsNullOrWhiteSpace(embeddedTrackPath))
        {
            var pictureData = LocalMediaAccess.ReadEmbeddedCover(embeddedTrackPath);
            if (pictureData is not { Length: > 0 })
                return null;

            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new MemoryStream(pictureData, writable: false);
            decoded = Bitmap.DecodeToWidth(stream, decodePixelWidth, interpolationMode);
        }
        else
        {
            var path = LocalImageSourceHelper.GetLocalFilePath(source);
            if (path is null)
                return null;

            cancellationToken.ThrowIfCancellationRequested();
            using var fileStream = LocalMediaAccess.OpenRead(path);
            decoded = Bitmap.DecodeToWidth(fileStream, decodePixelWidth, interpolationMode);
        }

        if (decoded is not null && useDiskCache && !string.IsNullOrWhiteSpace(diskCachePath))
        {
            TryWriteDiskThumbnail(decoded, diskCachePath);
        }

        return decoded;
    }

    private static void TryWriteDiskThumbnail(Bitmap bitmap, string targetPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bitmap.Save(tempPath, PngBitmapEncoderOptions.Default);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            // Best-effort thumbnail disk cache
        }
    }

    private sealed class ImageState
    {
        private readonly Image _image;
        private Bitmap? _ownedBitmap;
        private CancellationTokenSource? _loadCancellation;
        private int _loadVersion;
        private bool _isAttached;

        public ImageState(Image image)
        {
            _image = image;
            _isAttached = image.IsAttachedToVisualTree();
            image.AttachedToVisualTree += OnAttachedToVisualTree;
            image.DetachedFromVisualTree += OnDetachedFromVisualTree;
        }

        public void Reload()
        {
            var version = unchecked(++_loadVersion);
            CancelPendingLoad();
            ReleaseOwnedBitmap();

            if (!GetIsEnabled(_image))
                return;

            var source = GetSource(_image);
            if (string.IsNullOrWhiteSpace(source))
            {
                QueueDefaultFallback(version);
                return;
            }

            var isEmbeddedCover = LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(source, out _);
            var isLocalFile = LocalImageSourceHelper.GetLocalFilePath(source) is not null;
            if (!isEmbeddedCover && !isLocalFile)
                return;

            if (!_isAttached)
                return;

            var decodePixelWidth = Math.Max(1, GetDecodePixelWidth(_image));
            var cacheKey = BuildCacheKey(source, decodePixelWidth);
            var useSharedMemoryCache = decodePixelWidth <= 320;

            // L1 命中直接同步上屏，零闪烁零延迟
            if (useSharedMemoryCache && TryGetMemoryCached(cacheKey, out var cachedBitmap))
            {
                _image.Source = cachedBitmap;
                return;
            }

            var interpolationMode = GetDecodeInterpolationMode(_image);
            var cancellation = new CancellationTokenSource();
            _loadCancellation = cancellation;
            _ = LoadAndApplyAsync(source, cacheKey, decodePixelWidth, interpolationMode, useSharedMemoryCache, version, cancellation);
        }

        private async Task LoadAndApplyAsync(
            string source,
            string cacheKey,
            int decodePixelWidth,
            BitmapInterpolationMode interpolationMode,
            bool useSharedMemoryCache,
            int version,
            CancellationTokenSource cancellation)
        {
            Bitmap? bitmap = null;
            var isSharedBitmap = false;
            try
            {
                // 列表/网格缩略图开启 80ms 视口快速滚动防抖；大图（如播放页背景）立即解码
                if (decodePixelWidth < DebounceWidthThreshold)
                    await Task.Delay(ScrollDebounceMs, cancellation.Token).ConfigureAwait(false);

                await DecodeGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
                try
                {
                    if (useSharedMemoryCache && TryGetMemoryCached(cacheKey, out var hit))
                    {
                        bitmap = hit;
                        isSharedBitmap = true;
                    }
                    else
                    {
                        var decoded = await Task.Run(
                                () => DecodeOrLoadLocalBitmap(
                                    source,
                                    cacheKey,
                                    decodePixelWidth,
                                    interpolationMode,
                                    cancellation.Token),
                                cancellation.Token)
                            .ConfigureAwait(false);

                        if (decoded is not null && useSharedMemoryCache)
                        {
                            var stored = PutMemoryCached(cacheKey, decoded);
                            if (!ReferenceEquals(stored, decoded))
                                decoded.Dispose();
                            bitmap = stored;
                            isSharedBitmap = true;
                        }
                        else
                        {
                            bitmap = decoded;
                        }
                    }
                }
                finally
                {
                    DecodeGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // A newer source or a detached control owns the next state.
            }
            catch
            {
                // Invalid or unreadable artwork falls back to the shared default image.
            }

            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var isCanceled = cancellation.IsCancellationRequested;
                    if (ReferenceEquals(_loadCancellation, cancellation))
                        _loadCancellation = null;

                    cancellation.Dispose();

                    if (version != _loadVersion || !_isAttached || isCanceled)
                    {
                        if (!isSharedBitmap)
                            bitmap?.Dispose();
                        bitmap = null;
                        return;
                    }

                    if (bitmap is null)
                    {
                        QueueDefaultFallback(version);
                        return;
                    }

                    if (isSharedBitmap)
                    {
                        ReleaseOwnedBitmap();
                        _image.Source = bitmap;
                    }
                    else
                    {
                        ReplaceOwnedBitmap(bitmap);
                    }

                    bitmap = null;
                });
            }
            catch
            {
                cancellation.Dispose();
                if (!isSharedBitmap)
                    bitmap?.Dispose();
            }
        }

        private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs args)
        {
            _isAttached = true;
            Reload();
        }

        private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs args)
        {
            _isAttached = false;
            unchecked
            {
                _loadVersion++;
            }

            CancelPendingLoad();
            ReleaseOwnedBitmap();
        }

        private void ReplaceOwnedBitmap(Bitmap bitmap)
        {
            var previous = _ownedBitmap;
            _ownedBitmap = bitmap;
            _image.Source = bitmap;
            previous?.Dispose();
        }

        private void ReleaseOwnedBitmap()
        {
            var previous = _ownedBitmap;
            _ownedBitmap = null;
            if (previous is null)
                return;

            if (ReferenceEquals(_image.Source, previous))
                _image.Source = null;

            previous.Dispose();
        }

        private void CancelPendingLoad()
        {
            var cancellation = _loadCancellation;
            _loadCancellation = null;
            if (cancellation is null)
                return;

            cancellation.Cancel();
        }

        private void QueueDefaultFallback(int version)
        {
            if (!GetIsEnabled(_image) || !GetUseDefaultFallback(_image) || !_isAttached)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (version == _loadVersion &&
                    GetIsEnabled(_image) &&
                    _isAttached &&
                    _ownedBitmap is null)
                    _image.Source = SharedDefaultBitmap.Value;
            }, DispatcherPriority.Background);
        }
    }
}
