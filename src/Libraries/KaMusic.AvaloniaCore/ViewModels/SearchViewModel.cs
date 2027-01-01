using System;
using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class SearchViewModel(
    SearchClient searchClient,
    IOnlineCollectionDetailViewModelFactory collectionDetailFactory,
    INavigationService navigationService,
    PlayerViewModel player,
    ISongInteractionService songInteractions,
    ILogger<SearchViewModel> logger) : ObservableObject, ILoadErrorState
{
    private const string DefaultSongCover = CoverAssets.Song;
    private const string DefaultSingerCover = CoverAssets.Singer;
    private const string DefaultLoadErrorTitle = "搜索请求失败";
    private const string DefaultLoadErrorMessage = "请检查网络连接后重试";

    private int _searchVersion;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedSearchTypeIndex))]
    [NotifyPropertyChangedFor(nameof(IsSongType))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistType))]
    [NotifyPropertyChangedFor(nameof(IsAlbumType))]
    [NotifyPropertyChangedFor(nameof(IsSingerType))]
    [NotifyPropertyChangedFor(nameof(IsCurrentResultEmpty))]
    [NotifyPropertyChangedFor(nameof(ResultSummary))]
    public partial SearchType CurrentSearchType { get; set; } = SearchType.Song;

    public int SelectedSearchTypeIndex
    {
        get => (int)CurrentSearchType;
        set
        {
            if (value < 0 || value > (int)SearchType.Singer)
                return;

            var target = (SearchType)value;
            if (target == CurrentSearchType)
                return;

            SwitchSearchType(target);
        }
    }

    public bool IsSongType => CurrentSearchType == SearchType.Song;
    public bool IsPlaylistType => CurrentSearchType == SearchType.Playlist;
    public bool IsAlbumType => CurrentSearchType == SearchType.Album;
    public bool IsSingerType => CurrentSearchType == SearchType.Singer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCurrentResultEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowInitialPrompt))]
    [NotifyPropertyChangedFor(nameof(ResultSummary))]
    public partial bool HasSearched { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    [NotifyPropertyChangedFor(nameof(IsCurrentResultEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowInitialPrompt))]
    [NotifyPropertyChangedFor(nameof(ResultSummary))]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    [NotifyPropertyChangedFor(nameof(HasSearchKeyword))]
    [NotifyPropertyChangedFor(nameof(TopBarDisplayText))]
    public partial string SearchKeyword { get; set; } = "";

    [ObservableProperty]
    public partial string LastSearchedKeyword { get; set; } = "";

    [ObservableProperty]
    public partial bool HasLoadError { get; set; }

    [ObservableProperty]
    public partial string LoadErrorTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LoadErrorMessage { get; set; } = string.Empty;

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

    public bool HasSearchKeyword => !string.IsNullOrWhiteSpace(SearchKeyword);

    public string TopBarDisplayText =>
        HasSearchKeyword ? SearchKeyword.Trim() : "搜索歌曲、歌手、歌单或专辑...";

    public bool ShowInitialPrompt => !HasSearched && !IsSearching;

    public int CurrentResultCount => CurrentSearchType switch
    {
        SearchType.Song => Songs.Count,
        SearchType.Playlist => Playlists.Count,
        SearchType.Album => Albums.Count,
        SearchType.Singer => Singers.Count,
        _ => 0
    };

    public bool IsCurrentResultEmpty => HasSearched && !IsSearching && CurrentResultCount == 0;

    public string ResultSummary
    {
        get
        {
            if (IsSearching)
                return "正在检索...";
            if (!HasSearched)
                return "按 Enter 开始搜索";

            var unit = CurrentSearchType switch
            {
                SearchType.Song => "首单曲",
                SearchType.Playlist => "个歌单",
                SearchType.Album => "张专辑",
                SearchType.Singer => "位歌手",
                _ => "条结果"
            };
            return $"找到 {CurrentResultCount} {unit}";
        }
    }

    public AvaloniaList<SongItem> Songs { get; } = new();
    public AvaloniaList<SearchPlaylistItem> Playlists { get; } = new();
    public AvaloniaList<SearchAlbumItem> Albums { get; } = new();
    public AvaloniaList<SearchAuthorItem> Singers { get; } = new();

    partial void OnSearchKeywordChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value) && (HasSearched || IsSearching || HasLoadError))
        {
            _searchVersion++;
            IsSearching = false;
            HasSearched = false;
            LastSearchedKeyword = string.Empty;
            ClearLoadError();
            ClearResults();
            NotifyResultStateChanged();
        }
    }

    [RelayCommand]
    private void Open()
    {
        IsOpen = true;
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
    }

    [RelayCommand]
    private Task PlaySong(SongItem? song) =>
        song is null
            ? Task.CompletedTask
            : ((IPlaybackCommands)player).PlayAsync(song, Songs);

    [RelayCommand]
    private void AddSongToNext(SongItem? song)
    {
        if (song != null)
            ((IPlaybackCommands)player).AddToNext(song);
    }

    [RelayCommand]
    private Task ShowSongPlaylistDialog(SongItem? song) =>
        song is null
            ? Task.CompletedTask
            : songInteractions.ShowAddToPlaylistDialogAsync(song);

    [RelayCommand]
    private void ViewSongSinger(SingerLite? singer)
    {
        if (singer == null)
            return;

        IsOpen = false;
        songInteractions.NavigateToSinger(singer);
    }

    [RelayCommand]
    private void ViewSongAlbum(SongItem? song)
    {
        if (song == null)
            return;

        IsOpen = false;
        songInteractions.NavigateToAlbum(song);
    }

    private bool CanSearch() => !string.IsNullOrWhiteSpace(SearchKeyword);

    [RelayCommand(CanExecute = nameof(CanSearch), AllowConcurrentExecutions = true)]
    private async Task Search()
    {
        var keyword = SearchKeyword.Trim();
        if (string.IsNullOrWhiteSpace(keyword))
            return;

        var version = ++_searchVersion;
        var searchType = CurrentSearchType;

        LastSearchedKeyword = keyword;
        HasSearched = true;
        IsSearching = true;
        ClearLoadError();
        logger.LogInformation("正在搜索: {Keyword}, 类型: {Type}", keyword, searchType);

        ClearResults();
        NotifyResultStateChanged();

        try
        {
            switch (searchType)
            {
                case SearchType.Song:
                    await SearchSongsAsync(keyword, version);
                    break;
                case SearchType.Playlist:
                    await SearchPlaylistsAsync(keyword, version);
                    break;
                case SearchType.Album:
                    await SearchAlbumsAsync(keyword, version);
                    break;
                case SearchType.Singer:
                    await SearchSingersAsync(keyword, version);
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "搜索失败");
            if (version == _searchVersion)
                SetLoadError(DefaultLoadErrorTitle, ex.Message);
        }
        finally
        {
            if (version == _searchVersion)
            {
                IsSearching = false;
                NotifyResultStateChanged();
            }
        }
    }

    private void ClearResults()
    {
        Songs.Clear();
        Playlists.Clear();
        Albums.Clear();
        Singers.Clear();
    }

    private void NotifyResultStateChanged()
    {
        OnPropertyChanged(nameof(CurrentResultCount));
        OnPropertyChanged(nameof(IsCurrentResultEmpty));
        OnPropertyChanged(nameof(ResultSummary));
    }

    private async Task SearchSongsAsync(string keyword, int version)
    {
        var results = await searchClient.SearchAsync(keyword);
        if (version != _searchVersion)
            return;

        foreach (var item in results)
            Songs.Add(ConvertSong(item));
    }

    private async Task SearchPlaylistsAsync(string keyword, int version)
    {
        for (var page = 1; ; page++)
        {
            if (version != _searchVersion)
                return;

            try
            {
                var results = await searchClient.SearchSpecialAsync(keyword, page, pageSize: 100);
                if (version != _searchVersion)
                    return;

                if (results == null || results.Count == 0)
                    break;

                foreach (var item in results)
                    Playlists.Add(item);

                if (results.Count < 100)
                    break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "网络问题，歌单搜索中断");
                if (version == _searchVersion && (page == 1 || Playlists.Count == 0))
                    SetLoadError(DefaultLoadErrorTitle, ex.Message);
                break;
            }
        }
    }

    private async Task SearchAlbumsAsync(string keyword, int version)
    {
        for (var page = 1; ; page++)
        {
            if (version != _searchVersion)
                return;

            try
            {
                var results = await searchClient.SearchAlbumAsync(keyword, page, pageSize: 100);
                if (version != _searchVersion)
                    return;

                if (results == null || results.Count == 0)
                    break;

                foreach (var item in results)
                    Albums.Add(item);

                if (results.Count < 100)
                    break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "网络问题，专辑搜索中断");
                if (version == _searchVersion && (page == 1 || Albums.Count == 0))
                    SetLoadError(DefaultLoadErrorTitle, ex.Message);
                break;
            }
        }
    }

    private async Task SearchSingersAsync(string keyword, int version)
    {
        try
        {
            var results = await searchClient.SearchAuthorAsync(keyword, pageSize: 50);
            if (version != _searchVersion)
                return;

            if (results == null || results.Count == 0)
                return;

            Singers.AddRange(results);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "网络问题，歌手搜索失败");
            if (version == _searchVersion)
                SetLoadError(DefaultLoadErrorTitle, ex.Message);
        }
    }

    private void SwitchSearchType(SearchType target)
    {
        CurrentSearchType = target;
        ClearLoadError();
        ClearResults();
        NotifyResultStateChanged();

        if (!string.IsNullOrWhiteSpace(SearchKeyword))
            _ = Search();
    }

    [RelayCommand]
    private void OpenPlaylist(SearchPlaylistItem? item)
    {
        if (item == null)
            return;

        IsOpen = false;
        navigationService.NavigateTransient(collectionDetailFactory.CreatePlaylist(item));
    }

    [RelayCommand]
    private void OpenAlbum(SearchAlbumItem? item)
    {
        if (item == null)
            return;

        IsOpen = false;
        navigationService.NavigateTransient(collectionDetailFactory.CreateAlbum(item));
    }

    [RelayCommand]
    private void OpenSinger(SearchAuthorItem? item)
    {
        if (item is not { AuthorId: > 0 })
            return;

        IsOpen = false;
        songInteractions.NavigateToSinger(new SingerLite
        {
            Id = item.AuthorId,
            Name = item.Name,
            SingerPic = string.IsNullOrWhiteSpace(item.Cover) ? DefaultSingerCover : item.Cover
        });
    }

    public async Task SearchAsync(string keyword)
    {
        SearchKeyword = keyword;
        IsOpen = true;
        await Search();
    }

    private static SongItem ConvertSong(SongInfo item)
    {
        return new SongItem
        {
            Name = item.Name,
            Singer = item.Singer,
            Hash = item.Hash,
            AlbumId = item.AlbumId,
            AlbumAudioId = item.MixSongId,
            AlbumName = item.AlbumName,
            Singers = item.Singers,
            Cover = string.IsNullOrWhiteSpace(item.Cover) ? DefaultSongCover : item.Cover,
            DurationSeconds = item.Duration
        };
    }
}
