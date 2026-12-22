using AsyncImageLoader;
using Foundation;
using ImageIO;
using KuGou.Net.Infrastructure.Http;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Services;
using UIKit;
using KaMusic.Core.Contracts;

namespace KaMusic.iOS.Services;

internal static class IosArtwork
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly HttpClient Images = new(KgPrimaryHandler.Create())
    {
        MaxResponseContentBufferSize = MaxBytes,
        Timeout = TimeSpan.FromSeconds(15)
    };

    internal static Task<UIImage?> LoadAsync(string source, CancellationToken token) => Task.Run(async () =>
    {
        byte[]? bytes;
        if (BoundedDiskCachedWebImageLoader.TryNormalizeRemoteUrl(source) is { } url)
            bytes = ImageLoader.AsyncImageLoader is BoundedDiskCachedWebImageLoader loader
                ? await loader.GetExternalImageBytesAsync(url, Images).WaitAsync(token)
                : await Images.GetByteArrayAsync(url, token);
        else if (LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(source, out var song))
            bytes = LocalMediaAccess.ReadEmbeddedCover(song!);
        else if (LocalImageSourceHelper.GetLocalFilePath(source) is { } path && new FileInfo(path).Length <= MaxBytes)
            bytes = await File.ReadAllBytesAsync(path, token);
        else
            return null;

        token.ThrowIfCancellationRequested();
        if (bytes is not { Length: > 0 and <= MaxBytes }) return null;
        using var data = NSData.FromArray(bytes);
        using var image = CGImageSource.FromData(data);
        using var thumbnail = image?.CreateThumbnail(0, new CGImageThumbnailOptions
        {
            MaxPixelSize = 512, CreateThumbnailFromImageAlways = true, CreateThumbnailWithTransform = true
        });
        return thumbnail == null ? null : UIImage.FromImage(thumbnail);
    }, token);
}
