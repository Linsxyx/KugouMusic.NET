using System.Security.Cryptography;
using System.Text;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;

namespace KaMusic.Core.Playback;

/// <summary>
///     为不支持 Seek 的内容 URI 管道提供带容量预算的临时文件缓存（绑定 <see cref="CoreStorageContext" />）。
/// </summary>
public static class ContentStreamCache
{
    public const long MaxBytes = 128L * 1024 * 1024;
    private static readonly Lock Gate = new();

    public static string DirectoryPath => Path.Combine(CoreStorageContext.Default.CacheDirectory, "content-temp");

    public static FileStream Open(string uri, LocalMediaInfo info, Func<Stream> openSource) =>
        Open(DirectoryPath, uri, info, openSource);

    public static FileStream Open(
        string cacheDirectory,
        string uri,
        LocalMediaInfo info,
        Func<Stream> openSource)
    {
        if (info.Size > MaxBytes)
            throw new IOException("音频文档不支持定位且超过 128 MB 的临时缓存上限。");

        lock (Gate)
        {
            var directory = Directory.CreateDirectory(cacheDirectory);
            var key = $"{uri}|{info.Size}|{info.LastWriteTimeUtc.Ticks}";
            var path = Path.Combine(directory.FullName, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
            if (info.LastWriteTimeUtc > DateTime.UnixEpoch && info.Size > 0 && File.Exists(path) &&
                new FileInfo(path).Length == info.Size)
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return OpenCached(path);
            }

            var files = directory.GetFiles().OrderBy(f => f.LastWriteTimeUtc).ToArray();
            var used = files.Sum(f => f.Length);
            var oldest = 0;
            var temp = Path.Combine(directory.FullName, Path.GetRandomFileName());
            try
            {
                using var input = openSource();
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    var buffer = new byte[65536];
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        while (used + read > MaxBytes)
                        {
                            if (oldest == files.Length)
                                throw new IOException("音频文档超过 128 MB 的临时缓存上限。");
                            var victim = files[oldest++];
                            used -= victim.Length;
                            victim.Delete();
                        }

                        output.Write(buffer, 0, read);
                        used += read;
                    }

                    if (info.Size > 0 && output.Length != info.Size)
                        throw new IOException("音频文档长度不匹配。");
                }

                File.Move(temp, path, overwrite: true);
                return OpenCached(path);
            }
            finally
            {
                File.Delete(temp);
            }
        }
    }

    private static FileStream OpenCached(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    public static void Clear()
    {
        lock (Gate)
        {
            if (Directory.Exists(DirectoryPath))
                Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}
