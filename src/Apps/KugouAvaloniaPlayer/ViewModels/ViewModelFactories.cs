using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using CommunityToolkit.Mvvm.Messaging;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.DesktopLyric;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.ViewModels;

public interface ISingerViewModelFactory
{
    SingerViewModel Create(string authorId, string singerName);
}

public sealed class SingerViewModelFactory(
    ArtistClient artistClient,
    AlbumClient albumClient,
    PlaylistClient playlistClient,
    IKugouToastManager toastManager,
    IMessenger messenger,
    ILogger<SingerViewModel> logger)
    : ISingerViewModelFactory
{
    public SingerViewModel Create(string authorId, string singerName)
    {
        return new SingerViewModel(
            artistClient,
            albumClient,
            playlistClient,
            toastManager,
            messenger,
            logger,
            authorId,
            singerName);
    }
}

public interface IDiscoverTagViewModelFactory
{
    DiscoverTagViewModel Create();
}

public sealed class DiscoverTagViewModelFactory(
    PlaylistClient playlistClient,
    RecommendClient discoveryClient,
    KugouAvaloniaPlayer.Services.INavigationService navigationService,
    IKugouToastManager toastManager,
    IMessenger messenger,
    ILogger<DiscoverTagViewModel> logger)
    : IDiscoverTagViewModelFactory
{
    public DiscoverTagViewModel Create()
    {
        return new DiscoverTagViewModel(
            playlistClient,
            discoveryClient,
            navigationService,
            toastManager,
            messenger,
            logger);
    }
}

public interface IDesktopLyricViewModelFactory
{
    DesktopLyricViewModel Create(bool? canMousePassthrough = null);
}

public sealed class DesktopLyricViewModelFactory(
    PlayerViewModel playerViewModel,
    IUiPreferencesState uiPreferencesState,
    IDesktopLyricMousePassthroughService desktopLyricMousePassthroughService)
    : IDesktopLyricViewModelFactory
{
    public DesktopLyricViewModel Create(bool? canMousePassthrough = null)
    {
        return new DesktopLyricViewModel(
            playerViewModel,
            uiPreferencesState,
            canMousePassthrough ?? desktopLyricMousePassthroughService.IsSupported,
            usesSeparateLockOverlay: !desktopLyricMousePassthroughService.SupportsSelectiveHitTesting);
    }
}

public interface IOnlineCollectionDetailViewModelFactory
{
    OnlineCollectionDetailViewModel CreatePlaylist(SearchPlaylistItem item);
    OnlineCollectionDetailViewModel CreateAlbum(SearchAlbumItem item);
}

public sealed class OnlineCollectionDetailViewModelFactory(
    PlaylistClient playlistClient,
    AlbumClient albumClient,
    INavigationService navigationService,
    IMessenger messenger,
    IKugouToastManager toastManager,
    ILogger<OnlineCollectionDetailViewModel> logger)
    : IOnlineCollectionDetailViewModelFactory
{
    public OnlineCollectionDetailViewModel CreatePlaylist(SearchPlaylistItem item)
    {
        return OnlineCollectionDetailViewModel.CreateForPlaylist(
            item,
            playlistClient,
            albumClient,
            navigationService,
            messenger,
            toastManager,
            logger);
    }

    public OnlineCollectionDetailViewModel CreateAlbum(SearchAlbumItem item)
    {
        return OnlineCollectionDetailViewModel.CreateForAlbum(
            item,
            playlistClient,
            albumClient,
            navigationService,
            messenger,
            toastManager,
            logger);
    }
}
