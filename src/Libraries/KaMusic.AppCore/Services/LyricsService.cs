using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ZLinq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ATL;
using AvaloniaLyrics;
using Avalonia.Collections;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Services.LyricsParsing;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services;

public sealed record DownloadedOnlineLyric(string Content, string Extension);

public class LyricsService(LyricClient lyricClient, ILogger<LyricsService> logger)
{
    private const string EmbeddedRawLyricPrefix = "KUGOU_EMBEDDED_LYRIC:";
    private readonly Lock _loadLock = new();
    private long _loadGeneration;
    private LyricLineViewModel? _currentActiveLine;
    public AvaloniaList<LyricLineViewModel> LyricLines { get; } = new();
    public AvaloniaList<LyricLine> RenderLyricLines { get; } = new();
    public int CurrentLyricIndex { get; private set; } = -1;

    public void Clear() => BeginLoad();

    private long BeginLoad()
    {
        lock (_loadLock)
        {
            var generation = ++_loadGeneration;
            ClearLines(generation);
            return generation;
        }
    }

    private void ClearLines(long generation)
    {
        _currentActiveLine = null;
        CurrentLyricIndex = -1;
        LyricLines.Clear();
        if (generation == _loadGeneration)
            RenderLyricLines.Clear();
    }

    public LyricLineViewModel? SyncLyrics(double currentMs)
    {
        if (LyricLines.Count == 0)
        {
            CurrentLyricIndex = -1;
            return null;
        }

        int left = 0, right = LyricLines.Count - 1, resultIndex = 0;

        if (currentMs < LyricLines[0].StartTime) resultIndex = 0;
        else if (currentMs >= LyricLines[^1].StartTime) resultIndex = LyricLines.Count - 1;
        else
            while (left <= right)
            {
                var mid = left + (right - left) / 2;
                if (LyricLines[mid].StartTime <= currentMs)
                {
                    resultIndex = mid;
                    left = mid + 1;
                }
                else
                {
                    right = mid - 1;
                }
            }

        var activeLine = LyricLines[resultIndex];
        CurrentLyricIndex = resultIndex;

        if (_currentActiveLine != activeLine)
        {
            if (_currentActiveLine != null) _currentActiveLine.IsActive = false;
            activeLine.IsActive = true;
            _currentActiveLine = activeLine;
        }

        return activeLine;
    }

    public LyricLineViewModel? GetLineAt(int index)
    {
        return index >= 0 && index < LyricLines.Count ? LyricLines[index] : null;
    }

    public async Task LoadOnlineLyricsAsync(string hash, string name, CancellationToken cancellationToken = default)
    {
        var generation = BeginLoad();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var searchJson = await lyricClient.SearchLyricAsync(hash, null, name, "no").WaitAsync(cancellationToken);
            if (generation != Volatile.Read(ref _loadGeneration)) return;
            if (!searchJson.TryGetProperty("candidates", out var candidatesElem) ||
                candidatesElem.ValueKind != JsonValueKind.Array) return;

            var candidates = candidatesElem.EnumerateArray().AsValueEnumerable().ToList();
            if (candidates.Count == 0) return;

            var bestMatch = candidates.AsValueEnumerable().First();
            var id = bestMatch.GetProperty("id").GetString();
            var key = bestMatch.GetProperty("accesskey").GetString();
            var fmt = bestMatch.TryGetProperty("fmt", out var f) ? f.GetString() ?? "krc" : "krc";
            var ext = NormalizeLyricExtension(fmt);

            if (id != null && key != null)
            {
                if (PersistentLyricParseCache.TryLoadOnline(id, key, ext, out var cachedLines))
                {
                    var lines = cachedLines.AsValueEnumerable().Select(ToLyricLineViewModel).ToList();
                    AddLyricLines(lines, generation, cancellationToken);
                    return;
                }

                var lyricResult = await lyricClient.GetLyricAsync(id, key, fmt).WaitAsync(cancellationToken);
                if (generation != Volatile.Read(ref _loadGeneration)) return;
                if (!string.IsNullOrEmpty(lyricResult.DecodedContent))
                {
                    var lines = ParseLyricContent(lyricResult.DecodedContent, ext);
                    PersistentLyricParseCache.SaveOnline(id, key, ext, lines.AsValueEnumerable().Select(ToParsedLyricLine).ToList());
                    AddLyricLines(lines, generation, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "获取在线歌词失败");
        }
    }

    public async Task<DownloadedOnlineLyric?> DownloadOnlineLyricAsync(string hash, string name)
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
                var track = new Track(audioFilePath)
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

    public async Task LoadLocalLyricsAsync(string audioFilePath, CancellationToken cancellationToken = default)
    {
        var generation = BeginLoad();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<LyricLineViewModel> lines;
            string? lyricFilePath = null;
            if (!LocalMediaAccess.IsContentUri(audioFilePath) && Path.GetDirectoryName(audioFilePath) is { } directory)
                lyricFilePath = FindLyricFile(directory, Path.GetFileName(audioFilePath),
                    Path.GetFileNameWithoutExtension(audioFilePath));
            if (lyricFilePath != null)
            {
                var ext = Path.GetExtension(lyricFilePath).ToLowerInvariant();
                if (PersistentLyricParseCache.TryLoadLocalFile(lyricFilePath, ext, out var cachedLines))
                {
                    lines = cachedLines.AsValueEnumerable().Select(ToLyricLineViewModel).ToList();
                }
                else
                {
                    lines = await ParseLyricFileAsync(lyricFilePath, ext, cancellationToken);
                    PersistentLyricParseCache.SaveLocalFile(lyricFilePath, ext, lines.AsValueEnumerable().Select(ToParsedLyricLine).ToList());
                }
            }
            else
            {
                var embeddedLyrics = await Task.Run(() => ReadEmbeddedLyrics(audioFilePath), cancellationToken);
                if (string.IsNullOrWhiteSpace(embeddedLyrics))
                    return;

                var ext = DetectEmbeddedLyricFormat(embeddedLyrics);
                if (PersistentLyricParseCache.TryLoadEmbedded(audioFilePath, ext, embeddedLyrics, out var cachedLines))
                {
                    lines = cachedLines.AsValueEnumerable().Select(ToLyricLineViewModel).ToList();
                }
                else
                {
                    lines = ParseLyricContent(embeddedLyrics, ext);
                    PersistentLyricParseCache.SaveEmbedded(
                        audioFilePath,
                        ext,
                        embeddedLyrics,
                        lines.AsValueEnumerable().Select(ToParsedLyricLine).ToList());
                }
            }

            AddLyricLines(lines, generation, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载本地歌词失败");
        }
    }

    private string? FindLyricFile(string directory, string audioFileName, string audioFileNameWithoutExt)
    {
        var extensions = new[] { ".krc", ".lrc", ".qrc", ".vtt", ".yrc" };
        var searchPatterns = new List<Func<string?>>
        {
            () => extensions.AsValueEnumerable().Select(ext => Path.Combine(directory, audioFileName + ext)).FirstOrDefault(File.Exists),
            () => extensions.AsValueEnumerable().Select(ext => Path.Combine(directory, audioFileNameWithoutExt + ext))
                .FirstOrDefault(File.Exists),
            () =>
            {
                var allLyricFiles = Directory.GetFiles(directory, "*.*")
                    .AsValueEnumerable().Where(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
                return allLyricFiles.AsValueEnumerable().FirstOrDefault(f =>
                    Path.GetFileNameWithoutExtension(f).ToLowerInvariant()
                        .Contains(audioFileNameWithoutExt.ToLowerInvariant()));
            }
        };

        foreach (var strategy in searchPatterns)
        {
            var result = strategy();
            if (result != null) return result;
        }

        return null;
    }

    private async Task<List<LyricLineViewModel>> ParseLyricFileAsync(string filePath, string ext, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(filePath, cancellationToken);
        return LyricParserRegistry.Parse(content, ext);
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

    private static string DetectEmbeddedLyricFormat(string content)
    {
        var trimmed = content.TrimStart();
        if (trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("-->", StringComparison.Ordinal))
        {
            return ".vtt";
        }

        if (Regex.IsMatch(content, @"(?m)^\[\d+,\d+\]\("))
        {
            return ".yrc";
        }

        if (Regex.IsMatch(content, @"(?m)^\[\d+,\d+\].*?\(\d+,\d+\)"))
            return ".qrc";

        if (Regex.IsMatch(content, @"(?m)^\[\d+,\d+\]"))
            return ".krc";

        if (Regex.IsMatch(content, @"\[\d{1,3}:\d{2}(?:[.:]\d{1,4})?\]"))
            return ".lrc";

        return ".txt";
    }

    private static string NormalizeLyricExtension(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? ".krc" : value.Trim().ToLowerInvariant();
        return normalized.StartsWith(".", StringComparison.Ordinal) ? normalized : "." + normalized;
    }

    private static List<LyricLineViewModel> ParseLyricContent(string content, string ext)
    {
        return LyricParserRegistry.Parse(content, ext);
    }

    private void AddLyricLines(List<LyricLineViewModel> lines, long generation, CancellationToken cancellationToken)
    {
        var renderLines = lines.AsValueEnumerable().Select(ConvertToRenderLine).ToArray();
        lock (_loadLock)
        {
            if (generation != Volatile.Read(ref _loadGeneration) || cancellationToken.IsCancellationRequested)
                return;

            // 集合通知可能同步触发下一次切歌。
            ClearLines(generation);
            if (generation == _loadGeneration)
                LyricLines.AddRange(lines);
            if (generation == _loadGeneration)
                RenderLyricLines.AddRange(renderLines);
        }
    }

    private static LyricLine ConvertToRenderLine(LyricLineViewModel line)
    {
        return new LyricLine
        {
            Text = line.Content,
            Translation = string.IsNullOrWhiteSpace(line.Translation) ? null : line.Translation,
            Romanization = string.IsNullOrWhiteSpace(line.Romanization) ? null : line.Romanization,
            Start = TimeSpan.FromMilliseconds(line.StartTime),
            Duration = TimeSpan.FromMilliseconds(line.Duration),
            Words = line.Words.AsValueEnumerable().Select(ConvertToRenderWord).ToArray(),
            TranslationWords = line.TranslationWords.AsValueEnumerable().Select(ConvertToRenderWord).ToArray()
        };
    }

    private static LyricWord ConvertToRenderWord(LyricWordViewModel word)
    {
        return new LyricWord
        {
            Text = word.Text,
            Start = TimeSpan.FromMilliseconds(word.StartTime),
            Duration = TimeSpan.FromMilliseconds(word.Duration)
        };
    }

    private static ParsedLyricLine ToParsedLyricLine(LyricLineViewModel line)
    {
        return new ParsedLyricLine
        {
            Content = line.Content,
            Translation = line.Translation,
            Romanization = line.Romanization,
            StartTime = line.StartTime,
            Duration = line.Duration,
            HasWordLevelTranslation = line.HasWordLevelTranslation,
            IsKrcWordLevel = line.IsKrcWordLevel,
            Words = line.Words.AsValueEnumerable().Select(ToParsedLyricWord).ToList(),
            TranslationWords = line.TranslationWords.AsValueEnumerable().Select(ToParsedLyricWord).ToList()
        };
    }

    private static ParsedLyricWord ToParsedLyricWord(LyricWordViewModel word)
    {
        return new ParsedLyricWord
        {
            Text = word.Text,
            StartTime = word.StartTime,
            Duration = word.Duration
        };
    }

    private static LyricLineViewModel ToLyricLineViewModel(ParsedLyricLine line)
    {
        var viewModel = new LyricLineViewModel
        {
            Content = line.Content,
            Translation = line.Translation,
            Romanization = line.Romanization,
            StartTime = line.StartTime,
            Duration = line.Duration,
            HasWordLevelTranslation = line.HasWordLevelTranslation,
            IsKrcWordLevel = line.IsKrcWordLevel,
            IsActive = false
        };

        foreach (var word in line.Words)
            viewModel.Words.Add(ToLyricWordViewModel(word));

        foreach (var word in line.TranslationWords)
            viewModel.TranslationWords.Add(ToLyricWordViewModel(word));

        return viewModel;
    }

    private static LyricWordViewModel ToLyricWordViewModel(ParsedLyricWord word)
    {
        return new LyricWordViewModel
        {
            Text = word.Text,
            StartTime = word.StartTime,
            Duration = word.Duration
        };
    }
}
