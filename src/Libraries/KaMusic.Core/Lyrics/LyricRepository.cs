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
///     歌词加载、解析、缓存与本地内嵌读写仓储。
/// </summary>
public sealed partial class LyricRepository(
    LyricClient lyricClient,
    LyricParseCache? cache = null,
    ILogger<LyricRepository>? logger = null)
{
    private const string EmbeddedRawLyricPrefix = "KUGOU_EMBEDDED_LYRIC:";
    private readonly LyricParseCache _cache = cache ?? LyricParseCache.Default;
    private readonly ILogger<LyricRepository> _logger = logger ?? NullLogger<LyricRepository>.Instance;

    [GeneratedRegex(@"^\[[0-9]+,[0-9]+\]\(", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex YrcLineRegex();

    [GeneratedRegex(@"^\[[0-9]+,[0-9]+\].*?\([0-9]+,[0-9]+\)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex QrcLineRegex();

    [GeneratedRegex(@"^\[[0-9]+,[0-9]+\]", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex KrcLineRegex();

    [GeneratedRegex(@"^[ \t]*\[[0-9]{1,3}:[0-9]{2}(?:[.:][0-9]{1,4})?\]", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex LrcLineRegex();

    [GeneratedRegex(@"\[[0-9]{1,3}:[0-9]{2}(?:[.:][0-9]{1,4})?\]", RegexOptions.CultureInvariant)]
    private static partial Regex LrcTimestampRegex();

    public async Task<ParsedLyricDocument> LoadOnlineAsync(
        string hash,
        string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var searchJson = await lyricClient.SearchLyricAsync(hash, null, name, "no").WaitAsync(cancellationToken);
            if (!TrySelectBestCandidate(searchJson, out var candidate))
                return ParsedLyricDocument.Empty;

            // 缓存键与下载前可确定的请求格式绑定，避免同一候选二次加载时重复请求下载接口。
            var cacheExt = NormalizeLyricExtension(candidate.RequestFormat);
            if (_cache.TryLoadOnline(candidate.Id, candidate.AccessKey, cacheExt, out var cachedLines))
                return new ParsedLyricDocument(cachedLines);

            var lyricResult = await lyricClient.GetLyricAsync(candidate.Id, candidate.AccessKey, candidate.RequestFormat)
                .WaitAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(lyricResult.DecodedContent))
                return ParsedLyricDocument.Empty;

            var resolvedExt = ResolveOnlineLyricExtension(
                cacheExt,
                lyricResult.RawJson,
                lyricResult.DecodedContent);
            var lines = LyricParserRegistry.Parse(lyricResult.DecodedContent, resolvedExt);
            _cache.SaveOnline(candidate.Id, candidate.AccessKey, cacheExt, lines);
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
        if (!TrySelectBestCandidate(searchJson, out var candidate))
            return null;

        var result = await lyricClient.GetLyricAsync(candidate.Id, candidate.AccessKey, candidate.RequestFormat);
        if (string.IsNullOrWhiteSpace(result.DecodedContent))
            return null;

        var resolvedExt = ResolveOnlineLyricExtension(
            NormalizeLyricExtension(candidate.RequestFormat),
            result.RawJson,
            result.DecodedContent);
        return new DownloadedOnlineLyric(result.DecodedContent, resolvedExt);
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
        var normalized = content.AsSpan().TrimStart('\uFEFF');
        var trimmed = normalized.TrimStart();
        if (trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("-->", StringComparison.Ordinal))
        {
            return ".vtt";
        }

        if (YrcLineRegex().IsMatch(normalized))
            return ".yrc";

        if (QrcLineRegex().IsMatch(normalized))
            return ".qrc";

        if (KrcLineRegex().IsMatch(normalized))
            return ".krc";

        if (LrcTimestampRegex().IsMatch(normalized))
            return ".lrc";

        return ".txt";
    }

    public static string NormalizeLyricExtension(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? ".krc" : value.Trim().ToLowerInvariant();
        return normalized.StartsWith(".", StringComparison.Ordinal) ? normalized : "." + normalized;
    }

    private static bool TrySelectBestCandidate(JsonElement searchJson, out OnlineLyricCandidate candidate)
    {
        candidate = default;
        if (searchJson.ValueKind != JsonValueKind.Object ||
            !searchJson.TryGetProperty("candidates", out var candidatesElem) ||
            candidatesElem.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in candidatesElem.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var id = item.TryGetProperty("id", out var idElem) && idElem.ValueKind == JsonValueKind.String
                ? idElem.GetString()
                : null;
            var accessKey = item.TryGetProperty("accesskey", out var keyElem) && keyElem.ValueKind == JsonValueKind.String
                ? keyElem.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(accessKey))
                continue;

            var rawFormat = item.TryGetProperty("fmt", out var fmtElem) && fmtElem.ValueKind == JsonValueKind.String
                ? fmtElem.GetString()?.Trim().TrimStart('.')
                : null;

            candidate = new OnlineLyricCandidate(
                id,
                accessKey,
                string.IsNullOrWhiteSpace(rawFormat) ? "krc" : rawFormat);
            return true;
        }

        return false;
    }

    private static string ResolveOnlineLyricExtension(
        string requestedExt,
        JsonElement downloadJson,
        string decodedContent)
    {
        // 酷狗搜索候选通常不含 fmt，且 /download 会原样回显请求 fmt="krc"；
        // 当 contenttype != 0（如 1=LRC / 2=纯文本）时服务端返回明文，需按实际内容匹配解析器。
        var normalized = decodedContent.AsSpan().TrimStart('\uFEFF');
        var contentType = LyricClient.GetContentType(downloadJson);

        if (requestedExt == ".lrc" || contentType != 0)
        {
            if (KrcLineRegex().IsMatch(normalized))
                return ".krc";
            if (LrcLineRegex().IsMatch(normalized))
                return ".lrc";
            // 仅含 [ti:...]/[ar:...] 等元信息头的空 LRC 不应降级为 .txt，避免把标签渲染为歌词正文。
            return IsMetadataOnlyLyric(normalized) ? ".lrc" : ".txt";
        }

        if (requestedExt == ".krc" && !KrcLineRegex().IsMatch(normalized) && LrcLineRegex().IsMatch(normalized))
            return ".lrc";

        return requestedExt;
    }

    private static bool IsMetadataOnlyLyric(ReadOnlySpan<char> content)
    {
        var hasMetadataLine = false;
        foreach (var range in content.SplitAny("\r\n"))
        {
            var line = content[range].Trim();
            if (line.IsEmpty)
                continue;

            if (!IsMetadataTagLine(line))
                return false;

            hasMetadataLine = true;
        }

        return hasMetadataLine;
    }

    private static bool IsMetadataTagLine(ReadOnlySpan<char> line)
    {
        if (line.Length < 4 || line[0] != '[' || line[^1] != ']')
            return false;

        var colonIndex = line.IndexOf(':');
        if (colonIndex <= 1)
            return false;

        foreach (var c in line[1..colonIndex])
        {
            if (c is not (>= 'a' and <= 'z') and not (>= 'A' and <= 'Z'))
                return false;
        }

        return true;
    }

    private readonly record struct OnlineLyricCandidate(string Id, string AccessKey, string RequestFormat);
}
