using System;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class OnlineCollectionDetailViewModel : PageViewModelBase, ILoadErrorState, IActiveAlbumPage, IDisposable
{
    private const string DefaultSongCover = CoverAssets.Song;
    private const string DefaultCardCover = CoverAssets.Playlist;
    private const string DefaultLoadErrorTitle = "歌曲列表加载失败";
    private const string DefaultLoadErrorMessage = "请检查网络连接后重试";
    private const int PlaylistSongPageSize = 200;
    private const int AlbumSongPageSize = 50;

    private readonly PlaylistClient _playlistClient;
    private readonly AlbumClient _albumClient;
    private readonly INavigationService _navigationService;
    private readonly IMessenger _messenger;
    private readonly IKugouToastManager _toastManager;
    private readonly ILogger<OnlineCollectionDetailViewModel> _logger;

    private readonly DetailType _detailType;
    private readonly string _detailId;
    private readonly string _playlistGlobalId;
    private readonly string _playlistName;
    private readonly long _albumId;
    private long _albumAuthorId;
    private bool _albumMetadataHydrated;
    private int _currentPage = 1;
    private bool _hasMore = true;
    private bool _initialLoadFailed;
    private bool _isDisposed;

    internal Task? AlbumMetadataHydrationTask { get; private set; }
    internal Task? InitialLoadTask { get; private set; }
    internal long AlbumAuthorId => _albumAuthorId;

    [ObservableProperty]
    public partial string DetailCover { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(HasCollectionId))]
    public partial string DetailTitle { get; set; }

    [ObservableProperty]
    public partial string DetailSubTitle { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool HasLoadError { get; set; }

    [ObservableProperty]
    public partial string LoadErrorTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LoadErrorMessage { get; set; } = string.Empty;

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

    public override string DisplayName => DetailTitle;
    public override string Icon => "/Assets/Search.svg";
    public long ActiveAlbumId => _detailType == DetailType.Album ? _albumId : 0;

    public int PageSize => _detailType == DetailType.Album ? AlbumSongPageSize : PlaylistSongPageSize;
    public bool CanCollect => _detailType is DetailType.Playlist or DetailType.Album;
    public bool HasCollectionId => _detailType == DetailType.Album
        ? _albumId > 0 && !string.IsNullOrWhiteSpace(DetailTitle)
        : !string.IsNullOrWhiteSpace(_playlistGlobalId);
    public string CollectTooltip => _detailType == DetailType.Album ? "收藏专辑" : "收藏歌单";

    private OnlineCollectionDetailViewModel(
        PlaylistClient playlistClient,
        AlbumClient albumClient,
        INavigationService navigationService,
        IMessenger messenger,
        IKugouToastManager toastManager,
        ILogger<OnlineCollectionDetailViewModel> logger,
        DetailType detailType,
        string detailId,
        string title,
        string subtitle,
        string cover,
        string playlistGlobalId,
        string playlistName,
        long albumId)
    {
        _playlistClient = playlistClient;
        _albumClient = albumClient;
        _navigationService = navigationService;
        _messenger = messenger;
        _toastManager = toastManager;
        _logger = logger;
        _detailType = detailType;
        _detailId = detailId;
        _playlistGlobalId = playlistGlobalId;
        _playlistName = playlistName;
        _albumId = albumId;

        DetailTitle = title;
        DetailSubTitle = subtitle;
        DetailCover = cover;

        InitialLoadTask = LoadInitialAsync();
    }

    public static OnlineCollectionDetailViewModel CreateForPlaylist(
        SearchPlaylistItem item,
        PlaylistClient playlistClient,
        AlbumClient albumClient,
        INavigationService navigationService,
        IMessenger messenger,
        IKugouToastManager toastManager,
        ILogger<OnlineCollectionDetailViewModel> logger)
    {
        return new OnlineCollectionDetailViewModel(
            playlistClient,
            albumClient,
            navigationService,
            messenger,
            toastManager,
            logger,
            DetailType.Playlist,
            item.GlobalId,
            item.Name,
            $"{item.SongCount} 首歌曲 - {item.CreatorName}",
            string.IsNullOrWhiteSpace(item.Cover) ? DefaultCardCover : item.Cover,
            item.GlobalId,
            item.Name,
            0);
    }

    public static OnlineCollectionDetailViewModel CreateForAlbum(
        SearchAlbumItem item,
        PlaylistClient playlistClient,
        AlbumClient albumClient,
        INavigationService navigationService,
        IMessenger messenger,
        IKugouToastManager toastManager,
        ILogger<OnlineCollectionDetailViewModel> logger)
    {
        return new OnlineCollectionDetailViewModel(
            playlistClient,
            albumClient,
            navigationService,
            messenger,
            toastManager,
            logger,
            DetailType.Album,
            item.AlbumId.ToString(),
            item.Name,
            item.SingerName,
            string.IsNullOrWhiteSpace(item.Cover) ? DefaultCardCover : item.Cover,
            string.Empty,
            string.Empty,
            item.AlbumId);
    }

    private async Task LoadInitialAsync()
    {
        _initialLoadFailed = false;
        ClearLoadError();
        IsLoading = true;
        if (_detailType == DetailType.Album && _albumId > 0 && !_albumMetadataHydrated)
            AlbumMetadataHydrationTask = HydrateAlbumDetailAsync();

        try
        {
            await LoadPageAsync(isInitialLoad: true);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task HydrateAlbumDetailAsync()
    {
        try
        {
            var detail = await _albumClient.GetDetailAsync(_detailId);
            if (_isDisposed || detail is null)
                return;

            ApplyAlbumDetail(detail);
            _albumMetadataHydrated = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "静默回填专辑元数据失败，albumId={AlbumId}", _albumId);
        }
    }

    private void ApplyAlbumDetail(AlbumDetailInfo detail)
    {
        if (!string.IsNullOrWhiteSpace(detail.AlbumName))
            DetailTitle = detail.AlbumName.Trim();

        if (!string.IsNullOrWhiteSpace(detail.Cover))
            DetailCover = detail.Cover;

        var subtitle = BuildAlbumSubtitle(detail);
        if (!string.IsNullOrWhiteSpace(subtitle))
            DetailSubTitle = subtitle;

        if (_albumAuthorId <= 0 && detail.PrimaryAuthorId > 0)
            _albumAuthorId = detail.PrimaryAuthorId;
    }

    private string BuildAlbumSubtitle(AlbumDetailInfo detail)
    {
        var artist = !string.IsNullOrWhiteSpace(detail.DisplayArtist)
            ? detail.DisplayArtist
            : DetailSubTitle?.Trim() ?? string.Empty;
        var publishDate = detail.NormalizedPublishDate;

        if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(publishDate))
            return $"{artist} · {publishDate}";

        return !string.IsNullOrWhiteSpace(artist) ? artist : publishDate;
    }

    [RelayCommand]
    private async Task LoadMore()
    {
        if (IsLoading || IsLoadingMore || _isDisposed)
            return;

        if (_initialLoadFailed)
        {
            _currentPage = 1;
            _hasMore = true;
            await LoadInitialAsync();
            return;
        }

        if (!_hasMore)
            return;

        _currentPage++;
        await LoadPageAsync(isInitialLoad: false);
    }

    private async Task LoadPageAsync(bool isInitialLoad)
    {
        ClearLoadError();
        if (!isInitialLoad)
            IsLoadingMore = true;

        try
        {
            if (_detailType == DetailType.Playlist)
            {
                var data = await _playlistClient.GetSongsAsync(_detailId, _currentPage, PlaylistSongPageSize);
                if (_isDisposed)
                    return;

                if (data == null)
                {
                    _logger.LogWarning("Playlist detail response is null. detailId={DetailId} page={Page}",
                        _detailId, _currentPage);
                    MarkPageFailure(isInitialLoad, "服务器未返回歌单数据，请稍后重试");
                    return;
                }

                if (data.Status != 1)
                {
                    _logger.LogError("Error : {ErrorCode}", data.ErrorCode);
                    if (data.ErrorCode != 0 && data.Songs.Count == 0)
                    {
                        MarkPageFailure(isInitialLoad, $"歌曲列表加载失败（错误码：{data.ErrorCode}）");
                        return;
                    }
                }

                var songs = data.Songs;
                if (songs.Count < PlaylistSongPageSize)
                    _hasMore = false;

                var songItems = songs.AsValueEnumerable().Select(s =>
                {
                    var singerName = s.Singers.Count > 0
                        ? string.Join("、", s.Singers.AsValueEnumerable().Select(x => x.Name).ToArray())
                        : "未知";
                    return new SongItem
                    {
                        Name = s.Name,
                        Singer = singerName,
                        Hash = s.Hash,
                        AlbumId = s.AlbumId,
                        AlbumAudioId = s.MixSongId,
                        AlbumName = s.Album?.Name ?? "",
                        Singers = s.Singers,
                        Cover = string.IsNullOrWhiteSpace(s.Cover) ? DefaultSongCover : s.Cover,
                        DurationSeconds = s.DurationMs / 1000.0
                    };
                }).ToList();

                if (songItems.AsValueEnumerable().Any())
                    Songs.AddRange(songItems);
            }
            else if (_detailType == DetailType.Album)
            {
                var songs = await _albumClient.GetSongsAsync(_detailId, _currentPage, AlbumSongPageSize);
                if (_isDisposed)
                    return;

                if (songs == null)
                {
                    MarkPageFailure(isInitialLoad, "服务器未返回专辑数据，请稍后重试");
                    return;
                }

                if (songs.Count < AlbumSongPageSize)
                    _hasMore = false;

                var songItems = songs.AsValueEnumerable().Select(s =>
                {
                    var singerName = s.Singers.Count > 0
                        ? string.Join("、", s.Singers.AsValueEnumerable().Select(x => x.Name).ToArray())
                        : "未知";

                    return new SongItem
                    {
                        Name = s.Name,
                        Singer = singerName,
                        Hash = s.Hash,
                        AlbumId = s.AlbumId,
                        AlbumName = s.AlbumInfo.AlbumName,
                        Singers = s.Singers,
                        Cover = string.IsNullOrWhiteSpace(s.Cover) ? DefaultSongCover : s.Cover,
                        DurationSeconds = s.DurationMs / 1000.0
                    };
                }).ToList();

                if (songItems.AsValueEnumerable().Any())
                {
                    if ((string.IsNullOrWhiteSpace(DetailTitle) || string.Equals(DetailTitle, "专辑", StringComparison.Ordinal)) &&
                        !string.IsNullOrWhiteSpace(songItems[0].AlbumName))
                    {
                        DetailTitle = songItems[0].AlbumName.Trim();
                    }

                    if ((string.IsNullOrWhiteSpace(DetailCover) ||
                         string.Equals(DetailCover, DefaultCardCover, StringComparison.Ordinal) ||
                         string.Equals(DetailCover, DefaultSongCover, StringComparison.Ordinal)) &&
                        songItems[0].Cover is { } fallbackCover &&
                        !string.IsNullOrWhiteSpace(fallbackCover) &&
                        !string.Equals(fallbackCover, DefaultSongCover, StringComparison.Ordinal))
                    {
                        DetailCover = fallbackCover;
                    }

                    if (_albumAuthorId <= 0)
                    {
                        var authorId = songItems
                            .AsValueEnumerable().SelectMany(x => x.Singers)
                            .Select(x => x.Id)
                            .FirstOrDefault(x => x > 0);
                        if (authorId > 0)
                            _albumAuthorId = authorId;
                    }

                    Songs.AddRange(songItems);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载歌单/专辑详情失败");
            if (!_isDisposed)
                MarkPageFailure(isInitialLoad, ex.Message);
        }
        finally
        {
            if (!isInitialLoad)
                IsLoadingMore = false;
        }
    }

    private void MarkPageFailure(bool isInitialLoad, string? message)
    {
        if (isInitialLoad)
        {
            _initialLoadFailed = true;
            _hasMore = true;
        }
        else if (_currentPage > 1)
        {
            _currentPage--;
        }

        SetLoadError(DefaultLoadErrorTitle, message);
    }

    [RelayCommand]
    private void GoBack()
    {
        _navigationService.GoBack();
    }

    [RelayCommand]
    private async Task Collect()
    {
        if (_detailType == DetailType.Playlist)
        {
            await CollectPlaylistInternalAsync();
            return;
        }

        if (_detailType == DetailType.Album)
            await CollectAlbumInternalAsync();
    }

    private async Task CollectPlaylistInternalAsync()
    {
        if (string.IsNullOrEmpty(_playlistGlobalId))
            return;

        try
        {
            var result = await _playlistClient.CollectPlaylistAsync(_playlistName, _playlistGlobalId);
            if (result != null)
            {
                _messenger.Send(new PlaylistCollectionChangedEvent(PlaylistChangeKind.Created));
                _toastManager.CreateToast()
                    .OfType(NotificationType.Success)
                    .WithTitle("收藏成功")
                    .WithContent($"已将「{_playlistName}」收藏到我的歌单")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "收藏歌单失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("收藏失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    private async Task CollectAlbumInternalAsync()
    {
        if (_albumId <= 0 || string.IsNullOrWhiteSpace(DetailTitle))
            return;

        try
        {
            var result = await _playlistClient.CollectAlbumAsync(
                DetailTitle,
                _albumId,
                _albumAuthorId);

            if (result != null)
            {
                _messenger.Send(new PlaylistCollectionChangedEvent(PlaylistChangeKind.Created));
                _toastManager.CreateToast()
                    .OfType(NotificationType.Success)
                    .WithTitle("收藏成功")
                    .WithContent($"已将专辑「{DetailTitle}」收藏到我的歌单")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "收藏专辑失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("收藏失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        Songs.Clear();
        GC.SuppressFinalize(this);
    }
}
