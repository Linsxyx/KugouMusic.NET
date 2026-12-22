using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.History;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;

// 播放历史页的酷狗云端同步状态、听歌等级时长展示、云端全量重放刷新与本地历史分批补传逻辑。

namespace KugouAvaloniaPlayer.ViewModels;

public partial class HistoryViewModel
{
    private const string DefaultSongCover = CoverAssets.Song;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCloudNeedLogin))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineLoading))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineContent))]
    [NotifyPropertyChangedFor(nameof(CanPlayAll))]
    [NotifyPropertyChangedFor(nameof(CanSyncCloud))]
    [NotifyPropertyChangedFor(nameof(ShowCloudSyncStrip))]
    public partial bool IsCloudLoggedIn { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTimelineLoading))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineEmpty))]
    public partial bool IsCloudLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimelineEmptyTitle))]
    [NotifyPropertyChangedFor(nameof(TimelineEmptyDescription))]
    public partial string CloudSyncError { get; set; } = "";

    [ObservableProperty]
    public partial string CloudStatusText { get; set; } = "";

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

    private void InitializeCloudSyncBindings()
    {
        IsCloudLoggedIn = _cloudSync.IsLoggedIn;
        ApplyCloudGrade(_cloudSync.CurrentGrade);
        ApplyCloudHistoryState(_cloudSync.GetCloudHistoryState());
        _cloudSync.GradeInfoChanged += OnCloudGradeInfoChanged;
        _cloudSync.CloudHistoryChanged += OnCloudHistoryChanged;
    }

    private void OnCloudGradeInfoChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsCloudLoggedIn = _cloudSync.IsLoggedIn;
            ApplyCloudGrade(_cloudSync.CurrentGrade);
            if (!IsCloudLoggedIn)
                ApplyCloudHistoryState(_cloudSync.GetCloudHistoryState());
        });
    }

    private void OnCloudHistoryChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsCloudLoggedIn = _cloudSync.IsLoggedIn;
            ApplyCloudHistoryState(_cloudSync.GetCloudHistoryState());

            if (_isActive && !IsLocalOnlyFilter)
                _ = RebuildTimelineAsync();
        });
    }

    private void ActivateCloudSync()
    {
        IsCloudLoggedIn = _cloudSync.IsLoggedIn;
        ApplyCloudGrade(_cloudSync.CurrentGrade);
        ApplyCloudHistoryState(_cloudSync.GetCloudHistoryState());

        if (IsCloudLoggedIn)
        {
            _ = _cloudSync.RefreshGradeInfoAsync();
            _ = SyncCloudHistoryAsync(force: false);
        }
    }

    private async Task SyncCloudHistoryAsync(bool force)
    {
        if (!IsCloudLoggedIn)
            return;

        try
        {
            await _cloudSync.SyncCloudHistoryAsync(force: force);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "同步酷狗云端播放历史失败。");
        }
    }

    /// <summary>强制重新同步酷狗云端播放历史与听歌等级。</summary>
    [RelayCommand]
    public async Task RefreshCloudHistoryAsync()
    {
        IsCloudLoggedIn = _cloudSync.IsLoggedIn;
        if (!IsCloudLoggedIn)
        {
            ApplyCloudHistoryState(_cloudSync.GetCloudHistoryState());
            return;
        }

        try
        {
            var gradeTask = _cloudSync.RefreshGradeInfoAsync(force: true);
            var syncTask = _cloudSync.SyncCloudHistoryAsync(force: true);
            await Task.WhenAll(gradeTask, syncTask);

            ApplyCloudGrade(gradeTask.Result ?? _cloudSync.CurrentGrade);
            ApplyCloudHistoryState(_cloudSync.GetCloudHistoryState());
            await RebuildTimelineAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "刷新酷狗云端播放历史失败。");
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

    private void ApplyCloudHistoryState(CloudHistorySyncState state)
    {
        IsCloudLoading = IsCloudLoggedIn && state.IsSyncing;
        CloudSyncError = IsCloudLoggedIn ? state.LastError ?? "" : "";

        if (!IsCloudLoggedIn)
        {
            CloudStatusText = "登录后自动与酷狗概念版同步多端播放历史";
            return;
        }

        if (state.IsSyncing)
        {
            CloudStatusText = state.Records.Count > 0
                ? $"正在同步酷狗云端历史（已缓存 {state.Records.Count} 首）…"
                : "正在同步酷狗云端历史…";
            return;
        }

        if (!string.IsNullOrWhiteSpace(state.LastError))
        {
            CloudStatusText = state.Records.Count > 0
                ? $"云端同步异常（展示缓存 {state.Records.Count} 首）：{state.LastError}"
                : state.LastError;
            return;
        }

        if (state.Records.Count > 0)
        {
            var timeSuffix = state.LastSyncedAt.HasValue
                ? $" · {state.LastSyncedAt.Value.ToLocalTime():HH:mm} 更新"
                : state.IsFromCache
                    ? " · 本地缓存"
                    : "";
            CloudStatusText = $"已同步 {state.Records.Count} 首云端历史{timeSuffix}";
        }
        else
        {
            CloudStatusText = "酷狗云端多端历史已开启 · 起播在线歌曲自动同步";
        }
    }

    private void ApplyCloudGrade(GradeInfoModel? grade)
    {
        if (grade is null || !IsCloudLoggedIn)
        {
            CloudGradeBadgeText = "";
            CloudGradeTooltip = "";
            return;
        }

        var totalSeconds = grade.EffectiveListenSeconds ?? 0;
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
}
