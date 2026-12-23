using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Lyrics;
using KugouAvaloniaPlayer.Services;

namespace KugouAvaloniaPlayer.ViewModels;

public sealed record LyricSearchCandidateItem
{
    public required OnlineLyricCandidate Candidate { get; init; }
    public required string Title { get; init; }
    public required string Singer { get; init; }
    public required string FormatLabel { get; init; }
    public required string MetadataSummary { get; init; }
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
    private CancellationTokenSource? _searchCancellation;
    private int _searchVersion;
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
    public ObservableCollection<LyricSearchCandidateItem> Candidates { get; } = new();

    [ObservableProperty]
    public partial string SongKeyword { get; set; } = "";

    [ObservableProperty]
    public partial string SingerKeyword { get; set; } = "";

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
    public partial LyricSearchCandidateItem? SelectedCandidate { get; set; }

    public bool HasResults => !IsSearching && Candidates.Count > 0;

    public bool ShowEmptyState => !IsSearching && Candidates.Count == 0;

    public void StartInitialLoad()
    {
        _ = ExecuteSearchAsync(useSongHash: true);
    }

    [RelayCommand]
    private Task SearchAsync() => ExecuteSearchAsync(useSongHash: false);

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

    private async Task ExecuteSearchAsync(bool useSongHash)
    {
        if (_disposed)
            return;

        var songKeyword = SongKeyword?.Trim() ?? string.Empty;
        var singerKeyword = SingerKeyword?.Trim() ?? string.Empty;
        var hash = useSongHash ? _song.Hash : null;

        if (string.IsNullOrWhiteSpace(hash) &&
            string.IsNullOrWhiteSpace(songKeyword) &&
            string.IsNullOrWhiteSpace(singerKeyword))
        {
            Candidates.Clear();
            SelectedCandidate = null;
            EmptyTitle = "请输入歌名或歌手";
            EmptyDescription = "输入关键词后按 Enter 或点击搜索按钮查找候选歌词。";
            NotifyListStateChanged();
            return;
        }

        CancelActiveSearch();
        var version = ++_searchVersion;
        var cts = new CancellationTokenSource();
        _searchCancellation = cts;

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
            LyricSearchCandidateItem? preferredItem = null;
            foreach (var candidate in rawCandidates)
            {
                var item = LyricSearchCandidateItem.FromCandidate(candidate, currentId);
                Candidates.Add(item);
                if (item.IsCurrent)
                    preferredItem = item;
            }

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

            if (ReferenceEquals(_searchCancellation, cts))
                _searchCancellation = null;
            cts.Dispose();
        }
    }

    private void NotifyListStateChanged()
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    private void CancelActiveSearch()
    {
        var previous = Interlocked.Exchange(ref _searchCancellation, null);
        previous?.Cancel();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelActiveSearch();
    }
}
