using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class LocalMusicLibraryViewModel
{
    public AvaloniaList<LocalSourceItem> LibrarySources { get; } = new();

    private async Task RefreshStatsAndSourcesInternalAsync()
    {
        var stats = await _localMusicLibraryService.GetStatsAsync(SelectedGlobalSource);
        var sources = await _localMusicLibraryService.GetSourcesAsync();

        LibrarySources.Clear();
        LibrarySources.AddRange(sources.Select(s => new LocalSourceItem(s)));

        TotalTrackCount = stats.TotalTracks;
        LocalTrackCount = stats.LocalTracks;
        JellyfinTrackCount = stats.JellyfinTracks;
        TotalAlbumCount = stats.TotalAlbums;
        TotalArtistCount = stats.TotalArtists;
        OfflineSourceCount = stats.OfflineSources;
        MissingTrackCount = stats.MissingTracks;

        FolderPlaylistCount = LibrarySources.Count(s => s.IsLocalFolder);
        JellyfinPlaylistCount = LibrarySources.Count(s => s.IsJellyfin);
        RebuildExcludedFoldersList();
    }

    [RelayCommand]
    private async Task ImportLocalFolder()
    {
        var path = await _folderPickerService.PickSingleFolderAsync("选择本地音乐文件夹");
        if (string.IsNullOrWhiteSpace(path))
            return;

        IsLoadingMore = true;
        IsScanningProgressVisible = true;
        ScanProgressPercentage = 0;
        ScanProgressMessage = "准备扫描本地音乐目录...";
        try
        {
            var progress = new Progress<LocalScanProgress>(p =>
            {
                ScanProgressPercentage = p.Percentage;
                ScanProgressMessage = p.Message;
            });

            var result = await _localMusicLibraryService.ImportFolderSourceAsync(path, progress, forceFullRescan: false);
            await LoadLocalLibraryAsync();

            if (_folderWatcher is not null && EnableFolderWatcher)
                _ = _folderWatcher.SyncWatchedSourcesAsync();

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("导入完成")
                .WithContent($"已同步目录「{result.Source.Name}」，共 {result.Source.TrackCount} 首（跳过未变 {result.SkippedUnchanged} 首）。")
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入本地文件夹失败 path={Path}", path);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("导入失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsScanningProgressVisible = false;
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task RefreshLocalLibrary()
    {
        await RefreshAllSourcesCoreAsync(forceFullRescan: false);
    }

    [RelayCommand]
    private async Task ForceFullRescanLocalLibrary()
    {
        await RefreshAllSourcesCoreAsync(forceFullRescan: true);
    }

    private async Task RefreshAllSourcesCoreAsync(bool forceFullRescan)
    {
        if (IsRefreshingLocalLibrary)
            return;

        IsRefreshingLocalLibrary = true;
        IsScanningProgressVisible = true;
        ScanProgressPercentage = 0;
        ScanProgressMessage = forceFullRescan ? "正在全量重扫全部音乐库源..." : "正在增量扫描音乐库源...";

        try
        {
            var localProgress = new Progress<LocalScanProgress>(p =>
            {
                ScanProgressPercentage = p.Percentage;
                ScanProgressMessage = p.Message;
            });
            var jfProgress = new Progress<JellyfinImportProgress>(p =>
            {
                ScanProgressPercentage = p.Percentage;
                ScanProgressMessage = p.Message;
            });

            var results = await _localMusicLibraryService.RefreshAllSourcesAsync(
                localProgress,
                jfProgress,
                forceFullRescan);

            await LoadLocalLibraryAsync();

            var offlineCount = results.Count(r => r.SkippedOffline);
            var updatedTotal = results.Sum(r => r.UpdatedFiles);
            var skippedTotal = results.Sum(r => r.SkippedUnchanged);
            var relinkedTotal = results.Sum(r => r.RelinkedFiles);

            string summary;
            if (results.Count == 0)
            {
                summary = "当前还没有可刷新的导入源。";
            }
            else if (offlineCount > 0)
            {
                summary = $"已刷新 {results.Count - offlineCount} 个源（更新 {updatedTotal} / 跳过 {skippedTotal}），{offlineCount} 个离线目录已保护。";
            }
            else if (relinkedTotal > 0)
            {
                summary = $"扫描完成：更新 {updatedTotal} 首、跳过未变 {skippedTotal} 首、自动重连移动文件 {relinkedTotal} 首。";
            }
            else
            {
                summary = $"扫描完成：更新 {updatedTotal} 首、跳过未变 {skippedTotal} 首。";
            }

            _toastManager.CreateToast()
                .OfType(offlineCount > 0 ? NotificationType.Warning : NotificationType.Success)
                .WithTitle("扫描完成")
                .WithContent(summary)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "刷新本地音乐库失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("刷新失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsScanningProgressVisible = false;
            IsRefreshingLocalLibrary = false;
        }
    }

    [RelayCommand]
    private async Task RefreshSingleSource(LocalSourceItem? source)
    {
        await RefreshSingleSourceCoreAsync(source, forceFullRescan: false);
    }

    [RelayCommand]
    private async Task ForceRescanSingleSource(LocalSourceItem? source)
    {
        await RefreshSingleSourceCoreAsync(source, forceFullRescan: true);
    }

    private async Task RefreshSingleSourceCoreAsync(LocalSourceItem? source, bool forceFullRescan)
    {
        if (source is null || IsRefreshingLocalLibrary)
            return;

        IsRefreshingLocalLibrary = true;
        IsScanningProgressVisible = true;
        ScanProgressPercentage = 0;
        ScanProgressMessage = $"正在扫描「{source.Name}」...";

        try
        {
            var localProgress = new Progress<LocalScanProgress>(p =>
            {
                ScanProgressPercentage = p.Percentage;
                ScanProgressMessage = p.Message;
            });
            var jfProgress = new Progress<JellyfinImportProgress>(p =>
            {
                ScanProgressPercentage = p.Percentage;
                ScanProgressMessage = p.Message;
            });

            var result = await _localMusicLibraryService.RefreshSourceAsync(
                source.Id,
                localProgress,
                jfProgress,
                forceFullRescan);

            await LoadLocalLibraryAsync();

            if (result is null)
                return;

            var msg = result.SkippedOffline
                ? $"目录「{source.Name}」当前不可访问，已保护原有 {result.Source.TrackCount} 首曲目。"
                : $"「{source.Name}」已同步：共 {result.Source.TrackCount} 首（更新 {result.UpdatedFiles}，跳过 {result.SkippedUnchanged}）。";

            _toastManager.CreateToast()
                .OfType(result.SkippedOffline ? NotificationType.Warning : NotificationType.Success)
                .WithTitle(result.SkippedOffline ? "目录离线" : "源刷新完成")
                .WithContent(msg)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "刷新单个源失败 sourceId={SourceId}", source.Id);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("刷新失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsScanningProgressVisible = false;
            IsRefreshingLocalLibrary = false;
        }
    }

    [RelayCommand]
    private async Task RemoveSource(LocalSourceItem? source)
    {
        if (source is null)
            return;

        var confirmed = await _dialogManager.ConfirmDestructiveAsync(
            "移除音乐库源？",
            $"确定要移除「{source.Name}」吗？磁盘或服务器上的原文件不会被删除，已被自建歌单收藏的曲目仍会保留。",
            "移除源");
        if (!confirmed)
            return;

        try
        {
            await _localMusicLibraryService.RemoveSourceAsync(source.Id);
            await LoadLocalLibraryAsync();

            if (_folderWatcher is not null && EnableFolderWatcher)
                _ = _folderWatcher.SyncWatchedSourcesAsync();

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("已移除源")
                .WithContent($"已从曲库移除「{source.Name}」")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "移除源失败 sourceId={SourceId}", source.Id);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("移除失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private async Task CleanMissingTracks()
    {
        var confirmed = await _dialogManager.ConfirmDestructiveAsync(
            "清理失效曲目记录？",
            $"当前曲库共有 {MissingTrackCount} 首已失效/移动的文件记录。清理后将移除未被自建歌单引用的失效记录。",
            "立即清理");
        if (!confirmed)
            return;

        var removed = await _localMusicLibraryService.CleanMissingTracksAsync(includePlaylistReferences: false);
        await LoadLocalLibraryAsync();

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("清理完成")
            .WithContent($"已清理 {removed} 条失效曲目记录。")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    [RelayCommand]
    private async Task ImportJellyfinLibrary()
    {
        if (IsImportingJellyfinLibrary)
            return;

        var lastSettings = GetLastJellyfinSettings();
        var options = await _createPlaylistDialogService.PromptJellyfinConnectionAsync(lastSettings);
        if (options == null)
            return;

        IsImportingJellyfinLibrary = true;
        try
        {
            var libraries = await _jellyfinClient.GetMusicLibrariesAsync(options);
            if (libraries.Count == 0)
            {
                _toastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("未找到音乐库")
                    .WithContent("当前 Jellyfin 用户没有可导入的音乐媒体库。")
                    .Dismiss().After(TimeSpan.FromSeconds(4))
                    .Dismiss().ByClicking()
                    .Queue();
                return;
            }

            SaveJellyfinSettings(options);

            var library = await _createPlaylistDialogService.PromptJellyfinLibraryAsync(libraries);
            if (library == null)
                return;

            var progressBar = new ProgressBar
            {
                Value = 0,
                Minimum = 0,
                Maximum = 100,
                ShowProgressText = true
            };
            var progressText = new TextBlock { Text = "准备导入..." };
            var progressContent = new StackPanel
            {
                Spacing = 8,
                Children = { progressText, progressBar }
            };

            var progressToast = _toastManager.CreateToast()
                .WithTitle("正在同步 Jellyfin 媒体库...")
                .WithContent(progressContent)
                .Queue();

            var progressReporter = new Progress<JellyfinImportProgress>(p =>
            {
                progressBar.Value = p.Percentage;
                progressText.Text = p.Message;
            });

            LocalLibrarySourceSummary importedSource;
            try
            {
                importedSource = await _localMusicLibraryService.ImportJellyfinSourceAsync(
                    options,
                    library,
                    progressReporter);
            }
            finally
            {
                _toastManager.Dismiss(progressToast);
            }

            // 修复旧缺陷：同步完成后仅刷新统一曲库并提示结果，不再强制跳转进随机第一张专辑
            await LoadLocalLibraryAsync();

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("Jellyfin 同步完成")
                .WithContent($"已同步媒体库「{importedSource.Name}」，共 {importedSource.TrackCount} 首曲目，已自动归入专辑与歌手视图。")
                .Dismiss().After(TimeSpan.FromSeconds(5))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入 Jellyfin 媒体库失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("导入失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(5))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsImportingJellyfinLibrary = false;
        }
    }

    private static JellyfinServerSettings? GetLastJellyfinSettings()
    {
        var fingerprint = SettingsManager.Settings.LastJellyfinServerFingerprint;
        if (string.IsNullOrWhiteSpace(fingerprint))
            return null;

        return SettingsManager.Settings.JellyfinServers.GetValueOrDefault(fingerprint);
    }

    private void SaveJellyfinSettings(JellyfinConnectionOptions options)
    {
        var fingerprint = _jellyfinClient.GetServerFingerprint(options.ServerUrl);
        SettingsManager.Settings.JellyfinServers[fingerprint] = new JellyfinServerSettings
        {
            ServerUrl = options.ServerUrl.Trim().TrimEnd('/'),
            UserId = options.UserId.Trim(),
            ApiKey = options.ApiKey.Trim()
        };
        SettingsManager.Settings.LastJellyfinServerFingerprint = fingerprint;
        SettingsManager.Save();
    }
}
