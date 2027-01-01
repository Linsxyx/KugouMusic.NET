using System;
using System.Collections.Generic;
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

public partial class DiscoverTopCard : ObservableObject
{
    [ObservableProperty]
    public partial int CardId { get; set; }

    [ObservableProperty]
    public partial string Cover { get; set; } = CoverAssets.Playlist;

    [ObservableProperty]
    public partial string Description { get; set; } = "";

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    [ObservableProperty]
    public partial string SongSummary { get; set; } = "";

    [ObservableProperty]
    public partial string TagLabel { get; set; } = "";

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    public string TrackCountText => $"{Songs.Count} 首精选";

    public AvaloniaList<SongItem> Songs { get; } = [];
    public AvaloniaList<SongItem> PreviewSongs { get; } = [];
}

public partial class DiscoverPlaylist : ObservableObject
{
    [ObservableProperty]
    public partial string Cover { get; set; } = CoverAssets.Playlist;

    [ObservableProperty]
    public partial string CreatorName { get; set; } = "";

    [ObservableProperty]
    public partial string GlobalId { get; set; } = "";

    [ObservableProperty]
    public partial string Id { get; set; } = "";

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial long PlayCount { get; set; }

    public string PlayCountText => FormatPlayCount(PlayCount);
    public bool HasPlayCount => PlayCount > 0;

    partial void OnPlayCountChanged(long value)
    {
        OnPropertyChanged(nameof(PlayCountText));
        OnPropertyChanged(nameof(HasPlayCount));
    }

    private static string FormatPlayCount(long value)
    {
        return value switch
        {
            >= 100_000_000 => $"{value / 100_000_000d:0.#}亿",
            >= 10_000 => $"{value / 10_000d:0.#}万",
            > 0 => value.ToString("N0", CultureInfo.CurrentCulture),
            _ => ""
        };
    }
}

public sealed class DiscoverRankSongPreview
{
    public int Index { get; init; }

    public bool IsFirst => Index == 1;

    public string Name { get; init; } = "";
}

public partial class DiscoverRankCard : ObservableObject
{
    [ObservableProperty]
    public partial string Cover { get; set; } = CoverAssets.Song;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial long RankId { get; set; }

    public AvaloniaList<DiscoverRankSongPreview> TopSongs { get; } = [];
}

public partial class DiscoverViewModel : PageViewModelBase, ILoadErrorState, IDetailLoadErrorState
{
    private const string DefaultCardCover = CoverAssets.Playlist;
    private const string DefaultSongCover = CoverAssets.Song;
    private const string DefaultLoadErrorTitle = "发现页内容加载失败";
    private const string DefaultDetailLoadErrorTitle = "加载歌单歌曲失败";
    private const string DefaultLoadErrorMessage = "请检查网络连接后重试";
    private const int PlaylistPageSize = 30;
    private const int PlaylistSongPageSize = 200;

    private static readonly DiscoverTopCardDefinition[] TopCardDefinitions =
    [
        new(1, "私人专属好歌", "私人定制"),
        new(2, "经典怀旧金曲", "时光金曲"),
        new(3, "热门好歌精选", "热播精选"),
        new(4, "小众宝藏佳作", "小众宝藏"),
        new(5, "潮流尝鲜", "前沿新声"),
        new(6, "VIP 专属推荐", "VIP 甄选")
    ];

    private readonly RecommendClient _discoveryClient;
    private readonly IDiscoverTagViewModelFactory _discoverTagViewModelFactory;
    private readonly ILogger<DiscoverViewModel> _logger;
    private readonly IMessenger _messenger;
    private readonly INavigationService _navigationService;
    private readonly IPlaybackCommands _playbackCommands;
    private readonly PlaylistClient _playlistClient;
    private readonly RankClient _rankClient;
    private readonly RankViewModel _rankViewModel;
    private readonly IKugouToastManager _toastManager;
    private DetailSource _detailSource = DetailSource.None;
    private bool _hasMoreSongs = true;
    private int _songRequestVersion;
    private int _playlistLoadVersion;
    private bool _online = true;
    private int _playlistsChannelVersion;
    private int _displayedPlaylistCategory;
    private int _songPage = 1;
    private (string Title, string Message)? _topCardsLoadError;
    private (string Title, string Message)? _playlistsLoadError;
    private (string Title, string Message)? _ranksLoadError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveTopCard))]
    public partial DiscoverTopCard? ActiveTopCard { get; set; }

    [ObservableProperty]
    public partial string DetailCover { get; set; } = DefaultCardCover;

    [ObservableProperty]
    public partial string DetailSubtitle { get; set; } = "";

    [ObservableProperty]
    public partial string DetailTitle { get; set; } = "";

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreSongs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPlaylistsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowPlaylistsContent))]
    public partial bool IsPlaylistsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsShowingSongs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTopCardsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowTopCardsContent))]
    public partial bool IsTopCardsLoading { get; set; }

    [ObservableProperty]
    public partial int SelectedPlaylistChannelIndex { get; set; }

    [ObservableProperty]
    public partial DiscoverPlaylist? SelectedPlaylist { get; set; }

    [ObservableProperty]
    public partial DiscoverTopCard? SelectedTopCard { get; set; }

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

    public DiscoverViewModel(
        PlaylistClient playlistClient,
        RecommendClient discoveryClient,
        RankClient rankClient,
        RankViewModel rankViewModel,
        IDiscoverTagViewModelFactory discoverTagViewModelFactory,
        INavigationService navigationService,
        IPlaybackCommands playbackCommands,
        IKugouToastManager toastManager,
        IMessenger messenger,
        ILogger<DiscoverViewModel> logger,
        PageLoadOptions? pageLoadOptions = null)
    {
        _playlistClient = playlistClient;
        _discoveryClient = discoveryClient;
        _rankClient = rankClient;
        _rankViewModel = rankViewModel;
        _discoverTagViewModelFactory = discoverTagViewModelFactory;
        _navigationService = navigationService;
        _playbackCommands = playbackCommands;
        _toastManager = toastManager;
        _messenger = messenger;
        _logger = logger;
        if (pageLoadOptions is { DeferInitialLoad: true } or { DeferDiscoveryLoad: true })
            IsLoading = IsTopCardsLoading = IsPlaylistsLoading = IsRanksLoading = true;
        else
            _ = LoadContentAsync();
    }

    public override string DisplayName => "探索发现";
    public override string Icon => "/Assets/tag-svgrepo-com.svg";

    public bool CanCollectSelectedPlaylist => SelectedPlaylist is not null;
    public bool HasActiveTopCard => ActiveTopCard is not null;
    public bool HasTopCards => TopCards.Count > 0;
    public bool HasPlaylists => Playlists.Count > 0;
    public bool HasRanks => RankCards.Count > 0;
    public bool ShowTopCardsContent => !IsTopCardsLoading && HasTopCards;
    public bool ShowTopCardsEmpty => !IsTopCardsLoading && !HasTopCards;
    public bool ShowPlaylistsContent => !IsPlaylistsLoading && HasPlaylists;
    public bool ShowPlaylistsEmpty => !IsPlaylistsLoading && !HasPlaylists;
    public bool ShowRanksContent => !IsRanksLoading && HasRanks;
    public bool ShowRanksEmpty => !IsRanksLoading && !HasRanks;
    public AvaloniaList<DiscoverPlaylist> Playlists { get; } = [];
    public AvaloniaList<DiscoverRankCard> RankCards { get; } = [];
    public AvaloniaList<SongItem> SelectedDetailSongs { get; } = [];
    public AvaloniaList<SongItem> SelectedPlaylistSongs => SelectedDetailSongs;
    public AvaloniaList<DiscoverTopCard> TopCards { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRanksEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowRanksContent))]
    public partial bool IsRanksLoading { get; set; }

    public void ClearLoadError()
    {
        _topCardsLoadError = null;
        _playlistsLoadError = null;
        _ranksLoadError = null;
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

    private void UpdateFeedLoadError()
    {
        var active = _playlistsLoadError ?? _ranksLoadError ?? _topCardsLoadError;
        if (active is { } error)
        {
            SetLoadError(error.Title, error.Message);
        }
        else
        {
            HasLoadError = false;
            LoadErrorTitle = string.Empty;
            LoadErrorMessage = string.Empty;
        }
    }

    partial void OnSelectedPlaylistChanged(DiscoverPlaylist? value)
    {
        OnPropertyChanged(nameof(CanCollectSelectedPlaylist));
    }

    partial void OnSelectedPlaylistChannelIndexChanged(int value)
    {
        if (!_online || value is not (0 or 1))
            return;
        var channelVersion = ++_playlistsChannelVersion;
        _ = LoadRecommendedPlaylistsAsync(_playlistLoadVersion, channelVersion);
    }

    public void SetOnline(bool online)
    {
        _online = online;
        if (online)
            return;

        ++_playlistLoadVersion;
        ++_playlistsChannelVersion;
        IsLoading = IsPlaylistsLoading = IsRanksLoading = IsTopCardsLoading = false;
    }

    public async Task LoadContentAsync()
    {
        if (!_online)
            return;

        var version = ++_playlistLoadVersion;
        var channelVersion = ++_playlistsChannelVersion;
        ClearLoadError();
        IsLoading = true;

        try
        {
            await Task.WhenAll(
                LoadTopCardsAsync(),
                LoadRecommendedPlaylistsAsync(version, channelVersion),
                LoadRankCardsAsync(version));
        }
        finally
        {
            if (version == _playlistLoadVersion)
                IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task RefreshDiscovery()
    {
        await LoadContentAsync();
    }

    [RelayCommand]
    private async Task RetryTopCards()
    {
        await LoadTopCardsAsync();
    }

    [RelayCommand]
    private async Task RetryPlaylists()
    {
        var channelVersion = ++_playlistsChannelVersion;
        await LoadRecommendedPlaylistsAsync(_playlistLoadVersion, channelVersion);
    }

    [RelayCommand]
    private async Task RetryRanks()
    {
        await LoadRankCardsAsync(_playlistLoadVersion);
    }

    [RelayCommand]
    private void SelectTopCard(DiscoverTopCard? card)
    {
        if (card is null)
            return;

        foreach (var item in TopCards)
            item.IsActive = ReferenceEquals(item, card);

        ActiveTopCard = card;
    }

    [RelayCommand]
    private void OpenActiveTopCard()
    {
        OpenTopCard(ActiveTopCard);
    }

    [RelayCommand]
    private async Task PlayActiveTopCard()
    {
        if (ActiveTopCard is null || ActiveTopCard.Songs.Count == 0)
            return;

        await _playbackCommands.PlayCollectionAsync(ActiveTopCard.Songs);
    }

    [RelayCommand]
    private async Task PlayTopCardSong(SongItem? song)
    {
        if (song is null)
            return;

        await _playbackCommands.PlayAsync(song, ActiveTopCard?.Songs);
    }

    [RelayCommand]
    private async Task PlayPlaylist(DiscoverPlaylist? playlist)
    {
        if (playlist is null || string.IsNullOrWhiteSpace(playlist.GlobalId))
            return;

        try
        {
            var data = await _playlistClient.GetSongsAsync(playlist.GlobalId, 1, PlaylistSongPageSize);
            var songs = data?.Songs;
            if (songs is null || songs.Count == 0)
            {
                ShowWarning("歌单为空", $"「{playlist.Name}」中暂无可播放歌曲。");
                return;
            }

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
            }).ToArray();

            await _playbackCommands.PlayCollectionAsync(songItems);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "直接播放推荐歌单失败 globalId={GlobalId}", playlist.GlobalId);
            ShowWarning("播放失败", ex.Message);
        }
    }

    [RelayCommand]
    private void OpenPlaylistTags()
    {
        _navigationService.NavigateTransient(_discoverTagViewModelFactory.Create());
    }

    [RelayCommand]
    private void OpenRanksPage()
    {
        _rankViewModel.ShowRankList();
        _navigationService.Navigate(_rankViewModel);
    }

    [RelayCommand]
    private async Task OpenRankCard(DiscoverRankCard? card)
    {
        if (card is null)
            return;

        var openTask = _rankViewModel.OpenRankDetailFromPreviousPageAsync(card.RankId, card.Name, card.Cover);
        _navigationService.Navigate(_rankViewModel);
        await openTask;
    }

    [RelayCommand]
    private void OpenTopCard(DiscoverTopCard? card)
    {
        if (card == null || card.Songs.Count == 0)
            return;

        ClearDetailLoadError();
        _detailSource = DetailSource.TopCard;
        SelectedTopCard = card;
        SelectedPlaylist = null;
        DetailTitle = card.Title;
        DetailSubtitle = string.IsNullOrWhiteSpace(card.Description)
            ? $"{card.Songs.Count} 首歌曲"
            : card.Description;
        DetailCover = string.IsNullOrWhiteSpace(card.Cover) ? DefaultCardCover : card.Cover;

        SelectedDetailSongs.Clear();
        SelectedDetailSongs.AddRange(card.Songs);
        IsShowingSongs = true;
        _hasMoreSongs = false;
        IsLoadingMoreSongs = false;
    }

    [RelayCommand]
    private async Task OpenPlaylist(DiscoverPlaylist? playlist)
    {
        if (playlist is null || string.IsNullOrWhiteSpace(playlist.GlobalId))
            return;

        ClearDetailLoadError();
        _detailSource = DetailSource.Playlist;
        SelectedPlaylist = playlist;
        SelectedTopCard = null;
        DetailTitle = playlist.Name;
        DetailSubtitle = string.IsNullOrWhiteSpace(playlist.CreatorName) ? "推荐歌单" : $"by {playlist.CreatorName}";
        DetailCover = string.IsNullOrWhiteSpace(playlist.Cover) ? DefaultCardCover : playlist.Cover;

        SelectedDetailSongs.Clear();
        IsShowingSongs = true;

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
            _logger.LogWarning(ex, "收藏歌单失败 globalId={GlobalId}", playlist.GlobalId);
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
        SelectedTopCard = null;
        SelectedDetailSongs.Clear();
        DetailTitle = "";
        DetailSubtitle = "";
        DetailCover = DefaultCardCover;
        _detailSource = DetailSource.None;
    }

    [RelayCommand]
    private async Task LoadMoreSongs()
    {
        if (_detailSource != DetailSource.Playlist || IsLoadingMoreSongs || !_hasMoreSongs || SelectedPlaylist == null)
            return;

        _songPage++;
        await LoadMoreSongsInternal();
    }

    private async Task LoadTopCardsAsync()
    {
        if (!_online)
            return;

        var version = _playlistLoadVersion;
        _topCardsLoadError = null;
        UpdateFeedLoadError();
        IsTopCardsLoading = true;
        try
        {
            var cardTasks = TopCardDefinitions
                .AsValueEnumerable()
                .Select(LoadTopCardAsync)
                .ToArray();
            var loadedCards = await Task.WhenAll(cardTasks);
            if (version != _playlistLoadVersion)
                return;
            var cards = loadedCards
                .AsValueEnumerable()
                .Where(outcome => outcome.Card is { Songs.Count: > 0 })
                .Select(outcome => outcome.Card!)
                .ToList();

            if (cards.Count == 0)
            {
                var firstError = loadedCards
                    .AsValueEnumerable()
                    .Select(outcome => outcome.Error)
                    .FirstOrDefault(error => error is not null);
                if (firstError is not null)
                    _topCardsLoadError = ("探索主题加载失败", string.IsNullOrWhiteSpace(firstError.Message) ? DefaultLoadErrorMessage : firstError.Message);
                return;
            }

            _topCardsLoadError = null;
            TopCards.Clear();
            TopCards.AddRange(cards);

            var activeCard = ActiveTopCard is not null
                ? cards.AsValueEnumerable().FirstOrDefault(c => c.CardId == ActiveTopCard.CardId) ?? cards.AsValueEnumerable().FirstOrDefault()
                : cards.AsValueEnumerable().FirstOrDefault();

            foreach (var item in TopCards)
                item.IsActive = ReferenceEquals(item, activeCard);

            ActiveTopCard = activeCard;
            OnPropertyChanged(nameof(HasTopCards));
            OnPropertyChanged(nameof(ShowTopCardsContent));
            OnPropertyChanged(nameof(ShowTopCardsEmpty));
        }
        finally
        {
            if (version == _playlistLoadVersion)
            {
                IsTopCardsLoading = false;
                UpdateFeedLoadError();
                OnPropertyChanged(nameof(ShowTopCardsContent));
                OnPropertyChanged(nameof(ShowTopCardsEmpty));
            }
        }
    }

    private async Task<(DiscoverTopCard? Card, Exception? Error)> LoadTopCardAsync(DiscoverTopCardDefinition definition)
    {
        try
        {
            var response = await _discoveryClient.GetTopCardAsync(definition.CardId);
            return (MapTopCard(definition, response), null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载发现推荐卡失败。cardId={CardId}", definition.CardId);
            return (null, ex);
        }
    }

    private async Task LoadRecommendedPlaylistsAsync(int version, int channelVersion)
    {
        if (!_online)
            return;

        if (version == _playlistLoadVersion && channelVersion == _playlistsChannelVersion)
        {
            _playlistsLoadError = null;
            UpdateFeedLoadError();
        }

        IsPlaylistsLoading = true;
        var categoryId = SelectedPlaylistChannelIndex == 1 ? 11292 : 0;
        try
        {
            var result = await _discoveryClient.GetRecommendedPlaylistsAsync(categoryId: categoryId, page: 1, pageSize: PlaylistPageSize);
            if (version != _playlistLoadVersion || channelVersion != _playlistsChannelVersion)
                return;

            if (result?.Playlists == null || result.Playlists.Count == 0)
                return;

            var items = result.Playlists.AsValueEnumerable().Select(MapDiscoverPlaylist).ToList();
            _displayedPlaylistCategory = categoryId;
            _playlistsLoadError = null;
            Playlists.Clear();
            Playlists.AddRange(items);
        }
        catch (Exception ex)
        {
            if (version == _playlistLoadVersion && channelVersion == _playlistsChannelVersion)
            {
                var message = NetworkError.GetLocalProxyHint(ex) ?? DefaultLoadErrorMessage;
                _playlistsLoadError = ("加载推荐歌单失败", message);
                if (ex is not OperationCanceledException && ReferenceEquals(_navigationService?.CurrentPage, this))
                    ShowWarning("加载推荐歌单失败", message);
            }
            _logger.LogWarning(ex, "加载推荐歌单失败 categoryId={CategoryId}", categoryId);
        }
        finally
        {
            if (version == _playlistLoadVersion && channelVersion == _playlistsChannelVersion)
            {
                // Keep the last good result on refresh, but never label another channel's tracks as Hi-Res.
                if (_displayedPlaylistCategory != categoryId)
                    Playlists.Clear();
                IsPlaylistsLoading = false;
                UpdateFeedLoadError();
                OnPropertyChanged(nameof(HasPlaylists));
                OnPropertyChanged(nameof(ShowPlaylistsContent));
                OnPropertyChanged(nameof(ShowPlaylistsEmpty));
            }
        }
    }

    private async Task LoadRankCardsAsync(int version)
    {
        if (!_online)
            return;

        if (version == _playlistLoadVersion)
        {
            _ranksLoadError = null;
            UpdateFeedLoadError();
        }

        IsRanksLoading = true;
        try
        {
            var recommendedTask = _rankClient.GetRecommendedRanksAsync();
            var allRanksTask = _rankClient.GetAllRanksAsync();

            await Task.WhenAll(recommendedTask, allRanksTask);

            if (version != _playlistLoadVersion)
                return;

            var recommended = recommendedTask.Result?.Info;
            var allRanks = allRanksTask.Result?.Info;

            if (recommended == null || recommended.Count == 0 || allRanks == null || allRanks.Count == 0)
                return;

            var rankById = allRanks
                .AsValueEnumerable()
                .GroupBy(rank => rank.FileId)
                .ToDictionary(group => group.Key, group => group.AsValueEnumerable().First());

            var cards = recommended
                .AsValueEnumerable()
                .Select(rank => rankById.GetValueOrDefault(rank.FileId, rank))
                .Where(rank => rank.FileId > 0)
                .Select(MapRankCard)
                .Where(card => !string.IsNullOrWhiteSpace(card.Name))
                .Take(6)
                .ToList();

            if (cards.Count > 0)
            {
                _ranksLoadError = null;
                RankCards.Clear();
                RankCards.AddRange(cards);
            }
        }
        catch (Exception ex)
        {
            if (version == _playlistLoadVersion)
            {
                _ranksLoadError = ("排行榜加载失败", string.IsNullOrWhiteSpace(ex.Message) ? DefaultLoadErrorMessage : ex.Message);
                _logger.LogWarning(ex, "加载推荐排行榜失败");
            }
        }
        finally
        {
            if (version == _playlistLoadVersion)
            {
                IsRanksLoading = false;
                UpdateFeedLoadError();
                OnPropertyChanged(nameof(HasRanks));
                OnPropertyChanged(nameof(ShowRanksContent));
                OnPropertyChanged(nameof(ShowRanksEmpty));
            }
        }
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
                SelectedDetailSongs.AddRange(songItems);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载歌单歌曲失败 playlist={Playlist} page={Page}", selection.GlobalId, _songPage);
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

    private static DiscoverTopCard MapTopCard(DiscoverTopCardDefinition definition, TopCardResponse? response)
    {
        var card = new DiscoverTopCard
        {
            CardId = definition.CardId,
            Title = definition.Title,
            TagLabel = definition.TagLabel,
            Cover = string.IsNullOrWhiteSpace(response?.Cover) ? DefaultCardCover : response.Cover,
            Description = response?.RecommendDescription ?? ""
        };

        if (response?.Songs == null || response.Songs.Count == 0)
            return card;

        var songs = response.Songs.AsValueEnumerable().Select(MapTopCardSong).ToList();
        card.Songs.AddRange(songs);
        card.PreviewSongs.AddRange(songs.AsValueEnumerable().Take(3).ToArray());

        var firstSong = songs.AsValueEnumerable().FirstOrDefault();
        card.SongSummary = firstSong == null
            ? $"{songs.Count} 首歌曲"
            : $"{firstSong.Name} · {firstSong.Singer}";

        if (string.IsNullOrWhiteSpace(card.Description))
            card.Description = card.SongSummary;

        return card;
    }

    private static SongItem MapTopCardSong(TopCardSong item)
    {
        var singers = ResolveTopCardSingers(item);
        var singerText = singers.Count > 1
            ? string.Join("、", singers.AsValueEnumerable().Select(singer => singer.Name).ToArray())
            : !string.IsNullOrWhiteSpace(item.SingerName)
                ? item.SingerName
                : singers.Count > 0
                    ? singers[0].Name
                    : "未知";

        return new SongItem
        {
            Name = item.Name,
            Singer = singerText,
            Hash = item.Hash,
            AlbumId = item.AlbumId.ToString(CultureInfo.InvariantCulture),
            AlbumName = item.AlbumName,
            AudioId = item.AudioId,
            AlbumAudioId = long.TryParse(item.MixSongId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var albumAudioId)
                ? albumAudioId
                : 0,
            Singers = singers,
            Cover = string.IsNullOrWhiteSpace(item.SizableCover) ? DefaultSongCover : item.SizableCover,
            DurationSeconds = item.Duration
        };
    }

    private static List<SingerLite> ResolveTopCardSingers(TopCardSong item)
    {
        return item.Singers
            .AsValueEnumerable()
            .Where(singer => !string.IsNullOrWhiteSpace(singer.Name))
            .Select(singer => singer.Id > 0 ? singer : singer with { Id = -1 })
            .ToList();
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

    private static DiscoverRankCard MapRankCard(RankListItem item)
    {
        var firstSong = item.SongPreviews.AsValueEnumerable().FirstOrDefault();
        var songCover = firstSong?.TransParam?.UnionCover;

        var card = new DiscoverRankCard
        {
            RankId = item.FileId,
            Name = item.Name,
            Cover = string.IsNullOrWhiteSpace(songCover)
                ? string.IsNullOrWhiteSpace(item.Cover) ? DefaultSongCover : item.Cover
                : songCover
        };

        var topSongs = item.SongPreviews
            .AsValueEnumerable()
            .Select(song => string.IsNullOrWhiteSpace(song.Name) ? song.SongName : song.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Take(3)
            .Select((name, index) => new DiscoverRankSongPreview
            {
                Index = index + 1,
                Name = name
            })
            .ToList();

        card.TopSongs.AddRange(topSongs);
        return card;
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

    private readonly record struct DiscoverTopCardDefinition(int CardId, string Title, string TagLabel);

    private enum DetailSource
    {
        None,
        TopCard,
        Playlist
    }
}
