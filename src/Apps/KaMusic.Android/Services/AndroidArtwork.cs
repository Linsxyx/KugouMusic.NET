using Android.Graphics;
using Android.Media;
using AsyncImageLoader;
using KuGou.Net.Infrastructure.Http;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Contracts;

namespace KaMusic.Android.Services;

internal static class AndroidArtwork
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxDimension = 512;
    private static readonly HttpClient Images = new(KgPrimaryHandler.Create())
    {
        MaxResponseContentBufferSize = MaxBytes,
        Timeout = TimeSpan.FromSeconds(15)
    };

    internal static string? TryNormalizeRemoteUrl(string? source) =>
        BoundedDiskCachedWebImageLoader.TryNormalizeRemoteUrl(source);

    // File access, embedded art extraction and both decode passes run off the UI thread.
    internal static Task<Bitmap?> LoadAsync(string source, CancellationToken token) => Task.Run(async () =>
    {
        byte[]? data;
        if (TryNormalizeRemoteUrl(source) is { } url)
        {
            // Cancel only our wait when the UI still needs the same download.
            data = ImageLoader.AsyncImageLoader is BoundedDiskCachedWebImageLoader loader
                ? await loader.GetExternalImageBytesAsync(url, Images).WaitAsync(token)
                : await Images.GetByteArrayAsync(url, token);
            return Decode(data, token) ?? throw new InvalidDataException("Invalid or oversized media artwork.");
        }
        else if (LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(source, out var song))
        {
            if (LocalMediaAccess.IsContentUri(song))
                data = LocalMediaAccess.ReadEmbeddedCover(song!);
            else
            {
                using var retriever = new MediaMetadataRetriever();
                retriever.SetDataSource(song!);
                data = retriever.GetEmbeddedPicture();
            }
        }
        else if (LocalImageSourceHelper.GetLocalFilePath(source) is { } file && new FileInfo(file).Length <= MaxBytes)
            data = await File.ReadAllBytesAsync(file, token);
        else
            return null;

        return Decode(data, token);
    }, token);

    private static Bitmap? Decode(byte[]? data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data is not { Length: > 0 and <= MaxBytes })
            return null;
        using var options = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeByteArray(data, 0, data.Length, options);
        var size = Math.Max(options.OutWidth, options.OutHeight);
        if (size <= 0)
            return null;

        // Subsample to at most twice the target, then filter once to keep 400px covers sharp.
        var sample = 1;
        while (size / sample >= MaxDimension * 2)
            sample *= 2;
        options.InSampleSize = sample;
        options.InJustDecodeBounds = false;
        options.InPreferredConfig = Bitmap.Config.Argb8888;
        token.ThrowIfCancellationRequested();
        var decoded = BitmapFactory.DecodeByteArray(data, 0, data.Length, options);
        if (decoded == null)
            return null;

        size = Math.Max(decoded.Width, decoded.Height);
        if (size <= MaxDimension && Bitmap.Config.Argb8888!.Equals(decoded.GetConfig()))
            return decoded;

        using (decoded)
        {
            var scale = Math.Min(1, (double)MaxDimension / size);
            var width = Math.Max(1, (int)Math.Round(decoded.Width * scale));
            var height = Math.Max(1, (int)Math.Round(decoded.Height * scale));
            var result = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!);
            using var canvas = new Canvas(result);
            using var paint = new Paint(PaintFlags.FilterBitmap);
            using var target = new Rect(0, 0, width, height);
            canvas.DrawBitmap(decoded, null, target, paint);
            return result;
        }
    }
}
