using System;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class DiscoverPlaylistTag : ObservableObject
{
    [ObservableProperty]
    public partial int Index { get; set; }

    [ObservableProperty]
    public partial int TagId { get; set; }

    [ObservableProperty]
    public partial string TagName { get; set; } = "";
}

public partial class DiscoverPlaylistTagGroup : ObservableObject
{
    [ObservableProperty]
    public partial int Index { get; set; }

    [ObservableProperty]
    public partial int TagId { get; set; }

    [ObservableProperty]
    public partial string TagName { get; set; } = "";

    public AvaloniaList<DiscoverPlaylistTag> Son { get; } = [];
}

public partial class DiscoverTagViewModel : PageViewModelBase, ILoadErrorState, IDetailLoadErrorState
{
    private const string DefaultCardCover = CoverAssets.Playlist;
    private const string DefaultSongCover = CoverAssets.Song;
    private const string DefaultLoadErrorTitle = "加载推荐歌单失败";
    private const string DefaultDetailLoadErrorTitle = "加载歌单歌曲失败";
    private const string DefaultLoadErrorMessage = "请检查网络连接后重试";
    private const int PlaylistSongPageSize = 200;

    private readonly RecommendClient _discoveryClient;
    private readonly ILogger<DiscoverTagViewModel> _logger;
    private readonly IMessenger _messenger;
    private readonly INavigationService _navigationService;
    private readonly PlaylistClient _playlistClient;
    private readonly IKugouToastManager _toastManager;
    private bool _hasMoreSongs = true;
    private int _songRequestVersion;
    private int _playlistLoadVersion;
    private int _songPage = 1;
    private bool _suppressSelectionChanged;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreSongs { get; set; }

    [ObservableProperty]
    public partial bool IsShowingSongs { get; set; }

    [ObservableProperty]
    public partial int SelectedMainIndex { get; set; }

    [ObservableProperty]
    public partial DiscoverPlaylist? SelectedPlaylist { get; set; }

    [ObservableProperty]
    public partial int SelectedSubIndex { get; set; }

    [ObservableProperty]
    public partial bool HasLoadError { get; set; }

    [ObservableProperty]
    public partial string LoadErrorTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LoadErrorMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasDetailLoadError { get; set; }

    [ObservableProperty]
    public partial string DetailLoadErrorTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DetailLoadErrorMessage { get; set; } = string.Empty;

    public DiscoverTagViewModel(
        PlaylistClient playlistClient,
        RecommendClient discoveryClient,
        INavigationService navigationService,
        IKugouToastManager toastManager,
        IMessenger messenger,
        ILogger<DiscoverTagViewModel> logger)
    {
        _playlistClient = playlistClient;
        _discoveryClient = discoveryClient;
        _navigationService = navigationService;
        _toastManager = toastManager;
        _messenger = messenger;
        _logger = logger;
        _ = LoadTagsAsync();
    }

    public override string DisplayName => "主题歌单";
    public override string Icon => "/Assets/tag-svgrepo-com.svg";

    public AvaloniaList<DiscoverPlaylistTagGroup> Categories { get; } = [];
    public AvaloniaList<DiscoverPlaylistTag> CurrentSubCategories { get; } = [];
    public AvaloniaList<DiscoverPlaylist> Playlists { get; } = [];
    public AvaloniaList<SongItem> SelectedPlaylistSongs { get; } = [];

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

    public void ClearDetailLoadError()
    {
        HasDetailLoadError = false;
        DetailLoadErrorTitle = string.Empty;
        DetailLoadErrorMessage = string.Empty;
    }

    internal void SetDetailLoadError(string title, string? message)
    {
        DetailLoadErrorTitle = string.IsNullOrWhiteSpace(title) ? DefaultDetailLoadErrorTitle : title;
        DetailLoadErrorMessage = string.IsNullOrWhiteSpace(message) ? DefaultLoadErrorMessage : message;
        HasDetailLoadError = true;
    }

    [RelayCommand]
    public async Task LoadTagsAsync()
    {
        ClearLoadError();
        IsLoading = true;
        try
        {
            var tags = await _playlistClient.GetTagsAsync();
            Categories.Clear();
            CurrentSubCategories.Clear();
            Playlists.Clear();

            if (tags == null || tags.Count == 0)
                return;

            foreach (var category in tags)
            {
                var group = new DiscoverPlaylistTagGroup
                {
                    Index = Categories.Count,
                    TagId = category.TagId,
                    TagName = category.TagName
                };

                var subTags = category.Children
                    .AsValueEnumerable().OrderBy(x => x.Sort)
                    .Select((x, idx) => new DiscoverPlaylistTag
                    {
                        Index = idx,
                        TagId = x.TagId,
                        TagName = x.TagName
                    })
                    .ToList();

                if (subTags.Count != 0)
                    group.Son.AddRange(subTags);

                Categories.Add(group);
            }

            if (Categories.Count == 0)
                return;

            _suppressSelectionChanged = true;
            SelectedMainIndex = 0;
            ResetCurrentSubCategories(0);
            SelectedSubIndex = 0;
            _suppressSelectionChanged = false;

            if (CurrentSubCategories.Count == 0)
                return;

            await LoadPlaylistsAsync(CurrentSubCategories[0].TagId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载歌单分类标签失败");
            SetLoadError("加载标签失败", ex.Message);
            ShowWarning("加载标签失败", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnSelectedMainIndexChanged(int value)
    {
        if (_suppressSelectionChanged)
            return;

        _ = HandleMainCategoryChanged(value);
    }

    partial void OnSelectedSubIndexChanged(int value)
    {
        if (_suppressSelectionChanged)
            return;

        _ = HandleSubCategoryChanged(value);
    }

    [RelayCommand]
    private void NavigateBack()
    {
        _navigationService.GoBack();
    }

    [RelayCommand]
    private void SelectMainCategory(int index)
    {
        if (index < 0 || index >= Categories.Count)
            return;

        SelectedMainIndex = index;
    }

    [RelayCommand]
    private void SelectSubCategory(int index)
    {
        if (index < 0 || index >= CurrentSubCategories.Count)
            return;

        SelectedSubIndex = index;
    }

    private void ResetCurrentSubCategories(int mainIndex)
    {
        CurrentSubCategories.Clear();

        if (mainIndex < 0 || mainIndex >= Categories.Count)
            return;

        if (Categories[mainIndex].Son.Count > 0)
            CurrentSubCategories.AddRange(Categories[mainIndex].Son);
    }

    private async Task HandleMainCategoryChanged(int index)
    {
        if (index < 0 || index >= Categories.Count)
            return;

        ResetCurrentSubCategories(index);

        _suppressSelectionChanged = true;
        SelectedSubIndex = 0;
        _suppressSelectionChanged = false;

        if (CurrentSubCategories.Count == 0)
        {
            Playlists.Clear();
            return;
        }

        await LoadPlaylistsAsync(CurrentSubCategories[0].TagId);
    }

    private async Task HandleSubCategoryChanged(int index)
    {
        if (index < 0 || index >= CurrentSubCategories.Count)
            return;

        await LoadPlaylistsAsync(CurrentSubCategories[index].TagId);
    }

    private async Task LoadPlaylistsAsync(int tagId, int withSong = 0)
    {
        _ = withSong;
        var version = ++_playlistLoadVersion;
        ClearLoadError();
        IsLoading = true;
        try
        {
            var result = await _discoveryClient.GetRecommendedPlaylistsAsync(tagId);
            if (version != _playlistLoadVersion)
                return;

            Playlists.Clear();

            if (result?.Playlists == null || result.Playlists.Count == 0)
                return;

            var items = result.Playlists.AsValueEnumerable().Select(MapDiscoverPlaylist).ToList();
            Playlists.AddRange(items);
        }
        catch (Exception ex)
        {
            if (version == _playlistLoadVersion)
            {
                var message = NetworkError.GetLocalProxyHint(ex) ?? DefaultLoadErrorMessage;
                SetLoadError(DefaultLoadErrorTitle, message);
                if (ex is not OperationCanceledException && ReferenceEquals(_navigationService?.CurrentPage, this))
                    ShowWarning("加载推荐歌单失败", message);
            }
            _logger.LogWarning(ex, "加载主题推荐歌单失败 tagId={TagId}", tagId);
        }
        finally
        {
            if (version == _playlistLoadVersion)
                IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task OpenPlaylist(DiscoverPlaylist? playlist)
    {
        if (playlist is null || string.IsNullOrWhiteSpace(playlist.GlobalId))
            return;

        ClearDetailLoadError();
        SelectedPlaylist = playlist;
        IsShowingSongs = true;
        SelectedPlaylistSongs.Clear();

        _songPage = 1;
        _hasMoreSongs = true;
        IsLoadingMoreSongs = false;

        await LoadMoreSongsInternal();
    }

    [RelayCommand]
    private async Task CollectPlaylist()
    {
        if (SelectedPlaylist is not { } playlist || string.IsNullOrWhiteSpace(playlist.GlobalId))
            return;

        try
        {
            var result = await _playlistClient.CollectPlaylistAsync(playlist.Name, playlist.GlobalId);
            if (result != null)
            {
                _messenger.Send(new PlaylistCollectionChangedEvent(PlaylistChangeKind.Created));
                _toastManager.CreateToast()
                    .OfType(NotificationType.Success)
                    .WithTitle("收藏成功")
                    .WithContent($"已将「{playlist.Name}」收藏到我的歌单")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "收藏主题歌单失败 globalId={GlobalId}", playlist.GlobalId);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("收藏失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private void GoBack()
    {
        ClearDetailLoadError();
        IsShowingSongs = false;
        SelectedPlaylist = null;
        SelectedPlaylistSongs.Clear();
    }

    [RelayCommand]
    private async Task LoadMoreSongs()
    {
        if (IsLoadingMoreSongs || !_hasMoreSongs || SelectedPlaylist == null)
            return;

        _songPage++;
        await LoadMoreSongsInternal();
    }

    private async Task LoadMoreSongsInternal()
    {
        if (SelectedPlaylist == null)
            return;

        // A late page must not repopulate a closed detail or a newer selection.
        var version = ++_songRequestVersion;
        var selection = SelectedPlaylist;
        bool IsCurrent() => IsShowingSongs && version == _songRequestVersion && selection == SelectedPlaylist;
        ClearDetailLoadError();
        IsLoadingMoreSongs = true;
        try
        {
            var data = await _playlistClient.GetSongsAsync(SelectedPlaylist.GlobalId, _songPage, PlaylistSongPageSize);
            if (!IsCurrent())
                return;

            if (data == null)
            {
                _logger.LogWarning("LoadMoreSongs returned null response. playlist={Playlist} page={Page}",
                    SelectedPlaylist.GlobalId, _songPage);
                _songPage--;
                SetDetailLoadError(DefaultDetailLoadErrorTitle, "服务器未返回歌单数据，请稍后重试");
                return;
            }

            if (data.Status != 1)
            {
                _logger.LogError("Error : {ErrorCode}", data.ErrorCode);
                if (data.ErrorCode != 0 && data.Songs.Count == 0)
                {
                    _songPage--;
                    SetDetailLoadError(DefaultDetailLoadErrorTitle, $"歌单歌曲加载失败（错误码：{data.ErrorCode}）");
                    return;
                }
            }

            var songs = data.Songs;
            if (songs.Count < PlaylistSongPageSize)
                _hasMoreSongs = false;

            var songItems = songs.AsValueEnumerable().Select(s => new SongItem
            {
                Name = s.Name,
                Singer = s.Singers.Count > 0 ? string.Join("、", s.Singers.AsValueEnumerable().Select(x => x.Name).ToArray()) : "未知",
                Hash = s.Hash,
                AlbumId = s.AlbumId,
                AlbumAudioId = s.MixSongId,
                AlbumName = s.Album?.Name ?? "",
                FileId = s.FileId,
                Singers = s.Singers,
                Cover = string.IsNullOrWhiteSpace(s.Cover) ? DefaultSongCover : s.Cover,
                DurationSeconds = s.DurationMs / 1000.0
            }).ToList();

            if (songItems.Count > 0)
                SelectedPlaylistSongs.AddRange(songItems);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载主题歌单歌曲失败 playlist={Playlist} page={Page}", selection.GlobalId, _songPage);
            if (IsCurrent())
            {
                _songPage--;
                SetDetailLoadError(DefaultDetailLoadErrorTitle, ex.Message);
                ShowWarning("加载歌单歌曲失败", ex.Message);
            }
        }
        finally
        {
            if (version == _songRequestVersion)
                IsLoadingMoreSongs = false;
        }
    }

    private static DiscoverPlaylist MapDiscoverPlaylist(RecommendPlaylistItem item)
    {
        return new DiscoverPlaylist
        {
            Id = item.ListId.ToString(CultureInfo.InvariantCulture),
            GlobalId = item.GlobalId,
            Name = item.Name,
            Cover = string.IsNullOrWhiteSpace(item.Cover) ? DefaultCardCover : item.Cover!,
            PlayCount = item.PlayCount,
            CreatorName = item.CreatorName
        };
    }

    private void ShowWarning(string title, string content)
    {
        _toastManager.CreateToast()
            .OfType(NotificationType.Warning)
            .WithTitle(title)
            .WithContent(content)
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }
}
