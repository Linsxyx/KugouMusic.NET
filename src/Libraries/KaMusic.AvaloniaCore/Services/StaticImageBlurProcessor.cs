using System;
using System.IO;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace KugouAvaloniaPlayer.Services;

public sealed record BgraPixelSnapshot(byte[] Pixels, int Width, int Height, int Stride);

public static class StaticImageBlurProcessor
{
    public const int MaxOutputWidth = 960;

    /// <summary>
    /// Captures a detached BGRA8888 premultiplied pixel snapshot from an Avalonia <see cref="Bitmap"/>
    /// on the UI thread without PNG encoding. Optional <paramref name="maxWidth"/> / <paramref name="maxHeight"/>
    /// downscale before copying so background blur and palette passes stay small and fast.
    /// </summary>
    public static unsafe BgraPixelSnapshot CapturePixels(Bitmap bitmap, int maxWidth = 0, int maxHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var sourceSize = bitmap.PixelSize;
        if (sourceSize.Width <= 0 || sourceSize.Height <= 0)
            throw new InvalidOperationException("源图片尺寸无效。");

        Bitmap? scaled = null;
        var target = bitmap;
        var scale = 1d;
        if (maxWidth > 0 && sourceSize.Width > maxWidth)
            scale = Math.Min(scale, (double)maxWidth / sourceSize.Width);
        if (maxHeight > 0 && sourceSize.Height > maxHeight)
            scale = Math.Min(scale, (double)maxHeight / sourceSize.Height);

        if (scale < 1d)
        {
            var scaledSize = new PixelSize(
                Math.Max(1, (int)Math.Round(sourceSize.Width * scale)),
                Math.Max(1, (int)Math.Round(sourceSize.Height * scale)));
            scaled = bitmap.CreateScaledBitmap(scaledSize, BitmapInterpolationMode.LowQuality);
            target = scaled;
        }

        try
        {
            var size = target.PixelSize;
            var stride = checked(size.Width * 4);
            var pixels = new byte[checked(stride * size.Height)];
            fixed (byte* ptr = pixels)
            {
                using var framebuffer = new PinnedBufferFramebuffer(
                    (IntPtr)ptr,
                    size,
                    stride,
                    target.Dpi,
                    PixelFormats.Bgra8888,
                    AlphaFormat.Premul);
                target.CopyPixels(framebuffer);
            }

            return new BgraPixelSnapshot(pixels, size.Width, size.Height, stride);
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    /// <summary>
    /// Runs Skia Gaussian blur directly on a detached BGRA8888 premultiplied pixel buffer on a background thread
    /// without any PNG decode or encode round-trip.
    /// </summary>
    public static unsafe BgraPixelSnapshot CreateBlurredPixels(
        BgraPixelSnapshot source,
        double blurRadius,
        double displayWidth)
    {
        ValidateSnapshot(source);

        var outputWidth = Math.Min(source.Width, MaxOutputWidth);
        var outputHeight = Math.Max(1, (int)Math.Round(source.Height * (double)outputWidth / source.Width));
        var sourceInfo = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var outputInfo = new SKImageInfo(outputWidth, outputHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        var outputStride = checked(outputWidth * 4);
        var outputPixels = new byte[checked(outputStride * outputHeight)];

        using var surface = SKSurface.Create(outputInfo)
                            ?? throw new InvalidOperationException("无法创建播放页背景模糊画布。");
        using var blurFilter = blurRadius > 0
            ? CreateBlurFilter(blurRadius, outputWidth, displayWidth)
            : null;
        using var paint = new SKPaint
        {
            IsAntialias = true,
            ImageFilter = blurFilter
        };

        fixed (byte* srcPtr = source.Pixels)
        {
            using var sourceBitmap = new SKBitmap();
            if (!sourceBitmap.InstallPixels(sourceInfo, (IntPtr)srcPtr, source.Stride))
                throw new InvalidOperationException("无法装载源图像像素缓冲区。");

            var destination = SKRect.Create(outputWidth, outputHeight);
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.DrawBitmap(sourceBitmap, destination, paint);
            surface.Canvas.Flush();
        }

        fixed (byte* dstPtr = outputPixels)
        {
            if (!surface.ReadPixels(outputInfo, (IntPtr)dstPtr, outputStride, 0, 0))
                throw new InvalidOperationException("无法读取播放页背景模糊像素。");
        }

        return new BgraPixelSnapshot(outputPixels, outputWidth, outputHeight, outputStride);
    }

    /// <summary>
    /// Resamples a detached BGRA8888 premultiplied snapshot into a tightly packed straight-alpha RGBA8888
    /// buffer suitable for <c>PaletteExtractor.Extract</c>, avoiding PNG codecs and per-pixel P/Invoke calls.
    /// </summary>
    public static unsafe byte[] SampleUnpremulRgba(
        BgraPixelSnapshot source,
        int targetWidth = 50,
        int targetHeight = 50)
    {
        ValidateSnapshot(source);
        if (targetWidth <= 0 || targetHeight <= 0)
            return [];

        var srcInfo = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var dstInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var dstStride = checked(targetWidth * 4);
        var dstPixels = new byte[checked(dstStride * targetHeight)];

        fixed (byte* srcPtr = source.Pixels)
        fixed (byte* dstPtr = dstPixels)
        {
            using var srcBitmap = new SKBitmap();
            if (!srcBitmap.InstallPixels(srcInfo, (IntPtr)srcPtr, source.Stride))
                return [];

            using var dstPixmap = new SKPixmap(dstInfo, (IntPtr)dstPtr, dstStride);
            return srcBitmap.ScalePixels(dstPixmap, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None))
                ? dstPixels
                : [];
        }
    }

    /// <summary>
    /// Materializes a BGRA8888 premultiplied pixel snapshot into an Avalonia <see cref="WriteableBitmap"/>
    /// without PNG decoding.
    /// </summary>
    public static unsafe WriteableBitmap CreateWriteableBitmap(BgraPixelSnapshot snapshot)
    {
        ValidateSnapshot(snapshot);

        var bitmap = new WriteableBitmap(
            new PixelSize(snapshot.Width, snapshot.Height),
            new Vector(96, 96),
            PixelFormats.Bgra8888,
            AlphaFormat.Premul);

        using var framebuffer = bitmap.Lock();
        var rowBytesToCopy = snapshot.Width * 4;
        fixed (byte* srcBase = snapshot.Pixels)
        {
            var dstBase = (byte*)framebuffer.Address;
            if (framebuffer.RowBytes == snapshot.Stride && framebuffer.RowBytes == rowBytesToCopy)
            {
                var totalBytes = (long)snapshot.Stride * snapshot.Height;
                Buffer.MemoryCopy(srcBase, dstBase, totalBytes, totalBytes);
            }
            else
            {
                var copyBytes = Math.Min(rowBytesToCopy, Math.Min(framebuffer.RowBytes, snapshot.Stride));
                for (var y = 0; y < snapshot.Height; y++)
                {
                    Buffer.MemoryCopy(
                        srcBase + (long)y * snapshot.Stride,
                        dstBase + (long)y * framebuffer.RowBytes,
                        framebuffer.RowBytes,
                        copyBytes);
                }
            }
        }

        return bitmap;
    }

    public static byte[] CreateBlurredPng(
        ReadOnlySpan<byte> encodedSource,
        double blurRadius,
        double displayWidth)
    {
        using var sourceData = SKData.CreateCopy(encodedSource);
        using var source = SKBitmap.Decode(sourceData)
                           ?? throw new InvalidDataException("无法解码播放页背景图片。");

        var outputWidth = Math.Min(source.Width, MaxOutputWidth);
        var outputHeight = Math.Max(1, (int)Math.Round(source.Height * (double)outputWidth / source.Width));
        var imageInfo = new SKImageInfo(outputWidth, outputHeight, SKColorType.Bgra8888, SKAlphaType.Premul);

        using var surface = SKSurface.Create(imageInfo)
                            ?? throw new InvalidOperationException("无法创建播放页背景模糊画布。");
        using var blurFilter = blurRadius > 0
            ? CreateBlurFilter(blurRadius, outputWidth, displayWidth)
            : null;
        using var paint = new SKPaint
        {
            IsAntialias = true,
            ImageFilter = blurFilter
        };

        var destination = SKRect.Create(outputWidth, outputHeight);
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawBitmap(source, destination, paint);
        surface.Canvas.Flush();

        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100)
                            ?? throw new InvalidOperationException("无法编码播放页背景模糊图片。");
        return encoded.ToArray();
    }

    private static SKImageFilter CreateBlurFilter(double blurRadius, int outputWidth, double displayWidth)
    {
        var effectiveDisplayWidth = displayWidth > 0 ? displayWidth : outputWidth;
        var radiusInOutputPixels = blurRadius * outputWidth / effectiveDisplayWidth;
        var sigma = (float)(radiusInOutputPixels * 0.57735 + 0.5);
        return SKImageFilter.CreateBlur(sigma, sigma);
    }

    private static void ValidateSnapshot(BgraPixelSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.Pixels);
        if (snapshot.Width <= 0 || snapshot.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(snapshot), "像素快照尺寸必须为正数。");
        var minStride = checked(snapshot.Width * 4);
        if (snapshot.Stride < minStride)
            throw new ArgumentOutOfRangeException(nameof(snapshot), "像素快照行步长小于宽度所需字节数。");
        if (snapshot.Pixels.Length < checked((long)snapshot.Stride * snapshot.Height))
            throw new ArgumentException("像素缓冲区长度不足。", nameof(snapshot));
    }

    private sealed class PinnedBufferFramebuffer(
        IntPtr address,
        PixelSize size,
        int rowBytes,
        Vector dpi,
        PixelFormat format,
        AlphaFormat alphaFormat) : ILockedFramebuffer
    {
        public IntPtr Address { get; } = address;
        public PixelSize Size { get; } = size;
        public int RowBytes { get; } = rowBytes;
        public Vector Dpi { get; } = dpi;
        public PixelFormat Format { get; } = format;
        public AlphaFormat AlphaFormat { get; } = alphaFormat;

        public void Dispose()
        {
        }
    }
}
