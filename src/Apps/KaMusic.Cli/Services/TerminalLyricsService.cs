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

    public TerminalLyricsService(LyricRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    public TerminalLyricsService(LyricClient lyricClient)
        : this(new LyricRepository(lyricClient))
    {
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

    public IReadOnlyList<string> GetWindow(TimeSpan position, TerminalLyricMode mode)
    {
        var lines = _current.Lines;
        if (lines.Count == 0)
            return ["无歌词数据"];

        var currentMs = position.TotalMilliseconds;
        var currentIndex = LyricClock.FindActiveLineIndex(lines, currentMs);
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
    public IReadOnlyList<TerminalLyricLineView> GetRichWindow(TimeSpan position, TerminalLyricMode mode, int radius = 4)
    {
        var lines = _current.Lines;
        if (lines.Count == 0)
            return [];

        var currentMs = position.TotalMilliseconds;
        var currentIndex = LyricClock.FindActiveLineIndex(lines, currentMs);
        var result = new List<TerminalLyricLineView>(radius * 2 + 1);

        for (var offset = -radius; offset <= radius; offset++)
        {
            var index = currentIndex + offset;
            if (index < 0 || index >= lines.Count)
            {
                result.Add(new TerminalLyricLineView { Offset = offset, Primary = "" });
                continue;
            }

            var line = lines[index];
            var secondary = mode switch
            {
                TerminalLyricMode.Translation => EmptyToNull(line.Translation),
                TerminalLyricMode.Romanization => EmptyToNull(line.Romanization),
                TerminalLyricMode.Combined => EmptyToNull(string.Join(" · ",
                    new[] { line.Translation, line.Romanization }.Where(x => !string.IsNullOrWhiteSpace(x)))),
                _ => null
            };

            result.Add(new TerminalLyricLineView
            {
                Offset = offset,
                IsCurrent = offset == 0,
                Primary = line.Content,
                Secondary = secondary,
                Words = offset == 0 ? BuildWordProgress(line, currentMs) : []
            });
        }

        return result;
    }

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
