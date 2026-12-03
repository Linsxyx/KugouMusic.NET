using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Services;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;
using Vela.Avalonia.Charts;
using Vela.Avalonia.Controls;

// 播放历史页：分「播放记录」「听歌统计」「云端记录」三视图，本地记录与酷狗云端同步互补展示。

namespace KugouAvaloniaPlayer.ViewModels;

public partial class HistoryViewModel : PageViewModelBase
{
    private const int TimelinePageSize = 60;
    private const int RankPreviewCount = 5;
    private const int TopAlbumCount = 4;

    private static readonly ListeningRangeKind[] RangeKinds =
    [
        ListeningRangeKind.Last7Days,
        ListeningRangeKind.Last30Days,
        ListeningRangeKind.ThisYear,
        ListeningRangeKind.All
    ];

    private static readonly string[] RangeCaptions = ["近 7 天", "近 30 天", "今年", "全部时间"];

    private readonly PlaybackHistoryService _historyService;
    private readonly CloudListeningSyncService _cloudSync;
    private readonly IPlaybackCommands _playback;
    private readonly ISongInteractionService _songInteractions;
    private readonly IKugouToastManager _toastManager;
    private readonly ILogger<HistoryViewModel> _logger;
    private readonly DispatcherTimer _refreshDebounce;
    private bool _isActive;
    private bool _isDirty = true;
    private int _loadVersion;
    private string? _loadedUserId;

    public HistoryViewModel(
        PlaybackHistoryService historyService,
        CloudListeningSyncService cloudSync,
        IPlaybackCommands playback,
        ISongInteractionService songInteractions,
        IKugouToastManager toastManager,
        ILogger<HistoryViewModel> logger)
    {
        _historyService = historyService;
        _cloudSync = cloudSync;
        _playback = playback;
        _songInteractions = songInteractions;
        _toastManager = toastManager;
        _logger = logger;
        _refreshDebounce = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshDebounce.Tick += (_, _) =>
        {
            _refreshDebounce.Stop();
            _ = RefreshAsync();
        };
        _historyService.HistoryChanged += OnHistoryChanged;
        InitializeCloudSyncBindings();
    }

    public override string DisplayName => "播放历史";
    public override string Icon => "/Assets/history-svgrepo-com.svg";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTimelineTab))]
    [NotifyPropertyChangedFor(nameof(IsStatsTab))]
    [NotifyPropertyChangedFor(nameof(IsCloudTab))]
    [NotifyPropertyChangedFor(nameof(IsLocalTab))]
    [NotifyPropertyChangedFor(nameof(ShowLocalInitialLoading))]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineContent))]
    [NotifyPropertyChangedFor(nameof(ShowStatsContent))]
    [NotifyPropertyChangedFor(nameof(CanPlayAll))]
    [NotifyPropertyChangedFor(nameof(CanRefreshCloud))]
    [NotifyPropertyChangedFor(nameof(ShowCloudNeedLogin))]
    [NotifyPropertyChangedFor(nameof(ShowCloudLoading))]
    [NotifyPropertyChangedFor(nameof(ShowCloudEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowCloudList))]
    public partial int SelectedTabIndex { get; set; }

    public bool IsTimelineTab => SelectedTabIndex == 0;
    public bool IsStatsTab => SelectedTabIndex == 1;
    public bool IsCloudTab => SelectedTabIndex == 2;
    public bool IsLocalTab => !IsCloudTab;
    public bool ShowLocalInitialLoading => IsLocalTab && !HasLoadedOnce;
    public bool ShowTimelineContent => HasData && IsTimelineTab;
    public bool ShowStatsContent => HasData && IsStatsTab;
    public bool CanPlayAll => IsCloudTab ? HasCloudData : HasData;

    [ObservableProperty]
    public partial int SelectedRangeIndex { get; set; } = 1;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineContent))]
    [NotifyPropertyChangedFor(nameof(ShowStatsContent))]
    [NotifyPropertyChangedFor(nameof(CanPlayAll))]
    public partial bool HasData { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLocalInitialLoading))]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    public partial bool HasLoadedOnce { get; set; }

    public bool ShowEmpty => IsLocalTab && HasLoadedOnce && !HasData;

    [ObservableProperty]
    public partial string Subtitle { get; set; } = "";

    [ObservableProperty]
    public partial HistoryMetric? ListenedMetric { get; set; }

    [ObservableProperty]
    public partial HistoryMetric? PlaysMetric { get; set; }

    [ObservableProperty]
    public partial HistoryMetric? SongsMetric { get; set; }

    [ObservableProperty]
    public partial HistoryMetric? ArtistsMetric { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<VelaHeatmapEntry> HeatmapEntries { get; set; } = [];

    [ObservableProperty]
    public partial int HeatmapWeeks { get; set; } = 13;

    [ObservableProperty]
    public partial double HeatmapCellSize { get; set; } = 16;

    [ObservableProperty]
    public partial double HeatmapCellGap { get; set; } = 3.5;

    [ObservableProperty]
    public partial string HeatmapCaption { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<VelaBarDatum> HourlyData { get; set; } = [];

    [ObservableProperty]
    public partial Func<double, string>? HourlyValueFormatter { get; set; }

    [ObservableProperty]
    public partial string PeakHourText { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<HistoryArtistRow> TopArtists { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<HistoryTopSongRow> TopSongs { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<HistoryArtistRow> VisibleTopArtists { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<HistoryTopSongRow> VisibleTopSongs { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandRanksLabel))]
    public partial bool ShowAllRanks { get; set; }

    [ObservableProperty]
    public partial bool CanExpandRanks { get; set; }

    public string ExpandRanksLabel => ShowAllRanks ? "收起" : "展开 Top 10";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTopAlbums))]
    public partial IReadOnlyList<HistoryAlbumCard> TopAlbums { get; set; } = [];

    public bool HasTopAlbums => TopAlbums.Count > 0;

    /// <summary>热力图按周一开头，行标签只标一 / 三 / 五 / 日。</summary>
    public IReadOnlyList<string> HeatmapDayLabels { get; } = ["周一", "", "周三", "", "周五", "", "周日"];

    public Func<DateTime, string> HeatmapMonthFormatter { get; } = static date => $"{date.Month}月";

    public Func<DateTime, int, string> HeatmapTooltipFormatter { get; } = ListeningFormat.HeatmapTooltip;

    public Func<double, string> HourlyAxisFormatter { get; } = static value => value.ToString("0");

    private ListeningRangeKind CurrentKind => RangeKinds[Math.Clamp(SelectedRangeIndex, 0, RangeKinds.Length - 1)];

    private ListeningRange CurrentRange => ListeningRange.Create(CurrentKind, Today);

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    /// <summary>页面挂到可视树时调用：有新数据或切换了账号才重新查询。</summary>
    public void Activate()
    {
        _isActive = true;
        if (_isDirty || !string.Equals(_loadedUserId, _historyService.CurrentUserId, StringComparison.Ordinal))
            _ = RefreshAsync();
        ActivateCloudSync();
    }

    public void Deactivate()
    {
        _isActive = false;
        _refreshDebounce.Stop();
    }

    partial void OnSelectedRangeIndexChanged(int value)
    {
        _ = RefreshAsync();
    }

    private void OnHistoryChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _isDirty = true;
            if (!_isActive)
                return;

            // 播放中每首歌都会触发一次，合并成 1 秒内最多刷新一次。
            _refreshDebounce.Stop();
            _refreshDebounce.Start();
        });
    }

    /// <summary>重新查询仪表盘与时间线第一页。</summary>
    public async Task RefreshAsync()
    {
        _isDirty = false;
        var version = ++_loadVersion;
        var kind = CurrentKind;
        var range = CurrentRange;
        var userId = _historyService.CurrentUserId;
        var weeks = kind is ListeningRangeKind.ThisYear or ListeningRangeKind.All ? 53 : 26;
        var heatmapFrom = Today.AddDays(-weeks * 7);
        IsLoading = true;
        try
        {
            var dashboardTask = _historyService.GetDashboardAsync(kind, heatmapFrom, TopAlbumCount);
            var pageTask = _historyService.GetTimelinePageAsync(range, null, TimelinePageSize);
            await Task.WhenAll(dashboardTask, pageTask);
            if (version != _loadVersion)
                return;

            var dashboard = dashboardTask.Result;
            ApplyDashboard(dashboard, weeks);
            ResetTimeline(pageTask.Result, dashboard.Daily);
            _loadedUserId = userId;
            HasLoadedOnce = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载播放历史统计失败。");
        }
        finally
        {
            if (version == _loadVersion)
                IsLoading = false;
        }
    }

    private void ApplyDashboard(ListeningDashboard dashboard, int weeks)
    {
        var summary = dashboard.Summary;
        var previous = dashboard.PreviousSummary;
        HasData = summary.Plays > 0;
        Subtitle = HasData
            ? $"{RangeCaptions[Array.IndexOf(RangeKinds, CurrentKind)]} · 共 {summary.Plays} 次播放"
            : RangeCaptions[Array.IndexOf(RangeKinds, CurrentKind)];

        var (listenedValue, listenedSuffix, listenedDecimals) = ListeningFormat.Duration(summary.ListenedMs);
        var listenedDelta = ListeningFormat.Delta(summary.ListenedMs, previous?.ListenedMs);
        ListenedMetric = new HistoryMetric("实听时长", listenedValue, listenedSuffix, listenedDecimals,
            listenedDelta.Text, listenedDelta.Tone, "按真实收听时间累计");

        var playsDelta = ListeningFormat.Delta(summary.Plays, previous?.Plays);
        PlaysMetric = new HistoryMetric("播放次数", summary.Plays, " 次", 0, playsDelta.Text, playsDelta.Tone,
            "每次开始播放都计入");

        var songsDelta = ListeningFormat.Delta(summary.DistinctSongs, previous?.DistinctSongs);
        SongsMetric = new HistoryMetric("听过的歌", summary.DistinctSongs, " 首", 0, songsDelta.Text, songsDelta.Tone,
            "不同歌曲数");

        var artistsDelta = ListeningFormat.Delta(summary.DistinctArtists, previous?.DistinctArtists);
        ArtistsMetric = new HistoryMetric("听过的歌手", summary.DistinctArtists, " 位", 0, artistsDelta.Text,
            artistsDelta.Tone, "不同歌手数");

        HeatmapWeeks = weeks;
        // 53 周时缩小格子，保证常见窗口宽度下能完整显示到今天。
        HeatmapCellSize = weeks > 26 ? 10 : 15;
        HeatmapCellGap = weeks > 26 ? 3 : 3.5;
        HeatmapEntries = dashboard.Daily
            .Select(static daily => new VelaHeatmapEntry(daily.Day.ToDateTime(TimeOnly.MinValue),
                ListeningFormat.HeatmapValue(daily)))
            .ToList();
        var activeDays = dashboard.Daily.Count(static d => d.Plays > 0);
        var activeListenedMs = dashboard.Daily.Sum(static d => d.ListenedMs);
        HeatmapCaption = activeDays > 0 && activeListenedMs > 0
            ? $"近 {weeks} 周 · {activeDays} 天活跃 · 日均 {ListeningFormat.DurationText(activeListenedMs / activeDays)}"
            : $"近 {weeks} 周 · {activeDays} 天有听歌";

        ApplyHourly(dashboard.Hourly);
        ApplyRanks(dashboard);
    }

    private void ApplyHourly(IReadOnlyList<HourlyListening> hourly)
    {
        // 只有迁移来的旧数据（时长为 0）时退回按播放次数统计。
        var useMinutes = hourly.Sum(static h => h.ListenedMs) > 0;
        HourlyValueFormatter = useMinutes
            ? static value => $"{value:0} 分钟"
            : static value => $"{value:0} 次";
        HourlyData = hourly
            .Select(h => new VelaBarDatum(h.Hour.ToString(), useMinutes ? Math.Round(h.ListenedMs / 60_000.0) : h.Plays))
            .ToList();

        var peak = hourly
            .Where(h => useMinutes ? h.ListenedMs > 0 : h.Plays > 0)
            .OrderByDescending(h => useMinutes ? h.ListenedMs : h.Plays)
            .ThenBy(static h => h.Hour)
            .FirstOrDefault();
        PeakHourText = (useMinutes ? peak.ListenedMs : peak.Plays) > 0
            ? $"最常在 {peak.Hour:00}:00 – {(peak.Hour + 1) % 24:00}:00 听歌"
            : "";
    }

    private void ApplyRanks(ListeningDashboard dashboard)
    {
        var maxArtistPlays = Math.Max(1, dashboard.TopArtists.Count > 0 ? dashboard.TopArtists[0].Plays : 1);
        TopArtists = dashboard.TopArtists
            .Select((artist, index) => new HistoryArtistRow(
                index + 1,
                artist.SingerId,
                artist.Name,
                artist.Avatar ?? artist.FallbackCover,
                $"{artist.Plays} 次 · {artist.Songs} 首",
                artist.Plays / (double)maxArtistPlays))
            .ToList();

        var current = _playback.CurrentPlayingSong;
        TopSongs = dashboard.TopSongs
            .Select((rank, index) =>
            {
                var song = ListeningTrackMapper.ToSongItem(rank.Song);
                song.IsPlaying = current != null && song == current;
                var detail = rank.ListenedMs > 0
                    ? $"{rank.Plays} 次 · {ListeningFormat.DurationText(rank.ListenedMs)}"
                    : $"{rank.Plays} 次";
                return new HistoryTopSongRow(index + 1, song, detail);
            })
            .ToList();

        CanExpandRanks = TopArtists.Count > RankPreviewCount || TopSongs.Count > RankPreviewCount;
        if (!CanExpandRanks && ShowAllRanks)
            ShowAllRanks = false;
        UpdateVisibleRanks();

        TopAlbums = dashboard.TopAlbums
            .Select((album, index) => new HistoryAlbumCard(
                index + 1,
                album.Name,
                album.ArtistText,
                album.Cover,
                $"{album.Plays} 次 · {album.Songs} 首"))
            .ToList();
    }

    partial void OnShowAllRanksChanged(bool value)
    {
        UpdateVisibleRanks();
    }

    private void UpdateVisibleRanks()
    {
        VisibleTopArtists = ShowAllRanks ? TopArtists : TopArtists.Take(RankPreviewCount).ToList();
        VisibleTopSongs = ShowAllRanks ? TopSongs : TopSongs.Take(RankPreviewCount).ToList();
    }

    [RelayCommand]
    private void OpenStatsTab()
    {
        SelectedTabIndex = 1;
    }

    [RelayCommand]
    private void ToggleExpandRanks()
    {
        ShowAllRanks = !ShowAllRanks;
    }

    [RelayCommand]
    private async Task PlayTopSong(HistoryTopSongRow? row)
    {
        if (row is null)
            return;

        await _playback.PlayAsync(row.Song, TopSongs.Select(static r => r.Song).ToList());
    }

    [RelayCommand]
    private void OpenTopArtist(HistoryArtistRow? row)
    {
        if (row is null || !row.CanNavigate)
            return;

        _songInteractions.NavigateToSinger(new SingerLite
        {
            Id = row.SingerId,
            Name = row.Name,
            SingerPic = row.Cover ?? ""
        });
    }

    /// <summary>清空当前时间范围内的记录（由页面上的长按确认触发）。</summary>
    public async Task ClearCurrentRangeAsync()
    {
        var range = CurrentKind == ListeningRangeKind.All ? (ListeningRange?)null : CurrentRange;
        await _historyService.ClearAsync(range);
    }

    /// <summary>清空全部记录（由页面上的长按确认触发）。</summary>
    public async Task ClearAllAsync()
    {
        await _historyService.ClearAsync(null);
    }
}
