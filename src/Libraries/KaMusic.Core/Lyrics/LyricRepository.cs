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
    ILogger<LyricRepository>? logger = null,
    SearchClient? searchClient = null)
{
    private const string EmbeddedRawLyricPrefix = "KUGOU_EMBEDDED_LYRIC:";
    private const int MaxCandidateResults = 20;
    private const int MaxFallbackSongs = 3;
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

            return await LoadOnlineCandidateCoreAsync(candidate, cancellationToken);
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

    public async Task<ParsedLyricDocument> LoadOnlineCandidateAsync(
        OnlineLyricCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        if (!candidate.IsValid)
            return ParsedLyricDocument.Empty;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await LoadOnlineCandidateCoreAsync(candidate, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "按候选加载在线歌词失败: {CandidateId}", candidate.Id);
            return ParsedLyricDocument.Empty;
        }
    }

    /// <summary>
    ///     搜索酷狗全部候选歌词版本（man=yes）。当仅按关键词搜索无结果时，自动尝试规范化格式并通过歌曲搜索并发聚合候选。
    /// </summary>
    public async Task<IReadOnlyList<OnlineLyricCandidate>> SearchOnlineCandidatesAsync(
        string? hash,
        string? songName,
        string? singerName = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<OnlineLyricCandidate>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var queriedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keyword = CombineSingerAndSong(songName, singerName, " - ");

        if (!string.IsNullOrWhiteSpace(hash))
        {
            var trimmedHash = hash.Trim();
            queriedHashes.Add(trimmedHash);
            var byHash = await lyricClient.SearchLyricAsync(trimmedHash, null, keyword, "yes")
                .WaitAsync(cancellationToken);
            AppendCandidates(byHash, results, seenIds);
            if (results.Count > 0)
                return results;
        }

        if (string.IsNullOrWhiteSpace(keyword))
            return results;

        var byKeyword = await lyricClient.SearchLyricAsync(string.Empty, null, keyword, "yes")
            .WaitAsync(cancellationToken);
        AppendCandidates(byKeyword, results, seenIds);

        // 酷狗纯关键词歌词接口偏好 "歌手 - 歌名" 格式，单框空格输入时尝试转换为连字符格式。
        if (results.Count == 0 && TryBuildHyphenatedKeyword(songName, singerName, out var hyphenated))
        {
            var byHyphenated = await lyricClient.SearchLyricAsync(string.Empty, null, hyphenated, "yes")
                .WaitAsync(cancellationToken);
            AppendCandidates(byHyphenated, results, seenIds);
        }

        // 部分曲目在无 hash 时纯关键词歌词接口仍返回空，回退歌曲搜索拿 hash 并发聚合多版本候选。
        if (results.Count == 0 && searchClient is not null)
        {
            var songQuery = CombineSingerAndSong(songName, singerName, " ");
            if (!string.IsNullOrWhiteSpace(songQuery))
            {
                var songs = await searchClient.SearchAsync(songQuery, page: 1, pageSize: 5)
                    .WaitAsync(cancellationToken);
                var fallbackTargets = new List<(string Hash, string Keyword)>(MaxFallbackSongs);
                foreach (var song in songs)
                {
                    if (fallbackTargets.Count >= MaxFallbackSongs)
                        break;
                    if (string.IsNullOrWhiteSpace(song.Hash) || !queriedHashes.Add(song.Hash.Trim()))
                        continue;

                    // SongInfo.Name 来自 FileName，常已带 "歌手 - 歌名" 前缀，需先归一化避免拼接重复歌手名。
                    var normalizedTitle = KaMusic.Core.Contracts.Track.NormalizeDisplayTitle(song.Name, song.Singer);
                    var candidateKeyword = CombineSingerAndSong(normalizedTitle, song.Singer, " - ");
                    fallbackTargets.Add((song.Hash.Trim(), candidateKeyword));
                }

                if (fallbackTargets.Count > 0)
                {
                    var tasks = fallbackTargets.Select(target =>
                        SearchFallbackSongLyricsAsync(target.Hash, target.Keyword, cancellationToken)).ToArray();
                    var fallbackResponses = await Task.WhenAll(tasks);
                    foreach (var response in fallbackResponses)
                    {
                        if (response is { } json)
                            AppendCandidates(json, results, seenIds);
                    }
                }
            }
        }

        return results;
    }

    private async Task<JsonElement?> SearchFallbackSongLyricsAsync(
        string songHash,
        string keyword,
        CancellationToken cancellationToken)
    {
        try
        {
            return await lyricClient.SearchLyricAsync(songHash, null, keyword, "yes")
                .WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "回退歌曲歌词搜索失败: {Hash}", songHash);
            return null;
        }
    }

    public async Task<DownloadedOnlineLyric?> DownloadOnlineAsync(string hash, string name)
    {
        var searchJson = await lyricClient.SearchLyricAsync(hash, null, name, "no");
        if (!TrySelectBestCandidate(searchJson, out var candidate))
            return null;

        return await DownloadOnlineCandidateAsync(candidate);
    }

    public async Task<DownloadedOnlineLyric?> DownloadOnlineCandidateAsync(
        OnlineLyricCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        if (!candidate.IsValid)
            return null;

        var requestFormat = NormalizeRequestFormat(candidate.RequestFormat);
        var result = await lyricClient.GetLyricAsync(candidate.Id, candidate.AccessKey, requestFormat)
            .WaitAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(result.DecodedContent))
            return null;

        var resolvedExt = ResolveOnlineLyricExtension(
            NormalizeLyricExtension(requestFormat),
            result.RawJson,
            result.DecodedContent);
        return new DownloadedOnlineLyric(result.DecodedContent, resolvedExt);
    }

    private async Task<ParsedLyricDocument> LoadOnlineCandidateCoreAsync(
        OnlineLyricCandidate candidate,
        CancellationToken cancellationToken)
    {
        var requestFormat = NormalizeRequestFormat(candidate.RequestFormat);
        // 缓存键与下载前可确定的请求格式绑定，避免同一候选二次加载时重复请求下载接口。
        var cacheExt = NormalizeLyricExtension(requestFormat);
        var cachedLines = await Task.Run(
            () => _cache.TryLoadOnline(candidate.Id, candidate.AccessKey, cacheExt, out var hit) ? hit : null,
            cancellationToken);
        if (cachedLines is not null)
            return new ParsedLyricDocument(cachedLines);

        var downloaded = await DownloadOnlineCandidateAsync(candidate, cancellationToken);
        if (downloaded is null)
            return ParsedLyricDocument.Empty;

        var lines = LyricParserRegistry.Parse(downloaded.Content, downloaded.Extension);
        _cache.SaveOnline(candidate.Id, candidate.AccessKey, cacheExt, lines);
        return new ParsedLyricDocument(lines);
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

    private static bool TryGetCandidatesArray(JsonElement searchJson, out JsonElement candidatesElem)
    {
        candidatesElem = default;
        return searchJson.ValueKind == JsonValueKind.Object &&
               searchJson.TryGetProperty("candidates", out candidatesElem) &&
               candidatesElem.ValueKind == JsonValueKind.Array;
    }

    private static bool TrySelectBestCandidate(JsonElement searchJson, out OnlineLyricCandidate candidate)
    {
        candidate = null!;
        if (!TryGetCandidatesArray(searchJson, out var candidatesElem))
            return false;

        foreach (var item in candidatesElem.EnumerateArray())
        {
            if (TryParseCandidate(item, out candidate))
                return true;
        }

        return false;
    }

    private static void AppendCandidates(
        JsonElement searchJson,
        List<OnlineLyricCandidate> target,
        HashSet<string> seenIds)
    {
        if (!TryGetCandidatesArray(searchJson, out var candidatesElem))
            return;

        foreach (var item in candidatesElem.EnumerateArray())
        {
            if (target.Count >= MaxCandidateResults)
                break;
            if (TryParseCandidate(item, out var candidate) && seenIds.Add(candidate.Id))
                target.Add(candidate);
        }
    }

    private static bool TryParseCandidate(JsonElement item, out OnlineLyricCandidate candidate)
    {
        candidate = null!;
        if (item.ValueKind != JsonValueKind.Object)
            return false;

        var id = GetOptionalString(item, "id");
        var accessKey = GetOptionalString(item, "accesskey");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(accessKey))
            return false;

        var rawFormat = GetOptionalString(item, "fmt")?.Trim().TrimStart('.');
        var transUid = GetOptionalString(item, "transuid");
        var soundUid = GetOptionalString(item, "sounduid");

        candidate = new OnlineLyricCandidate
        {
            Id = id.Trim(),
            AccessKey = accessKey.Trim(),
            RequestFormat = NormalizeRequestFormat(rawFormat),
            Song = GetOptionalString(item, "song") ?? string.Empty,
            Singer = GetOptionalString(item, "singer") ?? string.Empty,
            DurationMs = GetOptionalInt64(item, "duration"),
            Creator = GetOptionalString(item, "nickname") ?? string.Empty,
            ProductFrom = GetOptionalString(item, "product_from") ?? string.Empty,
            Score = (int)GetOptionalInt64(item, "score"),
            ContentType = LyricClient.GetContentType(item),
            Language = GetOptionalString(item, "language") ?? string.Empty,
            HasTranslation = (!string.IsNullOrWhiteSpace(transUid) && transUid != "0") ||
                             !string.IsNullOrWhiteSpace(GetOptionalString(item, "transname")),
            HasRomanization = (!string.IsNullOrWhiteSpace(soundUid) && soundUid != "0") ||
                              !string.IsNullOrWhiteSpace(GetOptionalString(item, "soundname"))
        };
        return true;
    }

    private static string NormalizeRequestFormat(string? format)
    {
        var normalized = format?.Trim().TrimStart('.');
        return string.IsNullOrWhiteSpace(normalized) ? "krc" : normalized;
    }

    private static string CombineSingerAndSong(string? songName, string? singerName, string separator)
    {
        var song = songName?.Trim() ?? string.Empty;
        var singer = singerName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(song))
            return singer;
        if (string.IsNullOrEmpty(singer))
            return song;
        return $"{singer}{separator}{song}";
    }

    private static bool TryBuildHyphenatedKeyword(string? songName, string? singerName, out string hyphenated)
    {
        hyphenated = string.Empty;
        if (!string.IsNullOrWhiteSpace(singerName) || string.IsNullOrWhiteSpace(songName))
            return false;

        var trimmed = songName.Trim();
        if (trimmed.Contains('-', StringComparison.Ordinal))
            return false;

        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            return false;

        hyphenated = $"{parts[0]} - {string.Join(' ', parts[1..])}";
        return true;
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static long GetOptionalInt64(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var value))
            return 0;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), out var number) => number,
            _ => 0
        };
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
}
