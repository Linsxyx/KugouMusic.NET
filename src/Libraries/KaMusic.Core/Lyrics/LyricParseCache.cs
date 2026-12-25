using System.Security.Cryptography;
using System.Text;
using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using MemoryPack;
using ZLinq;

namespace KaMusic.Core.Lyrics;

/// <summary>
///     实例化歌词解析结果磁盘缓存（与历史 lyric-parse-cache/*.mpack v1 格式 100% 二进制兼容）。
/// </summary>
public sealed class LyricParseCache(CoreStorageContext storage)
{
    private const int SchemaVersion = 1;
    private const long MaxCacheBytes = 64L * 1024 * 1024;
    private const int MaxCacheFiles = 8192;
    internal const int TrimWriteThreshold = 32;
    internal const long TrimCooldownMs = 30_000;

    private int _writesSinceLastTrim;
    private long _lastTrimTickMs;
    private int _trimInProgress;

    public static LyricParseCache Default { get; } = new(CoreStorageContext.Default);

    private string CacheRoot => storage.LyricParseCacheDirectory;

    public bool TryLoadOnline(string id, string accessKey, string fmt, out List<ParsedLyricLine> lines)
    {
        var identity = CreateOnlineIdentity(id, accessKey, fmt);
        return TryLoad(identity, out lines);
    }

    public void SaveOnline(string id, string accessKey, string fmt, IReadOnlyList<ParsedLyricLine> lines)
    {
        Save(CreateOnlineIdentity(id, accessKey, fmt), lines);
    }

    public bool TryLoadLocalFile(string filePath, string ext, out List<ParsedLyricLine> lines)
    {
        lines = new List<ParsedLyricLine>();
        return TryCreateFileIdentity("local-file", filePath, ext, null, out var identity) &&
               TryLoad(identity, out lines);
    }

    public void SaveLocalFile(string filePath, string ext, IReadOnlyList<ParsedLyricLine> lines)
    {
        if (TryCreateFileIdentity("local-file", filePath, ext, null, out var identity))
        {
            Save(identity, lines);
        }
    }

    public bool TryLoadEmbedded(string audioFilePath, string ext, string content, out List<ParsedLyricLine> lines)
    {
        lines = new List<ParsedLyricLine>();
        return TryCreateFileIdentity("embedded", audioFilePath, ext, GetContentHash(content), out var identity) &&
               TryLoad(identity, out lines);
    }

    public void SaveEmbedded(
        string audioFilePath,
        string ext,
        string content,
        IReadOnlyList<ParsedLyricLine> lines)
    {
        if (TryCreateFileIdentity("embedded", audioFilePath, ext, GetContentHash(content), out var identity))
        {
            Save(identity, lines);
        }
    }

    private bool TryLoad(CacheIdentity identity, out List<ParsedLyricLine> lines)
    {
        lines = new List<ParsedLyricLine>();
        try
        {
            var fileInfo = new FileInfo(GetCachePath(identity));
            if (!fileInfo.Exists)
                return false;

            var payload = MemoryPackSerializer.Deserialize<ParsedLyricCachePayload>(File.ReadAllBytes(fileInfo.FullName));
            if (payload == null ||
                payload.SchemaVersion != SchemaVersion ||
                !string.Equals(payload.Identity, identity.Value, StringComparison.Ordinal) ||
                payload.Lines.Count == 0)
            {
                return false;
            }

            TouchCacheFile(fileInfo);
            lines = payload.Lines;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void Save(CacheIdentity identity, IReadOnlyList<ParsedLyricLine> lines)
    {
        if (lines.Count == 0)
            return;

        try
        {
            Directory.CreateDirectory(CacheRoot);
            var path = GetCachePath(identity);
            var tempPath = Path.Combine(CacheRoot, $"{identity.Hash}.{Guid.NewGuid():N}.tmp");
            var payload = new ParsedLyricCachePayload
            {
                SchemaVersion = SchemaVersion,
                Identity = identity.Value,
                Lines = lines.AsValueEnumerable().ToList()
            };

            File.WriteAllBytes(tempPath, MemoryPackSerializer.Serialize(payload));
            File.Move(tempPath, path, true);
            ScheduleTrimIfNeeded();
        }
        catch
        {
            // Parsed lyrics are a warm cache only; loading should always be able to re-parse.
        }
    }

    private static CacheIdentity CreateOnlineIdentity(string id, string accessKey, string fmt)
    {
        var value = string.Join(
            '|',
            SchemaVersion,
            "online",
            id.Trim(),
            accessKey.Trim(),
            NormalizeExtension(fmt));
        return new CacheIdentity(value, Hash(value));
    }

    private static bool TryCreateFileIdentity(
        string scope,
        string filePath,
        string ext,
        string? contentHash,
        out CacheIdentity identity)
    {
        identity = default;
        try
        {
            if (LocalMediaAccess.IsContentUri(filePath) && contentHash != null)
            {
                var key = string.Join('|', SchemaVersion, scope, filePath, NormalizeExtension(ext), contentHash);
                identity = new CacheIdentity(key, Hash(key));
                return true;
            }

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return false;

            var fullPath = Path.GetFullPath(filePath);
            var fileInfo = new FileInfo(fullPath);
            var value = string.Join(
                '|',
                SchemaVersion,
                scope,
                fullPath,
                fileInfo.Length,
                fileInfo.LastWriteTimeUtc.Ticks,
                NormalizeExtension(ext),
                contentHash ?? "");
            identity = new CacheIdentity(value, Hash(value));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ScheduleTrimIfNeeded()
    {
        var writes = Interlocked.Increment(ref _writesSinceLastTrim);
        if (writes < TrimWriteThreshold)
            return;

        var nowMs = Environment.TickCount64;
        var lastTrimMs = Volatile.Read(ref _lastTrimTickMs);
        if (lastTrimMs != 0 && nowMs - lastTrimMs < TrimCooldownMs)
            return;

        if (Interlocked.CompareExchange(ref _trimInProgress, 1, 0) != 0)
            return;

        Interlocked.Exchange(ref _writesSinceLastTrim, 0);
        Volatile.Write(ref _lastTrimTickMs, nowMs);

        var cacheRootSnapshot = CacheRoot;
        _ = Task.Run(() =>
        {
            try
            {
                TrimCache(cacheRootSnapshot);
            }
            finally
            {
                Volatile.Write(ref _trimInProgress, 0);
            }
        });
    }

    internal static void TrimCache(string cacheRoot)
    {
        try
        {
            var directory = new DirectoryInfo(cacheRoot);
            if (!directory.Exists)
                return;

            var files = directory
                .EnumerateFiles("*.mpack")
                .AsValueEnumerable().OrderByDescending(static x => x.LastWriteTimeUtc)
                .ToList();
            var totalBytes = files.AsValueEnumerable().Sum(static x => x.Length);
            if (files.Count <= MaxCacheFiles && totalBytes <= MaxCacheBytes)
                return;

            for (var i = files.Count - 1; i >= 0; i--)
            {
                if (files.Count <= MaxCacheFiles && totalBytes <= MaxCacheBytes)
                    break;

                var file = files[i];
                var length = file.Length;
                try
                {
                    file.Delete();
                    files.RemoveAt(i);
                    totalBytes -= length;
                }
                catch
                {
                    // Best effort cleanup only.
                }
            }
        }
        catch
        {
            // Best effort cleanup only.
        }
    }

    private string GetCachePath(CacheIdentity identity) =>
        Path.Combine(CacheRoot, $"{identity.Hash}.mpack");

    private static string GetContentHash(string content) => Hash(content);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string NormalizeExtension(string value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? ".krc" : value.Trim().ToLowerInvariant();
        return normalized.StartsWith(".", StringComparison.Ordinal) ? normalized : "." + normalized;
    }

    private static void TouchCacheFile(FileInfo fileInfo)
    {
        try
        {
            fileInfo.LastWriteTimeUtc = DateTime.UtcNow;
        }
        catch
        {
            // Best effort recency update only.
        }
    }

    private readonly record struct CacheIdentity(string Value, string Hash);
}
