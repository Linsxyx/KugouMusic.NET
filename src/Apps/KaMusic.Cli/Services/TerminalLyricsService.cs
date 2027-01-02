using System.Globalization;
using System.Text;
using KaMusic.Cli.Models;
using KaMusic.Core.Lyrics;
using KuGou.Net.Clients;

namespace KaMusic.Cli.Services;

/// <summary>
///     终端歌词窗口适配层：加载、解析与本地缓存委托至 <see cref="LyricRepository" />，时间轴查找委托至 <see cref="LyricClock" />。
/// </summary>
internal sealed class TerminalLyricsService
{
    private readonly LyricRepository _repository;
    private ParsedLyricDocument _current = ParsedLyricDocument.Empty;
    private ParsedLyricDocument? _formattedForDoc;
    private string? _cachedLrcText;

    public TerminalLyricsService(LyricRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    public TerminalLyricsService(LyricClient lyricClient)
        : this(new LyricRepository(lyricClient))
    {
    }

    public int LineCount => _current.Lines.Count;

    public ParsedLyricLine? GetLineAt(int index)
    {
        var lines = _current.Lines;
        return index >= 0 && index < lines.Count ? lines[index] : null;
    }

    public int FindActiveLineIndex(TimeSpan position, int offsetMs = 0)
    {
        var lines = _current.Lines;
        if (lines.Count == 0)
            return -1;

        var effectiveMs = LyricClock.ApplyOffset(position.TotalMilliseconds, offsetMs);
        return LyricClock.FindActiveLineIndex(lines, effectiveMs);
    }

    public (int Index, string Primary, string? Secondary, double StartMs) GetCurrentLineInfo(
        TimeSpan position,
        TerminalLyricMode mode,
        int offsetMs = 0)
    {
        var lines = _current.Lines;
        if (lines.Count == 0)
            return (-1, string.Empty, null, 0);

        var effectiveMs = LyricClock.ApplyOffset(position.TotalMilliseconds, offsetMs);
        var idx = LyricClock.FindActiveLineIndex(lines, effectiveMs);
        if (idx < 0 || idx >= lines.Count)
            return (-1, string.Empty, null, 0);

        var line = lines[idx];
        return (idx, line.Content, ResolveSecondary(line, mode), line.StartTime);
    }

    public void Clear()
    {
        _current = ParsedLyricDocument.Empty;
        _formattedForDoc = null;
        _cachedLrcText = null;
    }

    internal void SetDocumentForTest(ParsedLyricDocument document)
    {
        _current = document ?? ParsedLyricDocument.Empty;
        _formattedForDoc = null;
        _cachedLrcText = null;
    }

    /// <summary>
    ///     将当前已解析歌词格式化为标准 LRC 文本（供 Linux MPRIS xesam:asText 与 IPC 暴露给状态栏/歌词组件）。
    /// </summary>
    public string? FormatAsLrc()
    {
        var doc = _current;
        if (ReferenceEquals(doc, _formattedForDoc))
            return _cachedLrcText;

        var lines = doc.Lines;
        if (lines.Count == 0)
        {
            _formattedForDoc = doc;
            _cachedLrcText = null;
            return null;
        }

        var sb = new StringBuilder(lines.Count * 32);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.Content))
                continue;

            var ms = Math.Max(0, line.StartTime);
            var ts = TimeSpan.FromMilliseconds(ms);
            var minutes = (int)ts.TotalMinutes;
            var seconds = ts.Seconds;
            var centiseconds = ts.Milliseconds / 10;
            var tag = string.Create(CultureInfo.InvariantCulture, $"[{minutes:00}:{seconds:00}.{centiseconds:00}]");
            sb.Append(tag).AppendLine(line.Content.Trim());
            if (!string.IsNullOrWhiteSpace(line.Translation))
                sb.Append(tag).AppendLine(line.Translation.Trim());
        }

        var formatted = sb.Length > 0 ? sb.ToString().TrimEnd() : null;
        _formattedForDoc = doc;
        _cachedLrcText = formatted;
        return formatted;
    }

    public async Task LoadSongLyricsAsync(TerminalSongItem song, CancellationToken cancellationToken = default)
    {
        _current = ParsedLyricDocument.Empty;
        if (song.IsLocalFile && !string.IsNullOrWhiteSpace(song.LocalFilePath))
        {
            var localDoc = await _repository.LoadLocalAsync(song.LocalFilePath, cancellationToken).ConfigureAwait(false);
            if (!localDoc.IsEmpty)
            {
                _current = localDoc;
                return;
            }
        }

        var searchHash = song.IsLocalFile || song.IsRemoteStream ? "" : song.Hash;
        await LoadOnlineLyricsAsync(searchHash, $"{song.Singer} - {song.Name}".Trim(' ', '-'), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task LoadOnlineLyricsAsync(string hash, string name, CancellationToken cancellationToken = default)
    {
        _current = ParsedLyricDocument.Empty;
        try
        {
            _current = await _repository.LoadOnlineAsync(hash, name, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _current = ParsedLyricDocument.Empty;
        }
    }

    public IReadOnlyList<string> GetWindow(TimeSpan position, TerminalLyricMode mode, int offsetMs = 0)
    {
        var lines = _current.Lines;
        if (lines.Count == 0)
            return ["无歌词数据"];

        var effectiveMs = LyricClock.ApplyOffset(position.TotalMilliseconds, offsetMs);
        var currentIndex = LyricClock.FindActiveLineIndex(lines, effectiveMs);
        var window = new List<string>(7);

        for (var offset = -3; offset <= 3; offset++)
        {
            var index = currentIndex + offset;
            if (index < 0 || index >= lines.Count)
            {
                window.Add("");
                continue;
            }

            var prefix = offset == 0 ? "> " : "  ";
            window.Add(prefix + BuildLine(lines[index], mode));
        }

        return window;
    }

    /// <summary>
    ///     获取带主副行与逐字进度的歌词窗口，用于侧栏和沉浸页。
    /// </summary>
    public IReadOnlyList<TerminalLyricLineView> GetRichWindow(
        TimeSpan position,
        TerminalLyricMode mode,
        int radius = 4,
        int offsetMs = 0)
    {
        var lines = _current.Lines;
        if (lines.Count == 0)
            return [];

        var effectiveMs = LyricClock.ApplyOffset(position.TotalMilliseconds, offsetMs);
        var currentIndex = LyricClock.FindActiveLineIndex(lines, effectiveMs);
        return BuildRichWindow(lines, currentIndex, currentIndex, selectedIndex: -1, effectiveMs, mode, radius);
    }

    /// <summary>
    ///     获取以手动浏览行为中心的歌词窗口（支持沉浸页上下滚动歌词并按 Enter 跳转）。
    /// </summary>
    public IReadOnlyList<TerminalLyricLineView> GetRichWindowCenteredAt(
        int centerIndex,
        TimeSpan position,
        TerminalLyricMode mode,
        int radius = 5,
        int offsetMs = 0)
    {
        var lines = _current.Lines;
        if (lines.Count == 0)
            return [];

        var clampedCenter = Math.Clamp(centerIndex, 0, lines.Count - 1);
        var effectiveMs = LyricClock.ApplyOffset(position.TotalMilliseconds, offsetMs);
        var activeIndex = LyricClock.FindActiveLineIndex(lines, effectiveMs);
        return BuildRichWindow(lines, clampedCenter, activeIndex, clampedCenter, effectiveMs, mode, radius);
    }

    private static IReadOnlyList<TerminalLyricLineView> BuildRichWindow(
        IReadOnlyList<ParsedLyricLine> lines,
        int centerIndex,
        int activeIndex,
        int selectedIndex,
        double effectiveMs,
        TerminalLyricMode mode,
        int radius)
    {
        var result = new List<TerminalLyricLineView>(radius * 2 + 1);
        for (var offset = -radius; offset <= radius; offset++)
        {
            var index = centerIndex + offset;
            if (index < 0 || index >= lines.Count)
            {
                result.Add(new TerminalLyricLineView { Offset = offset, Primary = "" });
                continue;
            }

            var line = lines[index];
            var isCurrent = index == activeIndex;
            var isSelected = index == selectedIndex;

            result.Add(new TerminalLyricLineView
            {
                LineIndex = index,
                StartTimeMs = line.StartTime,
                Offset = offset,
                IsCurrent = isCurrent,
                IsSelected = isSelected,
                Primary = line.Content,
                Secondary = ResolveSecondary(line, mode),
                Words = isCurrent ? BuildWordProgress(line, effectiveMs) : []
            });
        }

        return result;
    }

    private static string? ResolveSecondary(ParsedLyricLine line, TerminalLyricMode mode) =>
        mode switch
        {
            TerminalLyricMode.Translation => EmptyToNull(line.Translation),
            TerminalLyricMode.Romanization => EmptyToNull(line.Romanization),
            TerminalLyricMode.Combined => EmptyToNull(string.Join(" · ",
                new[] { line.Translation, line.Romanization }.Where(x => !string.IsNullOrWhiteSpace(x)))),
            _ => null
        };

    private static IReadOnlyList<(string Text, float Progress)> BuildWordProgress(ParsedLyricLine line, double currentMs)
    {
        if (line.Words.Count == 0)
            return [];

        var words = new List<(string Text, float Progress)>(line.Words.Count);
        foreach (var word in line.Words)
        {
            var progress = word.Duration <= 0
                ? currentMs >= word.StartTime ? 1f : 0f
                : (float)Math.Clamp((currentMs - word.StartTime) / word.Duration, 0.0, 1.0);
            words.Add((word.Text, progress));
        }

        return words;
    }

    private static string? EmptyToNull(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string BuildLine(ParsedLyricLine line, TerminalLyricMode mode)
    {
        return mode switch
        {
            TerminalLyricMode.Translation when !string.IsNullOrWhiteSpace(line.Translation) =>
                $"{line.Content} / {line.Translation}",
            TerminalLyricMode.Romanization when !string.IsNullOrWhiteSpace(line.Romanization) =>
                $"{line.Content} / {line.Romanization}",
            TerminalLyricMode.Combined => string.Join(" / ",
                new[] { line.Content, line.Translation, line.Romanization }.Where(x => !string.IsNullOrWhiteSpace(x))),
            _ => line.Content
        };
    }
}
