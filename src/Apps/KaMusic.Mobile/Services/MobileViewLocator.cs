using Avalonia.Controls;
using Avalonia.Controls.Templates;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KaMusic.Mobile.Views.Extended;
using KaMusic.Mobile.Views.Player;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Services;

public sealed class MobileViewLocator : IDataTemplate
{
    public bool Match(object? data) => data is MobileShellViewModel or DiscoverViewModel
        or DailyRecommendViewModel or RankViewModel or DiscoverTagViewModel or SearchViewModel
        or MyPlaylistsViewModel or OnlineCollectionDetailViewModel or SingerViewModel or LoginViewModel
        or PlayerViewModel or NowPlayingViewModel or HistoryViewModel or UserCloudViewModel
        or LocalMusicLibraryViewModel or EqSettingsViewModel or MobileSettingsViewModel
        or MobileMultiPlatformDailyViewModel or MobileCustomDailySettingsViewModel or MobileProfileViewModel;

    public Control? Build(object? data) => data switch
    {
        MobileShellViewModel => new MobileMainView(),
        DiscoverViewModel => new MobileDiscoverView(),
        DailyRecommendViewModel => new MobileDailyRecommendView(),
        RankViewModel => new MobileRankView(),
        DiscoverTagViewModel => new MobileDiscoverTagView(),
        SearchViewModel => new MobileSearchView(),
        MyPlaylistsViewModel => new MobileLibraryView(),
        OnlineCollectionDetailViewModel => new MobileCollectionDetailView(),
        SingerViewModel => new MobileSingerView(),
        LoginViewModel => new MobileLoginView(),
        PlayerViewModel => new MobileMiniPlayerBar(),
        NowPlayingViewModel => new MobileNowPlayingView(),
        HistoryViewModel => new MobileHistoryView(),
        UserCloudViewModel => new MobileUserCloudView(),
        LocalMusicLibraryViewModel => new MobileLocalMusicView(),
        EqSettingsViewModel => new MobileEqSettingsView(),
        MobileSettingsViewModel => new MobileSettingsView(),
        MobileMultiPlatformDailyViewModel => new MobileMultiPlatformDailyView(),
        MobileCustomDailySettingsViewModel => new MobileCustomDailySettingsView(),
        MobileProfileViewModel => new MobileProfileView(),
        _ => null
    };

    // PageDeck takes a factory rather than a ContentPresenter, so set the context explicitly.
    internal static Control Create(object model)
    {
        var view = new MobileViewLocator().Build(model) ?? throw new ArgumentException("没有对应的移动页面", nameof(model));
        view.DataContext = model;
        return view;
    }
}
