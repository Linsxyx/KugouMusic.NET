using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;

// 播放历史页的云端播放记录（游标分页拉取）与酷狗云端听歌等级展示逻辑。

namespace KugouAvaloniaPlayer.ViewModels;

public partial class HistoryViewModel
{
    private const string DefaultSongCover = "avares://KugouAvaloniaPlayer/Assets/default_song.webp";

    private readonly HashSet<string> _cloudSeenKeys = new(StringComparer.Ordinal);
    private string? _cloudNextCursor;
    private int _cloudLoadVersion;
    private bool _cloudDirty = true;
    private string? _cloudLoadedUserId;

    /// <summary>云端播放记录列表（按酷狗云端返回顺序展示）。</summary>
    public AvaloniaList<HistorySongRowItem> CloudHistoryItems { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCloudNeedLogin))]
    [NotifyPropertyChangedFor(nameof(ShowCloudLoading))]
    [NotifyPropertyChangedFor(nameof(ShowCloudEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowCloudList))]
    [NotifyPropertyChangedFor(nameof(CanRefreshCloud))]
    public partial bool IsCloudLoggedIn { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCloudLoading))]
    [NotifyPropertyChangedFor(nameof(ShowCloudEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowCloudList))]
    public partial bool IsCloudLoading { get; set; }

    [ObservableProperty]
    public partial bool IsCloudLoadingMore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCloudLoading))]
    [NotifyPropertyChangedFor(nameof(ShowCloudEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowCloudList))]
    public partial bool HasCloudLoadedOnce { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCloudEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowCloudList))]
    [NotifyPropertyChangedFor(nameof(CanPlayAll))]
    public partial bool HasCloudData { get; set; }

    [ObservableProperty]
    public partial bool HasMoreCloudHistory { get; set; }

    [ObservableProperty]
    public partial string CloudStatusText { get; set; } = "";

    [ObservableProperty]
    public partial string CloudEmptyTitle { get; set; } = "云端还没有播放记录";

    [ObservableProperty]
    public partial string CloudEmptyDescription { get; set; } = "播放酷狗在线歌曲达到门槛后，会自动同步到云端播放历史。";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCloudGrade))]
    public partial string CloudGradeBadgeText { get; set; } = "";

    [ObservableProperty]
    public partial string CloudGradeTooltip { get; set; } = "";

    [ObservableProperty]
    public partial bool IsUploadingLocalToCloud { get; set; }

    [ObservableProperty]
    public partial string CloudUploadButtonText { get; set; } = "同步本地到云端";

    public bool HasCloudGrade => !string.IsNullOrWhiteSpace(CloudGradeBadgeText);
    public bool CanRefreshCloud => IsCloudTab && IsCloudLoggedIn;
    public bool ShowCloudNeedLogin => IsCloudTab && !IsCloudLoggedIn;
    public bool ShowCloudLoading => IsCloudTab && IsCloudLoggedIn && IsCloudLoading && !HasCloudLoadedOnce;
    public bool ShowCloudEmpty => IsCloudTab && IsCloudLoggedIn && HasCloudLoadedOnce && !IsCloudLoading && !HasCloudData;
    public bool ShowCloudList => IsCloudTab && IsCloudLoggedIn && HasCloudData;

    private void InitializeCloudSyncBindings()
    {
        IsCloudLoggedIn = _cloudSync.IsLoggedIn;
        ApplyCloudGrade(_cloudSync.CurrentGrade);
        _cloudSync.GradeInfoChanged += OnCloudGradeInfoChanged;
        _cloudSync.CloudHistoryUploaded += OnCloudHistoryUploaded;
    }

    private void OnCloudGradeInfoChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsCloudLoggedIn = _cloudSync.IsLoggedIn;
            ApplyCloudGrade(_cloudSync.CurrentGrade);
            if (!IsCloudLoggedIn)
                ResetCloudHistoryState();
        });
    }

    private void OnCloudHistoryUploaded(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _cloudDirty = true;
            if (_isActive && IsCloudTab && IsCloudLoggedIn && !IsUploadingLocalToCloud)
                _ = RefreshCloudHistoryAsync();
        });
    }

    private void ActivateCloudSync()
    {
        IsCloudLoggedIn = _cloudSync.IsLoggedIn;
        ApplyCloudGrade(_cloudSync.CurrentGrade);

        if (IsCloudLoggedIn)
        {
            _ = _cloudSync.RefreshGradeInfoAsync();
            if (IsCloudTab && (_cloudDirty || !string.Equals(_cloudLoadedUserId, _historyService.CurrentUserId, StringComparison.Ordinal)))
                _ = RefreshCloudHistoryAsync();
        }
        else
        {
            ResetCloudHistoryState();
        }
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value != 2)
            return;

        IsCloudLoggedIn = _cloudSync.IsLoggedIn;
        if (!IsCloudLoggedIn)
        {
            ResetCloudHistoryState();
            return;
        }

        if (_cloudDirty || !HasCloudLoadedOnce ||
            !string.Equals(_cloudLoadedUserId, _historyService.CurrentUserId, StringComparison.Ordinal))
        {
            _ = RefreshCloudHistoryAsync();
        }
    }

    /// <summary>重新拉取第一页酷狗云端播放历史并刷新听歌等级。</summary>
    [RelayCommand]
    public async Task RefreshCloudHistoryAsync()
    {
        IsCloudLoggedIn = _cloudSync.IsLoggedIn;
        if (!IsCloudLoggedIn)
        {
            ResetCloudHistoryState();
            return;
        }

        _cloudDirty = false;
        var version = ++_cloudLoadVersion;
        var userId = _historyService.CurrentUserId;
        IsCloudLoading = true;
        CloudEmptyTitle = "云端还没有播放记录";
        CloudEmptyDescription = "播放酷狗在线歌曲达到门槛后，会自动同步到云端播放历史。";

        try
        {
            var gradeTask = _cloudSync.RefreshGradeInfoAsync(force: true);
            var pageTask = _cloudSync.GetCloudHistoryPageAsync();
            await Task.WhenAll(gradeTask, pageTask);

            if (version != _cloudLoadVersion)
                return;

            ApplyCloudGrade(gradeTask.Result ?? _cloudSync.CurrentGrade);
            ApplyCloudPage(pageTask.Result, append: false);
            _cloudLoadedUserId = userId;
            HasCloudLoadedOnce = true;
        }
        catch (Exception ex)
        {
            if (version != _cloudLoadVersion)
                return;

            _logger.LogWarning(ex, "加载酷狗云端播放历史失败。");
            if (!HasCloudData)
            {
                CloudEmptyTitle = "加载云端播放记录失败";
                CloudEmptyDescription = "请检查网络连接或重新登录后再试。";
            }

            HasCloudLoadedOnce = true;
        }
        finally
        {
            if (version == _cloudLoadVersion)
                IsCloudLoading = false;
        }
    }

    /// <summary>将本地已有的酷狗在线历史记录分批补传到酷狗云端。</summary>
    [RelayCommand]
    private async Task UploadLocalHistoryToCloudAsync()
    {
        if (!IsCloudLoggedIn || IsUploadingLocalToCloud)
            return;

        IsUploadingLocalToCloud = true;
        CloudUploadButtonText = "正在统计本地记录…";
        try
        {
            var snapshot = await _historyService.GetCloudUploadSnapshotAsync();
            if (snapshot.Uploadable.Count == 0 && snapshot.ResolvableByHash.Count == 0)
            {
                var emptyMsg = snapshot.SkippedSongCount > 0
                    ? $"本地 {snapshot.SkippedSongCount} 首记录均为本地/云盘/无 Hash 曲目，无可上传的酷狗在线歌曲。"
                    : "本地暂无可同步到云端的在线播放记录。";
                _toastManager.CreateToast()
                    .OfType(NotificationType.Information)
                    .WithTitle("无需补传")
                    .WithContent(emptyMsg)
                    .Dismiss().After(TimeSpan.FromSeconds(4))
                    .Queue();
                return;
            }

            var result = await _cloudSync.UploadLocalHistoryBatchAsync(
                snapshot,
                onResolvedMixSongIds: updates => _historyService.BackfillMixSongIdsAsync(updates),
                onStageProgress: stageText =>
                {
                    Dispatcher.UIThread.Post(() => CloudUploadButtonText = stageText);
                });

            var summaryParts = new List<string>(3) { $"已同步 {result.UploadedCount} 首" };
            if (result.FailedCount > 0)
                summaryParts.Add($"失败 {result.FailedCount} 首");
            if (result.SkippedCount > 0)
                summaryParts.Add($"跳过 {result.SkippedCount} 首非在线/无 ID 曲目");

            var toastType = result.FailedCount == 0
                ? NotificationType.Success
                : result.UploadedCount > 0
                    ? NotificationType.Warning
                    : NotificationType.Error;

            _toastManager.CreateToast()
                .OfType(toastType)
                .WithTitle(result.FailedCount == 0 ? "云端记录同步完成" : "云端记录同步结束")
                .WithContent(string.Join("，", summaryParts))
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Queue();

            if (result.UploadedCount > 0)
                await RefreshCloudHistoryAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "批量补传本地记录到云端失败。");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("同步本地记录失败")
                .WithContent("请检查网络连接后重试。")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
        }
        finally
        {
            IsUploadingLocalToCloud = false;
            CloudUploadButtonText = "同步本地到云端";
        }
    }

    /// <summary>滚动接近底部时按 bp 游标加载下一页云端记录。</summary>
    [RelayCommand]
    private async Task LoadMoreCloudHistory()
    {
        if (!IsCloudLoggedIn || !HasMoreCloudHistory || IsCloudLoading || IsCloudLoadingMore ||
            string.IsNullOrWhiteSpace(_cloudNextCursor))
        {
            return;
        }

        var version = _cloudLoadVersion;
        var cursor = _cloudNextCursor;
        IsCloudLoadingMore = true;
        try
        {
            var page = await _cloudSync.GetCloudHistoryPageAsync(cursor);
            if (version == _cloudLoadVersion)
                ApplyCloudPage(page, append: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载更多云端播放历史失败。");
        }
        finally
        {
            if (version == _cloudLoadVersion)
                IsCloudLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task PlayCloudSong(SongItem? song)
    {
        if (song is null)
            return;

        await _playback.PlayAsync(song, CloudSongs());
    }

    private List<SongItem> CloudSongs()
    {
        var songs = new List<SongItem>(CloudHistoryItems.Count);
        foreach (var item in CloudHistoryItems)
            songs.Add(item.Song);
        return songs;
    }

    private void ApplyCloudPage(CloudPlayHistoryResponse? page, bool append)
    {
        if (!append)
        {
            CloudHistoryItems.Clear();
            _cloudSeenKeys.Clear();
            _cloudNextCursor = null;
        }

        if (page is null)
        {
            HasMoreCloudHistory = false;
            HasCloudData = CloudHistoryItems.Count > 0;
            UpdateCloudStatusText();
            return;
        }

        var current = _playback.CurrentPlayingSong;
        var today = Today;
        var rows = new List<HistorySongRowItem>(page.Items.Count);

        foreach (var entry in page.Items)
        {
            if (entry.Info is null)
                continue;

            var song = MapCloudHistorySong(entry);
            if (string.IsNullOrWhiteSpace(song.Hash) && song.AlbumAudioId <= 0)
                continue;

            var dedupKey = !string.IsNullOrWhiteSpace(entry.HistoryId)
                ? entry.HistoryId
                : $"{song.AlbumAudioId}:{song.Hash}:{entry.PlayedAtUnixSeconds}";
            if (!_cloudSeenKeys.Add(dedupKey))
                continue;

            song.IsPlaying = current != null && song == current;
            var timeText = FormatCloudPlayedTime(entry.PlayedAtUnixSeconds, today);
            var playsText = entry.PlayCount > 1 ? $"×{entry.PlayCount}" : "";
            rows.Add(new HistorySongRowItem(dedupKey, song, timeText, playsText));
        }

        if (rows.Count > 0)
            CloudHistoryItems.AddRange(rows);

        var nextCursor = page.Cursor;
        var cursorAdvanced = !string.IsNullOrWhiteSpace(nextCursor) &&
                             !string.Equals(nextCursor, _cloudNextCursor, StringComparison.Ordinal);
        _cloudNextCursor = cursorAdvanced ? nextCursor : null;
        HasMoreCloudHistory = page.HasMore && cursorAdvanced && rows.Count > 0;
        HasCloudData = CloudHistoryItems.Count > 0;
        UpdateCloudStatusText();
    }

    private void ResetCloudHistoryState()
    {
        _cloudLoadVersion++;
        _cloudDirty = true;
        _cloudLoadedUserId = null;
        _cloudNextCursor = null;
        _cloudSeenKeys.Clear();
        CloudHistoryItems.Clear();
        HasCloudData = false;
        HasCloudLoadedOnce = false;
        HasMoreCloudHistory = false;
        IsCloudLoading = false;
        IsCloudLoadingMore = false;
        CloudStatusText = "";
    }

    private void UpdateCloudStatusText()
    {
        CloudStatusText = HasCloudData
            ? $"已同步 {CloudHistoryItems.Count} 条酷狗云端记录 · 播放满 15 秒且过半自动上报"
            : "播放酷狗在线歌曲达到门槛后会自动同步到云端";
    }

    private void ApplyCloudGrade(GradeInfoModel? grade)
    {
        if (grade is null || !IsCloudLoggedIn)
        {
            CloudGradeBadgeText = "";
            CloudGradeTooltip = "";
            return;
        }

        var totalSeconds = grade.TotalListenSeconds ?? grade.DurationSeconds ?? 0;
        var durationText = totalSeconds > 0 ? ListeningFormat.DurationText(totalSeconds * 1000L) : "";

        CloudGradeBadgeText = (grade.Grade, durationText) switch
        {
            ( > 0 and var level, { Length: > 0 }) => $"Lv.{level} · 云端 {durationText}",
            ( > 0 and var level, _) => $"Lv.{level}",
            (_, { Length: > 0 }) => $"云端累计 {durationText}",
            _ => ""
        };

        var tooltipParts = new List<string>(3);
        if (grade.Grade is > 0)
            tooltipParts.Add($"酷狗听歌等级 Lv.{grade.Grade}");
        if (totalSeconds > 0)
            tooltipParts.Add($"云端累计听歌 {durationText}");
        if (grade.CurrentPoint is >= 0 && grade.NextGradePoint is > 0)
            tooltipParts.Add($"积分 {grade.CurrentPoint}/{grade.NextGradePoint}");
        tooltipParts.Add("在线播放每满 60 秒自动同步");
        CloudGradeTooltip = string.Join(" · ", tooltipParts);
    }

    private static SongItem MapCloudHistorySong(CloudPlayHistoryItem item)
    {
        var info = item.Info!;
        var mixSongId = item.MixSongId > 0 ? item.MixSongId : info.MixSongId;
        var singers = info.Singers ?? [];

        return new SongItem
        {
            Name = string.IsNullOrWhiteSpace(info.Name) ? "未知歌曲" : info.Name,
            Singer = string.IsNullOrWhiteSpace(info.SingerText) ? "未知歌手" : info.SingerText,
            Singers = singers,
            Hash = info.Hash ?? "",
            AlbumId = info.AlbumId ?? "",
            AlbumAudioId = mixSongId,
            AlbumName = info.AlbumName ?? "",
            AudioId = info.AudioId,
            FileId = info.FileId,
            Cover = string.IsNullOrWhiteSpace(info.Cover) ? DefaultSongCover : info.Cover,
            DurationSeconds = info.DurationMs > 0 ? info.DurationMs / 1000.0 : 0,
            PlaybackSource = SongPlaybackSource.Default
        };
    }

    private static string FormatCloudPlayedTime(long unixSeconds, DateOnly today)
    {
        if (unixSeconds <= 0)
            return "";

        var local = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
        var day = DateOnly.FromDateTime(local.DateTime);
        if (day == today)
            return local.ToString("HH:mm");
        if (day.Year == today.Year)
            return local.ToString("M/d");
        return local.ToString("yy/M/d");
    }
}
