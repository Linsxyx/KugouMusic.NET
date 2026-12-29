using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Lyrics;
using KugouAvaloniaPlayer.Services;

namespace KugouAvaloniaPlayer.ViewModels;

public sealed record LyricPreviewLineItem(
    string Timestamp,
    string Content,
    string SecondaryText)
{
    public bool HasSecondaryText => !string.IsNullOrWhiteSpace(SecondaryText);

    public static LyricPreviewLineItem FromParsedLine(ParsedLyricLine line)
    {
        var secondary = !string.IsNullOrWhiteSpace(line.Translation)
            ? line.Translation
            : line.Romanization;
        return new LyricPreviewLineItem(
            FormatTimestamp(line.StartTime),
            line.Content,
            secondary ?? string.Empty);
    }

    private static string FormatTimestamp(double milliseconds)
    {
        if (milliseconds < 0 || double.IsNaN(milliseconds) || double.IsInfinity(milliseconds))
            return "00:00";

        var span = TimeSpan.FromMilliseconds(milliseconds);
        var totalMinutes = (int)span.TotalMinutes;
        return string.Create(CultureInfo.InvariantCulture, $"{totalMinutes:00}:{span.Seconds:00}");
    }
}

public sealed record LyricSearchCandidateItem
{
    public required OnlineLyricCandidate Candidate { get; init; }
    public required string Title { get; init; }
    public required string Singer { get; init; }
    public required string FormatLabel { get; init; }
    public required string MetadataSummary { get; init; }
    public int Score { get; init; }
    public bool HasScore => Score > 0;
    public string ScoreText => Score > 0 ? $"{Score} 分" : string.Empty;
    public double DurationSeconds { get; init; }
    public bool IsCurrent { get; init; }

    public static LyricSearchCandidateItem FromCandidate(OnlineLyricCandidate candidate, string? currentSelectionId)
    {
        var tags = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(candidate.SourceLabel))
            tags.Add(candidate.SourceLabel);
        if (!string.IsNullOrWhiteSpace(candidate.Language))
            tags.Add(candidate.Language);
        if (candidate.HasTranslation)
            tags.Add("含翻译");
        if (candidate.HasRomanization)
            tags.Add("含音译");
        if (!string.IsNullOrWhiteSpace(candidate.Creator) &&
            !string.Equals(candidate.Creator, "热心用户", StringComparison.Ordinal))
            tags.Add($"制作：{candidate.Creator}");

        return new LyricSearchCandidateItem
        {
            Candidate = candidate,
            Title = string.IsNullOrWhiteSpace(candidate.Song) ? "未命名歌词" : candidate.Song,
            Singer = string.IsNullOrWhiteSpace(candidate.Singer) ? "未知歌手" : candidate.Singer,
            FormatLabel = candidate.FormatLabel,
            MetadataSummary = tags.Count > 0 ? string.Join(" · ", tags) : $"ID: {candidate.Id}",
            Score = candidate.Score,
            DurationSeconds = candidate.DurationSeconds,
            IsCurrent = !string.IsNullOrEmpty(currentSelectionId) &&
                        string.Equals(candidate.Id, currentSelectionId, StringComparison.Ordinal)
        };
    }
}

public sealed partial class LyricSearchDialogViewModel : ObservableObject, IDisposable
{
    private readonly SongItem _song;
    private readonly LyricsService _lyricsService;
    private readonly OnlineLyricCandidate? _currentSelection;
    private readonly Action<LyricSearchSelectionResult> _confirmAction;
    private readonly Action _cancelAction;
    private readonly Lock _ctsLock = new();
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _previewCancellation;
    private int _searchVersion;
    private int _previewVersion;
    private bool _disposed;

    public LyricSearchDialogViewModel(
        SongItem song,
        LyricsService lyricsService,
        OnlineLyricCandidate? currentSelection,
        Action<LyricSearchSelectionResult> confirmAction,
        Action cancelAction)
    {
        _song = song;
        _lyricsService = lyricsService;
        _currentSelection = currentSelection;
        _confirmAction = confirmAction;
        _cancelAction = cancelAction;

        Title = "搜索歌词";
        Subtitle = string.IsNullOrWhiteSpace(song.Singer)
            ? song.DisplayTitle
            : $"{song.DisplayTitle} - {song.Singer}";
        SongKeyword = song.DisplayTitle;
        SingerKeyword = song.Singer;
        HasCustomSelection = currentSelection is not null;
    }

    public string Title { get; }
    public string Subtitle { get; }
    public bool HasCustomSelection { get; }
    public AvaloniaList<LyricSearchCandidateItem> Candidates { get; } = new();
    public AvaloniaList<LyricPreviewLineItem> PreviewLines { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSongKeyword))]
    public partial string SongKeyword { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSingerKeyword))]
    public partial string SingerKeyword { get; set; } = "";

    public bool HasSongKeyword => !string.IsNullOrEmpty(SongKeyword);
    public bool HasSingerKeyword => !string.IsNullOrEmpty(SingerKeyword);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(HasResults))]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    public partial string EmptyTitle { get; set; } = "未找到匹配歌词";

    [ObservableProperty]
    public partial string EmptyDescription { get; set; } = "可调整歌名或歌手关键词后重新搜索。";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplySelectedCommand))]
    [NotifyPropertyChangedFor(nameof(HasSelectedCandidate))]
    [NotifyPropertyChangedFor(nameof(PreviewHeaderTitle))]
    [NotifyPropertyChangedFor(nameof(PreviewHeaderMeta))]
    public partial LyricSearchCandidateItem? SelectedCandidate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewLines))]
    [NotifyPropertyChangedFor(nameof(ShowPreviewEmptyState))]
    public partial bool IsPreviewLoading { get; set; }

    [ObservableProperty]
    public partial string PreviewEmptyMessage { get; set; } = "选择左侧候选歌词即可实时预览内容";

    public bool HasResults => !IsSearching && Candidates.Count > 0;
    public bool ShowEmptyState => !IsSearching && Candidates.Count == 0;
    public bool HasSelectedCandidate => SelectedCandidate is not null;
    public bool HasPreviewLines => !IsPreviewLoading && PreviewLines.Count > 0;
    public bool ShowPreviewEmptyState => !IsPreviewLoading && PreviewLines.Count == 0;

    public string PreviewHeaderTitle => SelectedCandidate is { } item
        ? $"{item.Title} - {item.Singer}"
        : "歌词预览";

    public string PreviewHeaderMeta
    {
        get
        {
            if (SelectedCandidate is not { } item)
                return "点击左侧候选版本查看正文、时间轴与翻译";

            var parts = new List<string>(3) { item.FormatLabel };
            if (item.HasScore)
                parts.Add($"评分 {item.Score}");
            if (!string.IsNullOrWhiteSpace(item.MetadataSummary))
                parts.Add(item.MetadataSummary);
            return string.Join(" · ", parts);
        }
    }

    public void StartInitialLoad()
    {
        _ = ExecuteSearchAsync(useSongHash: true);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SearchAsync() => ExecuteSearchAsync(useSongHash: false);

    [RelayCommand]
    private void ClearSongKeyword() => SongKeyword = string.Empty;

    [RelayCommand]
    private void ClearSingerKeyword() => SingerKeyword = string.Empty;

    private bool CanApplySelected() => SelectedCandidate is not null;

    [RelayCommand(CanExecute = nameof(CanApplySelected))]
    private void ApplySelected()
    {
        if (SelectedCandidate is { } item)
            _confirmAction(new LyricSearchSelectionResult(LyricSearchSelectionAction.Apply, item.Candidate));
    }

    [RelayCommand]
    private void ResetToDefault()
    {
        _confirmAction(new LyricSearchSelectionResult(LyricSearchSelectionAction.ResetToDefault));
    }

    [RelayCommand]
    private void Cancel() => _cancelAction();

    partial void OnSelectedCandidateChanged(LyricSearchCandidateItem? value)
    {
        _ = LoadPreviewAsync(value);
    }

    private async Task ExecuteSearchAsync(bool useSongHash)
    {
        if (_disposed)
            return;

        // 任何新搜索（包括空关键词）均先取消在途请求并复位状态，防止旧响应写回列表。
        CancelAndResetToken(ref _searchCancellation);
        var version = ++_searchVersion;

        var songKeyword = SongKeyword?.Trim() ?? string.Empty;
        var singerKeyword = SingerKeyword?.Trim() ?? string.Empty;
        var hash = useSongHash ? _song.Hash : null;

        if (string.IsNullOrWhiteSpace(hash) &&
            string.IsNullOrWhiteSpace(songKeyword) &&
            string.IsNullOrWhiteSpace(singerKeyword))
        {
            IsSearching = false;
            Candidates.Clear();
            SelectedCandidate = null;
            EmptyTitle = "请输入歌名或歌手";
            EmptyDescription = "输入关键词后按 Enter 或点击搜索按钮查找候选歌词。";
            NotifyListStateChanged();
            return;
        }

        var cts = ReplaceToken(ref _searchCancellation);
        if (cts is null)
            return;

        IsSearching = true;
        Candidates.Clear();
        SelectedCandidate = null;
        NotifyListStateChanged();

        try
        {
            var rawCandidates = await _lyricsService.SearchOnlineCandidatesAsync(
                hash,
                songKeyword,
                singerKeyword,
                cts.Token);

            if (_disposed || version != _searchVersion || cts.IsCancellationRequested)
                return;

            var currentId = _currentSelection?.Id;
            var items = new List<LyricSearchCandidateItem>(rawCandidates.Count);
            LyricSearchCandidateItem? preferredItem = null;
            foreach (var candidate in rawCandidates)
            {
                var item = LyricSearchCandidateItem.FromCandidate(candidate, currentId);
                items.Add(item);
                if (item.IsCurrent)
                    preferredItem = item;
            }

            Candidates.AddRange(items);
            SelectedCandidate = preferredItem ?? (Candidates.Count > 0 ? Candidates[0] : null);
            EmptyTitle = "未找到匹配歌词";
            EmptyDescription = "可尝试精简歌名、补充歌手名或切换其他关键词后重新搜索。";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (_disposed || version != _searchVersion)
                return;

            EmptyTitle = "搜索歌词失败";
            EmptyDescription = ex.Message;
        }
        finally
        {
            if (!_disposed && version == _searchVersion)
            {
                IsSearching = false;
                NotifyListStateChanged();
            }

            ReleaseToken(ref _searchCancellation, cts);
        }
    }

    private async Task LoadPreviewAsync(LyricSearchCandidateItem? item)
    {
        if (_disposed)
            return;

        CancelAndResetToken(ref _previewCancellation);
        var version = ++_previewVersion;
        PreviewLines.Clear();

        if (item is null)
        {
            IsPreviewLoading = false;
            PreviewEmptyMessage = "选择左侧候选歌词即可实时预览内容";
            NotifyPreviewStateChanged();
            return;
        }

        var cts = ReplaceToken(ref _previewCancellation);
        if (cts is null)
            return;

        IsPreviewLoading = true;
        NotifyPreviewStateChanged();

        try
        {
            var document = await _lyricsService.PreviewOnlineCandidateAsync(item.Candidate, cts.Token);
            if (_disposed || version != _previewVersion || cts.IsCancellationRequested)
                return;

            if (document.IsEmpty)
            {
                PreviewEmptyMessage = "该版本暂无可解析的歌词内容，建议尝试其他候选版本";
                return;
            }

            var previewItems = new List<LyricPreviewLineItem>(document.Lines.Count);
            foreach (var line in document.Lines)
                previewItems.Add(LyricPreviewLineItem.FromParsedLine(line));

            PreviewLines.AddRange(previewItems);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (_disposed || version != _previewVersion)
                return;

            PreviewEmptyMessage = $"预览加载失败：{ex.Message}";
        }
        finally
        {
            if (!_disposed && version == _previewVersion)
            {
                IsPreviewLoading = false;
                NotifyPreviewStateChanged();
            }

            ReleaseToken(ref _previewCancellation, cts);
        }
    }

    private void NotifyListStateChanged()
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    private void NotifyPreviewStateChanged()
    {
        OnPropertyChanged(nameof(HasPreviewLines));
        OnPropertyChanged(nameof(ShowPreviewEmptyState));
    }

    private CancellationTokenSource? ReplaceToken(ref CancellationTokenSource? slot)
    {
        lock (_ctsLock)
        {
            if (_disposed)
                return null;

            CancelLocked(ref slot);
            var cts = new CancellationTokenSource();
            slot = cts;
            return cts;
        }
    }

    private void CancelAndResetToken(ref CancellationTokenSource? slot)
    {
        lock (_ctsLock)
            CancelLocked(ref slot);
    }

    private void ReleaseToken(ref CancellationTokenSource? slot, CancellationTokenSource cts)
    {
        lock (_ctsLock)
        {
            if (ReferenceEquals(slot, cts))
                slot = null;
            cts.Dispose();
        }
    }

    private static void CancelLocked(ref CancellationTokenSource? slot)
    {
        var previous = slot;
        slot = null;
        if (previous is null)
            return;

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        lock (_ctsLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            CancelLocked(ref _searchCancellation);
            CancelLocked(ref _previewCancellation);
        }
    }
}
