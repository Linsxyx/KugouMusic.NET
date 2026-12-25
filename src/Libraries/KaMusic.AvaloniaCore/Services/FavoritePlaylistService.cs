using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using KaMusic.Core.Contracts;
using KaMusic.Core.Favorites;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.Services;

public sealed record PlaylistProgress(string Title, string Message);

public sealed class LikePlaylistCacheSnapshot
{
    public PlaylistItem Playlist { get; set; } = new();
    public List<SongItem> Songs { get; set; } = new();
    public string UpdatedAt { get; set; } = "";
    public string Source { get; set; } = "";
    public bool IsCompactCache { get; set; }
    public string UserId { get; set; } = "";
}

/// <summary>
///     Avalonia 收藏与加歌单交互适配层：核心“我喜欢”缓存、账号防串号、单曲串行 ToggleGate 与歌单写入全部委托给
///     <see cref="FavoriteLibraryService" />，本类仅负责 Avalonia 对话框、进度窗与 Toast 展示。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
public sealed class FavoritePlaylistService
{
    private readonly FavoriteLibraryService _library;
    private readonly IKugouToastManager _toastManager;
    private readonly IKugouDialogManager _dialogManager;
    private readonly IUiDispatcherService _uiDispatcher;
    private readonly SemaphoreSlim _addToPlaylistDialogLock = new(1, 1);

    internal TimeSpan UnlikeRetryDelay = TimeSpan.FromMilliseconds(500);

    public FavoritePlaylistService(
        FavoriteLibraryService library,
        IKugouToastManager toastManager,
        IKugouDialogManager dialogManager,
        IUiDispatcherService uiDispatcher)
    {
        _library = library;
        _toastManager = toastManager;
        _dialogManager = dialogManager;
        _uiDispatcher = uiDispatcher;
    }

    internal FavoritePlaylistService(
        UserClient userClient,
        PlaylistClient playlistClient,
        KgSessionManager sessionManager,
        UserCreatedPlaylistCacheService? userCreatedPlaylistCacheService,
        IKugouToastManager toastManager,
        IKugouDialogManager dialogManager,
        IUiDispatcherService uiDispatcher,
        ILogger<FavoritePlaylistService> logger)
        : this(
            new FavoriteLibraryService(
                userClient,
                playlistClient,
                sessionManager,
                userCreatedPlaylistCacheService,
                logger: new LoggerForwarder<FavoriteLibraryService>(logger)),
            toastManager,
            dialogManager,
            uiDispatcher)
    {
    }

    public Task LoadLikeListAsync() => _library.LoadLikeListAsync();

    public bool TryGetLikePlaylistCache(out LikePlaylistCacheSnapshot snapshot)
    {
        if (!_library.TryGetLikePlaylistSnapshot(out var coreSnapshot))
        {
            snapshot = new LikePlaylistCacheSnapshot();
            return false;
        }

        snapshot = new LikePlaylistCacheSnapshot
        {
            Playlist = new PlaylistItem
            {
                Name = coreSnapshot.Playlist.Name,
                Id = coreSnapshot.Playlist.Id,
                ListId = coreSnapshot.Playlist.ListId,
                Count = coreSnapshot.Playlist.TrackCount,
                Type = PlaylistType.Online,
                Cover = CoverAssets.Favorites
            },
            Songs = coreSnapshot.Tracks.AsValueEnumerable().Select(SongItem.FromTrack).ToList(),
            UpdatedAt = coreSnapshot.UpdatedAt,
            Source = coreSnapshot.Source,
            IsCompactCache = coreSnapshot.IsCompactCache,
            UserId = coreSnapshot.UserId
        };
        return true;
    }

    public bool IsLiked(string hash) => _library.IsLiked(hash);

    public Task<bool> ToggleLikeAsync(SongItem song, bool currentIsLiked)
    {
        _library.UnlikeRetryDelay = UnlikeRetryDelay;
        return _library.ToggleLikeAsync(song.ToTrack(), currentIsLiked);
    }

    public async Task ShowAddToPlaylistDialogAsync(SongItem song)
    {
        if (!await _addToPlaylistDialogLock.WaitAsync(0))
        {
            ShowToast(NotificationType.Information, "请稍候", "歌单列表正在加载中...");
            return;
        }

        try
        {
            var onlinePlaylists = await EnsureOnlinePlaylistsLoadedWithProgressAsync();
            if (onlinePlaylists is null)
                return;

            if (onlinePlaylists.Count == 0)
            {
                ShowToast(NotificationType.Warning, "提示", "请先创建歌单");
                return;
            }

            var dialogViewModel = new AddToPlaylistDialogViewModel(
                song.Name,
                song.Singer,
                song.Cover,
                onlinePlaylists.AsValueEnumerable().Select(AddToPlaylistDialogViewModel.ToPlaylistDialogItem).ToArray(),
                async selectedPlaylist =>
                {
                    DismissDialog();
                    await AddSongToPlaylistInnerAsync(song, selectedPlaylist.ListId, selectedPlaylist.Name);
                },
                DismissDialog);

            ShowDialog(dialogViewModel);
        }
        finally
        {
            _addToPlaylistDialogLock.Release();
        }
    }

    public Task ShowSongBatchActionDialogAsync(
        IReadOnlyList<SongItem> songs,
        IPlaybackCommands playbackCommands,
        bool allowAddToPlaylist = true)
    {
        if (songs.Count == 0)
        {
            ShowToast(NotificationType.Warning, "没有可操作的歌曲", "当前详情页还没有已加载的歌曲。");
            return Task.CompletedTask;
        }

        var dialogViewModel = new SongBatchActionDialogViewModel(
            songs,
            allowAddToPlaylist,
            selectedSongs =>
            {
                DismissDialog();
                playbackCommands.AddToQueue(selectedSongs.AsValueEnumerable().ToList());
                return Task.CompletedTask;
            },
            async selectedSongs =>
            {
                DismissDialog();
                await ShowMultiPlaylistSelectionDialogAsync(selectedSongs);
            },
            selectedSongs =>
            {
                DismissDialog();
                return playbackCommands.ReplaceQueueAsync(
                    selectedSongs.AsValueEnumerable().ToList(),
                    selectedSongs[0]);
            },
            DismissDialog);

        ShowDialog(dialogViewModel);
        return Task.CompletedTask;
    }

    private async Task ShowMultiPlaylistSelectionDialogAsync(IReadOnlyList<SongItem> songs)
    {
        if (!await _addToPlaylistDialogLock.WaitAsync(0))
        {
            ShowToast(NotificationType.Information, "请稍候", "歌单列表正在加载中...");
            return;
        }

        try
        {
            var onlinePlaylists = await EnsureOnlinePlaylistsLoadedWithProgressAsync();
            if (onlinePlaylists is null)
                return;

            if (onlinePlaylists.Count == 0)
            {
                ShowToast(NotificationType.Warning, "提示", "请先创建歌单");
                return;
            }

            var dialogViewModel = new MultiPlaylistSelectionDialogViewModel(
                songs.Count,
                onlinePlaylists.AsValueEnumerable().Select(AddToPlaylistDialogViewModel.ToPlaylistDialogItem).ToArray(),
                async selectedPlaylists =>
                {
                    DismissDialog();
                    await AddSongsToMultiplePlaylistsInnerAsync(songs, selectedPlaylists);
                },
                DismissDialog);

            ShowDialog(dialogViewModel);
        }
        finally
        {
            _addToPlaylistDialogLock.Release();
        }
    }

    private async Task<IReadOnlyList<UserPlaylistItem>?> EnsureOnlinePlaylistsLoadedWithProgressAsync()
    {
        ShowProgressDialog("加载歌单", "正在获取你的歌单列表...");
        OperationResult<IReadOnlyList<UserPlaylistItem>> result;
        try
        {
            result = await _library.EnsureCreatedPlaylistsLoadedAsync();
        }
        finally
        {
            DismissDialog();
        }

        if (result.Succeeded && result.Value is not null)
            return result.Value;

        var title = result.ErrorCode switch
        {
            FavoriteLibraryService.ErrorCodePlaylistNotInitialized => "歌单未初始化",
            FavoriteLibraryService.ErrorCodeTimeout => "加载超时",
            _ => "加载失败"
        };
        ShowToast(ToNotificationType(result.Severity), title, result.Message ?? "歌单列表获取失败，请稍后再试。");
        return null;
    }

    private async Task AddSongToPlaylistInnerAsync(SongItem song, string playlistId, string playlistName)
    {
        ShowProgressDialog("正在添加", $"准备将「{song.Name}」加入「{playlistName}」...");
        OperationResult result;
        try
        {
            result = await _library.AddTrackToPlaylistAsync(song.ToTrack(), playlistId, playlistName);
        }
        finally
        {
            DismissDialog();
        }

        var title = result.Succeeded
            ? "添加成功"
            : result.ErrorCode == FavoriteLibraryService.ErrorCodeTimeout
                ? "添加超时"
                : "添加失败";
        ShowToast(ToNotificationType(result.Severity), title, result.Message ?? string.Empty);
    }

    private async Task AddSongsToMultiplePlaylistsInnerAsync(
        IReadOnlyList<SongItem> songs,
        IReadOnlyList<PlaylistDialogPlaylistItemViewModel> selectedPlaylists)
    {
        if (songs.Count == 0 || selectedPlaylists.Count == 0)
            return;

        var tracks = songs.AsValueEnumerable().Select(static song => song.ToTrack()).ToArray();
        var targets = selectedPlaylists.AsValueEnumerable()
            .Select(static p => new PlaylistTarget(p.ListId, p.Name))
            .ToArray();

        ShowProgressDialog("正在添加", $"准备将 {tracks.Length} 首歌曲加入 {targets.Length} 个歌单...");
        OperationResult<BatchAddToPlaylistsResult> result;
        try
        {
            result = await _library.AddTracksToPlaylistsAsync(tracks, targets);
        }
        finally
        {
            DismissDialog();
        }

        var title = result.ErrorCode switch
        {
            FavoriteLibraryService.ErrorCodeNoValidTracks => "没有可添加的歌曲",
            FavoriteLibraryService.ErrorCodeTimeout => "添加超时",
            _ when result.Succeeded && result.Severity == OperationSeverity.Warning => "部分成功",
            _ when result.Succeeded => "添加成功",
            _ => "添加失败"
        };
        ShowToast(ToNotificationType(result.Severity), title, result.Message ?? string.Empty);
    }

    private static NotificationType ToNotificationType(OperationSeverity severity) => severity switch
    {
        OperationSeverity.Success => NotificationType.Success,
        OperationSeverity.Warning => NotificationType.Warning,
        OperationSeverity.Error => NotificationType.Error,
        _ => NotificationType.Information
    };

    private void ShowDialog(object content)
    {
        void Show()
        {
            _dialogManager.CreateDialog()
                .WithContent(content)
                .TryShow();
        }

        _uiDispatcher.RunOrPost(Show);
    }

    private void ShowProgressDialog(string title, string message) =>
        ShowDialog(new PlaylistProgress(title, message));

    private void DismissDialog()
    {
        void Dismiss()
        {
            _dialogManager.DismissDialog();
        }

        _uiDispatcher.RunOrPost(Dismiss);
    }

    private void ShowToast(NotificationType type, string title, string content)
    {
        _toastManager.CreateToast()
            .OfType(type)
            .WithTitle(title)
            .WithContent(content)
            .Dismiss().ByClicking()
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Queue();
    }
}
