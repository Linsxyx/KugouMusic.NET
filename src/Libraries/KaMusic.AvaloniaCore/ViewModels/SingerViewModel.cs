using System;
using System.Collections.Generic;
using ZLinq;
using System.Threading;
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

namespace KugouAvaloniaPlayer.ViewModels;

public partial class SingerViewModel : PageViewModelBase, IDetailLoadErrorState, IActiveAlbumPage, IDisposable
{
    private const string HotSortText = "热门";
    private const string NewSortText = "最新";
    private const string AlbumsText = "专辑";
    private const string DefaultDetailLoadErrorTitle = "歌曲列表加载失败";
    private const string DefaultDetailLoadErrorMessage = "请检查网络连接后重试";
    private const string DefaultSongCover = CoverAssets.Song;
    private const string DefaultCardCover = CoverAssets.Playlist;

    private readonly string _authorId;
    private readonly ILogger<SingerViewModel> _logger;
    private readonly IMessenger _messenger;
    private readonly ArtistClient _artistClient;
    private readonly AlbumClient _albumClient;
    private readonly PlaylistClient _playlistClient;
    private readonly IKugouToastManager _toastManager;

    private int _currentPage = 1;
    private int _currentAlbumPage = 1;
    private int _currentAlbumDetailPage = 1;
    private bool _hasMoreAlbums = true;
    private bool _hasMoreAlbumSongs = true;
    private bool _initialAlbumSongsLoadFailed;
    private long _currentAlbumId;
    private long _currentAlbumAuthorId;
    private bool _isDisposed;
    private int _albumRequestVersion;
    private int _albumSongsRequestVersion;
    private int _songRequestVersion;

    [ObservableProperty]
    public partial string CurrentSortText { get; set; } = HotSortText;

    private bool _hasMoreSongs = true;
    private bool _hasOfficialAvatar;

    // 最新/热门切换
    [ObservableProperty]
    public partial bool IsHotSort { get; set; } = true;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingAlbums { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreAlbums { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingAlbumSongs { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreAlbumSongs { get; set; }

    [ObservableProperty]
    public partial bool IsAlbumBrowserVisible { get; set; }

    [ObservableProperty]
    public partial bool IsAlbumDetailVisible { get; set; }

    [ObservableProperty]
    public partial string SingerAvatar { get; set; }

    [ObservableProperty]
    public partial string SingerName { get; set; }

    [ObservableProperty]
    public partial string? AlbumDetailCover { get; set; }

    [ObservableProperty]
    public partial string? AlbumDetailTitle { get; set; }

    [ObservableProperty]
    public partial string? AlbumDetailSubTitle { get; set; }

    [ObservableProperty]
    public partial bool HasDetailLoadError { get; set; }

    [ObservableProperty]
    public partial string DetailLoadErrorTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DetailLoadErrorMessage { get; set; } = string.Empty;

    public void ClearDetailLoadError()
    {
        HasDetailLoadError = false;
        DetailLoadErrorTitle = string.Empty;
        DetailLoadErrorMessage = string.Empty;
    }

    internal void SetDetailLoadError(string title, string? message)
    {
        DetailLoadErrorTitle = string.IsNullOrWhiteSpace(title) ? DefaultDetailLoadErrorTitle : title;
        DetailLoadErrorMessage = string.IsNullOrWhiteSpace(message) ? DefaultDetailLoadErrorMessage : message;
        HasDetailLoadError = true;
    }

    public SingerViewModel(
        ArtistClient artistClient,
        AlbumClient albumClient,
        PlaylistClient playlistClient,
        IKugouToastManager toastManager,
        IMessenger messenger,
        ILogger<SingerViewModel> logger,
        string authorId,
        string singerName)
    {
        _artistClient = artistClient;
        _albumClient = albumClient;
        _playlistClient = playlistClient;
        _toastManager = toastManager;
        _messenger = messenger;
        _logger = logger;
        _authorId = authorId;
        SingerName = singerName;
        SingerAvatar = CoverAssets.Singer;
        _ = LoadSongsAsync();
    }

    public override string DisplayName => "歌手详情";
    public long ActiveAlbumId => IsAlbumDetailVisible ? _currentAlbumId : 0;
    public override string Icon => CoverAssets.Singer;

    public IReadOnlyList<string> SortOptions { get; } = [HotSortText, NewSortText, AlbumsText];

    public AvaloniaList<SongItem> Songs { get; } = new();
    public AvaloniaList<SingerAlbumItem> Albums { get; } = new();
    public AvaloniaList<SongItem> AlbumSongs { get; } = new();

    public bool IsSongListVisible => !IsAlbumBrowserVisible && !IsAlbumDetailVisible;

    partial void OnCurrentSortTextChanged(string value)
    {
        if (_isDisposed)
            return;

        if (string.IsNullOrWhiteSpace(value))
        {
            CurrentSortText = HotSortText;
            return;
        }

        if (value == AlbumsText)
        {
            ClearDetailLoadError();
            _initialAlbumSongsLoadFailed = false;
            IsAlbumBrowserVisible = true;
            IsAlbumDetailVisible = false;
            OnPropertyChanged(nameof(IsSongListVisible));
            if (Albums.Count == 0)
                _ = LoadAlbumsAsync();
            return;
        }

        ClearDetailLoadError();
        _initialAlbumSongsLoadFailed = false;
        IsAlbumBrowserVisible = false;
        IsAlbumDetailVisible = false;
        OnPropertyChanged(nameof(IsSongListVisible));
        IsHotSort = value != NewSortText;
        _ = LoadSongsAsync();
    }

    partial void OnIsAlbumBrowserVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSongListVisible));
    }

    partial void OnIsAlbumDetailVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSongListVisible));
    }

    private async Task LoadSongsAsync()
    {
        if (_isDisposed)
            return;

        var requestVersion = Interlocked.Increment(ref _songRequestVersion);
        IsLoading = true;

        try
        {
            if (!_hasOfficialAvatar)
            {
                var avatar = await LoadOfficialAvatarAsync();
                if (!IsCurrentRequest(requestVersion, _songRequestVersion))
                    return;

                if (avatar is not null)
                {
                    _hasOfficialAvatar = true;
                    SingerAvatar = avatar;
                }
            }

            Songs.Clear();
            _hasMoreSongs = true;

            var firstPage = 1;

            var success = await LoadMoreSongsInternal(firstPage, requestVersion);

            if (success)
                _currentPage = firstPage;
        }
        finally
        {
            // 确保无论如何最后取消加载状态
            if (IsCurrentRequest(requestVersion, _songRequestVersion))
                IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task LoadMore()
    {
        if (_isDisposed || IsLoadingMore || IsLoading || !_hasMoreSongs)
            return;

        var nextPage = _currentPage + 1;
        var requestVersion = _songRequestVersion;

        var success = await LoadMoreSongsInternal(nextPage, requestVersion);

        if (success)
            _currentPage = nextPage;
    }

    private async Task<bool> LoadMoreSongsInternal(int page, int requestVersion)
    {
        IsLoadingMore = true;
        try
        {
            var sort = IsHotSort ? "hot" : "new";
            var result = await _artistClient.GetAudiosAsync(
                _authorId, page, 100, sort);
            if (!IsCurrentRequest(requestVersion, _songRequestVersion))
                return false;

            if (result?.Songs == null)
                return false;

            if (result.Songs.Count < 100)
                _hasMoreSongs = false;

            var songItems = result.Songs
                .AsValueEnumerable().Where(item => !string.IsNullOrEmpty(item.Hash))
                .Select(item => new SongItem
                {
                    Name = item.Name,
                    Singer = item.SingerName,
                    Hash = item.Hash,
                    AlbumId = item.AlbumId.ToString(),
                    AlbumAudioId = item.AlbumAudioId,
                    AlbumName = item.AlbumName,
                    DurationSeconds = item.Duration / 1000.0,
                    Cover = item.TransParam?.UnionCover
                })
                .ToList();

            if (songItems.Count > 0)
                Songs.AddRange(songItems);

            // Keep the first usable cover across pagination and sort changes.
            if (!_hasOfficialAvatar && SingerAvatar == CoverAssets.Singer)
                SingerAvatar = songItems.AsValueEnumerable().Select(song => NormalizeAvatar(song.Cover))
                    .FirstOrDefault(cover => cover != null) ?? CoverAssets.Singer;

            return true;
        }
        catch (Exception ex)
        {
            if (_isDisposed)
                return false;

            _logger.LogWarning(ex, "加载歌手歌曲失败，authorId={AuthorId}, page={Page}", _authorId, page);
            return false;
        }
        finally
        {
            if (IsCurrentRequest(requestVersion, _songRequestVersion))
            {
                IsLoading = false;
                IsLoadingMore = false;
            }
        }
    }

    private async Task<string?> LoadOfficialAvatarAsync()
    {
        try
        {
            var detail = await _artistClient.GetDetailAsync(_authorId);
            return detail?.Status == 1 ? NormalizeAvatar(detail.Cover) : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载歌手详情失败，authorId={AuthorId}", _authorId);
            return null;
        }
    }

    private static string? NormalizeAvatar(string? source)
    {
        // The shared URL normalizer rejects local resources (including all avares://
        // defaults) and resolves KuGou's {size} template at the cover cache size.
        var url = BoundedDiskCachedWebImageLoader.TryNormalizeRemoteUrl(source);
        return url is null || url.Contains("nopic", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("default_singer", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("default_song", StringComparison.OrdinalIgnoreCase)
            ? null : url;
    }

    [RelayCommand]
    private void ToggleSort()
    {
        CurrentSortText = IsHotSort ? NewSortText : HotSortText;
    }

    [RelayCommand]
    private async Task LoadMoreAlbums()
    {
        if (_isDisposed || IsLoadingAlbums || IsLoadingMoreAlbums || !_hasMoreAlbums)
            return;

        var nextPage = _currentAlbumPage + 1;
        var requestVersion = _albumRequestVersion;
        var success = await LoadMoreAlbumsInternal(nextPage, requestVersion);
        if (success)
            _currentAlbumPage = nextPage;
    }

    private async Task LoadAlbumsAsync()
    {
        if (_isDisposed)
            return;

        var requestVersion = Interlocked.Increment(ref _albumRequestVersion);
        IsLoadingAlbums = true;

        try
        {
            if (!IsCurrentRequest(requestVersion, _albumRequestVersion))
                return;

            Albums.Clear();
            _currentAlbumPage = 1;
            _hasMoreAlbums = true;

            await LoadMoreAlbumsInternal(_currentAlbumPage, requestVersion);
        }
        finally
        {
            if (IsCurrentRequest(requestVersion, _albumRequestVersion))
                IsLoadingAlbums = false;
        }
    }

    private async Task<bool> LoadMoreAlbumsInternal(int page, int requestVersion)
    {
        IsLoadingMoreAlbums = true;
        try
        {
            var result = await _artistClient.GetAlbumsAsync(_authorId, page, 50, "new");
            if (!IsCurrentRequest(requestVersion, _albumRequestVersion))
                return false;

            if (result?.Albums == null)
                return false;

            if (result.Albums.Count < 50)
                _hasMoreAlbums = false;

            var albums = result.Albums
                .AsValueEnumerable().Where(x => x.AlbumId > 0 && !string.IsNullOrWhiteSpace(x.AlbumName))
                .Select(ToSingerAlbumItem)
                .ToList();

            if (albums.Count > 0)
                Albums.AddRange(albums);

            return true;
        }
        catch (Exception ex)
        {
            if (_isDisposed)
                return false;

            _logger.LogWarning(ex, "加载歌手专辑失败，authorId={AuthorId}, page={Page}", _authorId, page);
            return false;
        }
        finally
        {
            if (IsCurrentRequest(requestVersion, _albumRequestVersion))
                IsLoadingMoreAlbums = false;
        }
    }

    [RelayCommand]
    private async Task OpenAlbum(SingerAlbumItem? item)
    {
        if (_isDisposed || item == null)
            return;

        var requestVersion = Interlocked.Increment(ref _albumSongsRequestVersion);
        _currentAlbumId = item.AlbumId;
        _currentAlbumAuthorId = item.AuthorId;
        if (_currentAlbumAuthorId <= 0 && long.TryParse(_authorId, out var authorId))
            _currentAlbumAuthorId = authorId;

        _currentAlbumDetailPage = 1;
        _hasMoreAlbumSongs = true;
        _initialAlbumSongsLoadFailed = false;
        ClearDetailLoadError();
        AlbumSongs.Clear();

        AlbumDetailTitle = item.AlbumName;
        AlbumDetailSubTitle = item.Subtitle;
        AlbumDetailCover = item.Cover;

        IsAlbumBrowserVisible = false;
        IsAlbumDetailVisible = true;
        IsLoadingAlbumSongs = true;

        try
        {
            await LoadMoreAlbumSongsInternal(requestVersion, isInitialLoad: true);
        }
        finally
        {
            if (IsCurrentRequest(requestVersion, _albumSongsRequestVersion))
                IsLoadingAlbumSongs = false;
        }
    }

    [RelayCommand]
    private async Task LoadMoreAlbumSongs()
    {
        if (_isDisposed || IsLoadingAlbumSongs || IsLoadingMoreAlbumSongs || _currentAlbumId <= 0)
            return;

        if (_initialAlbumSongsLoadFailed)
        {
            _currentAlbumDetailPage = 1;
            _hasMoreAlbumSongs = true;
            _initialAlbumSongsLoadFailed = false;
            var requestVersion = _albumSongsRequestVersion;
            IsLoadingAlbumSongs = true;
            try
            {
                await LoadMoreAlbumSongsInternal(requestVersion, isInitialLoad: true);
            }
            finally
            {
                if (IsCurrentRequest(requestVersion, _albumSongsRequestVersion))
                    IsLoadingAlbumSongs = false;
            }
            return;
        }

        if (!_hasMoreAlbumSongs)
            return;

        _currentAlbumDetailPage++;
        await LoadMoreAlbumSongsInternal(_albumSongsRequestVersion, isInitialLoad: false);
    }

    private async Task LoadMoreAlbumSongsInternal(int requestVersion, bool isInitialLoad)
    {
        ClearDetailLoadError();
        IsLoadingMoreAlbumSongs = true;
        try
        {
            var response = await _albumClient.GetAlbumSongsPageAsync(_currentAlbumId.ToString(), _currentAlbumDetailPage, 50);
            if (!IsCurrentRequest(requestVersion, _albumSongsRequestVersion))
                return;

            if (response.Status is not null and not 1 && (response.Songs == null || response.Songs.Count == 0))
            {
                _logger.LogWarning("加载歌手专辑详情失败，albumId={AlbumId}, page={Page}, error={ErrorCode}",
                    _currentAlbumId, _currentAlbumDetailPage, response.ErrorCode);
                MarkAlbumSongsFailure(isInitialLoad, response.ErrorCode is > 0
                    ? $"专辑歌曲加载失败（错误码：{response.ErrorCode}）"
                    : "服务器未返回专辑数据，请稍后重试");
                return;
            }

            var songs = response.Songs;
            if (songs == null)
            {
                MarkAlbumSongsFailure(isInitialLoad, "服务器未返回专辑数据，请稍后重试");
                return;
            }

            _initialAlbumSongsLoadFailed = false;
            if (songs.Count < 50)
                _hasMoreAlbumSongs = false;

            var songItems = songs.AsValueEnumerable().Select(s =>
            {
                var singerName = s.Singers.Count > 0
                    ? string.Join("、", s.Singers.AsValueEnumerable().Select(x => x.Name).ToArray())
                    : SingerName;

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
            }).Where(x => !string.IsNullOrWhiteSpace(x.Hash)).ToList();

            if (songItems.Count <= 0)
                return;

            if (_currentAlbumAuthorId <= 0)
            {
                var authorId = songItems
                    .AsValueEnumerable().SelectMany(x => x.Singers)
                    .Select(x => x.Id)
                    .FirstOrDefault(x => x > 0);
                if (authorId > 0)
                    _currentAlbumAuthorId = authorId;
            }

            AlbumSongs.AddRange(songItems);
        }
        catch (Exception ex)
        {
            if (_isDisposed)
                return;

            _logger.LogError(ex, "加载歌手专辑详情失败，albumId={AlbumId}, page={Page}",
                _currentAlbumId, _currentAlbumDetailPage);
            if (IsCurrentRequest(requestVersion, _albumSongsRequestVersion))
                MarkAlbumSongsFailure(isInitialLoad, ex.Message);
        }
        finally
        {
            if (IsCurrentRequest(requestVersion, _albumSongsRequestVersion))
                IsLoadingMoreAlbumSongs = false;
        }
    }

    private void MarkAlbumSongsFailure(bool isInitialLoad, string? message)
    {
        if (isInitialLoad)
        {
            _initialAlbumSongsLoadFailed = true;
            _hasMoreAlbumSongs = true;
        }
        else if (_currentAlbumDetailPage > 1)
        {
            _currentAlbumDetailPage--;
        }

        SetDetailLoadError(DefaultDetailLoadErrorTitle, message);
    }

    [RelayCommand]
    private void BackToAlbums()
    {
        if (_isDisposed)
            return;

        ClearDetailLoadError();
        _initialAlbumSongsLoadFailed = false;
        IsAlbumDetailVisible = false;
        IsAlbumBrowserVisible = true;
        AlbumSongs.Clear();
    }

    [RelayCommand]
    private async Task CollectAlbum()
    {
        if (_isDisposed || _currentAlbumId <= 0 || string.IsNullOrWhiteSpace(AlbumDetailTitle))
            return;

        try
        {
            var result = await _playlistClient.CollectAlbumAsync(
                AlbumDetailTitle,
                _currentAlbumId,
                _currentAlbumAuthorId);

            if (_isDisposed)
                return;

            if (result == null)
                return;

            _messenger.Send(new PlaylistCollectionChangedEvent(PlaylistChangeKind.Created));
            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("收藏成功")
                .WithContent($"已将专辑「{AlbumDetailTitle}」收藏到我的歌单")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            if (_isDisposed)
                return;

            _logger.LogError(ex, "收藏歌手专辑失败，albumId={AlbumId}", _currentAlbumId);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("收藏失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    private static SingerAlbumItem ToSingerAlbumItem(ArtistAlbumItem item)
    {
        var author = ResolveAlbumAuthorName(item);
        var authorId = item.Authors.AsValueEnumerable().Select(x => x.AuthorId).FirstOrDefault(x => x > 0);
        return new SingerAlbumItem(
            item.AlbumId,
            item.AlbumName,
            author,
            ResolveAlbumCover(item),
            BuildAlbumSubtitle(item, author),
            authorId);
    }

    private static string ResolveAlbumCover(ArtistAlbumItem item)
    {
        var cover = string.IsNullOrWhiteSpace(item.SizableCover) ? item.Cover : item.SizableCover;
        if (string.IsNullOrWhiteSpace(cover))
            return DefaultCardCover;

        return cover.Replace("{size}", "400");
    }

    private static string ResolveAlbumAuthorName(ArtistAlbumItem item)
    {
        return string.IsNullOrWhiteSpace(item.AuthorName)
            ? string.Join("、", item.Authors.AsValueEnumerable().Select(x => x.AuthorName).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray())
            : item.AuthorName;
    }

    private static string BuildAlbumSubtitle(ArtistAlbumItem item, string author)
    {
        if (!string.IsNullOrWhiteSpace(item.PublishDate) && !string.IsNullOrWhiteSpace(author))
            return $"{author} - {item.PublishDate}";

        if (!string.IsNullOrWhiteSpace(item.PublishDate))
            return item.PublishDate;

        return author;
    }

    private bool IsCurrentRequest(int requestVersion, int currentVersion)
    {
        return !_isDisposed && requestVersion == currentVersion;
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        Interlocked.Increment(ref _songRequestVersion);
        Interlocked.Increment(ref _albumRequestVersion);
        Interlocked.Increment(ref _albumSongsRequestVersion);

        Songs.Clear();
        Albums.Clear();
        AlbumSongs.Clear();
        GC.SuppressFinalize(this);
    }
}

public sealed record SingerAlbumItem(
    long AlbumId,
    string AlbumName,
    string AuthorName,
    string Cover,
    string Subtitle,
    long AuthorId);
