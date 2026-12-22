using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ATL;
using KaMusic.Core.Contracts;
using KaMusic.Core.Lyrics.Parsers;
using KuGou.Net.Clients;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZLinq;

namespace KaMusic.Core.Lyrics;

/// <summary>
///     纯无 UI 歌词加载、解析、缓存与本地内嵌读写仓储，供桌面端、移动端与 CLI 共享。
/// </summary>
public sealed class LyricRepository(
    LyricClient lyricClient,
    LyricParseCache? cache = null,
    ILogger<LyricRepository>? logger = null)
{
    private const string EmbeddedRawLyricPrefix = "KUGOU_EMBEDDED_LYRIC:";
    private readonly LyricParseCache _cache = cache ?? LyricParseCache.Default;
    private readonly ILogger<LyricRepository> _logger = logger ?? NullLogger<LyricRepository>.Instance;

    public async Task<ParsedLyricDocument> LoadOnlineAsync(
        string hash,
        string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var searchJson = await lyricClient.SearchLyricAsync(hash, null, name, "no").WaitAsync(cancellationToken);
            if (!searchJson.TryGetProperty("candidates", out var candidatesElem) ||
                candidatesElem.ValueKind != JsonValueKind.Array)
            {
                return ParsedLyricDocument.Empty;
            }

            var candidates = candidatesElem.EnumerateArray().AsValueEnumerable().ToList();
            if (candidates.Count == 0)
                return ParsedLyricDocument.Empty;

            var bestMatch = candidates[0];
            var id = bestMatch.GetProperty("id").GetString();
            var key = bestMatch.GetProperty("accesskey").GetString();
            var fmt = bestMatch.TryGetProperty("fmt", out var f) ? f.GetString() ?? "krc" : "krc";
            var ext = NormalizeLyricExtension(fmt);

            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(key))
                return ParsedLyricDocument.Empty;

            if (_cache.TryLoadOnline(id, key, ext, out var cachedLines))
                return new ParsedLyricDocument(cachedLines);

            var lyricResult = await lyricClient.GetLyricAsync(id, key, fmt).WaitAsync(cancellationToken);
            if (string.IsNullOrEmpty(lyricResult.DecodedContent))
                return ParsedLyricDocument.Empty;

            var lines = LyricParserRegistry.Parse(lyricResult.DecodedContent, ext);
            _cache.SaveOnline(id, key, ext, lines);
            return new ParsedLyricDocument(lines);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取在线歌词失败");
            return ParsedLyricDocument.Empty;
        }
    }

    public async Task<DownloadedOnlineLyric?> DownloadOnlineAsync(string hash, string name)
    {
        var searchJson = await lyricClient.SearchLyricAsync(hash, null, name, "no");
        if (!searchJson.TryGetProperty("candidates", out var candidatesElem) ||
            candidatesElem.ValueKind != JsonValueKind.Array)
            return null;

        var bestMatch = candidatesElem.EnumerateArray().FirstOrDefault();
        if (bestMatch.ValueKind == JsonValueKind.Undefined)
            return null;

        var id = bestMatch.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
        var key = bestMatch.TryGetProperty("accesskey", out var keyElement) ? keyElement.GetString() : null;
        var fmt = bestMatch.TryGetProperty("fmt", out var formatElement)
            ? formatElement.GetString() ?? "krc"
            : "krc";
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(key))
            return null;

        var result = await lyricClient.GetLyricAsync(id, key, fmt);
        return string.IsNullOrWhiteSpace(result.DecodedContent)
            ? null
            : new DownloadedOnlineLyric(result.DecodedContent, NormalizeLyricExtension(fmt));
    }

    public async Task<ParsedLyricDocument> LoadLocalAsync(
        string audioFilePath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? lyricFilePath = null;
            if (!LocalMediaAccess.IsContentUri(audioFilePath) && Path.GetDirectoryName(audioFilePath) is { } directory)
            {
                lyricFilePath = FindLyricFile(
                    directory,
                    Path.GetFileName(audioFilePath),
                    Path.GetFileNameWithoutExtension(audioFilePath));
            }

            if (lyricFilePath != null)
            {
                var ext = Path.GetExtension(lyricFilePath).ToLowerInvariant();
                if (_cache.TryLoadLocalFile(lyricFilePath, ext, out var cachedLines))
                    return new ParsedLyricDocument(cachedLines);

                var content = await File.ReadAllTextAsync(lyricFilePath, cancellationToken);
                var lines = LyricParserRegistry.Parse(content, ext);
                _cache.SaveLocalFile(lyricFilePath, ext, lines);
                return new ParsedLyricDocument(lines);
            }

            var embeddedLyrics = await Task.Run(() => ReadEmbeddedLyrics(audioFilePath), cancellationToken);
            if (string.IsNullOrWhiteSpace(embeddedLyrics))
                return ParsedLyricDocument.Empty;

            var embeddedExt = DetectEmbeddedLyricFormat(embeddedLyrics);
            if (_cache.TryLoadEmbedded(audioFilePath, embeddedExt, embeddedLyrics, out var cachedEmbedded))
                return new ParsedLyricDocument(cachedEmbedded);

            var parsedEmbedded = LyricParserRegistry.Parse(embeddedLyrics, embeddedExt);
            _cache.SaveEmbedded(audioFilePath, embeddedExt, embeddedLyrics, parsedEmbedded);
            return new ParsedLyricDocument(parsedEmbedded);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载本地歌词失败");
            return ParsedLyricDocument.Empty;
        }
    }

    public static async Task EmbedLyricsAsync(
        string audioFilePath,
        DownloadedOnlineLyric lyric,
        CancellationToken cancellationToken = default)
    {
        if (LocalMediaAccess.IsContentUri(audioFilePath))
            throw new UnauthorizedAccessException("此音频文档为只读，无法写入内嵌歌词。");
        if (!File.Exists(audioFilePath))
            throw new FileNotFoundException("本地音频文件不存在。", audioFilePath);

        await Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var track = new ATL.Track(audioFilePath)
                {
                    Lyrics =
                    [
                        new LyricsInfo
                        {
                            Description = "Kugou embedded lyric",
                            UnsynchronizedLyrics = EncodeEmbeddedRawLyric(lyric)
                        }
                    ]
                };

                if (!track.Save())
                    throw new IOException($"写入内嵌歌词失败: {audioFilePath}");
            },
            cancellationToken);
    }

    public static ParsedLyricDocument Parse(string content, string extension) =>
        new(LyricParserRegistry.Parse(content, NormalizeLyricExtension(extension)));

    private static string? FindLyricFile(string directory, string audioFileName, string audioFileNameWithoutExt)
    {
        string[] extensions = [".krc", ".lrc", ".qrc", ".vtt", ".yrc"];
        Func<string?>[] searchPatterns =
        [
            () => extensions.AsValueEnumerable().Select(ext => Path.Combine(directory, audioFileName + ext)).FirstOrDefault(File.Exists),
            () => extensions.AsValueEnumerable().Select(ext => Path.Combine(directory, audioFileNameWithoutExt + ext)).FirstOrDefault(File.Exists),
            () =>
            {
                var allLyricFiles = Directory.GetFiles(directory, "*.*")
                    .AsValueEnumerable().Where(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
                return allLyricFiles.AsValueEnumerable().FirstOrDefault(f =>
                    Path.GetFileNameWithoutExtension(f).ToLowerInvariant()
                        .Contains(audioFileNameWithoutExt.ToLowerInvariant()));
            }
        ];

        foreach (var strategy in searchPatterns)
        {
            var result = strategy();
            if (result != null)
                return result;
        }

        return null;
    }

    private static string? ReadEmbeddedLyrics(string audioFilePath)
    {
        try
        {
            return LocalMediaAccess.ReadTrack(audioFilePath, track => GetEmbeddedLyrics(track.Lyrics));
        }
        catch
        {
            return null;
        }
    }

    private static string? GetEmbeddedLyrics(IList<LyricsInfo>? lyrics)
    {
        if (lyrics == null || lyrics.Count == 0)
            return null;

        foreach (var entry in lyrics)
        {
            if (TryDecodeEmbeddedRawLyric(entry.UnsynchronizedLyrics, out var decodedContent))
                return decodedContent;

            if (entry.SynchronizedLyrics is { Count: > 0 })
            {
                var content = entry.FormatSynch();
                if (!string.IsNullOrWhiteSpace(content))
                    return content;
            }

            if (!string.IsNullOrWhiteSpace(entry.UnsynchronizedLyrics))
                return entry.UnsynchronizedLyrics;
        }

        return null;
    }

    private static string EncodeEmbeddedRawLyric(DownloadedOnlineLyric lyric)
    {
        var extension = NormalizeLyricExtension(lyric.Extension).TrimStart('.');
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes(lyric.Content));
        return $"{EmbeddedRawLyricPrefix}{extension}:{content}";
    }

    private static bool TryDecodeEmbeddedRawLyric(string? value, out string content)
    {
        content = string.Empty;
        if (string.IsNullOrWhiteSpace(value) ||
            !value.StartsWith(EmbeddedRawLyricPrefix, StringComparison.Ordinal))
            return false;

        var payloadStart = value.IndexOf(':', EmbeddedRawLyricPrefix.Length);
        if (payloadStart < 0 || payloadStart == value.Length - 1)
            return false;

        try
        {
            content = Encoding.UTF8.GetString(Convert.FromBase64String(value[(payloadStart + 1)..]));
            return !string.IsNullOrWhiteSpace(content);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string DetectEmbeddedLyricFormat(string content)
    {
        var trimmed = content.TrimStart();
        if (trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("-->", StringComparison.Ordinal))
        {
            return ".vtt";
        }

        if (Regex.IsMatch(content, @"(?m)^\[\d+,\d+\]\("))
            return ".yrc";

        if (Regex.IsMatch(content, @"(?m)^\[\d+,\d+\].*?\(\d+,\d+\)"))
            return ".qrc";

        if (Regex.IsMatch(content, @"(?m)^\[\d+,\d+\]"))
            return ".krc";

        if (Regex.IsMatch(content, @"\[\d{1,3}:\d{2}(?:[.:]\d{1,4})?\]"))
            return ".lrc";

        return ".txt";
    }

    public static string NormalizeLyricExtension(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? ".krc" : value.Trim().ToLowerInvariant();
        return normalized.StartsWith(".", StringComparison.Ordinal) ? normalized : "." + normalized;
    }
}
