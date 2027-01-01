using System.Windows.Input;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.ViewModels;

// Keep AppCore's live collections and commands. The presentation never owns a
// second queue, nor does it have to know which list launched the detail.
public sealed partial class MobilePlaylistDetail : ObservableObject
{
    public PageViewModelBase Source { get; }
    public AvaloniaList<SongItem> Songs { get; }
    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string Subtitle { get; private set; } = "";
    [ObservableProperty] public partial string? Artwork { get; private set; }
    public bool ShowHeart { get; }
    public bool IsRanked => Source is RankViewModel;
    public ICommand? LoadMore { get; }
    public int PageSize { get; }
    public ICommand? Collect { get; }
    public string CollectLabel { get; } = "收藏歌单";
    public ICommand? AddFiles { get; }
    public IReadOnlyList<string> SortOptions { get; } = [];
    public bool CanSort => SortOptions.Count > 0;
    public bool ShowSortPill => CanSort && AddFiles is null;
    public int PillCount => Collect is not null || CanSort ? 3 : 2;
    public bool CanRetry => Source is not LocalMusicLibraryViewModel;

    public void Retry()
    {
        switch (Source)
        {
            case DiscoverViewModel { SelectedPlaylist: { } playlist } discover when discover.OpenPlaylistCommand.CanExecute(playlist):
                discover.OpenPlaylistCommand.Execute(playlist);
                break;
            case DiscoverViewModel { SelectedTopCard: { } card } discover when discover.OpenTopCardCommand.CanExecute(card):
                discover.OpenTopCardCommand.Execute(card);
                break;
            case DiscoverTagViewModel { SelectedPlaylist: { } tagged } tag when tag.OpenPlaylistCommand.CanExecute(tagged):
                tag.OpenPlaylistCommand.Execute(tagged);
                break;
            case RankViewModel { SelectedRank: { } rankItem } rank when rank.OpenRankCommand.CanExecute(rankItem):
                rank.OpenRankCommand.Execute(rankItem);
                break;
            case OnlineCollectionDetailViewModel online when online.LoadMoreCommand.CanExecute(null):
                online.LoadMoreCommand.Execute(null);
                break;
            case MyPlaylistsViewModel { SelectedPlaylist: { } selected } library when library.OpenPlaylistCommand.CanExecute(selected):
                library.OpenPlaylistCommand.Execute(selected);
                break;
            case SingerViewModel singer when singer.LoadMoreAlbumSongsCommand.CanExecute(null):
                singer.LoadMoreAlbumSongsCommand.Execute(null);
                break;
        }
    }

    public string Sort
    {
        get => Source switch
        {
            MyPlaylistsViewModel library => library.CurrentSortText,
            LocalMusicLibraryViewModel local => local.CurrentSortText,
            _ => ""
        };
        set
        {
            if (Source is MyPlaylistsViewModel library)
                library.CurrentSortText = value;
            else if (Source is LocalMusicLibraryViewModel local)
                local.CurrentSortText = value;
        }
    }

    public bool IsLoading => Source switch
    {
        MyPlaylistsViewModel library => library.IsLoadingMore,
        LocalMusicLibraryViewModel local => local.IsLoadingMore,
        DiscoverViewModel discover => discover.IsLoadingMoreSongs,
        DiscoverTagViewModel tag => tag.IsLoadingMoreSongs,
        RankViewModel rank => rank.IsLoadingMore,
        OnlineCollectionDetailViewModel online => online.IsLoading || online.IsLoadingMore,
        SingerViewModel singer => singer.IsLoadingAlbumSongs || singer.IsLoadingMoreAlbumSongs,
        _ => false
    };

    internal void Refresh()
    {
        if (Source is SingerViewModel singer)
        {
            Title = singer.AlbumDetailTitle ?? "专辑";
            Subtitle = singer.AlbumDetailSubTitle ?? "";
            Artwork = LocalImageSourceHelper.ForPlayback(singer.AlbumDetailCover);
        }
        else if (Source is OnlineCollectionDetailViewModel online)
        {
            Title = online.DetailTitle;
            Subtitle = online.DetailSubTitle.TrimEnd(' ', '-');
            Artwork = LocalImageSourceHelper.ForPlayback(online.DetailCover);
        }
        OnPropertyChanged(nameof(IsLoading));
    }

    public MobilePlaylistDetail(PageViewModelBase source)
    {
        Source = source;
        string? cover;
        switch (source)
        {
            case MyPlaylistsViewModel library:
                var playlist = library.SelectedPlaylist;
                Title = playlist?.IsLikePlaylist == true ? "我喜欢的音乐" : playlist?.Name ?? "歌单";
                Subtitle = playlist?.Subtitle ?? "";
                cover = playlist?.Cover;
                ShowHeart = playlist?.IsLikePlaylist == true && IsPlaceholder(cover);
                Songs = library.SelectedPlaylistSongs;
                SortOptions = library.SortOptions;
                LoadMore = library.LoadMoreCommand;
                PageSize = playlist?.Type == PlaylistType.Album ? 50 : 200;
                break;
            case LocalMusicLibraryViewModel local:
                var item = local.SelectedPlaylist;
                Title = item?.Name ?? "本地音乐";
                Subtitle = item?.SourceBadgeText ?? "";
                cover = item?.Cover;
                Songs = local.SelectedPlaylistSongs;
                SortOptions = local.SortOptions;
                if (item?.IsManualSource == true)
                    AddFiles = local.AddLocalFilesCommand;
                break;
            case DiscoverViewModel discover:
                Title = discover.DetailTitle;
                Subtitle = discover switch
                {
                    { SelectedPlaylist: { } selected } => Caption(selected),
                    { SelectedTopCard: { } channel } => ChannelCaption(channel),
                    _ => discover.DetailSubtitle
                };
                cover = discover.DetailCover;
                Songs = discover.SelectedDetailSongs;
                if (discover.CanCollectSelectedPlaylist && !string.IsNullOrWhiteSpace(discover.SelectedPlaylist?.GlobalId))
                {
                    Collect = discover.CollectPlaylistCommand;
                    LoadMore = discover.LoadMoreSongsCommand;
                    PageSize = 200;
                }
                break;
            case DiscoverTagViewModel tag:
                Title = tag.SelectedPlaylist?.Name ?? "主题歌单";
                Subtitle = tag.SelectedPlaylist is { } tagged ? Caption(tagged) : "";
                cover = tag.SelectedPlaylist?.Cover;
                Songs = tag.SelectedPlaylistSongs;
                if (!string.IsNullOrWhiteSpace(tag.SelectedPlaylist?.GlobalId))
                    Collect = tag.CollectPlaylistCommand;
                LoadMore = tag.LoadMoreSongsCommand;
                PageSize = 200;
                break;
            case RankViewModel rank:
                Title = rank.SelectedRank?.Name ?? "排行榜";
                Subtitle = "酷狗排行榜";
                cover = rank.SelectedRank?.Cover;
                Songs = rank.SelectedRankSongs;
                LoadMore = rank.LoadMoreCommand;
                PageSize = 100;
                break;
            case SingerViewModel singer:
                Songs = singer.AlbumSongs;
                Collect = singer.CollectAlbumCommand;
                CollectLabel = "收藏专辑";
                LoadMore = singer.LoadMoreAlbumSongsCommand;
                PageSize = 50;
                Refresh();
                return;
            case OnlineCollectionDetailViewModel online:
                Title = online.DetailTitle;
                Subtitle = online.DetailSubTitle.TrimEnd(' ', '-');
                cover = online.DetailCover;
                Songs = online.Songs;
                Collect = online.CanCollect && online.HasCollectionId ? online.CollectCommand : null;
                CollectLabel = online.CollectTooltip;
                LoadMore = online.LoadMoreCommand;
                PageSize = online.PageSize;
                break;
            default:
                throw new ArgumentException("无法显示此歌单", nameof(source));
        }
        Artwork = ShowHeart ? null : LocalImageSourceHelper.ForPlayback(cover);
    }

    private static bool IsPlaceholder(string? cover) => string.IsNullOrWhiteSpace(cover) ||
        cover.StartsWith("avares://KaMusic.AvaloniaCore/Assets/", StringComparison.OrdinalIgnoreCase);

    // Some channels return their title verbatim as the recommendation description.
    internal static string ChannelCaption(DiscoverTopCard card) =>
        string.IsNullOrWhiteSpace(card.Description) || card.Description.Trim() == card.Title.Trim()
            ? card.TrackCountText : card.Description;

    private static string Caption(DiscoverPlaylist playlist) =>
        string.Join("  ·  ", new[] { playlist.CreatorName, playlist.HasPlayCount ? $"{playlist.PlayCountText} 次播放" : "" }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
}
