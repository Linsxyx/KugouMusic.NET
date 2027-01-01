using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.History;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;

// 播放历史页时间线：按天归并本机 SQLite 与酷狗云端历史、两路分页懒加载，以及统一双向删除。

namespace KugouAvaloniaPlayer.ViewModels;

public partial class HistoryViewModel
{
    private sealed record HistoryRowMeta(string? LocalSongKey, long CloudMixSongId, bool HasLocal, bool HasCloud);

    private readonly ConditionalWeakTable<SongItem, HistoryRowMeta> _rowMeta = new();
    private Dictionary<DateOnly, DailyListening> _dailyLookup = new();
    private MergedHistoryTimelineSession? _timelineSession;
    private DateOnly? _lastTimelineDay;
    private int _timelineRebuildVersion;

    /// <summary>时间线条目：<see cref="HistoryDayHeaderItem" /> 与 <see cref="HistorySongRowItem" /> 交替。</summary>
    public AvaloniaList<object> TimelineItems { get; } = new();

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool HasMoreTimeline { get; set; }

    private MergedHistoryTimelineSession CreateTimelineSession(
        ListeningRange range,
        HistorySourceFilter filter,
        IReadOnlyList<CloudHistoryRecord> cloudRecords)
    {
        return new MergedHistoryTimelineSession(
            fetchLocalPage: (cursor, pageSize) => _historyService.GetTimelinePageAsync(range, cursor, pageSize),
            cloudRecords: cloudRecords,
            range: range,
            filter: filter,
            localChunkSize: TimelinePageSize);
    }

    private IReadOnlyList<CloudHistoryRecord> ResolveEffectiveCloudRecords(HistorySourceFilter filter)
    {
        if (filter == HistorySourceFilter.LocalOnly || !IsCloudLoggedIn)
            return [];

        return _cloudSync.GetCloudHistoryState().Records;
    }

    /// <summary>仅重建时间线（切换全部/本机/云端筛选或云端同步完成时调用，不重复查本地仪表盘）。</summary>
    private async Task RebuildTimelineAsync()
    {
        var rebuildVersion = ++_timelineRebuildVersion;
        var loadVersion = _loadVersion;
        var range = CurrentRange;
        var filter = CurrentSourceFilter;
        var cloudRecords = ResolveEffectiveCloudRecords(filter);

        try
        {
            var session = CreateTimelineSession(range, filter, cloudRecords);
            var firstPage = await session.LoadNextPageAsync(TimelinePageSize);
            if (rebuildVersion != _timelineRebuildVersion || loadVersion != _loadVersion)
                return;

            ResetTimeline(session, firstPage, _dailyLookup.Values.ToList());
            UpdateSubtitle(cloudRecords, range, filter);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "重建融合播放历史时间线失败。");
        }
    }

    private void ResetTimeline(
        MergedHistoryTimelineSession session,
        IReadOnlyList<MergedTimelineEntry> firstPage,
        IReadOnlyList<DailyListening> daily)
    {
        _dailyLookup = daily.ToDictionary(static d => d.Day);
        _timelineSession = session;
        _lastTimelineDay = null;
        TimelineItems.Clear();
        AppendTimeline(firstPage, session.HasMore);
    }

    private void AppendTimeline(IReadOnlyList<MergedTimelineEntry> entries, bool hasMore)
    {
        var today = Today;
        var current = _playback.CurrentPlayingSong;
        var filter = CurrentSourceFilter;
        var items = new List<object>(entries.Count + 4);

        foreach (var entry in entries)
        {
            if (_lastTimelineDay != entry.Day)
            {
                _lastTimelineDay = entry.Day;
                items.Add(new HistoryDayHeaderItem(
                    entry.Day,
                    ListeningFormat.DayTitle(entry.Day, today),
                    BuildDayCaption(entry.Day, filter)));
            }

            var song = ListeningTrackMapper.ToSongItem(entry.Song);
            if (string.IsNullOrWhiteSpace(song.Cover))
                song.Cover = DefaultSongCover;
            song.IsPlaying = current != null && song == current;

            _rowMeta.AddOrUpdate(song, new HistoryRowMeta(
                entry.LocalSongKey,
                entry.CloudMixSongId,
                entry.HasLocal,
                entry.HasCloud));

            var timeText = entry.HasValidTimestamp
                ? entry.LastPlayedAt.ToLocalTime().ToString("HH:mm")
                : "";
            var playsText = entry.HasLocal && entry.LocalPlays > 1
                ? $"×{entry.LocalPlays}"
                : !entry.HasLocal && entry.CloudPlayCount > 1
                    ? $"×{entry.CloudPlayCount}"
                    : "";

            items.Add(new HistorySongRowItem(
                entry.GroupKey,
                song,
                timeText,
                playsText,
                entry.LocalSongKey,
                entry.CloudMixSongId,
                entry.HasLocal,
                entry.HasCloud));
        }

        if (items.Count > 0)
            TimelineItems.AddRange(items);

        HasMoreTimeline = hasMore;
    }

    /// <summary>直接查询本机听歌记录中可播放的最近曲目（供未激活历史页的无界面冷启动场景使用）。</summary>
    public async Task<SongItem[]> LoadRecentPlayableSongsAsync(int maxCount = 12)
    {
        if (maxCount <= 0)
            return [];

        var range = ListeningRange.Create(ListeningRangeKind.All, Today);
        var page = await _historyService.GetTimelinePageAsync(range, cursor: null, pageSize: Math.Max(maxCount * 3, 24));
        if (page.Items.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<SongItem>(Math.Min(maxCount, page.Items.Count));
        foreach (var entry in page.Items)
        {
            var song = ListeningTrackMapper.ToSongItem(entry.Song);
            if (string.IsNullOrWhiteSpace(song.Hash) &&
                string.IsNullOrWhiteSpace(song.LocalFilePath) &&
                string.IsNullOrWhiteSpace(song.RemoteUrl))
                continue;

            var key = !string.IsNullOrWhiteSpace(entry.Song.SongKey)
                ? entry.Song.SongKey
                : !string.IsNullOrWhiteSpace(song.Hash)
                    ? song.Hash
                    : song.LocalFilePath ?? song.RemoteUrl ?? song.DisplayTitle;
            if (!seen.Add(key))
                continue;

            if (string.IsNullOrWhiteSpace(song.Cover))
                song.Cover = DefaultSongCover;
            result.Add(song);
            if (result.Count >= maxCount)
                break;
        }

        return result.ToArray();
    }

    private string BuildDayCaption(DateOnly day, HistorySourceFilter filter)
    {
        if (day == DateOnly.MinValue)
            return "未标注播放时间";

        if (filter == HistorySourceFilter.CloudOnly)
            return "酷狗云端同步";

        if (_dailyLookup.TryGetValue(day, out var daily) && daily.Plays > 0)
        {
            return daily.ListenedMs > 0
                ? $"{daily.Plays} 次播放 · {ListeningFormat.DurationText(daily.ListenedMs)}"
                : $"{daily.Plays} 次播放";
        }

        return "云端同步";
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
        if (_timelineSession is not { HasMore: true } session || IsLoadingMore || IsLoading)
            return;

        var version = _loadVersion;
        var rebuildVersion = _timelineRebuildVersion;
        IsLoadingMore = true;
        try
        {
            var page = await session.LoadNextPageAsync(TimelinePageSize);
            if (version == _loadVersion && rebuildVersion == _timelineRebuildVersion && ReferenceEquals(_timelineSession, session))
                AppendTimeline(page, session.HasMore);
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
        var songs = IsTimelineTab
            ? TimelineSongs()
            : TopSongs.Count > 0
                ? TopSongs.Select(static r => r.Song).ToList()
                : TimelineSongs();
        if (songs.Count > 0)
            await _playback.PlayCollectionAsync(songs);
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

    [RelayCommand]
    private void ViewAlbum(SongItem? song)
    {
        if (song != null)
            _songInteractions.NavigateToAlbum(song);
    }

    /// <summary>
    ///     统一双向删除：在线歌曲已登录时先提交酷狗云端 op=0 墓碑并逐条确认，确认后再删除本机 SQLite 全部记录，
    ///     防止仅删本地后在下次同步时云端记录复活。
    /// </summary>
    [RelayCommand]
    private async Task RemoveFromHistory(SongItem? song)
    {
        if (song is null)
            return;

        _rowMeta.TryGetValue(song, out var meta);
        var localSongKey = meta?.LocalSongKey;
        var isOnlineCatalogSong = song.PlaybackSource == SongPlaybackSource.Default &&
                                  string.IsNullOrWhiteSpace(song.LocalFilePath) &&
                                  !string.Equals(song.LocalSourceType, "jellyfin", StringComparison.OrdinalIgnoreCase);
        var cloudMixSongId = meta is { CloudMixSongId: > 0 }
            ? meta.CloudMixSongId
            : isOnlineCatalogSong && song.AlbumAudioId > 0
                ? song.AlbumAudioId
                : 0;

        var shouldDeleteCloud = IsCloudLoggedIn && cloudMixSongId > 0 &&
                                (meta is null || meta.HasCloud || isOnlineCatalogSong);

        try
        {
            if (shouldDeleteCloud)
            {
                var operatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var cloudResult = await _cloudSync.RemoveCloudHistoryAsync([cloudMixSongId], operatedAt);
                if (!cloudResult.Accepted)
                {
                    _toastManager.CreateToast()
                        .OfType(NotificationType.Warning)
                        .WithTitle("云端删除未确认")
                        .WithContent(cloudResult.ErrorMessage ?? "服务端未确认移除该记录，本机记录暂不删除，请稍后重试。")
                        .Dismiss().After(TimeSpan.FromSeconds(3))
                        .Queue();
                    return;
                }
            }

            var deletedLocal = 0;
            if (!string.IsNullOrWhiteSpace(localSongKey) || cloudMixSongId > 0 || !string.IsNullOrWhiteSpace(song.Hash))
            {
                deletedLocal = await _historyService.DeleteSongByIdentityAsync(
                    localSongKey,
                    cloudMixSongId,
                    isOnlineCatalogSong ? song.Hash : null);
            }

            if (deletedLocal == 0)
                await RebuildTimelineAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除播放历史失败: songKey={SongKey}, mixSongId={MixSongId}", localSongKey, cloudMixSongId);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("删除播放历史失败")
                .WithContent("请检查网络连接后重试。")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
        }
    }
}
