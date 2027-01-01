using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.LocalRec.Models;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KaMusic.Tests;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Vela.Avalonia.Controls;
using Xunit;
using KaMusic.Core.Recommendations;
using KaMusic.Core.Radio;

namespace KaMusic.Mobile.Tests;

public sealed class CoreViewsTests
{
    [AvaloniaFact]
    public void AmbientShaderCompilesFromTheMobileAssemblyAndDetailsStayOpaque()
    {
        using var host = new Host();
        var main = Assert.IsType<MobileMainView>(host.Window.Content);
        var ambient = Assert.Single(host.Visible<VelaShaderBackground>());
        Assert.False(ambient.IsAnimated);
        Assert.False(ambient.IsHitTestVisible);
        Assert.Equal("SukiAmbientBubble.sksl", ambient.ShaderFile);
        var shader = VelaShaderEffect.FromEmbeddedResource(ambient.ShaderFile!, typeof(MobileMainView).Assembly);
        Assert.Equal(shader.RawSource, ambient.ShaderCode);
        Assert.Contains("computeBubble", shader.RawSource);
        Assert.True(ambient.Bounds.Width >= main.Bounds.Width);
        var stack = Assert.Single(host.Visible<VelaNavigationStack>());
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(stack.Background).Color);
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(Assert.Single(host.Visible<VelaPageDeck>()).Background).Color);
        host.Shell.OpenSearchCommand.Execute(null);
        var detail = Assert.IsType<DockPanel>(stack.CurrentContent);
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            host.Window.RequestedThemeVariant = theme;
            host.Layout();
            Assert.Equal(255, Assert.IsAssignableFrom<ISolidColorBrush>(detail.Background).Color.A);
            using var frame = host.Window.CaptureRenderedFrame();
            Assert.NotNull(frame);
        }
    }

    [AvaloniaFact]
    public void HomeShowsFiveDailySongsWithFullQueueCommandsAndActions()
    {
        using var host = new Host();
        var home = host.Check<MobileDiscoverView>(host.Shell.Discover);
        var daily = host.Shell.DailyRecommend;
        var preview = home.GetControl<Border>("DailyPreview");
        Assert.False(preview.IsVisible);
        var songs = Enumerable.Range(1, 8).Select(Track).ToArray();
        daily.Songs.AddRange(songs);
        daily.CurrentFmPreviewSong = Track(9);
        host.Layout();
        Assert.True(preview.IsEffectivelyVisible);
        Assert.Same(host.Shell.OpenDailyRecommendCommand, home.GetControl<Button>("DailyHero").Command);
        Assert.Same(songs[0], home.GetControl<Image>("DailyArtwork").DataContext);
        Assert.True(home.GetControl<Button>("FmHero").IsEffectivelyVisible);
        Assert.Same(daily.PlayHomeFmCommand, home.GetControl<Button>("FmPlay").Command);
        Assert.Contains(host.Visible<TextBlock>(), text => text.Text == daily.FmCardTagline);
        foreach (var name in new[] { "PlayAll", "DailyPlay" })
        {
            var play = home.GetControl<Button>(name);
            Assert.Same(daily.PlayAllCommand, play.Command);
            Assert.Null(play.CommandParameter);
        }
        var spotlight = home.GetControl<Border>("DailySpotlight");
        Assert.True(spotlight.IsEffectivelyVisible);
        Assert.Same(songs[0], spotlight.DataContext);
        var rows = home.GetControl<ItemsControl>("DailySongs");
        Assert.Equal(songs.Skip(1).Take(4), rows.Items.Cast<SongItem>());
        var allButtons = preview.GetVisualDescendants().OfType<Button>().ToList();
        Assert.Equal(songs.Take(5), allButtons.Where(b => b.Command == daily.PlaySongCommand && b.Name != "PlayAll").Select(b => b.CommandParameter));
        Assert.All(rows.GetVisualDescendants().OfType<MobileMediaInfo>(), info =>
            Assert.Equal(new Size(44, 44), info.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("cover")).Bounds.Size));
        var actions = allButtons.Single(b => b.Command == host.Shell.ShowSongActionsCommand && ReferenceEquals(b.CommandParameter, songs[1]));
        host.Tap(actions);
        Assert.Single(host.Visible<VelaActionSheet>());
    }

    [AvaloniaFact]
    public async Task PopulatedSectionsDoNotCollapseOrShowSkeletonsDuringRefresh()
    {
        using var host = new Host();
        var shell = host.Shell;
        var discover = shell.Discover;
        discover.IsPlaylistsLoading = discover.IsRanksLoading = discover.IsTopCardsLoading = true;
        host.Layout();
        Assert.NotEmpty(host.Visible<VelaSkeleton>());
        PopulateHome(shell);
        host.Layout();
        Assert.Empty(host.Visible<VelaSkeleton>());
        var scroll = Assert.IsType<ScrollViewer>(Assert.IsType<MobileMainView>(host.Window.Content).ActiveScroll);
        var extent = scroll.Extent;
        discover.IsPlaylistsLoading = discover.IsRanksLoading = discover.IsTopCardsLoading = false;
        discover.IsLoading = shell.DailyRecommend.IsDailyRecommendationsLoading = true;
        host.Layout();
        Assert.Equal(extent, scroll.Extent);
        Assert.False(Assert.Single(host.Visible<VelaPullToRefresh>()).IsRefreshing);
        host.Tap(Assert.Single(host.Visible<MobileDiscoverView>()).GetControl<Button>("DailyHero"));
        host.Check<MobileDailyRecommendView>(shell.DailyRecommend);
        Assert.Empty(host.Visible<VelaSkeleton>());
        Assert.False(Assert.Single(host.Visible<VelaPullToRefresh>()).IsRefreshing);
        Assert.True(shell.Navigation.PopPage());
        shell.SelectedTabIndex = 2;
        // Finish the first visit before simulating the next refresh.
        await shell.Library.LoadAllPlaylistsCommand.ExecutionTask!;
        shell.Library.IsLoadingPlaylists = true;
        host.Layout();
        Assert.Single(host.Visible<VelaSkeleton>());
        shell.Library.Items.Add(new PlaylistItem { Name = "自建", Type = PlaylistType.Online });
        host.Layout();
        Assert.Empty(host.Visible<VelaSkeleton>());
        Assert.True(Assert.Single(host.Visible<MobileLibraryView>()).GetControl<ItemsControl>("Playlists").IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task EmptyRefreshResponsesKeepTheLastGoodFeedForTheSameChannel()
    {
        using var host = new Host();
        var shell = host.Shell;
        PopulateHome(shell);
        host.Layout();
        var firstPlaylist = shell.Discover.Playlists[0];
        var firstSong = shell.DailyRecommend.Songs[0];
        var firstChart = shell.Discover.RankCards[0];
        var firstTheme = shell.Discover.TopCards[0];
        // The headless HTTP handler returns an empty response for each request.
        await shell.Discover.RefreshDiscoveryCommand.ExecuteAsync(null);
        await shell.DailyRecommend.RefreshDailyRecommendationsCommand.ExecuteAsync(null);
        host.Layout();
        Assert.Same(firstSong, shell.DailyRecommend.Songs[0]);
        Assert.Same(firstPlaylist, shell.Discover.Playlists[0]);
        Assert.Same(firstChart, shell.Discover.RankCards[0]);
        Assert.Same(firstTheme, shell.Discover.TopCards[0]);
        Assert.Empty(host.Visible<VelaSkeleton>());
        shell.Discover.SelectedPlaylistChannelIndex = 1;
        await shell.Discover.RetryPlaylistsCommand.ExecuteAsync(null);
        Assert.Empty(shell.Discover.Playlists);
    }

    [AvaloniaFact]
    public void HomeDragBackFromBottomAndNavigationKeepLoadedContentUntilAFreshPull()
    {
        using var host = new Host();
        var shell = host.Shell;
        PopulateHome(shell);
        var home = host.Check<MobileDiscoverView>(shell.Discover);
        var scroll = home.GetControl<ScrollViewer>("TabScroll");
        // Keep independent drags deterministic without momentum from the previous release.
        scroll.IsScrollInertiaEnabled = false;
        var refresh = Assert.Single(host.Visible<VelaPullToRefresh>());
        var command = shell.Discover.RefreshDiscoveryCommand;
        Assert.Same(command, refresh.RefreshCommand);
        var preview = home.GetControl<ItemsControl>("DailySongs").ItemsSource;
        var albums = home.GetControl<ItemsControl>("Albums").ItemsSource;
        Assert.True(scroll.ScrollBarMaximum.Y >= 500);
        scroll.ScrollToEnd();
        host.Layout();
        DragDown();
        Assert.True(scroll.Offset.Y < scroll.ScrollBarMaximum.Y);
        scroll.Offset = new Vector(0, 500);
        host.Layout();
        Assert.Equal(500, scroll.Offset.Y);
        var loading = new List<string?>();
        shell.Discover.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(DiscoverViewModel.IsLoading) or nameof(DiscoverViewModel.IsPlaylistsLoading)
                or nameof(DiscoverViewModel.IsRanksLoading) or nameof(DiscoverViewModel.IsTopCardsLoading))
                loading.Add(change.PropertyName);
        };
        shell.SelectedTabIndex = 3;
        host.Layout();
        shell.SelectedTabIndex = 0;
        host.Layout();
        shell.OpenDailyRecommendCommand.Execute(null);
        host.Layout();
        Assert.True(shell.Navigation.PopPage());
        host.Layout();
        Assert.Equal(500, scroll.Offset.Y);
        Assert.Same(preview, home.GetControl<ItemsControl>("DailySongs").ItemsSource);
        Assert.Same(albums, home.GetControl<ItemsControl>("Albums").ItemsSource);
        DragDown();
        Assert.True(scroll.Offset.Y < 500);
        scroll.Offset = new Vector(0, 40);
        host.Layout();
        DragDown();
        Assert.Equal(0, scroll.Offset.Y);
        Assert.False(refresh.IsRefreshing);
        Assert.Null(command.ExecutionTask);
        Assert.Empty(loading);
        // A new press starting at the top must still invoke the real refresh command.
        DragDown();
        Assert.NotNull(command.ExecutionTask);

        void DragDown()
        {
            using var finger = host.Window.TouchBegin(new Point(110, 170));
            host.Window.TouchMove(finger, new Point(110, 250));
            host.Layout();
            host.Window.TouchMove(finger, new Point(110, 390));
            host.Layout();
            host.Window.TouchEnd(finger, new Point(110, 390));
            host.Layout();
        }
    }

    private static void PopulateHome(MobileShellViewModel shell)
    {
        shell.DailyRecommend.Songs.AddRange(Enumerable.Range(1, 8).Select(Track));
        shell.Discover.Playlists.AddRange(Enumerable.Range(1, 15).Select(i => new DiscoverPlaylist { Name = $"歌单 {i}" }));
        shell.Discover.RankCards.Add(new DiscoverRankCard { Name = "热歌榜" });
        shell.Discover.TopCards.Add(new DiscoverTopCard { Title = "今日精选", TagLabel = "新声", Songs = { Track(9) } });
    }

    [AvaloniaFact]
    public void TabHeaderCollapseKeepsHeaderAndViewportLayoutValid()
    {
        using var host = new Host(traceLayout: true);
        var main = Assert.IsType<MobileMainView>(host.Window.Content);
        VelaSafeArea.SetSimulatedInsets(main, new Thickness(0, 24, 0, 16));
        for (var index = 0; index < 4; index++)
        {
            host.Shell.SelectedTabIndex = index;
            host.Layout();
            var scroll = Assert.IsType<ScrollViewer>(main.ActiveScroll);
            Assert.Contains("tab-scroll", scroll.Classes);
            Assert.Null(scroll.OpacityMask);
            var header = Assert.Single(host.Visible<VelaNavigationBar>());
            Assert.False(header.CollapseLayoutHeight);
            var content = Assert.IsType<StackPanel>(scroll.Content);
            // Even a signed-out tab with no network data needs room to scroll.
            content.MinHeight = 1500;
            host.Layout();
            var bounds = header.Bounds;
            var viewport = scroll.Viewport;
            Assert.Equal(header.TranslatePoint(default, main)!.Value.Y, scroll.TranslatePoint(default, main)!.Value.Y);
            Assert.Equal(24 + 48, bounds.Height);
            Assert.Equal(0, header.TranslatePoint(default, main)!.Value.Y);
            Assert.Equal(0, content.Margin.Top);
            Assert.Equal(bounds.Height, content.Children[0].Bounds.Height);
            Assert.Equal(bounds.Height + 8, content.Children[1].TranslatePoint(default, main)!.Value.Y);
            Assert.Contains(header, host.LayoutEvents);
            Assert.Contains(scroll, host.LayoutEvents);
            host.LayoutEvents.Clear();
            foreach (var offset in Enumerable.Range(0, 501).Append(0))
            {
                scroll.Offset = new Vector(0, offset);
                host.Window.UpdateLayout();
                Assert.Equal(offset, header.ScrollOffset);
                Assert.Equal(Math.Min(1, offset / header.CollapseDistance), header.CollapseProgress);
                Assert.Equal(bounds, header.Bounds);
                Assert.Equal(viewport, scroll.Viewport);
            }
            host.Layout();
            Assert.DoesNotContain(header, host.LayoutEvents);
            Assert.DoesNotContain(scroll, host.LayoutEvents);
        }
    }

    [AvaloniaFact]
    public void HomeShelvesTruncateLongTitlesAndLeaveRoomForTheSubtitle()
    {
        using var host = new Host();
        const string title = "一张足够长的歌单或专辑名称用来验证单行省略号";
        var discover = host.Shell.Discover;
        discover.Playlists.AddRange([
            new DiscoverPlaylist { Name = "主推歌单", CreatorName = "创建者" },
            new DiscoverPlaylist { Name = "次推一", CreatorName = "创建者" },
            new DiscoverPlaylist { Name = "次推二", CreatorName = "创建者" },
            new DiscoverPlaylist { Name = title, CreatorName = "创建者" }
        ]);
        var song = Track(1);
        song.AlbumName = title;
        discover.TopCards.Add(new DiscoverTopCard { Songs = { song } });
        host.Layout();
        var cards = host.Visible<MobilePlaylistCard>().ToArray();
        Assert.Equal(2, cards.Length);
        foreach (var card in cards)
        {
            var shelf = card.FindAncestorOfType<ScrollViewer>()!;
            Assert.InRange(shelf.Bounds.Height, 192, 196);
            var labels = card.GetVisualDescendants().OfType<TextBlock>().ToList();
            var name = Assert.Single(labels, label => label.Text == title);
            Assert.Equal(1, name.MaxLines);
            Assert.Equal(TextWrapping.NoWrap, name.TextWrapping);
            Assert.Same(TextTrimming.CharacterEllipsis, name.TextTrimming);
            var subtitle = Assert.Single(labels, label => label.Text == card.Subtitle);
            var bottom = subtitle.TranslatePoint(new Point(0, subtitle.Bounds.Height), shelf)!.Value.Y;
            Assert.InRange(shelf.Bounds.Height - bottom, 0, 16);
        }
    }

    [AvaloniaFact]
    public void DiscoveryRealizesOnlyNearbyPlaylistCovers()
    {
        using var host = new Host();
        var playlists = host.Shell.Discover.Playlists;
        playlists.AddRange(Enumerable.Range(1, 30).Select(i => new DiscoverPlaylist { Name = $"歌单 {i}" }));
        host.Layout();
        var cards = host.Visible<MobilePlaylistCard>().ToList();
        Assert.InRange(cards.Count, 2, 10);
        var shelf = cards[0].FindAncestorOfType<ScrollViewer>()!;
        shelf.Offset = new Vector(shelf.ScrollBarMaximum.X, 0);
        host.Layout();
        Assert.Contains(host.Visible<MobilePlaylistCard>(), card => ReferenceEquals(card.CommandParameter, playlists[^1]));
    }

    [AvaloniaFact]
    public void NineScreensRenderWithTheirAppCoreModels()
    {
        using var host = new Host();
        var shell = host.Shell;
        using var collection = host.Root.Collections.CreatePlaylist(new SearchPlaylistItem
        {
            Name = "午后小调", CreatorName = "测试用户", ListId = 1, SongCount = 1
        });
        using var singer = host.Root.Singers.Create("1", "测试歌手");
        var tags = host.Root.Tags.Create();
        collection.Songs.Add(Track(1));
        singer.Songs.Add(Track(2));
        shell.DailyRecommend.Songs.Add(Track(3));
        host.Check<MobileDiscoverView>(shell.Discover);
        host.Push<MobileDailyRecommendView>(shell.DailyRecommend);
        host.Push<MobileRankView>(shell.Rank);
        host.Push<MobileDiscoverTagView>(tags);
        shell.OpenSearchCommand.Execute(null);
        host.Check<MobileSearchView>(shell.Search);
        shell.Navigation.PopPage();
        shell.SelectedTabIndex = 2;
        host.Check<MobileLibraryView>(shell.Library);
        host.Push<MobileCollectionDetailView>(collection);
        host.Push<MobileSingerView>(singer);
        shell.Profile.OpenLoginCommand.Execute(null);
        host.Check<MobileLoginView>(shell.Profile.Login);
    }

    [AvaloniaFact]
    public void DiscoveryOpensAlbumDailyAndFm()
    {
        using var host = new Host();
        var shell = host.Shell;
        var card = new DiscoverTopCard { Title = "每日精选", TagLabel = "新声" };
        card.Songs.AddRange([Track(1), Track(2)]);
        shell.Discover.TopCards.Add(card);
        host.Check<MobileDiscoverView>(shell.Discover);
        var album = Assert.Single(host.Visible<MobilePlaylistCard>());
        Assert.Equal("山与海", album.Title);
        Assert.Same(shell.Search.OpenAlbumCommand, album.Command);
        host.Tap(album);
        Assert.IsType<OnlineCollectionDetailViewModel>(shell.Navigation.CurrentPage);
        shell.Navigation.PopPage();
        host.Layout();
        host.Tap(host.Visible<Button>().Single(button => button.Command == shell.OpenDailyRecommendCommand));
        Assert.Same(shell.DailyRecommend, shell.Navigation.CurrentPage);
        shell.Navigation.PopPage();
        host.Layout();
        var fm = host.Visible<TextBlock>().Single(text => text.Text == "私人漫游");
        host.Tap(fm);
        Assert.Equal(1, shell.SelectedTabIndex);
    }

    [AvaloniaFact]
    public void RankCategoriesSwitchAndOpenTheSelectedChart()
    {
        using var host = new Host();
        var rank = host.Shell.Rank;
        var hot = new RankSection { Title = "热榜", Items = { new RankItem { Name = "热歌榜", RankId = 1 } } };
        var newSongs = new RankSection { Title = "新歌", Items = { new RankItem { Name = "新歌榜", RankId = 2 } } };
        rank.RankSections.AddRange([hot, newSongs]);
        host.Shell.Discover.OpenRanksPageCommand.Execute(null);
        var page = host.Check<MobileRankView>(rank);
        var first = Assert.Single(host.Visible<MobilePlaylistCard>());
        Assert.Same(hot.Items[0], first.CommandParameter);
        var title = Assert.Single(first.GetVisualDescendants().OfType<TextBlock>(), label => label.Classes.Contains("title"));
        Assert.Equal(2, title.MaxLines);
        Assert.Equal(TextWrapping.Wrap, title.TextWrapping);
        host.Tap(page.FindControl<VelaSegmentedControl>("RankCategories")!.ContainerFromIndex(1)!);
        var card = Assert.Single(host.Visible<MobilePlaylistCard>());
        Assert.Same(newSongs.Items[0], card.CommandParameter);
        host.Tap(card);
        Assert.Same(newSongs.Items[0], rank.SelectedRank);
        Assert.True(rank.IsShowingSongs);
    }

    [AvaloniaFact]
    public void AlbumSearchOpensDetailAndBatchActions()
    {
        using var host = new Host();
        var shell = host.Shell;
        shell.OpenSearchCommand.Execute(null);
        shell.Search.SelectedSearchTypeIndex = (int)SearchType.Album;
        shell.Search.Albums.Add(new SearchAlbumItem { AlbumId = 17, Name = "山与海", SingerName = "测试歌手" });
        shell.Search.HasSearched = true;
        host.Layout();
        host.Tap(host.Visible<Button>().Single(button => button.Command == shell.Search.OpenAlbumCommand));
        var detail = Assert.IsType<OnlineCollectionDetailViewModel>(shell.Navigation.CurrentPage);
        detail.Songs.Add(Track(1));
        host.Check<MobileCollectionDetailView>(detail);
        Assert.Contains(host.Visible<Button>(), button => button.Command == detail.CollectCommand);
        host.Tap(host.Visible<Button>().Single(button => AutomationProperties.GetName(button) == "批量管理"));
        var list = host.Visible<ListBox>().Single(box => box.DataContext is SongBatchActionDialogViewModel);
        Assert.Single(list.Items);
    }

    [AvaloniaFact]
    public async Task SingerHeaderRendersFirstSongArtworkWhenTheArtistHasNoPhoto()
    {
        using var host = new Host();
        const string url = "http://img.kugou.com/400/cover.jpg";
        var token = TestContext.Current.CancellationToken;
        using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg"));
        using var buffer = new MemoryStream();
        await asset.CopyToAsync(buffer, token);
        var handler = new ArtworkTests.CoverHandler(buffer.ToArray());
        handler.Release.SetResult();
        using var http = new HttpClient(handler);
        var previous = AsyncImageLoader.ImageLoader.AsyncImageLoader;
        var cache = Directory.CreateTempSubdirectory();
        try
        {
            using var loader = new BoundedDiskCachedWebImageLoader(cache.FullName, TimeSpan.FromDays(1), http);
            AsyncImageLoader.ImageLoader.AsyncImageLoader = loader;
            using var singer = new SingerTestTransport(null, null, "http://img.kugou.com/{size}/cover.jpg").CreateSinger();
            host.Shell.Navigation.PushPage(singer);
            var view = host.Check<MobileSingerView>(singer);
            Assert.Equal(url, singer.SingerAvatar);
            var image = view.GetControl<Image>("HeroImage");
            Assert.Equal(Stretch.UniformToFill, image.Stretch);
            for (var i = 0; i < 100 && image.Source is null; i++)
            {
                await Task.Delay(10, token);
                host.Layout();
            }
            Assert.NotNull(image.Source);
            Assert.Same(image.Source, Assert.Single(view.GetVisualDescendants().OfType<AmbientCover>()).Artwork);
            var frame = Assert.IsType<Border>(image.Parent);
            Assert.Equal(new Size(112, 112), frame.Bounds.Size);
            Assert.True(frame.ClipToBounds);
            Assert.Equal(new CornerRadius(56), frame.CornerRadius);
        }
        finally
        {
            AsyncImageLoader.ImageLoader.AsyncImageLoader = previous;
            cache.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public void SingerActionsUseTheFilteredQueueAndLeaveTheSourceInOrder()
    {
        using var host = new Host();
        using var singer = new SingerTestTransport(null).CreateSinger();
        var songs = Enumerable.Range(1, 100).Select(Track).ToArray();
        songs[0].AlbumName = songs[2].AlbumName = "Ocean";
        singer.Songs.AddRange(songs);
        host.Shell.Navigation.PushPage(singer);
        var view = host.Check<MobileSingerView>(singer);
        var tracks = view.GetControl<MobileTrackList>("Tracks");
        Assert.Contains("immersive", tracks.Classes);
        Assert.Equal(100, tracks.PageSize);
        Assert.Same(singer.LoadMoreCommand, tracks.LoadMoreCommand);
        Assert.Equal(44, view.GetControl<Button>("Shuffle").Bounds.Height);
        var scroll = tracks.GetControl<ScrollViewer>("Scroller");
        scroll.Offset = new Vector(0, 350);
        host.Layout();
        Assert.True(view.GetControl<Border>("HeroCover").TranslatePoint(default, view)!.Value.Y < 0);
        host.Tap(view.GetControl<Button>("Search"));
        var query = view.GetControl<TextBox>("SongQuery");
        Assert.True(query.IsVisible);
        query.Text = " ocean ";
        host.Layout();
        Assert.Equal(0, scroll.Offset.Y);
        Assert.Equal([songs[0], songs[2]], tracks.Songs);
        Assert.Contains(host.Visible<TextBlock>(), text => text.Text == "2 首");
        Assert.Contains(host.Visible<Button>(), button => button.Command == singer.LoadMoreCommand);
        host.Tap(view.GetControl<Button>("PlayAll"));
        Assert.Equal([songs[0], songs[2]], host.Shell.Player.DisplayPlaybackQueue);
        songs[1].AlbumName = "Ocean";
        singer.Songs.Add(new SongItem { AlbumName = "Ocean", Name = "新歌", Hash = "more" });
        host.Layout();
        Assert.Equal(4, tracks.Songs!.Count);
        host.Tap(view.GetControl<Button>("Shuffle"));
        Assert.Equal(PlayMode.Shuffle, host.Shell.Player.CurrentPlayMode);
        Assert.Equal(PlayMode.Shuffle, SettingsManager.Settings.PlaybackMode);
        Assert.Equal(tracks.Songs.OrderBy(s => s.Hash), host.Shell.Player.DisplayPlaybackQueue.OrderBy(s => s.Hash));
        Assert.Equal(songs, singer.Songs.Take(songs.Length));
        host.Tap(view.GetControl<Button>("Batch"));
        var list = Assert.Single(host.Visible<ListBox>(), box => box.DataContext is SongBatchActionDialogViewModel);
        Assert.Equal(4, list.ItemCount);
    }

    [AvaloniaFact]
    public void SingerTabsAndMenuSwitchSortAndBackReturnsToThePreviousPage()
    {
        using var host = new Host();
        using var singer = new SingerTestTransport(null, "", "").CreateSinger();
        host.Shell.Navigation.PushPage(singer);
        var view = host.Check<MobileSingerView>(singer);
        var tabs = view.GetControl<VelaSegmentedControl>("SingerTabs");
        Assert.Equal("热门", tabs.SelectedItem);
        host.Tap(tabs.ContainerFromIndex(1)!);
        Assert.Equal("最新", singer.CurrentSortText);
        Assert.False(singer.IsHotSort);
        host.Tap(view.GetControl<Button>("More"));
        var menu = Assert.Single(host.Visible<VelaActionSheet>());
        Assert.Equal(["热门", "最新", "专辑", "批量管理"], menu.Items.Select(item => item.Title));
        Assert.Equal("最新", Assert.Single(menu.Items, item => item.Icon == PlayerIcons.Check).Title);
        host.Tap(Assert.Single(menu.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "热门"));
        Assert.True(singer.IsHotSort);
        Assert.Equal("热门", tabs.SelectedItem);
        host.Tap(view.GetControl<Button>("Back"));
        Assert.Same(host.Shell.Discover, host.Shell.Navigation.CurrentPage);
    }

    [AvaloniaFact]
    public void SingerTabsShareOneScrollerAndKeepLastActionsAboveTheMiniPlayer()
    {
        using var host = new Host();
        var main = Assert.IsType<MobileMainView>(host.Window.Content);
        VelaSafeArea.SetSimulatedInsets(main, new Thickness(0, 45, 0, 34));
        host.Shell.Player.CurrentPlayingSong = Track(1);
        using var singer = new SingerTestTransport(null).CreateSinger();
        singer.Songs.AddRange(Enumerable.Range(1, 100).Select(Track));
        singer.Albums.AddRange(Enumerable.Range(1, 50).Select(i =>
            new SingerAlbumItem(i, $"专辑 {i}", "测试歌手", "", "歌手", 1)));
        host.Shell.Navigation.PushPage(singer);
        var view = host.Check<MobileSingerView>(singer);
        var scroll = view.GetControl<MobileTrackList>("Tracks").GetControl<ScrollViewer>("Scroller");
        var mini = Assert.IsAssignableFrom<Control>(main.GetControl<VelaExpandableSheet>("PlayerSheet").CollapsedContent);
        CheckLastButton(singer.LoadMoreCommand);
        scroll.ScrollToHome();
        host.Layout();
        host.Tap(view.GetControl<VelaSegmentedControl>("SingerTabs").ContainerFromIndex(2)!);
        CheckLastButton(singer.LoadMoreAlbumsCommand);

        void CheckLastButton(System.Windows.Input.ICommand command)
        {
            scroll.ScrollToEnd();
            host.Layout();
            var button = Assert.Single(host.Visible<Button>(), button => button.Command == command);
            var bottom = button.TranslatePoint(new Point(0, button.Bounds.Height), main)!.Value.Y;
            Assert.InRange(bottom, 1, mini.TranslatePoint(default, main)!.Value.Y - 8);
        }
    }

    [AvaloniaFact]
    public void SingerAlbumsOpenAndReturnToTheBrowser()
    {
        using var host = new Host();
        using var singer = host.Root.Singers.Create("1", "测试歌手");
        singer.Albums.Add(new SingerAlbumItem(17, "山与海", "测试歌手", "", "首张专辑", 1));
        singer.Albums.Add(new SingerAlbumItem(18, "回声", "测试歌手", "", "第二张专辑", 1));
        host.Shell.Navigation.PushPage(singer);
        var view = host.Check<MobileSingerView>(singer);
        var tabs = view.FindControl<VelaSegmentedControl>("SingerTabs")!;
        host.Tap(tabs.ContainerFromIndex(2)!);
        Assert.True(singer.IsAlbumBrowserVisible);
        Assert.False(view.GetControl<Button>("PlayAll").IsEffectivelyVisible);
        Assert.Empty(host.Visible<MobileSongRow>());
        var cards = host.Visible<MobilePlaylistCard>().ToArray();
        Assert.Equal(2, cards.Length);
        Assert.Equal(cards[0].Bounds.Width, cards[1].Bounds.Width, 1);
        host.Tap(view.GetControl<Button>("Search"));
        var query = view.GetControl<TextBox>("SongQuery");
        query.Text = "未收录";
        host.Layout();
        Assert.True(view.GetControl<VelaEmptyState>("EmptyAlbums").IsEffectivelyVisible);
        query.Text = "山与海";
        host.Layout();
        host.Tap(Assert.Single(host.Visible<MobilePlaylistCard>()));
        Assert.True(singer.IsAlbumDetailVisible);
        var detail = host.Check<MobileCollectionDetailView>(singer);
        var model = Assert.IsType<MobilePlaylistDetail>(detail.GetControl<Grid>("Detail").DataContext);
        Assert.Equal("山与海", model.Title);
        Assert.Equal("首张专辑", model.Subtitle);
        Assert.Same(singer.CollectAlbumCommand, model.Collect);
        Assert.Equal("收藏专辑", model.CollectLabel);
        var tracks = detail.GetControl<MobileTrackList>("Tracks");
        Assert.Same(singer.AlbumSongs, tracks.Songs);
        Assert.Same(singer.LoadMoreAlbumSongsCommand, tracks.LoadMoreCommand);
        Assert.Equal(50, tracks.PageSize);
        singer.IsLoadingAlbumSongs = true;
        singer.AlbumDetailTitle = "更新后的标题";
        singer.AlbumDetailSubTitle = "更新后的介绍";
        singer.AlbumDetailCover = "avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg";
        host.Layout();
        Assert.Contains(host.Visible<TextBlock>(), text => text.Text == singer.AlbumDetailTitle);
        Assert.Contains(host.Visible<TextBlock>(), text => text.Text == singer.AlbumDetailSubTitle);
        Assert.Equal(singer.AlbumDetailCover, model.Artwork);
        Assert.True(tracks.IsLoading);
        singer.IsLoadingMoreAlbumSongs = true;
        singer.IsLoadingAlbumSongs = false;
        Assert.True(tracks.IsLoading);
        singer.IsLoadingMoreAlbumSongs = false;
        Assert.False(tracks.IsLoading);
        host.Tap(detail.GetControl<Button>("Back"));
        Assert.True(singer.IsAlbumBrowserVisible);
        Assert.Same(view, host.Check<MobileSingerView>(singer));
        Assert.Equal("专辑", tabs.SelectedItem);
        Assert.Equal("山与海", Assert.Single(host.Visible<MobilePlaylistCard>()).Title);
        host.Tap(view.GetControl<Button>("Search"));
        Assert.Equal(2, host.Visible<MobilePlaylistCard>().Count());
    }

    [AvaloniaFact]
    public void SearchInputTabsAndClearUseTheRealModel()
    {
        using var host = new Host();
        var home = Assert.Single(host.Visible<MobileDiscoverView>());
        Assert.Null(home.FindControl<Button>("SmartSearch"));
        Assert.Empty(home.GetVisualDescendants().OfType<TextBox>());
        Assert.DoesNotContain(home.GetVisualDescendants().OfType<Button>(), b => b.Command == host.Shell.OpenSearchCommand);
        var entry = Assert.IsType<Button>(Assert.Single(host.Visible<VelaBottomTabBar>()).TrailingOrbContent);
        Assert.True(entry.IsEffectivelyVisible);
        var position = entry.TranslatePoint(default, host.Window)!.Value;
        Assert.True(position.X > host.Window.Width / 2 && position.Y > host.Window.Height / 2);
        Assert.Same(host.Shell.OpenSearchCommand, entry.Command);
        host.Tap(entry);
        var search = host.Shell.Search;
        var view = host.Check<MobileSearchView>(search);
        var input = view.FindControl<TextBox>("Keyword")!;
        host.Tap(input);
        host.Window.KeyTextInput("山与海");
        host.Layout();
        Assert.Equal("山与海", search.SearchKeyword);
        var submit = host.Visible<Button>().Single(button => button.Command == search.SearchCommand);
        Assert.True(submit.IsEffectivelyEnabled);
        host.Tap(view.FindControl<Button>("ClearSearch")!);
        Assert.Empty(search.SearchKeyword);
        Assert.False(submit.IsEffectivelyEnabled);
        var tabs = view.FindControl<VelaSegmentedControl>("SearchTabs")!;
        foreach (var type in new[] { SearchType.Playlist, SearchType.Album, SearchType.Singer, SearchType.Song })
        {
            host.Tap(tabs.ContainerFromIndex((int)type)!);
            Assert.Equal(type, search.CurrentSearchType);
        }
    }

    [AvaloniaFact]
    public async Task TappingAFilteredCollectionSongReplacesTheQueueWithMatchingTracks()
    {
        using var host = new Host();
        using var probe = new PlaybackProbe();
        var shell = host.Shell;
        var songs = new[] { Track(1), probe.Song, Track(3) };
        var card = new DiscoverTopCard { Title = "精选" };
        card.Songs.AddRange([songs[0], new SongItem { Name = "其他", Hash = "hidden" }, songs[1], songs[2]]);
        shell.Discover.OpenTopCardCommand.Execute(card);
        var detail = host.Check<MobileCollectionDetailView>(shell.Discover);
        host.Tap(detail.GetControl<Button>("Search"));
        detail.GetControl<TextBox>("SongQuery").Text = "测试歌手";
        host.Layout();
        Assert.Equal(songs, detail.GetControl<MobileTrackList>("Tracks").Songs);
        await TapSecondSongAsync(host, probe, songs);
    }

    [AvaloniaTheory]
    [InlineData("search")]
    [InlineData("singer")]
    [InlineData("daily")]
    [InlineData("cloud")]
    public async Task TappingSecondSongReplacesPreviousQueueWithTheFullList(string page)
    {
        using var host = new Host();
        using var probe = new PlaybackProbe();
        var shell = host.Shell;
        var songs = new[] { Track(1), probe.Song, Track(3) };
        switch (page)
        {
            case "singer":
                var singer = new SingerTestTransport(null).CreateSinger();
                singer.Songs.AddRange(songs);
                shell.Navigation.NavigateTransient(singer);
                break;
            case "search":
                shell.Search.Songs.AddRange(songs);
                shell.OpenSearchCommand.Execute(null);
                break;
            case "daily":
                shell.DailyRecommend.Songs.AddRange(songs);
                shell.OpenDailyRecommendCommand.Execute(null);
                break;
            case "cloud":
                shell.Profile.IsLoggedIn = true;
                shell.Profile.OpenCloudCommand.Execute(null);
                host.Layout();
                shell.Profile.Cloud.Songs.AddRange(songs);
                break;
        }
        host.Layout();
        await TapSecondSongAsync(host, probe, songs);
    }

    [AvaloniaFact]
    public async Task ShuffleStartsWithTheTappedSongAndLeavesSearchResultsInOrder()
    {
        using var host = new Host();
        using var probe = new PlaybackProbe();
        var shell = host.Shell;
        shell.Player.ApplyPlayMode(PlayMode.Shuffle, saveSettings: false);
        var first = Track(1);
        shell.Search.Songs.AddRange([first, probe.Song]);
        shell.OpenSearchCommand.Execute(null);
        host.Layout();
        await TapSecondSongAsync(host, probe, [probe.Song, first]);
        Assert.Equal([first, probe.Song], shell.Search.Songs);
    }

    private static Task TapSecondSongAsync(Host host, PlaybackProbe probe, SongItem[] expectedQueue)
    {
        var player = host.Shell.Player;
        player.PlaybackQueue.Add(Track(99));
        var row = host.Visible<MobileSongRow>().ElementAt(1);
        Assert.Same(probe.Song, row.DataContext);
        var play = Assert.Single(row.GetVisualDescendants().OfType<Button>(),
            b => AutomationProperties.GetName(b) == probe.Song.DisplayTitle);
        return probe.AssertSelectionAsync(player, expectedQueue, play, host.Tap);
    }

    [AvaloniaFact]
    public void SongRowQueuesNextAndOpensTheActionSheetForThatSong()
    {
        using var host = new Host();
        var song = Track(1);
        var shell = host.Shell;
        shell.Search.Songs.Add(song);
        shell.OpenSearchCommand.Execute(null);
        host.Layout();
        var row = Assert.Single(host.Visible<MobileSongRow>());
        Assert.True(row.Bounds.Height >= 56);
        Assert.Contains(row.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == song.DisplayTitle);
        var swipe = Assert.Single(host.Visible<VelaSwipeActionItem>());
        var start = swipe.TranslatePoint(new Point(110, 32), host.Window)!.Value;
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(start + new Point(46, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseMove(start + new Point(130, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(start + new Point(130, 0), MouseButton.Left);
        host.Layout();
        var next = swipe.GetVisualDescendants().OfType<Button>().Single(button => button.Content as string == "下一首播放");
        host.Tap(next);
        Assert.Same(song, Assert.Single(shell.Player.DisplayPlaybackQueue));
        var actions = host.Visible<Button>().Single(button => button.Command == shell.ShowSongActionsCommand);
        Assert.Same(song, actions.CommandParameter);
        Assert.Equal(new Size(44, 44), actions.Bounds.Size);
        host.Tap(actions);
        var sheet = Assert.Single(host.Visible<VelaActionSheet>());
        Assert.Contains(sheet.Items, item => item.Title == "加入我喜欢");
    }

    [AvaloniaFact]
    public void PhoneLoginMovesFocusOnReturnAndRespectsSendingCountdownAndLoginStates()
    {
        using var host = new Host();
        host.Shell.Profile.OpenLoginCommand.Execute(null);
        var login = host.Shell.Profile.Login;
        var view = host.Check<MobileLoginView>(login);
        Assert.Equal(1, view.GetControl<VelaSegmentedControl>("LoginModes").SelectedIndex);
        var phone = view.GetControl<TextBox>("Phone");
        var code = view.GetControl<TextBox>("Code");
        Assert.Equal("手机号", AutomationProperties.GetName(phone));
        Assert.Equal("短信验证码", AutomationProperties.GetName(code));
        host.Tap(phone);
        host.Window.KeyTextInput("138000000009");
        Assert.Equal("13800000000", login.Mobile);
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        host.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.True(code.IsFocused);
        host.Window.KeyTextInput("123456");
        Assert.Equal("123456", login.Code);

        var send = Assert.Single(host.Visible<Button>(), button => button.Command == login.SendCodeCommand);
        Assert.Equal("获取验证码", send.Content);
        login.IsSendingCode = true;
        host.Layout();
        Assert.False(send.IsEffectivelyEnabled);
        login.Countdown = 28;
        login.IsSendingCode = false;
        host.Layout();
        Assert.Equal("28s", send.Content);
        Assert.False(send.IsEffectivelyEnabled);
        login.Countdown = 0;
        login.IsLoggingIn = true;
        host.Layout();
        Assert.True(send.IsEffectivelyEnabled);
        Assert.Equal("获取验证码", send.Content);
        var submit = Assert.Single(host.Visible<Button>(), button => button.Command == login.LoginCommand);
        Assert.False(submit.IsEffectivelyEnabled);
        Assert.Contains("loading", submit.Classes);
        login.IsLoggingIn = false;
        host.Layout();
        Assert.True(submit.IsEffectivelyEnabled);
        Assert.DoesNotContain("loading", submit.Classes);
    }

    [AvaloniaFact]
    public void LoginOffersAccountCardsWithAvatarsAndFallbackIdsUntilAnAccountIsChosen()
    {
        using var host = new Host();
        var login = host.Shell.Profile.Login;
        host.Shell.Profile.OpenLoginCommand.Execute(null);
        login.Mobile = "13800000000";
        login.Code = "123456";
        login.LoginAccountChoices.Add(new(17, "蓝调", null, "blue"));
        login.LoginAccountChoices.Add(new(23, "爵士", null, null));
        login.HasLoginAccountChoices = true;
        login.StatusMessage = "请选择需要登录的账号";
        host.Check<MobileLoginView>(login);
        Assert.DoesNotContain(host.Visible<Button>(), b => b.Command == login.LoginCommand);
        Assert.Contains(host.Visible<TextBlock>(), t => t.Text == login.StatusMessage);
        var cards = host.Visible<Button>().Where(b => b.Command == login.SelectLoginAccountCommand).ToArray();
        Assert.Equal(login.LoginAccountChoices, cards.Select(b => b.CommandParameter));
        Assert.Equal(new[] { "蓝调", "爵士" }, host.Visible<VelaAvatar>().Select(a => a.DisplayName));
        Assert.Contains(host.Visible<TextBlock>(), t => t.Text == "blue");
        Assert.Contains(host.Visible<TextBlock>(), t => t.Text == "酷狗 ID 23");
        host.Tap(cards[1]);
        Assert.False(login.HasLoginAccountChoices);
        Assert.Contains(host.Visible<Button>(), b => b.Command == login.LoginCommand);
    }

    [AvaloniaFact]
    public void QrLoginSwitchesModesRefreshesOnExpiredOverlayAndStopsPollingOnBack()
    {
        using var host = new Host();
        var shell = host.Shell;
        shell.SelectedTabIndex = 3;
        shell.Profile.OpenLoginCommand.Execute(null);
        var login = shell.Profile.Login;
        var view = host.Check<MobileLoginView>(login);
        var tabs = view.GetControl<VelaSegmentedControl>("LoginModes");
        var overlay = view.GetControl<Button>("ExpiredQr");
        host.Tap(tabs.ContainerFromIndex(0)!);
        Assert.True(login.IsQrLoginSelected);
        Assert.False(view.GetControl<TextBox>("Phone").IsEffectivelyVisible);
        login.IsQrExpired = false;
        login.QrCodeImageUrl = null;
        host.Layout();
        Assert.Single(host.Visible<VelaSkeleton>());
        Assert.False(overlay.IsEffectivelyVisible);
        login.QrCodeImageUrl = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        login.IsQrExpired = true;
        host.Check<MobileLoginView>(login);
        Assert.Empty(host.Visible<VelaSkeleton>());
        Assert.NotNull(Assert.Single(host.Visible<Image>(), i => AutomationProperties.GetName(i) == "登录二维码").Source);
        Assert.True(overlay.IsEffectivelyVisible);
        Assert.Same(login.RefreshQrCodeCommand, overlay.Command);
        Assert.Contains(host.Visible<Button>(), b => b != overlay && b.Command == login.RefreshQrCodeCommand);
        host.Tap(overlay);
        Assert.Null(login.QrCodeImageUrl);
        host.Tap(tabs.ContainerFromIndex(1)!);
        Assert.False(login.IsQrLoginSelected);
        Assert.True(view.GetControl<TextBox>("Phone").IsEffectivelyVisible);
        host.Tap(tabs.ContainerFromIndex(0)!);
        login.IsQrExpired = false;
        host.Tap(view.GetControl<Button>("Back"));
        Assert.Same(shell.Profile, shell.Navigation.CurrentPage);
        Assert.False(shell.Navigation.CanGoBack);
        Assert.True(login.IsQrExpired);
        Assert.Equal("请刷新二维码后重新扫码", login.QrStatusMessage);
    }

    [AvaloniaFact]
    public void TagCardsUseTwoColumnsAndPageWithinTheCurrentTag()
    {
        using var host = new Host();
        var tags = host.Root.Tags.Create();
        tags.Playlists.AddRange(Enumerable.Range(1, 14).Select(index =>
            new DiscoverPlaylist { Name = $"歌单 {index}", GlobalId = index.ToString(), PlayCount = 27000 }));
        tags.Playlists[0].Name = "足够长的主题歌单名称在双列网格中可以显示两行";
        host.Shell.Navigation.PushPage(tags);
        var view = host.Check<MobileDiscoverTagView>(tags);
        var cards = host.Visible<MobilePlaylistCard>().ToList();
        Assert.Equal(10, cards.Count);
        Assert.Same(tags.OpenPlaylistCommand, cards[0].Command);
        var origins = cards.Select(card => card.TranslatePoint(default, view)!.Value).ToArray();
        Assert.Equal(origins[0].Y, origins[1].Y);
        Assert.True(origins[1].X >= origins[0].X + cards[0].Bounds.Width);
        Assert.True(origins[2].Y >= origins[0].Y + cards[0].Bounds.Height);
        Assert.InRange(cards[0].Bounds.Width, 150, 186);
        var artwork = cards[0].FindControl<Border>("ArtworkFrame")!;
        Assert.Equal(cards[0].Bounds.Width, artwork.Bounds.Width);
        Assert.Equal(artwork.Bounds.Width, artwork.Bounds.Height);
        var labels = cards[0].GetVisualDescendants().OfType<TextBlock>().ToList();
        var title = Assert.Single(labels, label => label.Text == tags.Playlists[0].Name);
        var caption = Assert.Single(labels, label => label.Text == cards[0].Subtitle);
        Assert.Equal(2, title.MaxLines);
        Assert.True(title.Bounds.Height > caption.Bounds.Height);
        Assert.True(caption.TranslatePoint(new Point(0, caption.Bounds.Height), cards[0])!.Value.Y <= cards[0].Bounds.Height);
        var more = view.FindControl<Button>("More")!;
        view.FindControl<ScrollViewer>("Browse")!.ScrollToEnd();
        host.Layout();
        host.Tap(more);
        Assert.Equal(14, host.Visible<MobilePlaylistCard>().Count());
        Assert.False(more.IsVisible);
        tags.Playlists.Clear();
        host.Layout();
        Assert.Empty(host.Visible<MobilePlaylistCard>());
    }

    [AvaloniaFact]
    public void RankedSongsAreVirtualizedAndNumbered()
    {
        using var host = new Host();
        var rank = host.Shell.Rank;
        rank.SelectedRank = new RankItem { Name = "热歌榜" };
        rank.IsShowingSongs = true;
        rank.SelectedRankSongs.AddRange(Enumerable.Range(1, 500).Select(Track));
        host.Shell.Navigation.PushPage(rank);
        host.Check<MobileCollectionDetailView>(rank);
        var rows = host.Visible<MobileSongRow>().ToList();
        Assert.InRange(rows.Count, 3, 45);
        for (var i = 0; i < 3; i++)
        {
            var number = rows[i].FindControl<TextBlock>("Rank")!;
            Assert.True(number.IsVisible);
            Assert.Equal((i + 1).ToString(), number.Text);
            Assert.Contains("playing", number.Classes);
        }
        var scroller = rows[0].FindAncestorOfType<ScrollViewer>()!;
        scroller.ScrollToEnd();
        host.Layout();
        var last = host.Visible<MobileSongRow>().Single(row => ReferenceEquals(row.DataContext, rank.SelectedRankSongs[^1]));
        Assert.Equal("500", last.FindControl<TextBlock>("Rank")!.Text);
    }

    [AvaloniaFact]
    public void RankFilterKeepsPaginationAttachedToTheCompleteSource()
    {
        using var host = new Host();
        var rank = host.Shell.Rank;
        host.Shell.Navigation.PushPage(rank);
        rank.SelectedRank = new RankItem { Name = "热榜" };
        rank.IsShowingSongs = true;
        rank.SelectedRankSongs.AddRange(Enumerable.Range(1, 100).Select(Track));
        var detail = host.Check<MobileCollectionDetailView>(rank);
        var tracks = detail.GetControl<MobileTrackList>("Tracks");
        var more = Assert.Single(host.Visible<Button>(), button => button.Command == rank.LoadMoreCommand);
        host.Tap(detail.GetControl<Button>("Search"));
        detail.GetControl<TextBox>("SongQuery").Text = "第 1 首";
        host.Layout();
        Assert.Single(tracks.Songs!);
        Assert.True(more.IsEffectivelyVisible);
        rank.SelectedRankSongs.Add(Track(1));
        host.Layout();
        Assert.Equal(2, tracks.Songs!.Count);
        Assert.False(more.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void LibraryKeepsLikedSeparateFromCreatedCollectedAndAlbums()
    {
        using var host = new Host();
        var shell = host.Shell;
        var created = new PlaylistItem { Name = "自建", Type = PlaylistType.Online };
        var collected = new PlaylistItem { Name = "收藏", Type = PlaylistType.Online, UserPlaylistType = 1 };
        var album = new PlaylistItem { Name = "叶惠美", Type = PlaylistType.Album, Count = 11 };
        var liked = new PlaylistItem { Name = "我喜欢", IsLikePlaylist = true };
        shell.Library.Items.AddRange([created, collected, album, liked]);
        shell.SelectedTabIndex = 2;
        var view = host.Check<MobileLibraryView>(shell.Library);
        Assert.Same(liked, view.FindControl<Button>("Liked")!.CommandParameter);
        var list = view.FindControl<ItemsControl>("Playlists")!;
        Assert.Same(created, Assert.Single(list.Items));
        var tabs = view.FindControl<VelaSegmentedControl>("LibraryTabs")!;
        host.Tap(tabs.ContainerFromIndex(1)!);
        Assert.Same(collected, Assert.Single(list.Items));
        host.Tap(tabs.ContainerFromIndex(2)!);
        Assert.Same(album, Assert.Single(list.Items));
        shell.Library.Items.Remove(album);
        Assert.Empty(list.Items);
        host.Tap(tabs.ContainerFromIndex(1)!);
        shell.Library.Items.Remove(collected);
        Assert.Empty(list.Items);
    }

    [AvaloniaFact]
    public async Task LibraryUsesCoverGridCompactRowsAndLiveSourceBentoCards()
    {
        using var host = new Host();
        var shell = host.Shell;
        var liked = new PlaylistItem { Name = "喜欢", IsLikePlaylist = true, Count = 12 };
        shell.Library.Items.AddRange([liked, new PlaylistItem { Name = "自建", Type = PlaylistType.Online, Count = 3 }]);
        shell.SelectedTabIndex = 2;
        var page = host.Check<MobileLibraryView>(shell.Library);
        if (shell.Profile.LocalMusic.LoadLocalLibraryCommand.ExecutionTask is { } loadLocal)
            await loadLocal;
        shell.Profile.LocalMusic.TotalTrackCount = 126;
        shell.Profile.LocalMusic.FolderPlaylistCount = 3;
        shell.Profile.LocalMusic.JellyfinPlaylistCount = 1;
        host.Layout();
        Button Named(string name) => Assert.Single(host.Visible<Button>(), b => AutomationProperties.GetName(b) == name);
        Assert.Same(shell.Library.ImportExternalPlaylistCommand, Named("导入歌单").Command);
        shell.Library.IsImportingExternalPlaylist = true;
        Assert.False(Named("导入歌单").IsEffectivelyEnabled);
        Assert.Same(shell.Library.ShowCreatePlaylistDialogCommand, Named("新建歌单").Command);
        var localCard = Named("本地媒体");
        var cloudCard = Named("音乐云盘");
        Assert.Same(shell.Profile.OpenLocalMusicCommand, localCard.Command);
        Assert.Same(shell.Profile.OpenCloudCommand, cloudCard.Command);
        Assert.True(localCard.Bounds.Height >= 80);
        Assert.Equal(localCard.Bounds.Height, cloudCard.Bounds.Height, 1);
        Assert.Equal("本地 3 · Jellyfin 1", page.GetControl<TextBlock>("LocalBreakdown").Text);
        shell.Profile.LocalMusic.FolderPlaylistCount = 0;
        shell.Profile.LocalMusic.JellyfinPlaylistCount = 2;
        Assert.Equal("Jellyfin 2 个歌单", page.GetControl<TextBlock>("LocalBreakdown").Text);
        Assert.Equal(44, Named("播放我喜欢的音乐").Bounds.Width);
        liked.Count = 19;
        Assert.Equal("19 首歌曲", page.GetControl<TextBlock>("LikedCount").Text);
        var cards = page.GetControl<ItemsControl>("Playlists");
        Assert.Equal(2, Assert.IsType<KaMusic.Mobile.Controls.Core.VirtualizingTwoColumnPanel>(cards.ItemsPanelRoot).Columns);
        Assert.Contains(host.Visible<TextBlock>(), t => t.Text == "3 首");
        host.Tap(Named("切换视图"));
        Assert.IsType<VirtualizingStackPanel>(cards.ItemsPanelRoot);
        Assert.Equal("3 首歌曲", Assert.Single(host.Visible<MobileMediaInfo>()).Subtitle);
        host.Tap(Named("切换视图"));
        Assert.Equal(2, Assert.IsType<KaMusic.Mobile.Controls.Core.VirtualizingTwoColumnPanel>(cards.ItemsPanelRoot).Columns);
        shell.Library.Items.Clear();
        host.Layout();
        Assert.Same(shell.Profile.OpenLoginCommand, Assert.Single(host.Visible<Button>(), b => b.Content is "登录同步歌单").Command);
        shell.Profile.IsLoggedIn = true;
        host.Layout();
        Assert.Same(shell.Library.ShowCreatePlaylistDialogCommand, Assert.Single(host.Visible<Button>(), b => b.Content is "新建歌单").Command);
        host.Tap(page.GetControl<VelaSegmentedControl>("LibraryTabs").ContainerFromIndex(2)!);
        host.Tap(Assert.Single(host.Visible<Button>(), b => b.Content is "去发现好歌"));
        Assert.Equal(0, shell.SelectedTabIndex);
    }

    [AvaloniaFact]
    public void LibraryTwoColumnGridVirtualizesLargePlaylistCollections()
    {
        using var host = new Host();
        var shell = host.Shell;
        shell.Library.Items.AddRange(Enumerable.Range(1, 80).Select(i =>
            new PlaylistItem { Name = $"歌单 {i}", Type = PlaylistType.Online, Count = i }));
        shell.SelectedTabIndex = 2;
        var page = host.Check<MobileLibraryView>(shell.Library);
        var cards = page.GetControl<ItemsControl>("Playlists");
        Assert.IsType<KaMusic.Mobile.Controls.Core.VirtualizingTwoColumnPanel>(cards.ItemsPanelRoot);
        Assert.Equal(80, cards.ItemCount);
        var realized = cards.GetRealizedContainers().Count();
        Assert.InRange(realized, 4, 24);
    }

    [AvaloniaFact]
    public async Task ImmersiveActionsFilterTheLiveSourceAndShuffleWithoutReorderingIt()
    {
        using var host = new Host();
        var card = new DiscoverTopCard { Title = "精选" };
        var songs = Enumerable.Range(1, 12).Select(Track).ToArray();
        songs[0].Singer = "Echo";
        songs[1].AlbumName = "Ocean";
        card.Songs.AddRange(songs);
        host.Shell.Discover.OpenTopCardCommand.Execute(card);
        var detail = host.Check<MobileCollectionDetailView>(host.Shell.Discover);
        var query = detail.GetControl<TextBox>("SongQuery");
        var tracks = detail.GetControl<MobileTrackList>("Tracks");
        Assert.Equal(new Size(112, 112), detail.GetControl<Border>("HeroCover").Bounds.Size);
        var pills = host.Visible<Button>().Where(b => b.Classes.Contains("pill")).ToArray();
        Assert.Equal(2, pills.Length);
        Assert.All(pills, pill => Assert.Equal(44, pill.Bounds.Height));
        Assert.InRange(Math.Abs(pills[0].Bounds.Width - pills[1].Bounds.Width), 0, 1);
        Assert.Equal(393, detail.GetControl<MobileTrackList>("Tracks").GetControl<ScrollViewer>("Scroller").Viewport.Width);
        var row = host.Visible<MobileSongRow>().First();
        var cover = Assert.Single(row.GetVisualDescendants().OfType<Image>());
        // Image arranges to zero until the asynchronous cover decode completes.
        for (var i = 0; i < 100 && cover.Source is null; i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        host.Layout();
        Assert.NotNull(cover.Source);
        Assert.Equal(new Size(46, 46), cover.Bounds.Size);
        host.Tap(detail.GetControl<Button>("Search"));
        Assert.True(query.IsVisible);
        foreach (var (text, index) in new[] { ("echo", 0), ("Ocean", 1), ("第 3 首", 2) })
        {
            query.Text = text;
            host.Layout();
            Assert.Same(songs[index], Assert.Single(tracks.Songs!));
        }
        host.Tap(detail.GetControl<Button>("Search"));
        Assert.False(query.IsVisible);
        Assert.Equal(songs, tracks.Songs);
        host.Tap(detail.GetControl<Button>("Shuffle"));
        var queue = host.Shell.Player.DisplayPlaybackQueue;
        Assert.Equal(PlayMode.Shuffle, host.Shell.Player.CurrentPlayMode);
        Assert.Equal(PlayMode.Shuffle, SettingsManager.Settings.PlaybackMode);
        Assert.Equal(songs.OrderBy(song => song.Hash), queue.OrderBy(song => song.Hash));
        Assert.Equal(songs, host.Shell.Discover.SelectedDetailSongs);
        host.Shell.Player.ApplyPlayMode(PlayMode.Normal, saveSettings: false);
        Assert.Equal(songs.Select(song => song.Hash), host.Shell.Player.DisplayPlaybackQueue.Select(song => song.Hash));
        host.Tap(detail.GetControl<Button>("More"));
        Assert.Contains(Assert.Single(host.Visible<VelaActionSheet>()).Items, item => item.Title == "批量管理");
    }

    [AvaloniaFact]
    public void ShuffleModePlayAllAvoidsFirstTrackLockAndShuffleButtonExitsRepeatOne()
    {
        using var host = new Host();
        var card = new DiscoverTopCard { Title = "随机验证" };
        var songs = Enumerable.Range(1, 6).Select(Track).ToArray();
        card.Songs.AddRange(songs);
        host.Shell.Discover.OpenTopCardCommand.Execute(card);
        var detail = host.Check<MobileCollectionDetailView>(host.Shell.Discover);
        var player = host.Shell.Player;

        // 顺序模式下「播放全部」固定从第 1 首开始
        player.ApplyPlayMode(PlayMode.Normal, saveSettings: false);
        host.Tap(detail.GetControl<Button>("PlayAll"));
        Assert.Equal(songs.Select(s => s.Hash), player.DisplayPlaybackQueue.Select(s => s.Hash));

        // 切到随机模式后，当前曲为 songs[0]，再点「播放全部」应避开 songs[0] 且保持原序可还原
        player.ApplyPlayMode(PlayMode.Shuffle, saveSettings: false);
        host.Tap(detail.GetControl<Button>("PlayAll"));
        var pickedAfterPlayAll = player.DisplayPlaybackQueue[0];
        Assert.NotEqual(songs[0].Hash, pickedAfterPlayAll.Hash);
        Assert.Equal(songs.OrderBy(s => s.Hash), player.DisplayPlaybackQueue.OrderBy(s => s.Hash));

        // 处于单曲循环时点击「随机播放」按钮：应退出单曲循环并切到随机模式且持久化，避开当前曲并保留歌单原序
        player.ApplyPlayMode(PlayMode.RepeatOne, saveSettings: false);
        Assert.Equal(PlayMode.RepeatOne, player.CurrentPlayMode);
        host.Tap(detail.GetControl<Button>("Shuffle"));
        Assert.Equal(PlayMode.Shuffle, player.CurrentPlayMode);
        Assert.Equal(PlayMode.Shuffle, SettingsManager.Settings.PlaybackMode);
        Assert.NotEqual(pickedAfterPlayAll.Hash, player.DisplayPlaybackQueue[0].Hash);

        player.ApplyPlayMode(PlayMode.Normal, saveSettings: false);
        Assert.Equal(songs.Select(s => s.Hash), player.DisplayPlaybackQueue.Select(s => s.Hash));
    }

    [AvaloniaFact]
    public void DiscoverB2ShowsRecordSleeveShowcaseOnePlusTwoRanksAndImmersiveDailyDetail()
    {
        using var host = new Host();
        var shell = host.Shell;
        var daily = shell.DailyRecommend;
        var discover = shell.Discover;
        daily.Songs.AddRange(Enumerable.Range(1, 6).Select(Track));
        discover.Playlists.AddRange(Enumerable.Range(1, 5).Select(i =>
            new DiscoverPlaylist { Name = $"唱片歌单 {i}", PlayCount = i * 120_000, GlobalId = $"g{i}" }));
        discover.RankCards.AddRange(Enumerable.Range(1, 4).Select(i =>
        {
            var card = new DiscoverRankCard { Name = $"榜单 {i}", RankId = i };
            card.TopSongs.AddRange([
                new DiscoverRankSongPreview { Index = 1, Name = $"冠军曲 {i}" },
                new DiscoverRankSongPreview { Index = 2, Name = $"亚军曲 {i}" },
                new DiscoverRankSongPreview { Index = 3, Name = $"季军曲 {i}" }
            ]);
            return card;
        }));
        discover.TopCards.Add(new DiscoverTopCard { Title = "小众宝藏", TagLabel = "小众宝藏", Songs = { Track(7) } });

        var home = host.Check<MobileDiscoverView>(discover);
        Assert.True(home.GetControl<Border>("DailyLeftCoverFrame").IsEffectivelyVisible);
        Assert.True(home.GetControl<Border>("DailyRightCoverFrame").IsEffectivelyVisible);
        Assert.Same(discover.Playlists[0], home.GetControl<Grid>("FeaturedPlaylistHost").DataContext);
        Assert.Equal(2, home.GetControl<ItemsControl>("SecondaryPlaylists").ItemCount);
        Assert.Equal(2, home.GetControl<ItemsControl>("MorePlaylists").ItemCount);
        Assert.Same(discover.RankCards[0], home.GetControl<Button>("PrimaryRankCard").DataContext);
        Assert.Equal(2, home.GetControl<ItemsControl>("SecondaryRanks").ItemCount);
        Assert.True(home.GetControl<ScrollViewer>("MoreRanksShelf").IsEffectivelyVisible);
        Assert.DoesNotContain(home.GetControl<Grid>("FeaturedPlaylistHost").GetVisualDescendants().OfType<TextBlock>(),
            t => t.IsEffectivelyVisible && t.Text == "Hi-Res");
        discover.SelectedPlaylistChannelIndex = 1;
        host.Layout();
        if (discover.Playlists.Count == 0)
            discover.Playlists.Add(new DiscoverPlaylist { Name = "Hi-Res 典藏", PlayCount = 960_000, GlobalId = "hr1" });
        host.Layout();
        Assert.Contains(home.GetControl<Grid>("FeaturedPlaylistHost").GetVisualDescendants().OfType<TextBlock>(),
            t => t.IsEffectivelyVisible && t.Text == "Hi-Res");

        foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            host.Window.RequestedThemeVariant = theme;
            host.Layout();
            Assert.NotNull(host.Window.CaptureRenderedFrame());
        }

        host.Tap(home.GetControl<Button>("DailyHero"));
        var detail = host.Check<MobileDailyRecommendView>(daily);
        Assert.True(shell.Navigation.IsImmersive);
        Assert.False(string.IsNullOrWhiteSpace(detail.GetControl<TextBlock>("DayWatermark").Text));
        Assert.True(detail.GetControl<Border>("LeftCoverFrame").IsEffectivelyVisible);
        Assert.True(detail.GetControl<Border>("RightCoverFrame").IsEffectivelyVisible);
        Assert.True(detail.GetControl<Button>("PlayAll").IsEffectivelyEnabled);
        Assert.True(detail.GetControl<Button>("Shuffle").IsEffectivelyEnabled);
        host.Tap(detail.GetControl<Button>("More"));
        Assert.Contains(Assert.Single(host.Visible<VelaActionSheet>()).Items, item => item.Title == "随机播放全部");
        shell.ActionSheets.Close();
        host.Layout();
        foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            host.Window.RequestedThemeVariant = theme;
            host.Layout();
            Assert.NotNull(host.Window.CaptureRenderedFrame());
        }
        host.Tap(detail.GetControl<Button>("Back"));
        Assert.Same(discover, shell.Navigation.CurrentPage);
    }

    [AvaloniaFact]
    public async Task HomeCardSwitchesToNeteaseHeartbeatWhenBoundAndKeepsRoamingIsolated()
    {
        using var host = new Host();
        var home = host.Check<MobileDiscoverView>(host.Shell.Discover);
        var daily = host.Shell.DailyRecommend;
        var player = host.Shell.Player;
        var localRec = DailyLocalRec(daily);
        var messenger = DailyMessenger(daily);
        var session = DailySession(daily);
        var fmService = PlayerFmService(player);

        try
        {
            // Start cleanly unbound with signed-in KuGou session
            localRec.UnbindPlatform(LocalRecPlatforms.Netease);
            session.Session.Token = "test-kugou-token";
            session.Session.UserId = "123456";
            messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
            host.Layout();

            // 1. Unbound: Home card stays "私人漫游", tapping FmHero navigates to Tab 1 ("漫游")
            Assert.False(daily.IsHomeHeartbeatMode);
            Assert.Equal("私人漫游", home.GetControl<TextBlock>("FmHeroTitle").Text);
            Assert.Same(daily.PlayHomeFmCommand, home.GetControl<Button>("FmPlay").Command);
            host.Tap(home.GetControl<Button>("FmHero"));
            Assert.Equal(1, host.Shell.SelectedTabIndex);

            // Switch back to Home tab
            host.Shell.SelectedTabIndex = 0;
            host.Layout();

            // 2. Bind NetEase account -> Home card becomes "心动模式" while Tab 1 remains KuGou Normal FM
            localRec.Store.SaveCredential(new PlatformCredential
            {
                Platform = LocalRecPlatforms.Netease,
                RawSecret = "MUSIC_U=mobile_heartbeat_test",
                AccountName = "测试云村用户",
                UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
            messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
            host.Layout();

            Assert.True(daily.IsHomeHeartbeatMode);
            Assert.Equal(PersonalFmMode.Normal, daily.SelectedFmMode);
            Assert.Equal("心动模式", home.GetControl<TextBlock>("FmHeroTitle").Text);

            var kugouSong = new SongItem { Name = "酷狗漫游曲", Singer = "酷狗歌手", Hash = "KG_ROAM_1" };
            var hbSong1 = new SongItem
            {
                Name = "网易云心动曲一",
                Singer = "云村歌手",
                Hash = "NE_HB_1",
                PlaybackSource = SongPlaybackSource.PersonalFm
            };
            var hbSong2 = new SongItem
            {
                Name = "网易云心动曲二",
                Singer = "云村歌手",
                Hash = "NE_HB_2",
                PlaybackSource = SongPlaybackSource.PersonalFm
            };

            daily.PersonalFmSongs.Clear();
            daily.PersonalFmSongs.Add(kugouSong);
            daily.CurrentFmPreviewSong = kugouSong;
            daily.HomeHeartbeatSongs.Clear();
            daily.HomeHeartbeatSongs.Add(hbSong1);
            daily.HomeHeartbeatSongs.Add(hbSong2);
            daily.HomeHeartbeatPreviewSong = hbSong1;
            host.Layout();

            Assert.Equal("网易云心动曲一 · 云村歌手", home.GetControl<TextBlock>("FmHeroTagline").Text);
            Assert.Same(kugouSong, daily.CurrentFmPreviewSong);

            // 3. Activate NetEase Heartbeat session -> Home reflects active Heartbeat, Tab 1 stays isolated!
            await fmService.StartAsync([hbSong1, hbSong2], PersonalFmMode.NeteaseHeartbeat, PersonalFmSongPoolId.Taste);
            player.CurrentPlayingSong = hbSong1;
            host.Layout();

            Assert.True(daily.IsHomeHeartbeatActive);
            Assert.False(daily.IsFmActive);
            Assert.Equal(PersonalFmMode.Normal, daily.SelectedFmMode);
            Assert.Same(kugouSong, Assert.Single(daily.PersonalFmSongs));

            // Tapping FmHero opens NowPlaying directly instead of jumping to Tab 1
            Assert.False(host.Shell.IsNowPlayingExpanded);
            host.Tap(home.GetControl<Button>("FmHero"));
            Assert.Equal(0, host.Shell.SelectedTabIndex);
            Assert.True(host.Shell.IsNowPlayingExpanded);

            // 4. Unbinding NetEase cleanly clears Heartbeat session and restores "私人漫游"
            host.Shell.IsNowPlayingExpanded = false;
            localRec.UnbindPlatform(LocalRecPlatforms.Netease);
            messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
            host.Layout();

            Assert.False(daily.IsHomeHeartbeatMode);
            Assert.False(daily.IsHomeHeartbeatActive);
            Assert.False(player.IsPersonalFmSessionActive);
            Assert.Equal("私人漫游", home.GetControl<TextBlock>("FmHeroTitle").Text);
        }
        finally
        {
            localRec.UnbindPlatform(LocalRecPlatforms.Netease);
            fmService.Clear();
            session.Session.Token = string.Empty;
            session.Session.UserId = "0";
            messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
            host.Layout();
        }
    }

    [AvaloniaFact]
    public async Task DesktopFmOptionsDefaultToHeartbeatCycleFourModesAndSkipOnDislikeOrRefresh()
    {
        using var host = new Host();
        var mobileDaily = host.Shell.DailyRecommend;
        var localRec = DailyLocalRec(mobileDaily);
        var messenger = new WeakReferenceMessenger();
        var session = DailySession(mobileDaily);

        try
        {
            session.Session.Token = "desktop-test-token";
            session.Session.UserId = "654321";
            localRec.Store.SaveCredential(new PlatformCredential
            {
                Platform = LocalRecPlatforms.Netease,
                RawSecret = "MUSIC_U=desktop_heartbeat_test",
                AccountName = "桌面网易云",
                UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });

            using var desktopDaily = new DailyRecommendViewModel(
                DailyDiscovery(mobileDaily),
                DailyCustomClient(mobileDaily),
                localRec,
                DailyCacheSvc(mobileDaily),
                messenger,
                host.Shell.Player,
                DailySongInteractions(mobileDaily),
                session,
                DailyToast(mobileDaily),
                new PersonalFmUiOptions(EnableHeartbeatInMainFm: true),
                NullLogger<DailyRecommendViewModel>.Instance);

            // Default to Heartbeat Radio with "混排" / "全新" pool wording and next-song tooltips
            Assert.Equal(PersonalFmMode.NeteaseHeartbeat, desktopDaily.SelectedFmMode);
            Assert.Equal("心动 Radio", desktopDaily.FmCardTitle);
            Assert.Equal("混排", desktopDaily.FmSongPoolButtonText);
            Assert.Equal("心动 · 红心混排", desktopDaily.FmCardTagline);
            Assert.Equal("不喜欢并切下一首", desktopDaily.FmDislikeTooltip);
            Assert.Equal("下一首", desktopDaily.FmRefreshTooltip);

            desktopDaily.SelectedFmSongPoolId = PersonalFmSongPoolId.Style;
            Assert.Equal("全新", desktopDaily.FmSongPoolButtonText);
            Assert.Equal("心动 · 全新发现", desktopDaily.FmCardTagline);

            // Preview Dislike & Refresh both advance to the next song in Heartbeat mode
            var s1 = new SongItem { Name = "心动1", Singer = "歌手", Hash = "HB1" };
            var s2 = new SongItem { Name = "心动2", Singer = "歌手", Hash = "HB2" };
            var s3 = new SongItem { Name = "心动3", Singer = "歌手", Hash = "HB3" };
            desktopDaily.PersonalFmSongs.AddRange([s1, s2, s3]);
            desktopDaily.CurrentFmPreviewSong = s1;

            await desktopDaily.DislikePersonalFmCommand.ExecuteAsync(null);
            Assert.Same(s2, desktopDaily.CurrentFmPreviewSong);

            await desktopDaily.RefreshPersonalFmCommand.ExecuteAsync(null);
            Assert.Same(s3, desktopDaily.CurrentFmPreviewSong);

            // 4-mode cycle: NeteaseHeartbeat -> Normal -> Small -> Peak -> NeteaseHeartbeat
            await desktopDaily.CyclePersonalFmModeCommand.ExecuteAsync(null);
            Assert.Equal(PersonalFmMode.Normal, desktopDaily.SelectedFmMode);
            Assert.Equal("风格", desktopDaily.FmSongPoolButtonText);
            Assert.Equal("不喜欢", desktopDaily.FmDislikeTooltip);
            Assert.Equal("刷新", desktopDaily.FmRefreshTooltip);

            await desktopDaily.CyclePersonalFmModeCommand.ExecuteAsync(null);
            Assert.Equal(PersonalFmMode.Small, desktopDaily.SelectedFmMode);

            await desktopDaily.CyclePersonalFmModeCommand.ExecuteAsync(null);
            Assert.Equal(PersonalFmMode.Peak, desktopDaily.SelectedFmMode);

            await desktopDaily.CyclePersonalFmModeCommand.ExecuteAsync(null);
            Assert.Equal(PersonalFmMode.NeteaseHeartbeat, desktopDaily.SelectedFmMode);

            // Unbinding NetEase automatically falls back to KuGou Normal FM
            localRec.UnbindPlatform(LocalRecPlatforms.Netease);
            messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
            host.Layout();
            Assert.Equal(PersonalFmMode.Normal, desktopDaily.SelectedFmMode);
        }
        finally
        {
            localRec.UnbindPlatform(LocalRecPlatforms.Netease);
            session.Session.Token = string.Empty;
            session.Session.UserId = "0";
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_localRecService")]
    private static extern ref LocalDailyRecommendService DailyLocalRec(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_messenger")]
    private static extern ref IMessenger DailyMessenger(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sessionManager")]
    private static extern ref KgSessionManager DailySession(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_discoveryClient")]
    private static extern ref KuGou.Net.Clients.RecommendClient DailyDiscovery(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_customDailyRecommendClient")]
    private static extern ref CustomDailyRecommendClient DailyCustomClient(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dailyCache")]
    private static extern ref DailyRecommendCacheService DailyCacheSvc(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_songInteractions")]
    private static extern ref ISongInteractionService DailySongInteractions(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_toastManager")]
    private static extern ref IKugouToastManager DailyToast(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_personalFmService")]
    private static extern ref PersonalFmService PlayerFmService(PlayerViewModel player);

    [AvaloniaFact]
    public void ImmersiveDetailHeadersScrollUnderProgressiveBlurAndSyncLightStatusBars()
    {
        using var host = new Host();
        var app = Assert.IsType<MobileTestApp>(Application.Current);
        var platform = Assert.IsType<MobileTestApp.TestPlatform>(host.Shell.Platform);
        var main = Assert.IsType<MobileMainView>(host.Window.Content);
        VelaSafeArea.SetSimulatedInsets(main, new Thickness(0, 45, 0, 34));
        app.RequestedThemeVariant = ThemeVariant.Light;
        host.Layout();

        var songs = Enumerable.Range(1, 30).Select(Track).ToArray();

        // 1. MobileCollectionDetailView
        using var collection = host.Root.Collections.CreatePlaylist(new SearchPlaylistItem
        {
            Name = "午夜漫游歌单", CreatorName = "测试用户", ListId = 1, SongCount = songs.Length
        });
        collection.Songs.AddRange(songs);
        host.Shell.Navigation.PushPage(collection);
        var collectionView = host.Check<MobileCollectionDetailView>(collection);
        VerifyImmersiveScroll(collectionView, hasCollapsedTitle: true, expectedTitle: "午夜漫游歌单", hasSearch: true);
        Assert.True(host.Shell.Navigation.PopPage());
        host.Layout();
        Assert.False(platform.DarkSystemBarBackground);

        // 2. MobileSingerView
        using var singer = new SingerTestTransport(null).CreateSinger();
        singer.Songs.AddRange(songs);
        host.Shell.Navigation.PushPage(singer);
        var singerView = host.Check<MobileSingerView>(singer);
        VerifyImmersiveScroll(singerView, hasCollapsedTitle: true, expectedTitle: singer.SingerName, hasSearch: true);
        Assert.True(host.Shell.Navigation.PopPage());
        host.Layout();
        Assert.False(platform.DarkSystemBarBackground);

        // 3. MobileDailyRecommendView
        host.Shell.DailyRecommend.Songs.AddRange(songs);
        host.Shell.Navigation.PushPage(host.Shell.DailyRecommend);
        var dailyView = host.Check<MobileDailyRecommendView>(host.Shell.DailyRecommend);
        VerifyImmersiveScroll(dailyView, hasCollapsedTitle: false, expectedTitle: "每日推荐", hasSearch: false);
        Assert.True(host.Shell.Navigation.PopPage());
        host.Layout();
        Assert.False(platform.DarkSystemBarBackground);

        void VerifyImmersiveScroll(UserControl view, bool hasCollapsedTitle, string expectedTitle, bool hasSearch)
        {
            var tracks = view.GetControl<MobileTrackList>("Tracks");
            var topChrome = view.GetControl<Grid>("TopChrome");
            var blur = view.GetControl<VelaProgressiveBlur>("HeaderBlur");
            var scroll = tracks.GetControl<ScrollViewer>("Scroller");

            // Full-bleed scroll: tracklist starts at Y=0 behind TopChrome instead of hard-clipping under Row 0.
            Assert.Equal(0, tracks.TranslatePoint(default, view)!.Value.Y);
            Assert.True(topChrome.Bounds.Height >= 45 + 44);
            Assert.False(blur.IsVisible);
            Assert.Equal(0, blur.Opacity);
            Assert.DoesNotContain("scrolled", topChrome.Classes);
            Assert.True(platform.DarkSystemBarBackground);

            TextBlock? collapsedTitle = hasCollapsedTitle ? view.GetControl<TextBlock>("CollapsedTitle") : null;
            if (collapsedTitle is not null)
            {
                Assert.False(collapsedTitle.IsVisible);
                Assert.Equal(expectedTitle, collapsedTitle.Text);
            }

            // Scroll well past the hero so the sheet glides fully behind TopChrome.
            scroll.Offset = new Vector(0, 420);
            host.Layout();
            Assert.True(blur.IsVisible);
            Assert.Equal(1, blur.Opacity, 3);
            Assert.Contains("scrolled", topChrome.Classes);
            Assert.False(platform.DarkSystemBarBackground);
            if (collapsedTitle is not null)
            {
                Assert.True(collapsedTitle.IsVisible);
                Assert.Equal(1, collapsedTitle.Opacity, 3);
            }

            // Opening inline search hides CollapsedTitle cleanly so it never collides with SongQuery.
            if (hasSearch)
            {
                host.Tap(view.GetControl<Button>("Search"));
                Assert.False(collapsedTitle!.IsVisible);
                host.Tap(view.GetControl<Button>("Search"));
                Assert.True(collapsedTitle.IsVisible);
            }

            // Verify rendering succeeds cleanly in both Light and Dark themes while scrolled.
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                app.RequestedThemeVariant = theme;
                host.Layout();
                Assert.Equal(theme == ThemeVariant.Dark, platform.DarkSystemBarBackground);
                using var frame = host.Window.CaptureRenderedFrame();
                Assert.NotNull(frame);
            }
            app.RequestedThemeVariant = ThemeVariant.Light;
            host.Layout();

            // Scrolling back to top restores dark-hero chrome and white status bar icons.
            scroll.ScrollToHome();
            host.Layout();
            Assert.False(blur.IsVisible);
            Assert.DoesNotContain("scrolled", topChrome.Classes);
            Assert.True(platform.DarkSystemBarBackground);
        }
    }

    private static SongItem Track(int index) => new()
    {
        Name = $"测试歌手 - 第 {index} 首歌", Singer = "测试歌手", AlbumName = "山与海", AlbumId = "17", Hash = $"hash{index}"
    };

    private sealed class Host : IDisposable, ILogSink
    {
        private readonly ILogSink? _previous = Logger.Sink;
        private readonly List<string> _errors = [];
        private readonly bool _traceLayout;
        private readonly string _savedSettings;
        public List<Control> LayoutEvents { get; } = [];
        private readonly MobileTestApp _app = Assert.IsType<MobileTestApp>(Application.Current);
        public MobileAppRoot Root => _app.EnsureRootInitialized();
        public MobileShellViewModel Shell => Root.ShellViewModel;
        public Window Window { get; } = new() { Width = 393, Height = 852 };

        public Host(bool traceLayout = false)
        {
            _traceLayout = traceLayout;
            Logger.Sink = this;
            Window.Content = _app.CreateMainView();
            SettingsManager.Save();
            _savedSettings = AppSqliteStore.LoadValue("settings", "app")!;
            Window.Show();
            Layout();
        }

        public bool IsEnabled(LogEventLevel level, string area) =>
            area == LogArea.Binding && level >= LogEventLevel.Warning || _traceLayout && area == LogArea.Layout;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
            Log(level, area, source, messageTemplate, []);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] values)
        {
            if (area == LogArea.Layout && source is VelaNavigationBar or ScrollViewer)
                LayoutEvents.Add((Control)source);
            else if (area == LogArea.Binding && IsEnabled(level, area))
                _errors.Add($"{source} {messageTemplate} {string.Join(" ", values)}");
        }

        public IEnumerable<T> Visible<T>() where T : Control =>
            Window.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible);

        public void Push<T>(PageViewModelBase model) where T : Control
        {
            Shell.Navigation.PushPage(model);
            Check<T>(model);
            Assert.True(Shell.Navigation.PopPage());
        }

        public T Check<T>(object model) where T : Control
        {
            Layout();
            var view = Assert.Single(Visible<T>());
            Assert.Same(model, view.DataContext);
            Assert.InRange(view.Bounds.Width, 390, 393);
            Assert.InRange(view.Bounds.Height, 600, 852);
            using var frame = Window.CaptureRenderedFrame();
            Assert.Equal(new PixelSize(393, 852), frame!.PixelSize);
            return view;
        }

        public void Tap(Control target)
        {
            var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), Window)!.Value;
            Assert.True(Window.Bounds.Contains(center), $"{target} center {center} outside viewport");
            Window.MouseDown(center, MouseButton.Left);
            Window.MouseUp(center, MouseButton.Left);
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        public void Dispose()
        {
            Logger.Sink = _previous;
            Window.Close();
            AppSqliteStore.SaveValue("settings", "app", _savedSettings);
            SettingsManager.Load();
            _app.Shutdown();
            Assert.True(_errors.Count == 0, string.Join(Environment.NewLine, _errors));
        }
    }
}
