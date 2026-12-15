using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class CoreViewsTests
{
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
            Assert.Equal(bounds.Height, content.Children[0].Bounds.Height);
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
        var fm = host.Visible<TextBlock>().Single(text => text.Text == "私人 FM");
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
        Assert.Same(hot.Items[0], Assert.Single(host.Visible<MobilePlaylistCard>()).CommandParameter);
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
        host.Tap(host.Visible<Button>().Single(button => button.Content as string == "批量"));
        var list = host.Visible<ListBox>().Single(box => box.DataContext is SongBatchActionDialogViewModel);
        Assert.Single(list.Items);
    }

    [AvaloniaFact]
    public void SingerAlbumsOpenAndReturnToTheBrowser()
    {
        using var host = new Host();
        using var singer = host.Root.Singers.Create("1", "测试歌手");
        singer.Albums.Add(new SingerAlbumItem(17, "山与海", "测试歌手", "", "首张专辑", 1));
        host.Shell.Navigation.PushPage(singer);
        var view = host.Check<MobileSingerView>(singer);
        var tabs = view.FindControl<VelaSegmentedControl>("SingerTabs")!;
        host.Tap(tabs.ContainerFromIndex(2)!);
        Assert.True(singer.IsAlbumBrowserVisible);
        host.Tap(Assert.Single(host.Visible<MobilePlaylistCard>()));
        Assert.True(singer.IsAlbumDetailVisible);
        Assert.Equal("山与海", singer.AlbumDetailTitle);
        host.Tap(host.Visible<Button>().Single(button => button.Command == singer.BackToAlbumsCommand));
        Assert.True(singer.IsAlbumBrowserVisible);
    }

    [AvaloniaFact]
    public void SearchInputTabsAndClearUseTheRealModel()
    {
        using var host = new Host();
        host.Tap(host.Visible<Button>().Single(button => button.Command == host.Shell.OpenSearchCommand));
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
        var play = host.Visible<Button>().Single(button => button.Command == shell.Player.PlaySongCommand);
        Assert.Same(song, play.CommandParameter);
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
    public void LoginTabsAndCodeCountdownFollowTheModel()
    {
        using var host = new Host();
        host.Shell.Profile.OpenLoginCommand.Execute(null);
        var login = host.Shell.Profile.Login;
        var view = host.Check<MobileLoginView>(login);
        var tabs = view.FindControl<VelaSegmentedControl>("LoginModes")!;
        Assert.Equal(1, tabs.SelectedIndex);
        host.Tap(tabs.ContainerFromIndex(0)!);
        Assert.True(login.IsQrLoginSelected);
        Assert.Contains(host.Visible<Button>(), button => button.Command == login.RefreshQrCodeCommand);
        host.Tap(tabs.ContainerFromIndex(1)!);
        Assert.False(login.IsQrLoginSelected);
        host.Tap(view.FindControl<TextBox>("Phone")!);
        host.Window.KeyTextInput("13800000000");
        login.Countdown = 28;
        host.Layout();
        Assert.Equal("13800000000", login.Mobile);
        var send = host.Visible<Button>().Single(button => button.Command == login.SendCodeCommand);
        Assert.Equal("28s", send.Content);
        Assert.False(send.IsEffectivelyEnabled);
        login.Countdown = 0;
        host.Layout();
        Assert.True(send.IsEffectivelyEnabled);
    }

    [AvaloniaFact]
    public void TagCardsUseTwoColumnsAndPageWithinTheCurrentTag()
    {
        using var host = new Host();
        var tags = host.Root.Tags.Create();
        tags.Playlists.AddRange(Enumerable.Range(1, 14).Select(index =>
            new DiscoverPlaylist { Name = $"歌单 {index}", GlobalId = index.ToString(), PlayCount = 27000 }));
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
        host.Check<MobileRankView>(rank);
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
    public void LibraryKeepsLikedSeparateFromCreatedAndCollected()
    {
        using var host = new Host();
        var shell = host.Shell;
        var created = new PlaylistItem { Name = "自建", Type = PlaylistType.Online };
        var collected = new PlaylistItem { Name = "收藏", Type = PlaylistType.Online, UserPlaylistType = 1 };
        var liked = new PlaylistItem { Name = "我喜欢", IsLikePlaylist = true };
        shell.Library.Items.AddRange([created, collected, liked]);
        shell.SelectedTabIndex = 2;
        var view = host.Check<MobileLibraryView>(shell.Library);
        Assert.Same(liked, view.FindControl<Button>("Liked")!.CommandParameter);
        var list = view.FindControl<ItemsControl>("Playlists")!;
        Assert.Same(created, Assert.Single(list.Items));
        host.Tap(view.FindControl<VelaSegmentedControl>("LibraryTabs")!.ContainerFromIndex(1)!);
        Assert.Same(collected, Assert.Single(list.Items));
        shell.Library.Items.Remove(collected);
        Assert.Empty(list.Items);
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
            _app.Shutdown();
            Assert.True(_errors.Count == 0, string.Join(Environment.NewLine, _errors));
        }
    }
}
