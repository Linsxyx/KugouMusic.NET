using KugouAvaloniaPlayer.Services;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class UserCloudViewModel(
    UserClient userClient,
    IKugouToastManager toastManager,
    ILogger<UserCloudViewModel> logger) : PageViewModelBase, ILoadErrorState
{
    private const int PageSize = 100;
    private const string DefaultCollectionCover = CoverAssets.Playlist;
    private const string DefaultSongCover = CoverAssets.Song;
    private const string DefaultLoadErrorTitle = "云盘数据加载失败";
    private const string DefaultLoadErrorMessage = "请检查网络连接后重试";

    private int _currentPage = 1;
    private CancellationTokenSource? _backgroundLoadCts;
    private int _loadVersion;
    private bool _hasMoreSongs = true;
    private bool _isBackgroundLoading;

    [ObservableProperty]
    public partial string Cover { get; set; } = DefaultCollectionCover;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial string Subtitle { get; set; } = "登录后可查看你的云盘歌曲";

    [ObservableProperty]
    public partial string Title { get; set; } = "我的云盘";

    [ObservableProperty]
    public partial bool HasLoadError { get; set; }

    [ObservableProperty]
    public partial string LoadErrorTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LoadErrorMessage { get; set; } = string.Empty;

    public override string DisplayName => "用户云盘";
    public override string Icon => "/Assets/cloud-download-svgrepo-com.svg";

    public AvaloniaList<SongItem> Songs { get; } = new();

    public void ClearLoadError()
    {
        HasLoadError = false;
        LoadErrorTitle = string.Empty;
        LoadErrorMessage = string.Empty;
    }

    internal void SetLoadError(string title, string? message)
    {
        LoadErrorTitle = string.IsNullOrWhiteSpace(title) ? DefaultLoadErrorTitle : title;
        LoadErrorMessage = string.IsNullOrWhiteSpace(message) ? DefaultLoadErrorMessage : message;
        HasLoadError = true;
    }

    [RelayCommand]
    private async Task LoadCloud()
    {
        if (IsLoading)
            return;

        CancelBackgroundLoad();
        ClearLoadError();
        var loadVersion = Interlocked.Increment(ref _loadVersion);

        if (!userClient.IsLoggedIn())
        {
            Songs.Clear();
            _currentPage = 1;
            _hasMoreSongs = false;
            Cover = DefaultCollectionCover;
            Subtitle = "登录后可查看你的云盘歌曲";
            return;
        }

        IsLoading = true;
        IsLoadingMore = false;
        Songs.Clear();
        _currentPage = 1;
        _hasMoreSongs = true;

        var loaded = false;
        try
        {
            loaded = await LoadPageInternalAsync(1, resetExisting: true, loadVersion);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载云盘歌曲失败");
            if (IsCurrentLoad(loadVersion))
                SetLoadError(DefaultLoadErrorTitle, ex.Message);
            toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("加载云盘失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsLoading = false;
        }

        if (loaded)
            StartBackgroundLoad(loadVersion);
    }

    [RelayCommand]
    private async Task LoadMore()
    {
        if (IsLoading || IsLoadingMore || _isBackgroundLoading || !_hasMoreSongs || !userClient.IsLoggedIn())
            return;

        ClearLoadError();
        IsLoadingMore = true;

        try
        {
            await LoadPageInternalAsync(_currentPage + 1, resetExisting: false, _loadVersion);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载更多云盘歌曲失败");
            SetLoadError("加载更多云盘歌曲失败", ex.Message);
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    private async Task<bool> LoadPageInternalAsync(int page, bool resetExisting, int loadVersion)
    {
        var data = await userClient.GetCloudAsync(page, PageSize);
        if (!IsCurrentLoad(loadVersion))
            return false;

        if (data == null)
        {
            _hasMoreSongs = false;
            if (resetExisting)
            {
                Cover = DefaultCollectionCover;
                Subtitle = "暂时无法读取云盘数据";
                SetLoadError(DefaultLoadErrorTitle, "暂时无法读取云盘数据");
            }
            return false;
        }

        if (data.Status != 1)
        {
            _hasMoreSongs = false;
            if (resetExisting)
            {
                Cover = DefaultCollectionCover;
                Subtitle = "云盘数据加载失败";
                SetLoadError(
                    DefaultLoadErrorTitle,
                    data.ErrorCode != 0 ? $"云盘数据加载失败（错误码：{data.ErrorCode}）" : "云盘数据加载失败");
            }
            logger.LogWarning("加载云盘数据失败。status={Status}, errorCode={ErrorCode}", data.Status, data.ErrorCode);
            return false;
        }

        ClearLoadError();
        Subtitle = BuildSubtitle(data);

        var songItems = data.Songs.AsValueEnumerable().Select(ToSongItem).ToList();
        if (resetExisting)
            Songs.Clear();

        if (songItems.Count > 0)
            Songs.AddRange(songItems);

        _currentPage = page;

        if (resetExisting)
        {
            Cover = songItems.AsValueEnumerable()
                        .Select(x => x.Cover)
                        .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x) &&
                                             !string.Equals(x, DefaultSongCover, StringComparison.OrdinalIgnoreCase))
                    ?? DefaultCollectionCover;
        }

        _hasMoreSongs = songItems.Count >= PageSize && (data.ListCount <= 0 || Songs.Count < data.ListCount);
        return true;
    }

    private void StartBackgroundLoad(int loadVersion)
    {
        if (!IsCurrentLoad(loadVersion) || !_hasMoreSongs)
            return;

        CancelBackgroundLoad();

        var cts = new CancellationTokenSource();
        _backgroundLoadCts = cts;
        _isBackgroundLoading = true;
        _ = CompleteCloudInBackgroundAsync(loadVersion, cts);
    }

    private async Task CompleteCloudInBackgroundAsync(int loadVersion, CancellationTokenSource cts)
    {
        IsLoadingMore = true;
        try
        {
            while (!cts.IsCancellationRequested && IsCurrentLoad(loadVersion) && _hasMoreSongs)
            {
                var loaded = await LoadPageInternalAsync(_currentPage + 1, resetExisting: false, loadVersion);
                if (!loaded)
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "后台补全云盘歌曲失败。page={Page}", _currentPage + 1);
        }
        finally
        {
            if (ReferenceEquals(_backgroundLoadCts, cts))
            {
                _backgroundLoadCts = null;
                _isBackgroundLoading = false;
                IsLoadingMore = false;
                cts.Dispose();
            }
        }
    }

    private bool IsCurrentLoad(int loadVersion)
    {
        return _loadVersion == loadVersion && userClient.IsLoggedIn();
    }

    private void CancelBackgroundLoad()
    {
        var cts = _backgroundLoadCts;
        _backgroundLoadCts = null;
        _isBackgroundLoading = false;
        IsLoadingMore = false;

        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    internal static SongItem ToSongItem(UserCloudSong song)
    {
        var singerName = song.Authors.Count > 0
            ? string.Join("、", song.Authors.AsValueEnumerable().Select(x => x.AuthorName).ToArray())
            : string.IsNullOrWhiteSpace(song.AuthorName) ? "未知" : song.AuthorName;

        var singers = song.Authors.AsValueEnumerable().Select(x => new SingerLite
        {
            Id = x.AuthorId,
            Name = x.AuthorName,
            SingerPic = x.Avatar ?? string.Empty
        }).ToList();

        return new SongItem
        {
            Name = song.Name,
            Singer = singerName,
            Hash = song.Hash,
            AudioId = song.AudioId,
            AlbumId = song.Album?.AlbumId > 0
                ? song.Album.AlbumId.ToString(CultureInfo.InvariantCulture)
                : string.Empty,
            AlbumAudioId = song.AlbumAudioId,
            AlbumName = song.Album?.AlbumName ?? string.Empty,
            Cover = string.IsNullOrWhiteSpace(song.Cover) ? DefaultSongCover : song.Cover,
            DurationSeconds = song.DurationMs / 1000.0,
            Singers = singers,
            PlaybackSource = SongPlaybackSource.UserCloud
        };
    }

    private static string BuildSubtitle(UserCloudResponse response)
    {
        var songPart = response.ListCount > 0 ? $"{response.ListCount} 首歌曲" : "云盘歌曲";
        if (response.MaxSize <= 0)
            return songPart;

        return $"{songPart} · 已用 {FormatBytes(response.UsedSize)} / {FormatBytes(response.MaxSize)}";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = Math.Max(bytes, 0);
        var unitIndex = 0;

        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        var format = unitIndex == 0 ? "0" : "0.##";
        return value.ToString(format, CultureInfo.InvariantCulture) + " " + units[unitIndex];
    }
}
