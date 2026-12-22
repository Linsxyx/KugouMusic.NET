using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.History;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Services;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging;

// 播放历史页：精简为「播放记录（本机+酷狗云端融合，支持全部/本机/云端筛选）」与「听歌统计（纯本机精确统计+云端等级时长）」双视图。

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
    private int _lastLocalPlays;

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
        TimelineItems.CollectionChanged += OnTimelineItemsCollectionChanged;
        _historyService.HistoryChanged += OnHistoryChanged;
        InitializeCloudSyncBindings();
    }

    public override string DisplayName => "播放历史";
    public override string Icon => "/Assets/history-svgrepo-com.svg";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTimelineTab))]
    [NotifyPropertyChangedFor(nameof(IsStatsTab))]
    [NotifyPropertyChangedFor(nameof(ShowCloudNeedLogin))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineLoading))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineContent))]
    [NotifyPropertyChangedFor(nameof(ShowStatsLoading))]
    [NotifyPropertyChangedFor(nameof(ShowStatsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowStatsContent))]
    [NotifyPropertyChangedFor(nameof(CanPlayAll))]
    [NotifyPropertyChangedFor(nameof(CanSyncCloud))]
    [NotifyPropertyChangedFor(nameof(ShowCloudSyncStrip))]
    public partial int SelectedTabIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentSourceFilter))]
    [NotifyPropertyChangedFor(nameof(IsAllSourceFilter))]
    [NotifyPropertyChangedFor(nameof(IsLocalOnlyFilter))]
    [NotifyPropertyChangedFor(nameof(IsCloudOnlyFilter))]
    [NotifyPropertyChangedFor(nameof(ShowCloudNeedLogin))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineLoading))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineContent))]
    [NotifyPropertyChangedFor(nameof(CanPlayAll))]
    [NotifyPropertyChangedFor(nameof(TimelineEmptyTitle))]
    [NotifyPropertyChangedFor(nameof(TimelineEmptyDescription))]
    public partial int SelectedSourceIndex { get; set; }

    public bool IsTimelineTab => SelectedTabIndex == 0;
    public bool IsStatsTab => SelectedTabIndex == 1;

    public HistorySourceFilter CurrentSourceFilter =>
        (HistorySourceFilter)Math.Clamp(SelectedSourceIndex, 0, 2);

    public bool IsAllSourceFilter => CurrentSourceFilter == HistorySourceFilter.All;
    public bool IsLocalOnlyFilter => CurrentSourceFilter == HistorySourceFilter.LocalOnly;
    public bool IsCloudOnlyFilter => CurrentSourceFilter == HistorySourceFilter.CloudOnly;

    public bool ShowCloudNeedLogin => IsTimelineTab && IsCloudOnlyFilter && !IsCloudLoggedIn;

    public bool ShowTimelineLoading =>
        IsTimelineTab &&
        !ShowCloudNeedLogin &&
        !HasTimelineData &&
        ((!HasLoadedOnce && IsLoading) || (IsCloudLoggedIn && !IsLocalOnlyFilter && IsCloudLoading));

    public bool ShowTimelineEmpty =>
        IsTimelineTab &&
        !ShowCloudNeedLogin &&
        !ShowTimelineLoading &&
        !HasTimelineData &&
        HasLoadedOnce;

    public bool ShowTimelineContent => IsTimelineTab && !ShowCloudNeedLogin && HasTimelineData;

    public bool ShowStatsLoading => IsStatsTab && !HasLoadedOnce && IsLoading;
    public bool ShowStatsEmpty => IsStatsTab && HasLoadedOnce && !HasData;
    public bool ShowStatsContent => IsStatsTab && HasData;

    public bool CanPlayAll => IsTimelineTab
        ? HasTimelineData && !ShowCloudNeedLogin
        : HasData || HasTimelineData;

    public bool CanSyncCloud => IsTimelineTab && IsCloudLoggedIn;
    public bool ShowCloudSyncStrip => IsTimelineTab && IsCloudLoggedIn;
    public bool CanClearLocal => HasData;

    public string TimelineEmptyTitle => CurrentSourceFilter switch
    {
        HistorySourceFilter.CloudOnly when !string.IsNullOrWhiteSpace(CloudSyncError) => "加载酷狗云端记录失败",
        HistorySourceFilter.CloudOnly => "这段时间云端还没有播放记录",
        HistorySourceFilter.LocalOnly => "这段时间本机还没有播放记录",
        _ => "这段时间还没有播放记录"
    };

    public string TimelineEmptyDescription => CurrentSourceFilter switch
    {
        HistorySourceFilter.CloudOnly when !string.IsNullOrWhiteSpace(CloudSyncError) => CloudSyncError,
        HistorySourceFilter.CloudOnly => "在本机或其他设备播放在线歌曲后，会自动同步到酷狗概念版云端；也可切换到「全部」时间范围查看更早记录。",
        HistorySourceFilter.LocalOnly => "在本机播放歌曲后，这里会记录你的听歌足迹与统计。",
        _ => "在本机或其他登录同一酷狗账号的设备播放在线歌曲后，记录会自动同步到这里。"
    };

    [ObservableProperty]
    public partial int SelectedRangeIndex { get; set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTimelineLoading))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowStatsLoading))]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStatsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowStatsContent))]
    [NotifyPropertyChangedFor(nameof(CanPlayAll))]
    [NotifyPropertyChangedFor(nameof(CanClearLocal))]
    public partial bool HasData { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTimelineLoading))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineContent))]
    [NotifyPropertyChangedFor(nameof(CanPlayAll))]
    public partial bool HasTimelineData { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTimelineLoading))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowStatsLoading))]
    [NotifyPropertyChangedFor(nameof(ShowStatsEmpty))]
    public partial bool HasLoadedOnce { get; set; }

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
    public partial IReadOnlyList<HistoryDailyHeatmapEntry> HeatmapEntries { get; set; } = [];

    [ObservableProperty]
    public partial int HeatmapWeeks { get; set; } = 13;

    [ObservableProperty]
    public partial double HeatmapCellSize { get; set; } = 16;

    [ObservableProperty]
    public partial double HeatmapCellGap { get; set; } = 3.5;

    [ObservableProperty]
    public partial string HeatmapCaption { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<HistoryChartPoint> HourlyData { get; set; } = [];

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

    /// <summary>页面挂到可视树时调用：有新数据或切换了账号才重新查询，并按需触发云端同步。</summary>
    public void Activate()
    {
        _isActive = true;
        if (_isDirty || !HasLoadedOnce || !string.Equals(_loadedUserId, _historyService.CurrentUserId, StringComparison.Ordinal))
            _ = RefreshAsync();
        ActivateCloudSync();
    }

    public void Deactivate()
    {
        _isActive = false;
        _refreshDebounce.Stop();
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value is < 0 or > 1)
            SelectedTabIndex = Math.Clamp(value, 0, 1);
    }

    partial void OnSelectedRangeIndexChanged(int value)
    {
        _ = RefreshAsync();
    }

    partial void OnSelectedSourceIndexChanged(int value)
    {
        if (value is < 0 or > 2)
        {
            SelectedSourceIndex = Math.Clamp(value, 0, 2);
            return;
        }

        _ = RebuildTimelineAsync();

        if (!IsLocalOnlyFilter && IsCloudLoggedIn && !_cloudSync.GetCloudHistoryState().HasSyncedOnce)
            _ = SyncCloudHistoryAsync(force: false);
    }

    private void OnTimelineItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var hasRows = false;
        foreach (var item in TimelineItems)
        {
            if (item is HistorySongRowItem)
            {
                hasRows = true;
                break;
            }
        }

        HasTimelineData = hasRows;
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

    /// <summary>重新查询仪表盘与融合时间线第一页。</summary>
    public async Task RefreshAsync()
    {
        _isDirty = false;
        var version = ++_loadVersion;
        var kind = CurrentKind;
        var range = CurrentRange;
        var filter = CurrentSourceFilter;
        var userId = _historyService.CurrentUserId;
        var weeks = kind is ListeningRangeKind.ThisYear or ListeningRangeKind.All ? 53 : 26;
        var heatmapFrom = Today.AddDays(-weeks * 7);
        var cloudRecords = ResolveEffectiveCloudRecords(filter);

        IsLoading = true;
        try
        {
            var dashboardTask = _historyService.GetDashboardAsync(kind, heatmapFrom, TopAlbumCount);
            var session = CreateTimelineSession(range, filter, cloudRecords);
            var firstPageTask = session.LoadNextPageAsync(TimelinePageSize);

            await Task.WhenAll(dashboardTask, firstPageTask);
            if (version != _loadVersion)
                return;

            var dashboard = dashboardTask.Result;
            ApplyDashboard(dashboard, weeks);
            ResetTimeline(session, firstPageTask.Result, dashboard.Daily);
            UpdateSubtitle(cloudRecords, range, filter);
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

    /// <summary>下拉刷新 / 显式同步：同时刷新本机统计、强制重放酷狗云端历史并更新听歌等级。</summary>
    public async Task RefreshWithCloudAsync()
    {
        if (IsCloudLoggedIn)
        {
            await Task.WhenAll(
                RefreshAsync(),
                RefreshCloudHistoryAsync());
            return;
        }

        await RefreshAsync();
    }

    private void ApplyDashboard(ListeningDashboard dashboard, int weeks)
    {
        var summary = dashboard.Summary;
        var previous = dashboard.PreviousSummary;
        _lastLocalPlays = summary.Plays;
        HasData = summary.Plays > 0;

        var (listenedValue, listenedSuffix, listenedDecimals) = ListeningFormat.Duration(summary.ListenedMs);
        var listenedDelta = ListeningFormat.Delta(summary.ListenedMs, previous?.ListenedMs);
        ListenedMetric = new HistoryMetric("实听时长", listenedValue, listenedSuffix, listenedDecimals,
            listenedDelta.Text, listenedDelta.Tone, "按本机真实收听累计");

        var playsDelta = ListeningFormat.Delta(summary.Plays, previous?.Plays);
        PlaysMetric = new HistoryMetric("播放次数", summary.Plays, " 次", 0, playsDelta.Text, playsDelta.Tone,
            "每次本机起播计入");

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
            .Select(static daily => new HistoryDailyHeatmapEntry(daily.Day.ToDateTime(TimeOnly.MinValue),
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

    private void UpdateSubtitle(
        IReadOnlyList<CloudHistoryRecord> cloudRecords,
        ListeningRange range,
        HistorySourceFilter filter)
    {
        var caption = RangeCaptions[Array.IndexOf(RangeKinds, CurrentKind)];
        var cloudInRange = filter == HistorySourceFilter.LocalOnly || !IsCloudLoggedIn
            ? 0
            : HistoryTimelineMerger.FilterAndSortCloudRecords(cloudRecords, range).Count;

        Subtitle = filter switch
        {
            HistorySourceFilter.LocalOnly => _lastLocalPlays > 0
                ? $"{caption} · 本机 {_lastLocalPlays} 次播放"
                : caption,
            HistorySourceFilter.CloudOnly => cloudInRange > 0
                ? $"{caption} · 云端 {cloudInRange} 首"
                : caption,
            _ => (_lastLocalPlays > 0, cloudInRange > 0) switch
            {
                (true, true) => $"{caption} · 本机 {_lastLocalPlays} 次 · 云端 {cloudInRange} 首",
                (true, false) => $"{caption} · 共 {_lastLocalPlays} 次播放",
                (false, true) => $"{caption} · 云端同步 {cloudInRange} 首",
                _ => caption
            }
        };
    }

    private void ApplyHourly(IReadOnlyList<HourlyListening> hourly)
    {
        // 只有迁移来的旧数据（时长为 0）时退回按播放次数统计。
        var useMinutes = hourly.Sum(static h => h.ListenedMs) > 0;
        HourlyValueFormatter = useMinutes
            ? static value => $"{value:0} 分钟"
            : static value => $"{value:0} 次";
        HourlyData = hourly
            .Select(h => new HistoryChartPoint(h.Hour.ToString(), useMinutes ? Math.Round(h.ListenedMs / 60_000.0) : h.Plays))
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

    /// <summary>清空当前时间范围内的本机记录（不影响酷狗云端记录；由页面上的长按确认触发）。</summary>
    public async Task ClearCurrentRangeAsync()
    {
        var range = CurrentKind == ListeningRangeKind.All ? (ListeningRange?)null : CurrentRange;
        await _historyService.ClearAsync(range);
    }

    /// <summary>清空全部本机记录（不影响酷狗云端记录；由页面上的长按确认触发）。</summary>
    public async Task ClearAllAsync()
    {
        await _historyService.ClearAsync(null);
    }
}
