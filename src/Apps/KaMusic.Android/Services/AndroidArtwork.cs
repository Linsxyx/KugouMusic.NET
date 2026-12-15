using Android.Graphics;
using Android.Media;
using KugouAvaloniaPlayer.Converters;

namespace KaMusic.Android.Services;

internal static class AndroidArtwork
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly HttpClient Images = new() { MaxResponseContentBufferSize = MaxBytes, Timeout = TimeSpan.FromSeconds(15) };

    // File access, embedded art extraction and both decode passes run off the UI thread.
    internal static Task<Bitmap?> LoadAsync(string source, CancellationToken token) => Task.Run(async () =>
    {
        byte[]? data;
        if (LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(source, out var song))
        {
            using var retriever = new MediaMetadataRetriever();
            retriever.SetDataSource(song!);
            data = retriever.GetEmbeddedPicture();
        }
        else if (LocalImageSourceHelper.GetLocalFilePath(source) is { } file && new FileInfo(file).Length <= MaxBytes)
            data = await File.ReadAllBytesAsync(file, token);
        else if (Uri.TryCreate(source, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
        {
            using var response = await Images.GetAsync(url, token);
            response.EnsureSuccessStatusCode();
            data = await response.Content.ReadAsByteArrayAsync(token);
        }
        else
            return null;

        token.ThrowIfCancellationRequested();
        if (data is not { Length: > 0 and <= MaxBytes })
            return null;
        using var options = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeByteArray(data, 0, data.Length, options);
        var size = Math.Max(options.OutWidth, options.OutHeight);
        if (size <= 0)
            return null;

        var sample = 1;
        while (size / sample > 384)
            sample *= 2;
        options.InSampleSize = sample;
        options.InJustDecodeBounds = false;
        token.ThrowIfCancellationRequested();
        return BitmapFactory.DecodeByteArray(data, 0, data.Length, options);
    }, token);
}
