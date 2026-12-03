using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Services;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;

// 播放历史页下半部分：按天分组的时间线（分页懒加载）以及歌曲行上的播放 / 删除等操作。

namespace KugouAvaloniaPlayer.ViewModels;

public partial class HistoryViewModel
{
    private readonly ConditionalWeakTable<SongItem, string> _songKeys = new();
    private Dictionary<DateOnly, DailyListening> _dailyLookup = new();
    private TimelineCursor? _nextCursor;
    private DateOnly? _lastTimelineDay;

    /// <summary>时间线条目：<see cref="HistoryDayHeaderItem" /> 与 <see cref="HistorySongRowItem" /> 交替。</summary>
    public AvaloniaList<object> TimelineItems { get; } = new();

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool HasMoreTimeline { get; set; }

    private void ResetTimeline(TimelinePage page, IReadOnlyList<DailyListening> daily)
    {
        _dailyLookup = daily.ToDictionary(static d => d.Day);
        _lastTimelineDay = null;
        TimelineItems.Clear();
        AppendTimeline(page);
    }

    private void AppendTimeline(TimelinePage page)
    {
        var today = Today;
        var current = _playback.CurrentPlayingSong;
        var items = new List<object>(page.Items.Count + 4);
        foreach (var entry in page.Items)
        {
            if (_lastTimelineDay != entry.Day)
            {
                _lastTimelineDay = entry.Day;
                items.Add(new HistoryDayHeaderItem(entry.Day, ListeningFormat.DayTitle(entry.Day, today),
                    BuildDayCaption(entry.Day)));
            }

            var song = ListeningTrackMapper.ToSongItem(entry.Song);
            song.IsPlaying = current != null && song == current;
            _songKeys.AddOrUpdate(song, entry.Song.SongKey);
            items.Add(new HistorySongRowItem(
                entry.Song.SongKey,
                song,
                entry.LastPlayedAt.ToLocalTime().ToString("HH:mm"),
                entry.Plays > 1 ? $"×{entry.Plays}" : ""));
        }

        TimelineItems.AddRange(items);
        _nextCursor = page.Next;
        HasMoreTimeline = page.Next is not null;
    }

    private string BuildDayCaption(DateOnly day)
    {
        if (!_dailyLookup.TryGetValue(day, out var daily))
            return "";

        return daily.ListenedMs > 0
            ? $"{daily.Plays} 次播放 · {ListeningFormat.DurationText(daily.ListenedMs)}"
            : $"{daily.Plays} 次播放";
    }

    private List<SongItem> TimelineSongs()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var songs = new List<SongItem>();
        foreach (var item in TimelineItems)
        {
            if (item is HistorySongRowItem row && seen.Add(row.SongKey))
                songs.Add(row.Song);
        }

        return songs;
    }

    [RelayCommand]
    private async Task LoadMore()
    {
        if (_nextCursor is not { } cursor || IsLoadingMore || IsLoading)
            return;

        var version = _loadVersion;
        IsLoadingMore = true;
        try
        {
            var page = await _historyService.GetTimelinePageAsync(CurrentRange, cursor, TimelinePageSize);
            if (version == _loadVersion)
                AppendTimeline(page);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载更多播放历史失败。");
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task PlayAll()
    {
        var songs = IsCloudTab ? CloudSongs() : TimelineSongs();
        if (songs.Count > 0)
            await _playback.PlayAsync(songs[0], songs);
    }

    [RelayCommand]
    private async Task PlaySong(SongItem? song)
    {
        if (song is null)
            return;

        await _playback.PlayAsync(song, TimelineSongs());
    }

    [RelayCommand]
    private void AddToNext(SongItem? song)
    {
        if (song != null)
            _playback.AddToNext(song);
    }

    [RelayCommand]
    private async Task ShowPlaylistDialog(SongItem? song)
    {
        if (song != null)
            await _songInteractions.ShowAddToPlaylistDialogAsync(song);
    }

    [RelayCommand]
    private async Task MatchLocalLyrics(SongItem? song)
    {
        if (song != null)
            await _songInteractions.MatchLocalLyricsAsync(song);
    }

    [RelayCommand]
    private void ViewSinger(SingerLite? singer)
    {
        if (singer != null)
            _songInteractions.NavigateToSinger(singer);
    }

    /// <summary>从历史中删除这首歌的全部播放记录。</summary>
    [RelayCommand]
    private async Task RemoveFromHistory(SongItem? song)
    {
        if (song is null || !_songKeys.TryGetValue(song, out var songKey))
            return;

        try
        {
            await _historyService.DeleteSongAsync(songKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除播放历史失败。 songKey={SongKey}", songKey);
        }
    }
}
