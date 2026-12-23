using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Embedding;
using Avalonia.Controls.Platform;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.DesktopPreview;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KaMusic.Mobile.Views.Extended;
using KaMusic.Mobile.Views.Player;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Motion;
using Vela.Avalonia.Tokens;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MobileShellTests
{
    [AvaloniaFact]
    public void SharedCoverLoaderStaysActiveWithoutInterceptingTouches()
    {
        using var host = new Host();
        var cover = host.Get<Image>("CoverLoader");
        Assert.Same(cover, host.View.TrackCover);
        Assert.True(cover.IsEffectivelyVisible);
        Assert.False(cover.IsHitTestVisible);
        Assert.Equal(0, cover.Opacity);
        Assert.Equal(1, cover.Width);
        Assert.Equal(1, cover.Height);
    }

    [AvaloniaFact]
    public void OnlyTheCurrentTabDrivesGlassChromeAndSearchIsAlwaysReachable()
    {
        using var host = new Host();
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        var player = host.Get<VelaExpandableSheet>("PlayerSheet");
        var search = Assert.IsType<Button>(tabs.TrailingOrbContent);
        Assert.Equal(VelaBottomTabBarVariant.Floating, tabs.Variant);
        Assert.Equal(VelaSurfaceMaterial.LiquidGlass, tabs.SurfaceMaterial);
        Assert.True(tabs.ApplyBottomSafeArea);
        Assert.Same(host.Shell.OpenSearchCommand, search.Command);
        host.Shell.Player.CurrentPlayingSong = new SongItem { Name = "测试歌曲" };
        host.Window.Height = 480;
        for (var index = 0; index < 4; index++)
        {
            var last = host.View.ActiveScroll;
            host.Shell.SelectedTabIndex = index;
            host.Layout();
            Assert.False(tabs.IsMinimized);
            Assert.False(VelaMobileChrome.GetIsMinimized(last));
            var scroll = Assert.IsType<ScrollViewer>(host.View.ActiveScroll);
            Assert.True(VelaMobileChrome.GetTrackScroll(scroll));
            var bar = Assert.Single(host.View.GetVisualDescendants().OfType<VelaNavigationBar>(), b => b.IsEffectivelyVisible);
            Assert.Equal(tabs.Items[index].Header, bar.Title);
            Assert.Equal(VelaNavigationBarDisplayMode.LargeTitle, bar.DisplayMode);
            Assert.True(bar.UseGlassChrome);
            Assert.Equal(VelaSurfaceMaterial.LiquidGlass, bar.SurfaceMaterial);
            Assert.Equal(0, bar.CollapseProgress);
            Assert.Equal(158, Assert.IsType<StackPanel>(scroll.Content).Margin.Bottom);
            scroll.Offset = new Vector(0, 64);
            host.Layout();
            Assert.Equal(1, bar.CollapseProgress);
            Assert.Equal(scroll.Offset.Y, bar.ScrollOffset);
            Assert.True(tabs.IsMinimized);
            Assert.Equal(1, player.MinimizeProgress);
            Assert.True(search.IsEffectivelyVisible);
            var pill = Assert.IsType<MobileMiniPlayerBar>(player.CollapsedContent);
            Assert.Equal(new Point(76, 480 - 11 - 58), pill.TranslatePoint(default, host.View));
            Assert.Equal(393 - 152, pill.Bounds.Width);
            Assert.False(pill.GetControl<Button>("Queue").IsVisible);
            tabs.SetCurrentValue(VelaBottomTabBar.IsMinimizedProperty, false);
            Assert.False(VelaMobileChrome.GetIsMinimized(scroll));
            scroll.ScrollToHome();
            host.Layout();
            Assert.Equal(0, bar.CollapseProgress);
            scroll.Offset = new Vector(0, 64);
            host.Layout();
            Assert.True(tabs.IsMinimized);
        }

        var center = search.TranslatePoint(new Point(28, 28), host.Window)!.Value;
        host.Window.MouseDown(center, MouseButton.Left);
        host.Window.MouseUp(center, MouseButton.Left);
        host.Layout();
        Assert.True(host.Shell.Search.IsOpen);
        Assert.False(tabs.IsMinimized);
        Assert.True(tabs.IsVisible);
        Assert.Equal(1, tabs.HideProgress);
        Assert.Equal(0, player.MinimizeProgress);
        Assert.True(host.Back());
        Assert.False(tabs.IsMinimized);
        Assert.True(tabs.IsVisible);
        Assert.Equal(0, tabs.HideProgress);
        Assert.Equal(3, host.Shell.SelectedTabIndex);
    }

    [AvaloniaFact]
    public async Task LibraryAndDiscoverPushDetailsAndBackRestoresExactlyOneTab()
    {
        using var host = new Host();
        var shell = host.Shell;
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        var platform = Assert.IsType<MobileTestApp.TestPlatform>(shell.Platform);
        host.App.RequestedThemeVariant = ThemeVariant.Light;
        foreach (var index in new[] { 0, 2 })
        {
            shell.SelectedTabIndex = index;
            var feed = host.View.ActiveScroll;
            VelaMobileChrome.SetIsMinimized(feed, true);
            if (index == 0)
                await shell.Discover.OpenPlaylistCommand.ExecuteAsync(new DiscoverPlaylist { Name = "推荐", GlobalId = "42" });
            else
                await shell.Library.OpenPlaylistCommand.ExecuteAsync(new PlaylistItem { Name = "喜欢", Type = PlaylistType.Online, Id = "7", IsLikePlaylist = true });
            host.Layout();
            Assert.Equal(2, stack.Depth);
            var detail = Assert.IsType<MobileCollectionDetailView>(stack.CurrentContent);
            Assert.True(platform.DarkSystemBarBackground);
            Assert.Equal(1, tabs.HideProgress);
            Assert.False(tabs.IsMinimized);
            Assert.Equal(12, host.Get<VelaExpandableSheet>("PlayerSheet").BottomOffset);
            Assert.DoesNotContain(detail.GetVisualDescendants(), child => child is VelaNavigationBar);
            var pills = detail.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("pill") && b.IsEffectivelyVisible);
            Assert.Equal(["随机播放", "批量管理", index == 0 ? "收藏歌单" : "排序"], pills.Select(AutomationProperties.GetName));
            Assert.True(host.Back());
            Assert.False(platform.DarkSystemBarBackground);
            Assert.Equal(1, stack.Depth);
            Assert.False(shell.Discover.IsShowingSongs || shell.Library.IsShowingSongs);
            Assert.Equal(index, shell.SelectedTabIndex);
            Assert.Same(feed, host.View.ActiveScroll);
            Assert.Equal(0, tabs.HideProgress);
            Assert.False(host.Back());
        }
    }

    [AvaloniaFact]
    public async Task SingerAlbumBackAndSwipePreserveTheSingerAndRestoreSystemBarsOnExit()
    {
        using var host = new Host();
        var navigation = host.Shell.Navigation;
        var platform = Assert.IsType<MobileTestApp.TestPlatform>(host.Shell.Platform);
        host.App.RequestedThemeVariant = ThemeVariant.Light;
        host.Shell.OpenSearchCommand.Execute(null);
        var previous = navigation.CurrentPage;
        Assert.False(navigation.IsImmersive);
        Assert.False(platform.DarkSystemBarBackground);
        host.Shell.Search.OpenSingerCommand.Execute(new SearchAuthorItem { AuthorId = 42, Name = "测试歌手" });
        var singer = Assert.IsType<SingerViewModel>(navigation.CurrentPage);
        var album = new SingerAlbumItem(17, "山与海", "测试歌手", "", "首张专辑", 42);
        singer.Albums.Add(album);
        singer.CurrentSortText = "专辑";
        host.Layout();
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        Assert.IsType<MobileSingerView>(stack.CurrentContent);
        Assert.True(navigation.IsImmersive);
        Assert.True(platform.DarkSystemBarBackground);
        Assert.Equal(3, stack.Depth);
        foreach (var gesture in new[] { "swipe", "model", "back" })
        {
            await singer.OpenAlbumCommand.ExecuteAsync(album);
            if (gesture == "back")
            {
                host.Recreate();
                stack = host.Get<VelaNavigationStack>("MainNavStack");
            }
            host.Layout();
            Assert.Same(singer, Assert.IsType<PlaylistPage>(navigation.CurrentPage).Source);
            Assert.True(navigation.IsImmersive);
            Assert.True(platform.DarkSystemBarBackground);
            Assert.Equal(4, stack.Depth);
            Assert.Same(singer, Assert.IsType<MobileCollectionDetailView>(stack.CurrentContent).DataContext);
            if (gesture == "swipe")
            {
                using var finger = host.Window.TouchBegin(new Point(6, 116));
                host.Window.TouchMove(finger, new Point(246, 116));
                host.Window.TouchEnd(finger, new Point(246, 116));
            }
            else if (gesture == "model")
                singer.BackToAlbumsCommand.Execute(null);
            else
                Assert.True(host.Back());
            host.Layout();
            Assert.Equal(3, stack.Depth);
            Assert.Same(singer, navigation.CurrentPage);
            Assert.False(singer.IsAlbumDetailVisible);
            Assert.True(singer.IsAlbumBrowserVisible);
            var view = Assert.IsType<MobileSingerView>(stack.CurrentContent);
            Assert.Equal("专辑", view.GetControl<VelaSegmentedControl>("SingerTabs").SelectedItem);
            Assert.True(platform.DarkSystemBarBackground);
        }
        Assert.True(host.Back());
        Assert.Same(previous, navigation.CurrentPage);
        Assert.False(navigation.IsImmersive);
        Assert.False(platform.DarkSystemBarBackground);
        Assert.True(Assert.Single(host.View.GetVisualDescendants().OfType<MobileSearchView>()).IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task TagRankAndLocalReturnToTheirOwnListAndSearchCollectionsReturnToSearch()
    {
        using var host = new Host();
        var root = host.App.EnsureRootInitialized();
        var shell = host.Shell;
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var tag = root.Tags.Create();
        var local = shell.Profile.LocalMusic;

        shell.Navigation.NavigateTransient(tag);
        await tag.OpenPlaylistCommand.ExecuteAsync(new DiscoverPlaylist { Name = "主题", GlobalId = "42" });
        CheckReturn(tag);
        Assert.False(tag.IsShowingSongs);
        Assert.True(host.Back());

        shell.Discover.OpenRanksPageCommand.Execute(null);
        await shell.Rank.OpenRankCommand.ExecuteAsync(new RankItem { Name = "热榜", RankId = 1 });
        CheckReturn(shell.Rank);
        Assert.False(shell.Rank.IsShowingSongs);
        Assert.True(host.Back());

        await shell.Discover.OpenRankCardCommand.ExecuteAsync(new DiscoverRankCard { Name = "热榜", RankId = 1 });
        host.Layout();
        Assert.Equal(2, stack.Depth);
        Assert.True(host.Back());
        Assert.False(shell.Rank.IsShowingSongs);
        Assert.Same(shell.Discover, shell.Navigation.CurrentPage);

        shell.Profile.OpenLocalMusicCommand.Execute(null);
        await local.OpenPlaylistCommand.ExecuteAsync(new PlaylistItem { Name = "本地", Type = PlaylistType.Local });
        host.Layout();
        var detail = Assert.IsType<MobileCollectionDetailView>(stack.CurrentContent);
        Assert.Contains(detail.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Command == local.AddLocalFilesCommand);
        detail.GetControl<Button>("More").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        host.Layout();
        var actions = Assert.Single(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        Assert.Equal(local.SortOptions, actions.Items.Take(3).Select(a => a.Title));
        Assert.True(host.Back());
        CheckReturn(local);
        Assert.False(local.IsShowingSongs);
        Assert.True(host.Back());

        shell.OpenSearchCommand.Execute(null);
        var search = shell.Navigation.CurrentPage!;
        shell.Navigation.NavigateTransient(root.Collections.CreatePlaylist(new SearchPlaylistItem { Name = "歌单", GlobalId = "22" }));
        CheckReturn(search);
        shell.Navigation.NavigateTransient(root.Collections.CreateAlbum(new SearchAlbumItem { Name = "专辑", AlbumId = 17 }));
        CheckReturn(search);

        void CheckReturn(PageViewModelBase page)
        {
            host.Layout();
            Assert.Equal(3, stack.Depth);
            Assert.IsType<MobileCollectionDetailView>(stack.CurrentContent);
            Assert.True(host.Back());
            Assert.Equal(2, stack.Depth);
            Assert.Same(page, shell.Navigation.CurrentPage);
            Assert.Single(stack.GetVisualDescendants().OfType<VelaNavigationBar>());
        }
    }

    [AvaloniaFact]
    public void BackPrioritySurvivesHostRecreationAndStopsAtTheRoot()
    {
        using var host = new Host();
        var shell = host.Shell;
        shell.Discover.IsShowingSongs = true;
        host.Recreate();
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var dialogs = host.Get<VelaDialogHost>("DialogHost");
        var sheets = host.Get<VelaBottomSheetHost>("SheetHost");
        shell.Player.CurrentPlayingSong = new SongItem { Name = "测试" };
        shell.OpenNowPlayingCommand.Execute(null);
        shell.ActionSheets.ShowActionSheet([new() { Title = "操作" }]);
        Assert.True(shell.DialogManager.CreateDialog().WithTitle("确认").TryShow());
        host.Layout();
        Assert.True(host.Back());
        Assert.False(dialogs.IsDialogOpen);
        Assert.True(sheets.IsSheetOpen);
        Assert.True(host.Back());
        Assert.False(sheets.IsSheetOpen);
        Assert.True(shell.IsNowPlayingExpanded);
        Assert.True(host.Back());
        Assert.False(shell.IsNowPlayingExpanded);
        Assert.Equal(2, stack.Depth);
        Assert.True(host.Back());
        Assert.False(shell.Discover.IsShowingSongs);
        Assert.Equal(1, stack.Depth);
        Assert.False(host.Back());
    }

    [AvaloniaFact]
    public void SwipeOverlayAndModelChangesSynchronizeWithoutPoppingAnotherPage()
    {
        using var host = new Host();
        var shell = host.Shell;
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var rank = shell.Rank;
        shell.Navigation.PushPage(rank);
        rank.IsShowingSongs = true;
        host.Layout();
        using (var finger = host.Window.TouchBegin(new Point(6, 116)))
        {
            host.Window.TouchMove(finger, new Point(246, 116));
            host.Window.TouchEnd(finger, new Point(246, 116));
        }
        Assert.False(rank.IsShowingSongs);
        Assert.Equal(2, stack.Depth);
        rank.IsShowingSongs = true;
        host.Layout();
        var detail = Assert.IsType<MobileCollectionDetailView>(stack.CurrentContent);
        detail.GetControl<Button>("Back").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(rank.IsShowingSongs);
        Assert.Equal(2, stack.Depth);
        rank.IsShowingSongs = true;
        rank.IsShowingSongs = false;
        Assert.Equal(2, stack.Depth);
        rank.IsShowingSongs = true;
        shell.OpenSearchCommand.Execute(null);
        rank.IsShowingSongs = false;
        Assert.True(shell.Search.IsOpen);
        Assert.True(host.Back());
        Assert.Same(rank, shell.Navigation.CurrentPage);
        Assert.Equal(2, stack.Depth);
        rank.IsShowingSongs = true;
        Assert.True(shell.Navigation.PopToRoot());
        Assert.False(rank.IsShowingSongs);
        Assert.False(host.Back());
    }

    [AvaloniaFact]
    public void FinalSongClearsBothTheRestoredDockAndTheDetailPlayer()
    {
        using var host = new Host();
        VelaSafeArea.SetSimulatedInsets(host.View, new Thickness(0, 59, 0, 34));
        var shell = host.Shell;
        var songs = Enumerable.Range(1, 20).Select(n => new SongItem { Name = $"歌曲 {n}" }).ToArray();
        shell.Player.CurrentPlayingSong = songs[0];
        shell.Library.SelectedPlaylistSongs.AddRange(songs);
        shell.Library.IsShowingSongs = true;
        shell.SelectedTabIndex = 2;
        host.Layout();
        var scroll = Assert.Single(host.View.GetVisualDescendants().OfType<MobileSongRow>().First()
            .GetVisualAncestors().OfType<ScrollViewer>());
        scroll.ScrollToEnd();
        host.Layout();
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        Assert.Equal(1, tabs.HideProgress);
        Assert.False(tabs.IsMinimized);
        AssertLastRowAbovePlayer();

        shell.Search.Songs.AddRange(songs);
        shell.OpenSearchCommand.Execute(null);
        host.Layout();
        var search = Assert.Single(host.View.GetVisualDescendants().OfType<MobileSearchView>());
        var rows = search.GetVisualDescendants().OfType<MobileSongRow>();
        rows.First().FindAncestorOfType<ScrollViewer>()!.ScrollToEnd();
        host.Layout();
        AssertLastRowAbovePlayer();

        void AssertLastRowAbovePlayer()
        {
            var last = Assert.Single(host.View.GetVisualDescendants().OfType<MobileSongRow>(),
                row => ReferenceEquals(row.DataContext, songs[^1]));
            var bottom = last.TranslatePoint(new Point(0, last.Bounds.Height), host.View)!.Value.Y;
            var mini = Assert.IsType<MobileMiniPlayerBar>(host.Get<VelaExpandableSheet>("PlayerSheet").CollapsedContent);
            Assert.InRange(bottom, 1, mini.TranslatePoint(default, host.View)!.Value.Y - 8);
        }
    }

    [AvaloniaFact]
    public void TabsKeepTheirViewsAndModels()
    {
        using var host = new Host();
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        var deck = host.Get<VelaPageDeck>("PageDeck");
        var shell = host.Shell;
        Assert.Equal(["发现", "漫游", "曲库", "我的"], tabs.Items.Select(item => item.Header));
        Assert.Equal(VelaPageCacheMode.KeepAlive, deck.PageCacheMode);
        Assert.Equal(VelaPageTransitionMode.CompositorFade, deck.TransitionMode);
        var first = Assert.Single(deck.Children);
        object[] models = [shell.Discover, shell.DailyRecommend, shell.Library, shell.Profile];
        for (var i = 0; i < 4; i++)
        {
            var item = tabs.Items[i];
            var center = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), host.Window)!.Value;
            host.Window.MouseDown(center, MouseButton.Left);
            host.Window.MouseUp(center, MouseButton.Left);
            host.Layout();
            Assert.Equal(i, shell.SelectedTabIndex);
            Assert.Same(models[i], Assert.Single(deck.Children, child => child.IsVisible).DataContext);
        }
        shell.Navigation.SelectTab(0);
        Assert.Equal(0, tabs.SelectedIndex);
        Assert.Equal(4, deck.CachedPageCount);
        Assert.Same(first, Assert.Single(deck.Children, child => child.IsVisible));
    }

    [AvaloniaFact]
    public void BackAndPopToRootSynchronizeStackAndTabChrome()
    {
        using var host = new Host();
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        var shell = host.Shell;
        shell.OpenSearchCommand.Execute(null);
        host.Layout();
        Assert.Single(host.View.GetVisualDescendants().OfType<MobileSearchView>());
        Assert.True(tabs.IsVisible);
        Assert.Equal(1, tabs.HideProgress);
        shell.Navigation.PushPage(shell.Profile.Settings);
        Assert.Equal(3, stack.Depth);
        Assert.True(host.Back());
        Assert.Equal(2, stack.Depth);
        Assert.Equal(1, tabs.HideProgress);
        Assert.Same(shell.Search, Assert.IsType<MobilePage>(shell.Navigation.CurrentPage).Model);
        Assert.True(shell.Navigation.PopPage());
        Assert.False(host.Back());
        Assert.False(shell.Search.IsOpen);
        Assert.True(tabs.IsVisible);
        Assert.Equal(0, tabs.HideProgress);
        shell.Navigation.PushPage(shell.Rank);
        shell.Navigation.PushPage(shell.DailyRecommend);
        Assert.True(shell.Navigation.PopToRoot());
        Assert.False(stack.CanGoBack);
        Assert.Equal(0, tabs.HideProgress);
        Assert.Same(shell.Discover, shell.Navigation.CurrentPage);
    }

    [AvaloniaFact]
    public void DockFollowsAnAnimatedPushAndItsImmediateReversal()
    {
        using var host = new Host();
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        var player = host.Get<VelaExpandableSheet>("PlayerSheet");
        var previous = VelaMotionOptions.ReducedMotion;
        try
        {
            VelaSafeArea.SetSimulatedInsets(host.View, new Thickness(0, 59, 0, 0));
            VelaMotionOptions.ReducedMotion = false;
            host.Shell.OpenSearchCommand.Execute(null);
            host.Window.UpdateLayout();
            var detail = Assert.IsAssignableFrom<Control>(stack.CurrentContent);
            var header = Assert.Single(detail.GetVisualDescendants().OfType<VelaNavigationBar>());
            var title = Assert.Single(header.GetVisualDescendants().OfType<StackPanel>(), p => p.Name == "PART_InlineTitle");
            Assert.Equal(59 + 44, header.Bounds.Height);
            Assert.Equal(0, title.Opacity);
            Assert.True(stack.CanGoBack);
            Assert.Equal(0, tabs.HideProgress);
            Assert.Equal(84, player.BottomOffset);
            host.Layout();
            var progress = stack.DetailProgress;
            Assert.InRange(progress, 0.00001, 0.99999);
            Assert.Equal(59 + 44, header.Bounds.Height);
            Assert.Equal(progress, title.Opacity, 5);
            Assert.Equal(progress, tabs.HideProgress);
            Assert.Equal(84 - 72 * progress, player.BottomOffset, 5);
            Assert.True(host.Shell.Navigation.PopPage());
            Assert.False(stack.CanGoBack);
            Assert.True(tabs.IsVisible);
            Assert.Equal(progress, tabs.HideProgress);
            Assert.Equal(84 - 72 * progress, player.BottomOffset, 5);
        }
        finally
        {
            VelaMotionOptions.ReducedMotion = previous;
        }
        host.Layout();
        Assert.Equal(0, tabs.HideProgress);
        Assert.Equal(84, player.BottomOffset);
    }

    [AvaloniaFact]
    public void SwipeBackMovesThePlayerAndTabsTogetherAndCanBeCancelled()
    {
        using var host = new Host();
        host.Window.Width = 400;
        VelaSafeArea.SetSimulatedInsets(host.View, new Thickness(0, 59, 0, 34));
        host.Shell.Player.CurrentPlayingSong = new SongItem { Name = "测试" };
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        var player = host.Get<VelaExpandableSheet>("PlayerSheet");
        var backdrop = host.Get<Border>("TabBackdrop");
        host.Shell.OpenSearchCommand.Execute(null);
        AssertDock(1, 12);
        player.Expand();
        AssertDock(1, 12);
        player.Collapse();
        AssertDock(1, 12);

        using (var finger = host.Window.TouchBegin(new Point(8, 200)))
        {
            host.Window.TouchMove(finger, new Point(108, 200));
            AssertDock(0.75, 30);
            stack.IsSwipeBackEnabled = false;
            host.Window.TouchEnd(finger, new Point(108, 200));
            AssertDock(1, 12);
        }
        stack.IsSwipeBackEnabled = true;
        using (var finger = host.Window.TouchBegin(new Point(8, 200)))
        {
            host.Window.TouchMove(finger, new Point(208, 200));
            AssertDock(0.5, 48);
            host.Window.TouchEnd(finger, new Point(208, 200));
        }
        Assert.False(host.Shell.Navigation.CanGoBack);
        AssertDock(0, 84);
        player.Expand();
        AssertDock(0, 84);
        player.Collapse();
        AssertDock(0, 84);

        void AssertDock(double detail, double offset)
        {
            host.Layout();
            Assert.True(tabs.IsVisible);
            Assert.Equal(detail, stack.DetailProgress);
            Assert.Equal(Math.Max(player.ExpansionProgress, detail), tabs.HideProgress);
            Assert.Equal(1 - tabs.HideProgress, backdrop.Opacity);
            Assert.Equal(34 + offset, player.BottomOffset);
            if (!player.IsExpanded)
            {
                var mini = Assert.IsType<MobileMiniPlayerBar>(player.CollapsedContent);
                Assert.Equal(host.View.Bounds.Height - 34 - offset - mini.Bounds.Height,
                    mini.TranslatePoint(default, host.View)!.Value.Y);
            }
        }
    }

    [AvaloniaFact]
    public void SystemBarsFollowThePlayerAcrossThemeChangesAndRecreation()
    {
        using var host = new Host();
        var platform = Assert.IsType<MobileTestApp.TestPlatform>(host.Shell.Platform);
        host.App.RequestedThemeVariant = ThemeVariant.Light;
        Assert.False(platform.DarkSystemBarBackground);
        host.Shell.Player.CurrentPlayingSong = new SongItem { Name = "测试" };
        host.Shell.OpenNowPlayingCommand.Execute(null);
        Assert.True(platform.DarkSystemBarBackground);
        host.App.RequestedThemeVariant = ThemeVariant.Dark;
        host.App.RequestedThemeVariant = ThemeVariant.Light;
        Assert.True(platform.DarkSystemBarBackground);
        host.Recreate();
        Assert.True(platform.DarkSystemBarBackground);
        Assert.True(host.Back());
        Assert.False(platform.DarkSystemBarBackground);
    }

    [AvaloniaFact]
    public void PlayerAndQueueConsumeBackBeforeNavigation()
    {
        using var host = new Host();
        var shell = host.Shell;
        var player = host.Get<VelaExpandableSheet>("PlayerSheet");
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        Assert.False(player.IsSheetVisible);
        shell.Player.CurrentPlayingSong = new SongItem { Name = "测试歌曲" };
        host.Layout();
        Assert.True(player.IsSheetVisible);
        Assert.Same(shell.Player, Assert.IsType<MobileMiniPlayerBar>(player.CollapsedContent).DataContext);
        player.Expand();
        host.Layout();
        Assert.Same(shell.NowPlaying, Assert.IsType<MobileNowPlayingView>(player.ExpandedContent).DataContext);
        Assert.True(shell.IsNowPlayingExpanded);
        Assert.Equal(1, player.ExpansionProgress);
        Assert.Equal(player.ExpansionProgress, tabs.HideProgress);
        shell.OpenQueueCommand.Execute(null);
        host.Layout();
        Assert.True(host.Back());
        Assert.True(player.IsExpanded);
        Assert.True(host.Back());
        Assert.False(shell.IsNowPlayingExpanded);
        Assert.Equal(0, tabs.HideProgress);
        shell.Player.CurrentPlayingSong = null;
        Assert.False(player.IsSheetVisible);
    }

    [AvaloniaFact]
    public void OverlaysOpenAndCloseWithoutClosingNewerDialogs()
    {
        using var host = new Host();
        var shell = host.Shell;
        var sheet = host.Get<VelaBottomSheetHost>("SheetHost");
        var dialogs = host.Get<VelaDialogHost>("DialogHost");
        var toasts = host.Get<VelaToastHost>("ToastHost");
        shell.ActionSheets.ShowActionSheet([new() { Title = "操作" }]);
        host.Layout();
        Assert.True(sheet.IsSheetOpen);
        Assert.Single(sheet.GetVisualDescendants().OfType<VelaActionSheet>());
        shell.ActionSheets.Close();
        Assert.False(sheet.IsSheetOpen);
        var message = new TextBlock { Text = "消息" };
        var handle = shell.ToastManager.CreateToast().WithTitle("提示").WithContent(message).Queue();
        host.Layout();
        Assert.True(toasts.IsVisualAncestorOf(message));
        handle.Dismiss();
        host.Layout();
        Assert.False(toasts.IsVisualAncestorOf(message));
        var dismissed = 0;
        var first = shell.DialogManager.CreateDialog().WithTitle("第一").OnDismissed(_ => dismissed++);
        Assert.True(first.TryShow());
        Assert.True(dialogs.IsDialogOpen);
        Assert.True(shell.DialogManager.CreateDialog().WithTitle("第二").WithActionButton("完成", _ => { }).TryShow());
        Assert.False(shell.DialogManager.TryDismissDialog(first.Dialog));
        Assert.True(dialogs.IsDialogOpen);
        Assert.True(host.Back());
        host.Layout();
        Assert.False(dialogs.IsDialogOpen);
        Assert.Equal(1, dismissed);
    }

    [AvaloniaFact]
    public void ActivityFactoryRecreatesHostsAndRestoresNavigation()
    {
        using var host = new Host();
        var oldView = host.View;
        var shell = host.Shell;
        shell.Navigation.SelectTab(3);
        shell.OpenSearchCommand.Execute(null);
        shell.ActionSheets.ShowSheet(new TextBlock());
        var oldSheet = host.Get<VelaBottomSheetHost>("SheetHost");
        var oldDialog = host.Get<VelaDialogHost>("DialogHost");
        var oldToast = host.Get<VelaToastHost>("ToastHost");
        Assert.True(shell.DialogManager.CreateDialog().WithTitle("第一").TryShow());
        host.Window.Content = null;
        Assert.False(oldSheet.IsSheetOpen);
        Assert.False(oldDialog.IsDialogOpen);
        Assert.False(shell.DialogManager.CreateDialog().TryShow());
        host.Recreate();
        Assert.NotSame(oldView, host.View);
        Assert.Same(shell, host.Shell);
        Assert.Equal(3, shell.SelectedTabIndex);
        Assert.Equal(2, host.Get<VelaNavigationStack>("MainNavStack").Depth);
        var message = new TextBlock { Text = "新的消息" };
        shell.ToastManager.CreateToast().WithContent(message).Queue();
        shell.ActionSheets.ShowSheet(new TextBlock());
        Assert.True(shell.DialogManager.CreateDialog().WithTitle("第二").TryShow());
        host.Layout();
        Assert.True(host.Get<VelaToastHost>("ToastHost").IsVisualAncestorOf(message));
        Assert.False(oldToast.IsVisualAncestorOf(message));
        Assert.True(host.Get<VelaBottomSheetHost>("SheetHost").IsSheetOpen);
        Assert.True(host.Get<VelaDialogHost>("DialogHost").IsDialogOpen);
        Assert.False(oldSheet.IsSheetOpen);
        Assert.False(oldDialog.IsDialogOpen);
    }

    [AvaloniaFact]
    public void LocatorBuildsAllRegisteredScreens()
    {
        using var host = new Host();
        var root = host.App.EnsureRootInitialized();
        var shell = root.ShellViewModel;
        using var singer = root.Singers.Create("1", "测试歌手");
        using var collection = root.Collections.CreatePlaylist(new SearchPlaylistItem { Name = "测试歌单", ListId = 1 });
        (object Model, Type View)[] cases =
        [
            (shell, typeof(MobileMainView)), (shell.Discover, typeof(MobileDiscoverView)),
            (shell.DailyRecommend, typeof(MobileDailyRecommendView)), (shell.Rank, typeof(MobileRankView)),
            (root.Tags.Create(), typeof(MobileDiscoverTagView)), (shell.Search, typeof(MobileSearchView)),
            (shell.Library, typeof(MobileLibraryView)), (collection, typeof(MobileCollectionDetailView)),
            (singer, typeof(MobileSingerView)), (shell.Profile.Login, typeof(MobileLoginView)),
            (shell.Player, typeof(MobileMiniPlayerBar)), (shell.NowPlaying, typeof(MobileNowPlayingView)),
            (shell.Profile.History, typeof(MobileHistoryView)), (shell.Profile.Cloud, typeof(MobileUserCloudView)),
            (shell.Profile.LocalMusic, typeof(MobileLocalMusicView)), (shell.Profile.Equalizer, typeof(MobileEqSettingsView)),
            (shell.Profile.Settings, typeof(MobileSettingsView)), (shell.Profile, typeof(MobileProfileView))
        ];
        var locator = new MobileViewLocator();
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        VelaSafeArea.SetSimulatedInsets(host.View, new Thickness(0, 59, 0, 34));
        foreach (var (model, view) in cases)
        {
            Assert.True(locator.Match(model));
            Assert.IsType(view, locator.Build(model));
            if (model == shell.Search)
                shell.OpenSearchCommand.Execute(null);
            else if (model == shell.Profile.Login)
                shell.Profile.OpenLoginCommand.Execute(null);
            else if (model is PageViewModelBase page && page != shell.Discover)
                shell.Navigation.PushPage(page);
            else
                continue;

            host.Layout();
            var content = Assert.Single(stack.GetVisualDescendants().OfType<Control>(),
                control => control.GetType() == view && control.DataContext == model);
            if (model == collection || model == singer || model == shell.DailyRecommend || model == shell.Profile.Login)
            {
                Assert.Same(content, stack.CurrentContent);
                Assert.Equal(model != shell.Profile.Login, shell.Navigation.IsImmersive);
                Assert.Empty(stack.GetVisualDescendants().OfType<VelaNavigationBar>());
                Assert.Equal(0, content.TranslatePoint(default, stack)!.Value.Y);
                Assert.True(content.GetControl<Button>("Back").TranslatePoint(default, stack)!.Value.Y >= 59);
            }
            else if (model != shell.Library && model != shell.Profile)
            {
                var bar = Assert.Single(stack.GetVisualDescendants().OfType<VelaNavigationBar>());
                Assert.True(bar.ShowBackButton && bar.UseGlassChrome && bar.ApplyTopSafeArea);
                Assert.Equal(VelaSurfaceMaterial.LiquidGlass, bar.SurfaceMaterial);
                Assert.Equal(59 + 44, bar.Bounds.Height);
                Assert.Equal(bar.Bounds.Height, content.TranslatePoint(default, stack)!.Value.Y);
            }
            Assert.True(shell.Navigation.PopPage());
        }
        Assert.False(locator.Match(null));
        Assert.Null(locator.Build(new object()));
    }

    [AvaloniaFact]
    public void LoginRespectsSystemBarsAndKeyboardAndExpiresTheQrCodeOnViewRecreation()
    {
        using var host = new Host();
        var shell = host.Shell;
        var platform = Assert.IsType<MobileTestApp.TestPlatform>(shell.Platform);
        shell.SelectedTabIndex = 3;
        VelaSafeArea.SetSimulatedInsets(host.View, new Thickness(0, 59, 0, 34));
        shell.Profile.OpenLoginCommand.Execute(null);
        var login = shell.Profile.Login;
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var view = Assert.IsType<MobileLoginView>(stack.CurrentContent);
        Assert.False(shell.Navigation.IsImmersive);
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            host.App.RequestedThemeVariant = theme;
            host.Layout();
            Assert.Equal(theme == ThemeVariant.Dark, platform.DarkSystemBarBackground);
            Assert.Equal(255, Assert.IsAssignableFrom<ISolidColorBrush>(view.Background).Color.A);
            Assert.Equal(new Size(44, 44), view.GetControl<Button>("Back").Bounds.Size);
            using var frame = host.Window.CaptureRenderedFrame();
            Assert.NotNull(frame);
        }

        var body = Assert.Single(view.GetVisualDescendants().OfType<VelaSafeArea>(), area => area.AvoidKeyboard);
        var scroll = Assert.IsType<ScrollViewer>(body.Content);
        var height = scroll.Bounds.Height;
        VelaSafeArea.SetSimulatedKeyboardHeight(host.View, 300);
        host.Layout();
        Assert.Equal(height + 34 - 300, scroll.Bounds.Height);
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height);

        login.IsQrLoginSelected = true;
        host.Layout();
        login.IsQrExpired = false;
        host.Recreate();
        Assert.True(login.IsQrExpired);
        Assert.Equal("请刷新二维码后重新扫码", login.QrStatusMessage);
        var restored = Assert.IsType<MobileLoginView>(host.Get<VelaNavigationStack>("MainNavStack").CurrentContent);
        Assert.NotSame(view, restored);
        Assert.True(restored.GetControl<Button>("ExpiredQr").IsEffectivelyVisible);
        Assert.True(host.Back());
        Assert.Same(shell.Profile, shell.Navigation.CurrentPage);
    }

    [AvaloniaFact]
    public void SafeAreaAndKeyboardReserveOnlyTheOccupiedSpace()
    {
        using var host = new Host();
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        VelaSafeArea.SetSimulatedInsets(host.View, new Thickness(0, 59, 0, 34));
        host.Layout();
        var player = host.Get<VelaExpandableSheet>("PlayerSheet");
        Assert.Equal(114, tabs.Bounds.Height);
        Assert.Equal(852, stack.Bounds.Height);
        var bar = Assert.Single(stack.GetVisualDescendants().OfType<VelaNavigationBar>(), b => b.IsEffectivelyVisible);
        Assert.Equal(59 + 48, bar.Bounds.Height);
        Assert.Equal(84 + 34, player.BottomOffset);
        Assert.Equal(11 + 34, player.MinimizedBottomOffset);
        host.Shell.Player.CurrentPlayingSong = new SongItem { Name = "测试" };
        host.Layout();
        Assert.Equal(158 + 34, ((StackPanel)((ScrollViewer)host.View.ActiveScroll).Content!).Margin.Bottom);
        Assert.True(host.Get<VelaToastHost>("ToastHost").Margin.Bottom > player.BottomOffset + player.CollapsedHeight);
        host.Shell.OpenSearchCommand.Execute(null);
        host.Layout();
        var detail = Assert.Single(stack.GetVisualDescendants().OfType<MobileSearchView>());
        var header = Assert.Single(stack.GetVisualDescendants().OfType<VelaNavigationBar>());
        Assert.True(header.ApplyTopSafeArea && header.UseGlassChrome && header.ShowBackButton);
        Assert.Equal(VelaSurfaceMaterial.LiquidGlass, header.SurfaceMaterial);
        Assert.Equal(59 + 44, header.Bounds.Height);
        Assert.Equal(852 - 59 - 44 - 34 - 82, detail.Bounds.Height);
        Assert.Equal(34 + 12, player.BottomOffset);
        VelaSafeArea.SetSimulatedKeyboardHeight(host.View, 300);
        host.Layout();
        Assert.Equal(852 - 59 - 44 - 300 - 82, detail.Bounds.Height);
        Assert.Equal(300 + 12, player.BottomOffset);
        VelaSafeArea.SetSimulatedKeyboardHeight(host.View, 0);
        VelaSafeArea.SetSimulatedInsets(host.View, new Thickness());
        host.Shell.Player.CurrentPlayingSong = null;
        host.Layout();
        Assert.Equal(852 - 44, detail.Bounds.Height);
    }

    [AvaloniaFact]
    public void AttachingMainViewEnablesEdgeToEdgeInsetsWhenPlatformDefaultsOff()
    {
        var app = Assert.IsType<MobileTestApp>(Application.Current);
        var (insets, updateInsets) = CreateAndroidLikeInsetsManager(new Thickness(0, 32, 0, 24));
        var inner = CreateHeadlessTopLevelImpl();
        var root = new EmbeddableControlRoot(WrapTopLevelWithInsets(inner, insets))
        {
            Width = 393,
            Height = 852
        };
        try
        {
            var view = app.CreateMainView();
            root.Content = view;
            root.Prepare();
            root.StartRendering();
            Dispatcher.UIThread.RunJobs();
            root.Measure(new Size(393, 852));
            root.Arrange(new Rect(0, 0, 393, 852));
            root.UpdateLayout();

            Assert.True(insets.DisplayEdgeToEdgePreference);
            Assert.True(insets.DisplaysEdgeToEdge);

            var stack = Assert.IsType<VelaNavigationStack>(view.FindControl<VelaNavigationStack>("MainNavStack"));
            var bar = Assert.Single(stack.GetVisualDescendants().OfType<VelaNavigationBar>(), b => b.IsEffectivelyVisible);
            var bottomInset = Assert.IsType<VelaSafeArea>(view.FindControl<VelaSafeArea>("BottomInset"));
            Assert.Equal(32 + 48, bar.Bounds.Height);
            Assert.Equal(24, bottomInset.Padding.Bottom);

            updateInsets(new Thickness(0, 44, 0, 16));
            Dispatcher.UIThread.RunJobs();
            root.UpdateLayout();
            Assert.Equal(44 + 48, bar.Bounds.Height);
            Assert.Equal(16, bottomInset.Padding.Bottom);
        }
        finally
        {
            root.StopRendering();
            root.Dispose();
            app.Shutdown();
        }
    }

    [AvaloniaFact]
    public void PlaylistDialogRendersAsASelectableBottomSheet()
    {
        using var host = new Host();
        var sheet = host.Get<VelaBottomSheetHost>("SheetHost");
        var dialogs = host.Shell.DialogManager;
        var item = new PlaylistDialogPlaylistItemViewModel { ListId = "7", Name = "新建歌单", Cover = "" };
        var model = new AddToPlaylistDialogViewModel("测试", "歌手", null, [item],
            _ => Task.CompletedTask, dialogs.DismissDialog);
        Assert.True(dialogs.CreateDialog().WithContent(model).TryShow());
        host.Layout();
        Assert.True(sheet.IsSheetOpen);
        Assert.False(host.Get<VelaDialogHost>("DialogHost").IsDialogOpen);
        var list = Assert.Single(sheet.GetVisualDescendants().OfType<ListBox>(), box => box.DataContext == model);
        list.SelectedIndex = 0;
        Assert.Same(item, model.SelectedPlaylist);
        Assert.True(model.ConfirmCommand.CanExecute(null));
        Assert.True(host.Back());
        Assert.False(sheet.IsSheetOpen);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldActivityCanBeCollectedWhileTheRootAndReplacementAreAlive(bool drag)
    {
        using var host = new Host();
        var old = ReplaceView(host, drag);
        // Avalonia's one-shot long-press timer retains the original pointer
        // event (and its source) until the platform's hold interval elapses.
        if (drag)
            await Task.Delay(host.App.PlatformSettings!.HoldWaitDuration + TimeSpan.FromMilliseconds(50),
                TestContext.Current.CancellationToken);
        for (var i = 0; i < 3; i++)
        {
            host.Layout();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(old.IsAlive);
        Assert.Same(host.App.EnsureRootInitialized().ShellViewModel, host.Shell);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ReplaceView(Host host, bool drag)
    {
        host.Shell.Player.CurrentPlayingSong = new SongItem { Name = "测试" };
        host.Shell.SelectedTabIndex = 2;
        VelaMobileChrome.SetIsMinimized(host.View.ActiveScroll, true);
        host.Shell.OpenSearchCommand.Execute(null);
        host.Layout();
        var player = host.Get<VelaExpandableSheet>("PlayerSheet");
        if (drag)
        {
            var mini = Assert.IsType<MobileMiniPlayerBar>(player.CollapsedContent);
            var start = mini.TranslatePoint(new Point(100, 29), host.Window)!.Value;
            host.Window.MouseDown(start, MouseButton.Left);
            host.Window.MouseMove(start.WithY(330), RawInputModifiers.LeftMouseButton);
            host.Layout();
            Assert.True(Assert.IsType<Grid>(player.SharedElementContent).IsEffectivelyVisible);
            host.Window.MouseUp(start.WithY(330), MouseButton.Left);
        }
        else
            player.Expand();
        Assert.True(player.IsExpanded);
        host.Shell.DialogManager.CreateDialog().WithTitle("测试").TryShow();
        host.Shell.ActionSheets.ShowSheet(new TextBlock());
        host.Shell.ToastManager.CreateToast().WithTitle("测试").Queue();
        host.Layout();
        var weak = new WeakReference(host.View);
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        Assert.IsType<TransformGroup>(stack.RenderTransform);
        host.Window.Content = null;
        Assert.Null(stack.RenderTransform);
        Assert.Null(stack.Clip);
        host.Recreate();
        Assert.True(host.Get<VelaExpandableSheet>("PlayerSheet").IsExpanded);
        Assert.IsType<TransformGroup>(host.Get<VelaNavigationStack>("MainNavStack").RenderTransform);
        return weak;
    }

    [AvaloniaFact]
    public void PreviewChangesViewportKeyboardAppearanceAndBackInPlace()
    {
        var app = Assert.IsType<MobileTestApp>(Application.Current);
        var view = app.CreateMainView();
        var preview = new PreviewWindow(view);
        try
        {
            preview.Show();
            var devices = preview.FindControl<ComboBox>("Devices")!;
            (int Width, int Height, int Top, int Bottom)[] presets =
                [(393, 852, 59, 34), (412, 915, 44, 24), (360, 780, 32, 16), (768, 1024, 24, 20)];
            for (var i = 0; i < presets.Length; i++)
            {
                devices.SelectedIndex = i;
                preview.UpdateLayout();
                var preset = presets[i];
                Assert.Equal(new Size(preset.Width, preset.Height), view.Bounds.Size);
                Assert.Equal(new Thickness(0, preset.Top, 0, preset.Bottom), VelaSafeArea.GetSimulatedInsets(view));
            }

            devices.SelectedIndex = 0;
            var landscape = preview.GetControl<ToggleSwitch>("Landscape");
            landscape.IsChecked = true;
            preview.UpdateLayout();
            Assert.Equal(new Size(852, 393), view.Bounds.Size);
            Assert.Equal(new Thickness(59, 0, 59, 20), VelaSafeArea.GetSimulatedInsets(view));
            landscape.IsChecked = false;
            preview.UpdateLayout();
            Assert.Equal(new Size(393, 852), view.Bounds.Size);
            Assert.Equal(new Thickness(0, 59, 0, 34), VelaSafeArea.GetSimulatedInsets(view));
            preview.FindControl<ToggleSwitch>("SafeAreas")!.IsChecked = false;
            Assert.Equal(new Thickness(), VelaSafeArea.GetSimulatedInsets(view));
            preview.FindControl<ToggleSwitch>("Keyboard")!.IsChecked = true;
            Assert.Equal(300, VelaSafeArea.GetSimulatedKeyboardHeight(view));
            preview.FindControl<ToggleSwitch>("Keyboard")!.IsChecked = false;
            Assert.Equal(0, VelaSafeArea.GetSimulatedKeyboardHeight(view));
            var toggleTabs = preview.GetControl<Button>("ToggleTabs");
            toggleTabs.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(view.GetControl<VelaBottomTabBar>("BottomTabBar").IsMinimized);
            var togglePlayer = preview.GetControl<Button>("TogglePlayer");
            Assert.False(togglePlayer.IsEnabled);
            view.Shell.Player.CurrentPlayingSong = new SongItem { Name = "测试" };
            Assert.True(togglePlayer.IsEnabled);
            togglePlayer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(view.Shell.IsNowPlayingExpanded);
            togglePlayer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(view.Shell.IsNowPlayingExpanded);
            preview.FindControl<ToggleSwitch>("DarkMode")!.IsChecked = true;
            Assert.Equal(ThemeVariant.Dark, view.ActualThemeVariant);
            preview.FindControl<ComboBox>("Accents")!.SelectedItem = VelaAccent.Green;
            Assert.Equal(VelaAccent.Green, app.Styles.OfType<VelaTheme>().Single().Accent);

            view.Shell.OpenSearchCommand.Execute(null);
            preview.FindControl<Button>("HardwareBack")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(view.Shell.Navigation.CanGoBack);
        }
        finally
        {
            preview.Close();
            app.Shutdown();
        }
    }

    [AvaloniaFact]
    public void SearchEntryAndTrackMenuUseTheShellCommands()
    {
        using var host = new Host();
        var shell = host.Shell;
        var button = Assert.IsType<Button>(host.Get<VelaBottomTabBar>("BottomTabBar").TrailingOrbContent);
        Assert.Same(shell.OpenSearchCommand, button.Command);
        button.Command!.Execute(null);
        var song = new SongItem { Name = "测试单曲", Singer = "测试歌手", Hash = "abcd" };
        shell.Search.Songs.Add(song);
        host.Layout();
        var search = Assert.Single(host.View.GetVisualDescendants().OfType<MobileSearchView>());
        var menu = Assert.Single(search.GetVisualDescendants().OfType<Button>(),
            candidate => candidate.Command == shell.ShowSongActionsCommand);
        Assert.Same(song, menu.CommandParameter);
        menu.Command!.Execute(menu.CommandParameter);
        host.Layout();
        var actions = Assert.Single(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        Assert.Equal(6, actions.Items.Count);
        Assert.True(host.Back());
        Assert.True(shell.Navigation.CanGoBack);
    }

    private sealed class Host : IDisposable
    {
        public MobileTestApp App { get; } = Assert.IsType<MobileTestApp>(Application.Current);
        public Window Window { get; } = new() { Width = 393, Height = 852 };
        public MobileMainView View => Assert.IsType<MobileMainView>(Window.Content);
        public MobileShellViewModel Shell => View.Shell;

        public Host()
        {
            Recreate();
            Window.Show();
            Layout();
        }

        public void Recreate()
        {
            // Avalonia reserves IActivityApplicationLifetime implementations for its backends.
            // Exercise the same factory delegate that MobileApp assigns to Android.
            Func<Control> mainViewFactory = App.CreateMainView;
            Window.Content = mainViewFactory();
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        public bool Back()
        {
            var args = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            Window.RaiseEvent(args);
            Layout();
            return args.Handled;
        }

        public T Get<T>(string name) where T : Control => Assert.IsType<T>(View.FindControl<T>(name));

        public void Dispose()
        {
            Window.Close();
            App.Shutdown();
        }
    }

    private static ITopLevelImpl CreateHeadlessTopLevelImpl()
    {
        var manager = typeof(TopLevel).Assembly.GetType("Avalonia.Controls.Platform.PlatformManager", throwOnError: true)!;
        var create = manager.GetMethod("CreateWindow", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        return Assert.IsAssignableFrom<ITopLevelImpl>(create.Invoke(null, null));
    }

    private static (IInsetsManager Manager, Action<Thickness> UpdateInsets) CreateAndroidLikeInsetsManager(Thickness initial)
    {
        // Avalonia marks IInsetsManager and ITopLevelImpl as [NotClientImplementable].
        // DispatchProxy lets tests mirror AndroidInsetsManager's API < 35 behavior directly.
        var manager = DispatchProxy.Create<IInsetsManager, AndroidLikeInsetsProxy>();
        var proxy = (AndroidLikeInsetsProxy)(object)manager;
        proxy.EdgeToEdgePadding = initial;
        return (manager, proxy.UpdateInsets);
    }

    private static ITopLevelImpl WrapTopLevelWithInsets(ITopLevelImpl inner, IInsetsManager insets)
    {
        var wrapped = DispatchProxy.Create<ITopLevelImpl, TopLevelInsetsProxy>();
        var proxy = (TopLevelInsetsProxy)(object)wrapped;
        proxy.Inner = inner;
        proxy.Insets = insets;
        return wrapped;
    }

    public class AndroidLikeInsetsProxy : DispatchProxy
    {
        private bool? _isSystemBarVisible = true;
        private bool _displayEdgeToEdgePreference;
        private Color? _systemBarColor;
        private EventHandler<SafeAreaChangedArgs>? _safeAreaChanged;

        public Thickness EdgeToEdgePadding { get; set; }

        public void UpdateInsets(Thickness padding)
        {
            EdgeToEdgePadding = padding;
            _safeAreaChanged?.Invoke(this, new SafeAreaChangedArgs(
                _displayEdgeToEdgePreference ? EdgeToEdgePadding : default));
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_IsSystemBarVisible" => _isSystemBarVisible,
            "set_IsSystemBarVisible" => Set(ref _isSystemBarVisible, (bool?)args![0]),
            "get_DisplayEdgeToEdgePreference" => _displayEdgeToEdgePreference,
            "set_DisplayEdgeToEdgePreference" => Set(ref _displayEdgeToEdgePreference, (bool)args![0]!),
            "get_DisplaysEdgeToEdge" => _displayEdgeToEdgePreference,
            "get_SafeAreaPadding" => _displayEdgeToEdgePreference ? EdgeToEdgePadding : default,
            "get_SystemBarColor" => _systemBarColor,
            "set_SystemBarColor" => Set(ref _systemBarColor, (Color?)args![0]),
            "add_SafeAreaChanged" => AddEvent((EventHandler<SafeAreaChangedArgs>?)args![0]),
            "remove_SafeAreaChanged" => RemoveEvent((EventHandler<SafeAreaChangedArgs>?)args![0]),
            _ => null
        };

        private static object? Set<T>(ref T field, T value)
        {
            field = value;
            return null;
        }

        private object? AddEvent(EventHandler<SafeAreaChangedArgs>? handler)
        {
            _safeAreaChanged += handler;
            return null;
        }

        private object? RemoveEvent(EventHandler<SafeAreaChangedArgs>? handler)
        {
            _safeAreaChanged -= handler;
            return null;
        }
    }

    public class TopLevelInsetsProxy : DispatchProxy
    {
        public ITopLevelImpl Inner { get; set; } = null!;
        public IInsetsManager Insets { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
                return null;
            if (targetMethod.Name == nameof(IOptionalFeatureProvider.TryGetFeature) &&
                args is [Type featureType] && featureType == typeof(IInsetsManager))
                return Insets;
            return targetMethod.Invoke(Inner, args);
        }
    }
}
