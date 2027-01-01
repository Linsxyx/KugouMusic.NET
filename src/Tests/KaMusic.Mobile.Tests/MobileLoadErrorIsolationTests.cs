using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core.Favorites;
using KaMusic.Core.Radio;
using KaMusic.Core.Recommendations;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KaMusic.Mobile.Views.Extended;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MobileLoadErrorIsolationTests
{
    [AvaloniaFact]
    public void UnrelatedErrorToastDoesNotShowErrorBannerOnAnyOfTheSixViews()
    {
        using var host = new ShellHost();
        var toasts = host.Shell.ToastManager;

        // 1. MobileDiscoverView
        var discover = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDiscoverView>());
        var discoverBanner = discover.GetControl<MobileErrorBanner>("DiscoverErrorBanner");
        Assert.False(discoverBanner.IsVisible);
        QueueUnrelatedToasts(toasts);
        host.Layout();
        Assert.False(discoverBanner.IsVisible);

        // 2. MobileSearchView
        host.Shell.OpenSearchCommand.Execute(null);
        host.Layout();
        var search = Assert.Single(host.View.GetVisualDescendants().OfType<MobileSearchView>());
        var searchBanner = search.GetControl<MobileErrorBanner>("SearchErrorBanner");
        Assert.False(searchBanner.IsVisible);
        QueueUnrelatedToasts(toasts);
        host.Layout();
        Assert.False(searchBanner.IsVisible);

        // 3. MobileRankView
        host.Shell.Navigation.PushPage(host.Shell.Rank);
        host.Layout();
        var rank = Assert.Single(host.View.GetVisualDescendants().OfType<MobileRankView>());
        var rankBanner = rank.GetControl<MobileErrorBanner>("RankErrorBanner");
        Assert.False(rankBanner.IsVisible);
        QueueUnrelatedToasts(toasts);
        host.Layout();
        Assert.False(rankBanner.IsVisible);

        // 4. MobileDailyRecommendView
        host.Shell.Navigation.PushPage(host.Shell.DailyRecommend);
        host.Layout();
        var daily = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDailyRecommendView>());
        var dailyBanner = daily.GetControl<MobileErrorBanner>("DailyErrorBanner");
        Assert.False(dailyBanner.IsVisible);
        QueueUnrelatedToasts(toasts);
        host.Layout();
        Assert.False(dailyBanner.IsVisible);

        // 5. MobileCollectionDetailView
        while (host.Shell.Navigation.CanGoBack)
            host.Shell.Navigation.PopPage();
        host.Layout();
        var card = new DiscoverTopCard { Title = "测试频道" };
        card.Songs.Add(new SongItem { Name = "频道歌曲", Singer = "歌手", Hash = "card-1" });
        host.Shell.Discover.OpenTopCardCommand.Execute(card);
        host.Layout();
        var collection = Assert.Single(host.View.GetVisualDescendants().OfType<MobileCollectionDetailView>());
        var collectionBanner = collection.GetControl<MobileErrorBanner>("CollectionErrorBanner");
        Assert.False(collectionBanner.IsVisible);
        QueueUnrelatedToasts(toasts);
        host.Layout();
        Assert.False(collectionBanner.IsVisible);

        // 6. MobileUserCloudView (neither unrelated Toast nor hardcoded Chinese Subtitle triggers banner)
        host.Shell.Profile.IsLoggedIn = true;
        host.Shell.Navigation.PushPage(host.Shell.Profile.Cloud);
        host.Layout();
        var cloud = Assert.Single(host.View.GetVisualDescendants().OfType<MobileUserCloudView>());
        var cloudBanner = cloud.GetControl<MobileErrorBanner>("CloudErrorBanner");
        Assert.False(cloudBanner.IsVisible);
        QueueUnrelatedToasts(toasts);
        host.Shell.Profile.Cloud.Subtitle = "云盘数据加载失败";
        host.Layout();
        Assert.False(cloudBanner.IsVisible);
        host.Shell.Profile.Cloud.Subtitle = "暂时无法读取云盘数据";
        host.Layout();
        Assert.False(cloudBanner.IsVisible);
    }

    [AvaloniaFact]
    public void DualViewViewModelsIsolateFeedErrorsFromCollectionDetailErrors()
    {
        using var host = new ShellHost();

        // DiscoverViewModel: feed error vs detail error must not cross-contaminate
        var discoverView = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDiscoverView>());
        var discoverBanner = discoverView.GetControl<MobileErrorBanner>("DiscoverErrorBanner");

        var card = new DiscoverTopCard { Title = "精选主题" };
        card.Songs.Add(new SongItem { Name = "曲目一", Singer = "歌手", Hash = "h1" });
        host.Shell.Discover.OpenTopCardCommand.Execute(card);
        host.Layout();
        var collectionView = Assert.Single(host.View.GetVisualDescendants().OfType<MobileCollectionDetailView>());
        var collectionBanner = collectionView.GetControl<MobileErrorBanner>("CollectionErrorBanner");

        host.Shell.Discover.SetLoadError("发现页失败", "仅影响发现页");
        host.Layout();
        Assert.True(discoverBanner.IsVisible);
        Assert.False(collectionBanner.IsVisible);

        host.Shell.Discover.ClearLoadError();
        host.Shell.Discover.SetDetailLoadError("歌单详情失败", "仅影响详情页");
        host.Layout();
        Assert.False(discoverBanner.IsVisible);
        Assert.True(collectionBanner.IsVisible);
        Assert.Equal("歌单详情失败", collectionBanner.Title);
        Assert.Equal("仅影响详情页", collectionBanner.Message);

        // RankViewModel: rank list error vs rank detail error must not cross-contaminate
        host.Shell.Navigation.PushPage(host.Shell.Rank);
        host.Layout();
        var rankView = Assert.Single(host.View.GetVisualDescendants().OfType<MobileRankView>());
        var rankBanner = rankView.GetControl<MobileErrorBanner>("RankErrorBanner");

        host.Shell.Rank.SelectedRank = new RankItem { RankId = 8888, Name = "飙升榜" };
        host.Shell.Rank.IsShowingSongs = true;
        host.Shell.Navigation.PushPage(host.Shell.Rank);
        host.Layout();
        var rankDetail = host.View.GetVisualDescendants().OfType<MobileCollectionDetailView>().Last();
        var rankDetailBanner = rankDetail.GetControl<MobileErrorBanner>("CollectionErrorBanner");

        host.Shell.Rank.SetLoadError("榜单列表失败", "仅影响榜单页");
        host.Layout();
        Assert.True(rankBanner.IsVisible);
        Assert.False(rankDetailBanner.IsVisible);

        host.Shell.Rank.ClearLoadError();
        host.Shell.Rank.SetDetailLoadError("榜单歌曲失败", "仅影响榜单详情");
        host.Layout();
        Assert.False(rankBanner.IsVisible);
        Assert.True(rankDetailBanner.IsVisible);
        Assert.Equal("榜单歌曲失败", rankDetailBanner.Title);
        Assert.Equal("仅影响榜单详情", rankDetailBanner.Message);
    }

    [AvaloniaFact]
    public async Task RealLoadFailureShowsBannerAndRetryClearsItAcrossAllSixViews()
    {
        var token = TestContext.Current.CancellationToken;
        var transport = new ToggleableTransport { ShouldFail = true };
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "10086";
        session.Session.Token = "test-token";

        var rankClient = new RankClient(transport);
        var searchClient = new SearchClient(transport, session);
        var playlistClient = new PlaylistClient(transport, session);
        var albumClient = new AlbumClient(transport);
        var recommendClient = new RecommendClient(transport, session);
        var userClient = new UserClient(transport, session);
        var toastManager = new MobileToastManager();
        var messenger = new WeakReferenceMessenger();
        var nav = new NoOpNavigationService();

        // 1. MobileRankView + RankViewModel
        var rankVm = new RankViewModel(
            rankClient,
            nav,
            toastManager,
            NullLogger<RankViewModel>.Instance,
            new PageLoadOptions { DeferInitialLoad = true });
        await VerifyViewFailureAndRetryAsync(
            new MobileRankView { DataContext = rankVm },
            "RankErrorBanner",
            failAsync: () => rankVm.LoadAllRanksCommand.ExecuteAsync(null),
            allowSuccess: () => transport.ShouldFail = false,
            waitSettledAsync: () => WaitUntilAsync(() => !rankVm.LoadAllRanksCommand.IsRunning && rankVm.RankSections.Count > 0, token),
            expectedTitle: "获取排行榜失败");
        Assert.Single(rankVm.RankSections);

        // 2. MobileSearchView + SearchViewModel (Song + Singer search)
        transport.ShouldFail = true;
        var searchVm = new SearchViewModel(
            searchClient,
            new DummyCollectionFactory(),
            nav,
            null!,
            null!,
            NullLogger<SearchViewModel>.Instance);
        searchVm.SearchKeyword = "稻香";
        await VerifyViewFailureAndRetryAsync(
            new MobileSearchView { DataContext = searchVm },
            "SearchErrorBanner",
            failAsync: () => searchVm.SearchCommand.ExecuteAsync(null),
            allowSuccess: () => transport.ShouldFail = false,
            waitSettledAsync: () => WaitUntilAsync(() => !searchVm.IsSearching && searchVm.Songs.Count > 0, token),
            expectedTitle: "搜索请求失败");
        Assert.Single(searchVm.Songs);

        // Verify singer search (previously swallowed catch) also surfaces structured error
        transport.ShouldFail = true;
        searchVm.SelectedSearchTypeIndex = (int)SearchType.Singer;
        await searchVm.SearchCommand.ExecuteAsync(null);
        Assert.True(searchVm.HasLoadError);
        transport.ShouldFail = false;
        await searchVm.SearchCommand.ExecuteAsync(null);
        Assert.False(searchVm.HasLoadError);
        Assert.Single(searchVm.Singers);

        // 3. MobileUserCloudView + UserCloudViewModel (exception AND non-1 status code)
        transport.ShouldFail = true;
        var cloudVm = new UserCloudViewModel(userClient, toastManager, NullLogger<UserCloudViewModel>.Instance);
        using (var host = new ShellHost())
        {
            host.Shell.Profile.IsLoggedIn = true;
            var cloudView = new MobileUserCloudView { DataContext = cloudVm };
            var cloudWindow = new Window { Width = 393, Height = 852, Content = cloudView };
            cloudWindow.Show();
            try
            {
                await cloudVm.LoadCloudCommand.ExecuteAsync(null);
                Pump(cloudWindow);
                var banner = cloudView.GetControl<MobileErrorBanner>("CloudErrorBanner");
                Assert.True(cloudVm.HasLoadError);
                Assert.True(banner.IsVisible);
                Assert.Equal("云盘数据加载失败", banner.Title);

                // Non-1 status code also sets structured error
                transport.ShouldFail = false;
                transport.CloudErrorStatus = true;
                await cloudVm.LoadCloudCommand.ExecuteAsync(null);
                Pump(cloudWindow);
                Assert.True(cloudVm.HasLoadError);
                Assert.True(banner.IsVisible);

                // Retry succeeds and clears banner
                transport.CloudErrorStatus = false;
                ClickButton(banner.GetControl<Button>("RetryButton"), cloudWindow);
                await WaitUntilAsync(() => !cloudVm.IsLoading && cloudVm.Songs.Count > 0, token);
                Pump(cloudWindow);
                Assert.False(cloudVm.HasLoadError);
                Assert.False(banner.IsVisible);
                Assert.Single(cloudVm.Songs);
            }
            finally
            {
                cloudWindow.Close();
            }
        }

        // 4. MobileCollectionDetailView + OnlineCollectionDetailViewModel (page-1 failure & retry!)
        transport.ShouldFail = true;
        using var onlineVm = OnlineCollectionDetailViewModel.CreateForPlaylist(
            new SearchPlaylistItem { GlobalId = "gid-1", Name = "测试歌单", CreatorName = "测试", SongCount = 1 },
            playlistClient,
            albumClient,
            nav,
            messenger,
            toastManager,
            NullLogger<OnlineCollectionDetailViewModel>.Instance);
        await WaitUntilAsync(() => !onlineVm.IsLoading && onlineVm.HasLoadError, token);
        Assert.True(onlineVm.HasLoadError);

        var detailView = new MobileCollectionDetailView { DataContext = onlineVm };
        var detailWindow = new Window { Width = 393, Height = 852, Content = detailView };
        detailWindow.Show();
        try
        {
            Pump(detailWindow);
            var banner = detailView.GetControl<MobileErrorBanner>("CollectionErrorBanner");
            Assert.True(banner.IsVisible);
            Assert.Equal("歌曲列表加载失败", banner.Title);

            transport.ShouldFail = false;
            ClickButton(banner.GetControl<Button>("RetryButton"), detailWindow);
            await WaitUntilAsync(() => !onlineVm.IsLoading && !onlineVm.IsLoadingMore && onlineVm.Songs.Count > 0, token);
            Pump(detailWindow);
            Assert.False(onlineVm.HasLoadError);
            Assert.False(banner.IsVisible);
            Assert.Single(onlineVm.Songs);
        }
        finally
        {
            detailWindow.Close();
        }

        // 5. MobileDiscoverView + DiscoverViewModel (feed failure & retry + detail isolation)
        transport.ShouldFail = true;
        var discoverVm = new DiscoverViewModel(
            playlistClient,
            recommendClient,
            rankClient,
            rankVm,
            new DummyTagFactory(),
            nav,
            new NoOpPlaybackCommands(),
            toastManager,
            messenger,
            NullLogger<DiscoverViewModel>.Instance,
            new PageLoadOptions { DeferInitialLoad = true });

        await VerifyViewFailureAndRetryAsync(
            new MobileDiscoverView { DataContext = discoverVm },
            "DiscoverErrorBanner",
            failAsync: () => discoverVm.RefreshDiscoveryCommand.ExecuteAsync(null),
            allowSuccess: () => transport.ShouldFail = false,
            waitSettledAsync: () => WaitUntilAsync(() => !discoverVm.IsLoading && discoverVm.Playlists.Count > 0, token),
            expectedTitle: "加载推荐歌单失败");
        Assert.False(discoverVm.HasDetailLoadError);

        // Now fail playlist detail inside DiscoverViewModel and verify feed error stays false
        transport.ShouldFail = true;
        var targetPlaylist = Assert.Single(discoverVm.Playlists);
        await discoverVm.OpenPlaylistCommand.ExecuteAsync(targetPlaylist);
        Assert.True(discoverVm.HasDetailLoadError);
        Assert.False(discoverVm.HasLoadError);

        var discoverDetailView = new MobileCollectionDetailView { DataContext = discoverVm };
        var discoverDetailWindow = new Window { Width = 393, Height = 852, Content = discoverDetailView };
        discoverDetailWindow.Show();
        try
        {
            Pump(discoverDetailWindow);
            var banner = discoverDetailView.GetControl<MobileErrorBanner>("CollectionErrorBanner");
            Assert.True(banner.IsVisible);

            transport.ShouldFail = false;
            ClickButton(banner.GetControl<Button>("RetryButton"), discoverDetailWindow);
            await WaitUntilAsync(() => !discoverVm.IsLoadingMoreSongs && discoverVm.SelectedDetailSongs.Count > 0, token);
            Pump(discoverDetailWindow);
            Assert.False(discoverVm.HasDetailLoadError);
            Assert.False(banner.IsVisible);
            Assert.Single(discoverVm.SelectedDetailSongs);
        }
        finally
        {
            discoverDetailWindow.Close();
        }

        // 6. MobileDailyRecommendView + DailyRecommendViewModel
        transport.ShouldFail = true;
        using var hostForDaily = new ShellHost();
        var runtime = hostForDaily.App.EnsureHeadlessPlaybackRootInitialized().Runtime;
        var prevCustomEnabled = SettingsManager.Settings.CustomDailyRecommend.Enabled;
        SettingsManager.Settings.CustomDailyRecommend.Enabled = false;
        try
        {
            using var dailyVm = new DailyRecommendViewModel(
                recommendClient,
                new CustomDailyRecommendClient(new HttpClient()),
                runtime.LocalDailyRecommend,
                runtime.DailyRecommendCache,
                messenger,
                hostForDaily.Shell.Player,
                null!,
                session,
                toastManager,
                new PersonalFmUiOptions(),
                NullLogger<DailyRecommendViewModel>.Instance);

            await VerifyViewFailureAndRetryAsync(
                new MobileDailyRecommendView { DataContext = dailyVm },
                "DailyErrorBanner",
                failAsync: () => dailyVm.RefreshDailyRecommendationsCommand.ExecuteAsync(null),
                allowSuccess: () => transport.ShouldFail = false,
                waitSettledAsync: () => WaitUntilAsync(() => !dailyVm.IsDailyRecommendationsLoading && dailyVm.Songs.Count > 0, token),
                expectedTitle: "每日推荐加载失败");
            Assert.Single(dailyVm.Songs);
        }
        finally
        {
            SettingsManager.Settings.CustomDailyRecommend.Enabled = prevCustomEnabled;
        }
    }

    [AvaloniaFact]
    public async Task MobileCollectionDetailView_MyPlaylistsViewModel_ShowsErrorBannerAndRetriesOnlinePlaylistAndAlbum()
    {
        var token = TestContext.Current.CancellationToken;
        var transport = new ToggleableTransport { ShouldFail = true };
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "10086";
        session.Session.Token = "test-token";

        var userClient = new UserClient(transport, session);
        var playlistClient = new PlaylistClient(transport, session);
        var albumClient = new AlbumClient(transport);
        var toastManager = new MobileToastManager();
        var messenger = new WeakReferenceMessenger();

        using var libraryVm = new MyPlaylistsViewModel(
            userClient,
            playlistClient,
            albumClient,
            null!,
            new UserCreatedPlaylistCacheService(),
            toastManager,
            new MobileDialogManager(new MobileActionSheetService()),
            null!,
            null!,
            new NoOpNavigationService(),
            messenger,
            NullLogger<MyPlaylistsViewModel>.Instance,
            new PageLoadOptions { DeferInitialLoad = true });

        // 1. User online playlist: exception -> non-1 status -> retry succeeds -> GoBack clears error
        var onlinePlaylist = new PlaylistItem
        {
            Name = "我的歌单",
            Id = "gid-user-1",
            ListId = 101,
            Type = PlaylistType.Online
        };
        await libraryVm.OpenPlaylistCommand.ExecuteAsync(onlinePlaylist);
        Assert.True(libraryVm.HasDetailLoadError);
        Assert.Empty(libraryVm.SelectedPlaylistSongs);

        var playlistView = new MobileCollectionDetailView { DataContext = libraryVm };
        var playlistWindow = new Window { Width = 393, Height = 852, Content = playlistView };
        playlistWindow.Show();
        try
        {
            Pump(playlistWindow);
            var banner = playlistView.GetControl<MobileErrorBanner>("CollectionErrorBanner");
            Assert.True(banner.IsVisible);
            Assert.Equal("歌曲列表加载失败", banner.Title);

            // Non-1 status code also surfaces structured detail error
            transport.ShouldFail = false;
            transport.PlaylistErrorStatus = true;
            ClickButton(banner.GetControl<Button>("RetryButton"), playlistWindow);
            await WaitUntilAsync(() => !libraryVm.IsLoadingMore && libraryVm.HasDetailLoadError, token);
            Pump(playlistWindow);
            Assert.True(banner.IsVisible);
            Assert.Contains("20018", banner.Message);

            // Retry recovers and populates songs
            transport.PlaylistErrorStatus = false;
            ClickButton(banner.GetControl<Button>("RetryButton"), playlistWindow);
            await WaitUntilAsync(() => !libraryVm.IsLoadingMore && libraryVm.SelectedPlaylistSongs.Count > 0, token);
            Pump(playlistWindow);
            Assert.False(libraryVm.HasDetailLoadError);
            Assert.False(banner.IsVisible);
            Assert.Single(libraryVm.SelectedPlaylistSongs);

            // GoBack clears any active detail error
            libraryVm.SetDetailLoadError("歌单错误", "临时失败");
            Pump(playlistWindow);
            Assert.True(banner.IsVisible);
            libraryVm.GoBackCommand.Execute(null);
            Pump(playlistWindow);
            Assert.False(libraryVm.HasDetailLoadError);
            Assert.False(banner.IsVisible);
        }
        finally
        {
            playlistWindow.Close();
        }

        // 2. Collected album in MyPlaylistsViewModel: exception -> null songs -> retry succeeds
        transport.ShouldFail = true;
        var albumPlaylist = new PlaylistItem
        {
            Name = "收藏专辑",
            Id = "9001",
            ListId = 202,
            Type = PlaylistType.Album
        };
        await libraryVm.OpenPlaylistCommand.ExecuteAsync(albumPlaylist);
        Assert.True(libraryVm.HasDetailLoadError);
        Assert.Empty(libraryVm.SelectedPlaylistSongs);

        var albumView = new MobileCollectionDetailView { DataContext = libraryVm };
        var albumWindow = new Window { Width = 393, Height = 852, Content = albumView };
        albumWindow.Show();
        try
        {
            Pump(albumWindow);
            var banner = albumView.GetControl<MobileErrorBanner>("CollectionErrorBanner");
            Assert.True(banner.IsVisible);

            transport.ShouldFail = false;
            transport.AlbumNullSongs = true;
            ClickButton(banner.GetControl<Button>("RetryButton"), albumWindow);
            await WaitUntilAsync(() => !libraryVm.IsLoadingMore && libraryVm.HasDetailLoadError, token);
            Pump(albumWindow);
            Assert.True(banner.IsVisible);

            transport.AlbumNullSongs = false;
            ClickButton(banner.GetControl<Button>("RetryButton"), albumWindow);
            await WaitUntilAsync(() => !libraryVm.IsLoadingMore && libraryVm.SelectedPlaylistSongs.Count > 0, token);
            Pump(albumWindow);
            Assert.False(libraryVm.HasDetailLoadError);
            Assert.False(banner.IsVisible);
            Assert.Single(libraryVm.SelectedPlaylistSongs);
        }
        finally
        {
            albumWindow.Close();
        }
    }

    [AvaloniaFact]
    public async Task MobileCollectionDetailView_SingerViewModel_ShowsErrorBannerAndRetriesPageOneAfterExceptionAndNullSongs()
    {
        var token = TestContext.Current.CancellationToken;
        var transport = new ToggleableTransport();
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "10086";
        session.Session.Token = "test-token";

        var artistClient = new ArtistClient(transport, session);
        var albumClient = new AlbumClient(transport);
        var playlistClient = new PlaylistClient(transport, session);
        var toastManager = new MobileToastManager();
        var messenger = new WeakReferenceMessenger();

        using var singerVm = new SingerViewModel(
            artistClient,
            albumClient,
            playlistClient,
            toastManager,
            messenger,
            NullLogger<SingerViewModel>.Instance,
            authorId: "1001",
            singerName: "周杰伦");

        await WaitUntilAsync(() => !singerVm.IsLoading, token);

        var album = new SingerAlbumItem(
            AlbumId: 9001,
            AlbumName: "测试专辑",
            AuthorName: "周杰伦",
            Cover: CoverAssets.Playlist,
            Subtitle: "周杰伦 - 2026-01-01",
            AuthorId: 1001);

        // 1. Initial page-1 failure via exception -> retry must request page 1 and populate songs
        transport.ShouldFail = true;
        await singerVm.OpenAlbumCommand.ExecuteAsync(album);
        Assert.True(singerVm.HasDetailLoadError);
        Assert.Empty(singerVm.AlbumSongs);

        var detailView = new MobileCollectionDetailView { DataContext = singerVm };
        var detailWindow = new Window { Width = 393, Height = 852, Content = detailView };
        detailWindow.Show();
        try
        {
            Pump(detailWindow);
            var banner = detailView.GetControl<MobileErrorBanner>("CollectionErrorBanner");
            Assert.True(banner.IsVisible);
            Assert.Equal("歌曲列表加载失败", banner.Title);

            transport.AlbumRequestedPages.Clear();
            transport.ShouldFail = false;
            ClickButton(banner.GetControl<Button>("RetryButton"), detailWindow);
            await WaitUntilAsync(
                () => !singerVm.IsLoadingAlbumSongs && !singerVm.IsLoadingMoreAlbumSongs && singerVm.AlbumSongs.Count > 0,
                token);
            Pump(detailWindow);
            Assert.Equal([1], transport.AlbumRequestedPages);
            Assert.False(singerVm.HasDetailLoadError);
            Assert.False(banner.IsVisible);
            Assert.Single(singerVm.AlbumSongs);

            // 2. Initial page-1 failure via null songs -> retry must STILL allow page-1 retry (not lock _hasMoreAlbumSongs=false)
            transport.AlbumRequestedPages.Clear();
            transport.AlbumNullSongs = true;
            await singerVm.OpenAlbumCommand.ExecuteAsync(album);
            Pump(detailWindow);
            Assert.True(singerVm.HasDetailLoadError);
            Assert.True(banner.IsVisible);
            Assert.Empty(singerVm.AlbumSongs);
            Assert.Equal([1], transport.AlbumRequestedPages);

            transport.AlbumRequestedPages.Clear();
            transport.AlbumNullSongs = false;
            ClickButton(banner.GetControl<Button>("RetryButton"), detailWindow);
            await WaitUntilAsync(
                () => !singerVm.IsLoadingAlbumSongs && !singerVm.IsLoadingMoreAlbumSongs && singerVm.AlbumSongs.Count > 0,
                token);
            Pump(detailWindow);
            Assert.Equal([1], transport.AlbumRequestedPages);
            Assert.False(singerVm.HasDetailLoadError);
            Assert.False(banner.IsVisible);
            Assert.Single(singerVm.AlbumSongs);

            // 3. BackToAlbums clears any active detail error
            singerVm.SetDetailLoadError("专辑错误", "临时失败");
            Pump(detailWindow);
            Assert.True(banner.IsVisible);
            singerVm.BackToAlbumsCommand.Execute(null);
            Pump(detailWindow);
            Assert.False(singerVm.HasDetailLoadError);
            Assert.False(banner.IsVisible);
        }
        finally
        {
            detailWindow.Close();
        }
    }

    private static async Task VerifyViewFailureAndRetryAsync(
        UserControl view,
        string bannerName,
        Func<Task> failAsync,
        Action allowSuccess,
        Func<Task> waitSettledAsync,
        string expectedTitle)
    {
        var window = new Window { Width = 393, Height = 852, Content = view };
        window.Show();
        try
        {
            Pump(window);
            var banner = view.GetControl<MobileErrorBanner>(bannerName);
            Assert.False(banner.IsVisible);

            await failAsync();
            Pump(window);

            Assert.True(banner.IsEffectivelyVisible);
            Assert.Equal(expectedTitle, banner.Title);
            Assert.False(string.IsNullOrWhiteSpace(banner.Message));

            allowSuccess();
            ClickButton(banner.GetControl<Button>("RetryButton"), window);
            await waitSettledAsync();
            Pump(window);

            Assert.False(banner.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    private static void QueueUnrelatedToasts(MobileToastManager toasts)
    {
        toasts.CreateToast()
            .OfType(NotificationType.Error)
            .WithTitle("后台播放失败")
            .WithContent("无关模块的错误提示")
            .Queue();
        toasts.CreateToast()
            .OfType(NotificationType.Warning)
            .WithTitle("无关警告")
            .WithContent("不应污染页面错误横幅")
            .Queue();
    }

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void ClickButton(Button button, Window window)
    {
        if (ControlAutomationPeer.CreatePeerForElement(button) is IInvokeProvider invoker)
        {
            invoker.Invoke();
        }
        else
        {
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (button.Command is { } cmd && cmd.CanExecute(button.CommandParameter))
                cmd.Execute(button.CommandParameter);
        }
        Pump(window);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken token)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15, token);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), "Timed out waiting for async VM retry to settle.");
    }

    private sealed class ShellHost : IDisposable
    {
        public MobileTestApp App { get; }
        public MobileShellViewModel Shell { get; }
        public MobileMainView View { get; }
        public Window Window { get; }

        public ShellHost()
        {
            App = Assert.IsType<MobileTestApp>(Application.Current);
            App.Shutdown();
            MobileApp.ConfigurePlatform(MobileTestApp.DefaultPlatform);
            Shell = App.EnsureRootInitialized().ShellViewModel;
            View = new MobileMainView { DataContext = Shell };
            Window = new Window { Width = 393, Height = 852, Content = View };
            Window.Show();
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public void Dispose()
        {
            Window.Close();
            App.Shutdown();
        }
    }

    private sealed class ToggleableTransport : IKgTransport
    {
        public bool ShouldFail { get; set; }
        public bool CloudErrorStatus { get; set; }
        public bool PlaylistErrorStatus { get; set; }
        public bool AlbumNullSongs { get; set; }
        public List<int> AlbumRequestedPages { get; } = [];

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            if (request.Path == "/v1/album_audio/lite" &&
                request.Body is JsonObject body &&
                body["page"] is { } pageNode &&
                int.TryParse(pageNode.ToJsonString(), out var requestedPage))
            {
                AlbumRequestedPages.Add(requestedPage);
            }

            if (ShouldFail)
                throw new HttpRequestException("模拟网络中断");

            return Task.FromResult(request.Path switch
            {
                "/ocean/v6/rank/list" => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        info = new[]
                        {
                            new { rankid = 6666, rankname = "飙升榜", classify = 1 }
                        }
                    }
                }),
                "/mobileservice/api/v5/rank/rec_rank_list" => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        info = new[]
                        {
                            new { rankid = 6666, rankname = "飙升榜", classify = 1 }
                        }
                    }
                }),
                "/v3/search/song" => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        total = 1,
                        lists = new[]
                        {
                            new { SongName = "稻香", SingerName = "周杰伦", FileHash = "hash-1", Duration = 223 }
                        }
                    }
                }),
                "/v1/search/author" => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        lists = new[]
                        {
                            new { AuthorId = 1001, AuthorName = "周杰伦", Avatar = "" }
                        }
                    }
                }),
                "/v1/get_list" when CloudErrorStatus => JsonSerializer.SerializeToElement(new
                {
                    status = 0,
                    error_code = 20018
                }),
                "/v1/get_list" => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        list_count = 1,
                        used_size = 1024,
                        max_size = 1048576,
                        list = new[]
                        {
                            new { name = "云盘曲目", hash = "cloud-1", timelen = 180000, author_name = "上传者" }
                        }
                    }
                }),
                "/pubsongs/v2/get_other_list_file_nofilt" when PlaylistErrorStatus => JsonSerializer.SerializeToElement(new
                {
                    status = 0,
                    error_code = 20018
                }),
                "/pubsongs/v2/get_other_list_file_nofilt" => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        count = 1,
                        songs = new[]
                        {
                            new { name = "歌单曲目", hash = "pl-1", timelen = 210000 }
                        }
                    }
                }),
                "/v1/album_audio/lite" when AlbumNullSongs => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        total = 0,
                        songs = (object?)null
                    }
                }),
                "/v1/album_audio/lite" => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        total = 1,
                        songs = new[]
                        {
                            new
                            {
                                @base = new { audio_name = "专辑曲目", author_name = "周杰伦", album_id = 9001L },
                                audio_info = new { hash = "alb-song-1", duration = 240000 },
                                album_info = new { album_name = "测试专辑", cover = "" },
                                authors = new[] { new { author_id = 1001L, author_name = "周杰伦" } }
                            }
                        }
                    }
                }),
                "/everyday_song_recommend" => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        creation_date = "20261226",
                        sub_title = "今日精选",
                        song_list = new[]
                        {
                            new { songname = "日推曲目", author_name = "歌手", hash = "daily-1", time_length = 200 }
                        }
                    }
                }),
                _ when request.Path.Contains("special_recommend", StringComparison.Ordinal) ||
                       request.Path.Contains("recommend", StringComparison.Ordinal) => JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    data = new
                    {
                        special_list = new[]
                        {
                            new { specialid = 101, global_collection_id = "gid-101", specialname = "测试推荐歌单", nickname = "官方" }
                        },
                        song_list = new[]
                        {
                            new { songname = "推荐卡曲目", author_name = "歌手", hash = "top-1", time_length = 190 }
                        }
                    }
                }),
                _ => JsonSerializer.SerializeToElement(new { status = 1, data = new { } })
            });
        }
    }

    private sealed class NoOpNavigationService : INavigationService
    {
        public PageViewModelBase? CurrentPage => null;
        public bool CanGoBack => false;
        public event Action<PageViewModelBase?>? CurrentPageChanged
        {
            add { }
            remove { }
        }
        public void NavigateRoot(PageViewModelBase page) { }
        public void Navigate(PageViewModelBase page) { }
        public void NavigateTransient(PageViewModelBase page) { }
        public bool GoBack() => false;
    }

    private sealed class DummyCollectionFactory : IOnlineCollectionDetailViewModelFactory
    {
        public OnlineCollectionDetailViewModel CreatePlaylist(SearchPlaylistItem item) => throw new NotSupportedException();
        public OnlineCollectionDetailViewModel CreateAlbum(SearchAlbumItem item) => throw new NotSupportedException();
    }

    private sealed class DummyTagFactory : IDiscoverTagViewModelFactory
    {
        public DiscoverTagViewModel Create() => throw new NotSupportedException();
    }

    private sealed class NoOpPlaybackCommands : IPlaybackCommands
    {
        public SongItem? CurrentPlayingSong => null;
        public Task PlayAsync(SongItem song, IReadOnlyList<SongItem>? context = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PlayCollectionAsync(IReadOnlyList<SongItem> songs, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void TogglePlayPause() { }
        public Task PlayPreviousAsync(bool preservePlaybackState = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PlayNextAsync(bool preservePlaybackState = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Stop() { }
        public void AddToNext(SongItem song) { }
        public void AddToQueue(IReadOnlyList<SongItem> songs) { }
        public Task ReloadLyricsAsync(SongItem song) => Task.CompletedTask;
        public Task ReplaceQueueAsync(IReadOnlyList<SongItem> songs, SongItem? currentSong = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
