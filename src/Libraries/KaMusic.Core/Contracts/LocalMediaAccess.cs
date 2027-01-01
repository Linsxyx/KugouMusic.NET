using ATL;
using SimpleAudio;

namespace KaMusic.Core.Contracts;

public sealed record LocalMediaInfo(string DisplayName, long Size, DateTime LastWriteTimeUtc, string? MimeType = null);

/// <summary>Read-only documents identified by opaque content URIs. Each open owns an independent seekable stream.</summary>
public interface ILocalMediaProvider
{
    bool Exists(string uri);
    LocalMediaInfo GetInfo(string uri);
    Stream OpenRead(string uri);
}

public static class LocalMediaAccess
{
    private static ILocalMediaProvider? _provider;

    public static void Configure(ILocalMediaProvider? provider)
    {
        _provider = provider;
        SimpleAudioPlayer.CustomSourceOpener = provider == null
            ? null
            : source => IsContentUri(source) ? provider.OpenRead(source) : null;
    }

    public static bool IsContentUri(string? path) =>
        path?.StartsWith("content://", StringComparison.OrdinalIgnoreCase) == true;

    public static bool Exists(string? path) =>
        IsContentUri(path) ? _provider?.Exists(path!) == true : File.Exists(path);

    private static ILocalMediaProvider Provider =>
        _provider ?? throw new NotSupportedException("当前平台无法读取此媒体文档。");

    public static LocalMediaInfo GetInfo(string path)
    {
        if (IsContentUri(path))
            return Provider.GetInfo(path);
        var file = new FileInfo(path);
        return new(file.Name, file.Length, file.LastWriteTimeUtc);
    }

    public static Stream OpenRead(string path) =>
        IsContentUri(path) ? Provider.OpenRead(path) : File.OpenRead(path);

    // ATL loads pictures lazily. Keep the descriptor alive until the caller has read all required tags.
    internal static T ReadTrack<T>(
        string path,
        Func<ATL.Track, T> read,
        LocalMediaInfo? info = null,
        ReadWriteOptions? options = null)
    {
        if (!IsContentUri(path))
            return read(options is null ? new ATL.Track(path) : new ATL.Track(path, options, load: true));

        info ??= GetInfo(path);
        using var stream = OpenRead(path);
        var mime = info.MimeType;
        if (string.IsNullOrWhiteSpace(mime) || mime == "application/octet-stream")
            mime = Path.GetExtension(info.DisplayName);
        return read(options is null ? new ATL.Track(stream, mime) : new ATL.Track(stream, mime, options));
    }

    public static byte[]? ReadEmbeddedCover(string path) => ReadTrack(path, track =>
    {
        var pictures = track.EmbeddedPictures;
        return (pictures.FirstOrDefault(p => p.PicType == PictureInfo.PIC_TYPE.Front && p.PictureData.Length > 0)
                ?? pictures.FirstOrDefault(p => p.PictureData.Length > 0))?.PictureData;
    });
}
