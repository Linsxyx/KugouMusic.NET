using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using KaMusic.Core.Playback;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;
using Xunit;

namespace KaMusic.Desktop.PerfTests;

public sealed class DesktopPerfBenchmarkTests(ITestOutputHelper output)
{
    private const int StandardScrollFrames = 60;
    private const int MediumScrollFrames = 40;

    [AvaloniaFact]
    [Trait("Category", "Benchmark")]
    public void RunFullDesktopHeadlessPerfMatrix_LiquidGlassVsSolid_AndMemorySoak()
    {
        // Warm up JIT, Skia shader compilation, and Vela theme statics once so LiquidGlass vs Solid
        // startup/first-frame comparison is apples-to-apples without process-first cold JIT skew.
        var (processColdStartupMs, warmupWindowRef) = RunWarmupWindow();

        // Allow brief startup async debounce tasks to finish before verifying MainWindow GC collection.
        var warmupWindowCollected = WaitForCollection(warmupWindowRef, maxWaitMs: 2000);

        var liquidReport = RunFullJourney(PlaybackBarMaterial.LiquidGlass, "Desktop Full Journey (LiquidGlass)");
        var solidReport = RunFullJourney(PlaybackBarMaterial.Solid, "Desktop Full Journey (Solid)");
        var soakMarkdown = RunMemorySoakTest();

        var comparison = BuildComparisonMarkdown(
            processColdStartupMs,
            warmupWindowCollected,
            liquidReport,
            solidReport,
            soakMarkdown);
        var reportPath = ResolveReportOutputPath();
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        File.WriteAllText(reportPath, comparison, Encoding.UTF8);

        output.WriteLine(comparison);
        output.WriteLine($"[PerfReportSaved] {reportPath}");

        Assert.NotEmpty(liquidReport.Scenarios);
        Assert.NotEmpty(solidReport.Scenarios);
        Assert.True(File.Exists(reportPath));
    }

    [AvaloniaFact]
    [Trait("Category", "Regression")]
    public void TransientDetailPages_AreCollectedAndDoNotGrowPageDeckCache()
    {
        using var host = new DesktopPerfHost(PlaybackBarMaterial.LiquidGlass);
        host.Navigation.NavigateRoot(host.Discover);
        host.PumpFrame();

        // Warm up the single reusable transient slot once so baseline count includes it.
        var (warmVmRef, warmViewRef) = PushAndPopTransientDetail(host, "warm_1", "热身歌手");
        WaitForHostGc(host, () => !warmVmRef.TryGetTarget(out _) && !warmViewRef.TryGetTarget(out _), maxWaitMs: 1000);
        var baselineDeckCount = host.GetPageDeckChildCount();

        Assert.False(warmVmRef.TryGetTarget(out _), "Warmup transient SingerViewModel should be collected after GoBack.");
        Assert.False(warmViewRef.TryGetTarget(out _), "Warmup transient SingerView should be collected after GoBack.");

        var vmRefs = new List<WeakReference<PageViewModelBase>>();
        var viewRefs = new List<WeakReference<Control>>();

        for (var i = 0; i < 4; i++)
        {
            var (singerVmRef, singerViewRef) = PushAndPopTransientDetail(host, $"s_{i}", $"测试歌手 {i}");
            vmRefs.Add(singerVmRef);
            viewRefs.Add(singerViewRef);

            var (colVmRef, colViewRef) = PushAndPopTransientCollection(host, 8000 + i);
            vmRefs.Add(colVmRef);
            viewRefs.Add(colViewRef);
        }

        host.SettleAsyncTasks(200);
        host.PumpFrame();
        WaitForHostGc(
            host,
            () => vmRefs.All(r => !r.TryGetTarget(out _)) && viewRefs.All(r => !r.TryGetTarget(out _)),
            maxWaitMs: 1200);

        var afterDeckCount = host.GetPageDeckChildCount();
        Assert.Equal(baselineDeckCount, afterDeckCount);

        var aliveTypes = vmRefs
            .Select((r, idx) => r.TryGetTarget(out var target) ? $"#{idx}:{target.GetType().Name}" : null)
            .Where(s => s is not null)
            .ToList();
        var aliveViews = viewRefs.Count(r => r.TryGetTarget(out _));
        output.WriteLine($"PageDeck children: baseline={baselineDeckCount}, after={afterDeckCount}; aliveVms={aliveTypes.Count} [{string.Join(", ", aliveTypes)}], aliveViews={aliveViews}");

        // Also verify nested transient stack: Discover -> Singer -> OnlineCollection -> Back -> Singer -> Back -> Discover
        VerifyNestedTransientNavigation(host);

        Assert.Empty(aliveTypes);
        Assert.Equal(0, aliveViews);
    }

    private static void VerifyNestedTransientNavigation(DesktopPerfHost host)
    {
        var singer = host.SingerFactory.Create("nested_1", "嵌套歌手");
        DesktopPerfSeeder.SeedSinger(singer, host.Covers);
        host.Navigation.NavigateTransient(singer);
        host.PumpFrame();
        Assert.Same(singer, host.MainVm.ActivePage);
        Assert.NotNull(host.Window.GetVisualDescendants().OfType<SingerView>().FirstOrDefault());

        var collection = host.CollectionDetailFactory.CreatePlaylist(new SearchPlaylistItem
        {
            ListId = 99901,
            GlobalId = "nested_col_1",
            Name = "嵌套合集",
            Cover = host.Covers.GetRemoteCoverUrl(2)
        });
        DesktopPerfSeeder.SeedOnlineCollectionDetail(collection, host.Covers);
        host.Navigation.NavigateTransient(collection);
        host.PumpFrame();
        Assert.Same(collection, host.MainVm.ActivePage);
        Assert.NotNull(host.Window.GetVisualDescendants().OfType<OnlineCollectionDetailView>().FirstOrDefault());

        Assert.True(host.Navigation.GoBack());
        host.PumpFrame();
        Assert.Same(singer, host.MainVm.ActivePage);
        Assert.NotNull(host.Window.GetVisualDescendants().OfType<SingerView>().FirstOrDefault());

        Assert.True(host.Navigation.GoBack());
        host.PumpFrame();
        Assert.Same(host.Discover, host.MainVm.ActivePage);
    }

    private static (WeakReference<PageViewModelBase>, WeakReference<Control>) PushAndPopTransientDetail(
        DesktopPerfHost host,
        string authorId,
        string name)
    {
        var vm = host.SingerFactory.Create(authorId, name);
        DesktopPerfSeeder.SeedSinger(vm, host.Covers);
        host.Navigation.NavigateTransient(vm);
        host.PumpFrame();

        var view = host.Window.GetVisualDescendants().OfType<SingerView>().FirstOrDefault();
        Assert.NotNull(view);

        var vmRef = new WeakReference<PageViewModelBase>(vm);
        var viewRef = new WeakReference<Control>(view);

        host.Navigation.GoBack();
        host.PumpFrame();
        return (vmRef, viewRef);
    }

    private static (WeakReference<PageViewModelBase>, WeakReference<Control>) PushAndPopTransientCollection(
        DesktopPerfHost host,
        long listId)
    {
        var vm = host.CollectionDetailFactory.CreatePlaylist(new SearchPlaylistItem
        {
            ListId = listId,
            GlobalId = $"leak_check_{listId}",
            Name = $"测试合集 {listId}",
            Cover = host.Covers.GetRemoteCoverUrl((int)(listId % 48))
        });
        DesktopPerfSeeder.SeedOnlineCollectionDetail(vm, host.Covers);
        host.Navigation.NavigateTransient(vm);
        host.PumpFrame();

        var view = host.Window.GetVisualDescendants().OfType<OnlineCollectionDetailView>().FirstOrDefault();
        Assert.NotNull(view);

        var vmRef = new WeakReference<PageViewModelBase>(vm);
        var viewRef = new WeakReference<Control>(view);

        host.Navigation.GoBack();
        host.PumpFrame();
        return (vmRef, viewRef);
    }

    private static void ForceFullGc()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private static PerfReportBuilder RunFullJourney(PlaybackBarMaterial material, string suiteTitle)
    {
        var report = new PerfReportBuilder(suiteTitle, material.ToString());

        using var host = new DesktopPerfHost(material);

        // Record Cold Startup First Frame
        report.AddScenario(PerfReportBuilder.Summarize(
            "Startup",
            "MainWindow Cold First Frame (DailyRecommend)",
            "Window ctor + Show + Layout + 1st Skia frame",
            [new FrameSample(host.StartupFirstFrameMs, 0, 0)],
            0, 0, 0,
            host.ImageLoaderInstance));

        report.AddCheckpoint(PerfReportBuilder.CaptureCheckpoint(
            "01. Startup (Post-FirstFrame)", host.ImageLoaderInstance, measureAfterGc: true));

        // ─── 1. Daily Recommend ───
        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "DailyRecommend (60 songs + FM)",
            host.FindActivePageScrollViewer(),
            frames: StandardScrollFrames));

        // ─── 2. History (Timeline + Stats) ───
        report.AddScenario(host.MeasurePageSwitch(
            "ColdSwitch",
            "-> HistoryView (Timeline)",
            () => host.Navigation.NavigateRoot(host.History),
            notes: "SQLite 320 events / 70d"));

        host.History.SelectedRangeIndex = 3; // All-time so all 70d / 320 events appear
        _ = host.History.RefreshAsync();
        host.SettleAsyncTasks(350);
        host.PumpFrame();

        var historyView = host.Window.GetVisualDescendants().OfType<HistoryView>().FirstOrDefault();
        var timelineList = historyView?.FindControl<ListBox>("TimelineList");
        var timelineScroll = timelineList?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()
                             ?? host.FindActivePageScrollViewer();

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "History Timeline (320 events)",
            timelineScroll,
            frames: StandardScrollFrames));

        report.AddScenario(host.MeasurePageSwitch(
            "TabSwitch",
            "History Timeline -> Stats (Heatmap+Charts)",
            () => host.History.SelectedTabIndex = 1,
            notes: "Vela Charts + Heatmap + Top cards"));
        host.SettleAsyncTasks(150);
        host.PumpFrame();

        var statsScroll = historyView?.FindControl<ScrollViewer>("StatsScroll")
                          ?? host.FindActivePageScrollViewer();
        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "History Stats (Heatmap + Hourly + Ranks)",
            statsScroll,
            frames: MediumScrollFrames));

        host.History.SelectedTabIndex = 0;
        host.PumpFrame();

        // ─── 3. Local Music Library (All Sections + Detail) ───
        report.AddScenario(host.MeasurePageSwitch(
            "ColdSwitch",
            "-> LocalMusicLibrary (Overview)",
            () => host.Navigation.NavigateRoot(host.LocalLibrary),
            notes: "SQLite v2: 600 tracks / 40 albums / 30 artists"));

        _ = host.LocalLibrary.LoadLocalLibraryCommand.ExecuteAsync(null);
        host.SettleAsyncTasks(280);
        host.PumpFrame();

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "LocalLibrary Overview",
            host.FindActivePageScrollViewer(),
            frames: 30));

        // Albums section (40 albums grid)
        report.AddScenario(host.MeasurePageSwitch(
            "TabSwitch",
            "LocalLibrary -> Albums (40 cards)",
            () => host.LocalLibrary.SelectedSectionIndex = (int)LocalLibrarySection.Albums));
        host.SettleAsyncTasks(200);
        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "LocalLibrary Albums Grid (40)",
            host.FindActivePageScrollViewer(),
            frames: 50));

        // Artists section (30 artists)
        report.AddScenario(host.MeasurePageSwitch(
            "TabSwitch",
            "LocalLibrary -> Artists (30)",
            () => host.LocalLibrary.SelectedSectionIndex = (int)LocalLibrarySection.Artists));
        host.SettleAsyncTasks(200);
        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "LocalLibrary Artists List (30)",
            host.FindActivePageScrollViewer(),
            frames: MediumScrollFrames));

        // Songs section (600 tracks virtualized)
        report.AddScenario(host.MeasurePageSwitch(
            "TabSwitch",
            "LocalLibrary -> Songs (600 tracks)",
            () => host.LocalLibrary.SelectedSectionIndex = (int)LocalLibrarySection.Songs));
        host.SettleAsyncTasks(220);
        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "LocalLibrary Songs List (600)",
            host.FindActivePageScrollViewer(),
            frames: StandardScrollFrames));

        // Folders section
        report.AddScenario(host.MeasurePageSwitch(
            "TabSwitch",
            "LocalLibrary -> Folders",
            () => host.LocalLibrary.SelectedSectionIndex = (int)LocalLibrarySection.Folders));
        host.SettleAsyncTasks(150);

        // Playlists section + open manual playlist detail (80 tracks)
        report.AddScenario(host.MeasurePageSwitch(
            "TabSwitch",
            "LocalLibrary -> Playlists (6)",
            () => host.LocalLibrary.SelectedSectionIndex = (int)LocalLibrarySection.Playlists));
        host.SettleAsyncTasks(180);

        var firstLocalPlaylist = host.LocalLibrary.ManualPlaylists.FirstOrDefault();
        if (firstLocalPlaylist is not null)
        {
            report.AddScenario(host.MeasurePageSwitch(
                "DeepJump",
                "LocalLibrary -> ManualPlaylist Detail (80)",
                () =>
                {
                    _ = host.LocalLibrary.OpenPlaylistCommand.ExecuteAsync(firstLocalPlaylist);
                }));
            host.SettleAsyncTasks(180);
            report.AddScenario(host.MeasureScroll(
                "Scroll",
                "LocalLibrary Playlist Detail (80)",
                host.FindActivePageScrollViewer(),
                frames: MediumScrollFrames));
            host.LocalLibrary.GoBackCommand.Execute(null);
            host.PumpFrame();
        }

        host.LocalLibrary.SelectedSectionIndex = (int)LocalLibrarySection.Overview;
        host.PumpFrame();

        report.AddCheckpoint(PerfReportBuilder.CaptureCheckpoint(
            "02. After Daily+History+Local", host.ImageLoaderInstance, measureAfterGc: false));

        // ─── 4. Discover View ───
        report.AddScenario(host.MeasurePageSwitch(
            "ColdSwitch",
            "-> DiscoverView (6 TopCards + 60 Playlists + 8 Ranks)",
            () => host.Navigation.NavigateRoot(host.Discover)));
        host.SettleAsyncTasks(180);

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "Discover Main Vertical",
            host.FindActivePageScrollViewer(sv => sv.Name != "PlaylistsScrollViewer"),
            frames: StandardScrollFrames));

        var discoverPlaylistsScroll = host.Window.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault(sv => sv.Name == "PlaylistsScrollViewer" && sv.IsEffectivelyVisible);
        if (discoverPlaylistsScroll is not null)
        {
            report.AddScenario(host.MeasureHorizontalScroll(
                "Scroll",
                "Discover Playlists Horizontal (60)",
                discoverPlaylistsScroll,
                frames: MediumScrollFrames));
        }

        // ─── 5. Rank View + Drill-down Detail ───
        report.AddScenario(host.MeasurePageSwitch(
            "ColdSwitch",
            "-> RankView (24 Ranks / 3 Sections)",
            () => host.Navigation.Navigate(host.Rank)));
        host.SettleAsyncTasks(150);

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "RankView Overview (24)",
            host.FindActivePageScrollViewer(),
            frames: 30));

        var firstRank = host.Rank.Ranks.First();
        report.AddScenario(host.MeasurePageSwitch(
            "DeepJump",
            "RankView -> Rank Detail (200 songs)",
            () =>
            {
                host.Rank.SelectedRank = firstRank;
                host.Rank.SelectedRankSongs.Clear();
                host.Rank.SelectedRankSongs.AddRange(DesktopPerfSeeder.BuildSongs(200, host.Covers, "榜单", seedOffset: 700));
                host.Rank.IsShowingSongs = true;
            }));
        host.SettleAsyncTasks(120);

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "RankView Song Detail (200)",
            host.FindActivePageScrollViewer(),
            frames: 50));

        host.Rank.IsShowingSongs = false;
        host.Navigation.GoBack();
        host.PumpFrame();

        // ─── 6. User Cloud View ───
        report.AddScenario(host.MeasurePageSwitch(
            "ColdSwitch",
            "-> UserCloudView (300 songs)",
            () => host.Navigation.NavigateRoot(host.UserCloud)));
        host.SettleAsyncTasks(120);

        // UserCloudView runs LoadCloudCommand on attach, which clears Songs when offline/unauthenticated.
        // Re-populate the 300 songs after attach so the virtualized SongCollectionDetailView scroll is exercised.
        if (host.UserCloud.Songs.Count == 0)
        {
            host.UserCloud.IsLoading = false;
            host.UserCloud.ClearLoadError();
            host.UserCloud.Songs.AddRange(DesktopPerfSeeder.BuildSongs(300, host.Covers, "云盘", seedOffset: 100));
            host.PumpFrame();
        }

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "UserCloudView (300 songs)",
            host.FindActivePageScrollViewer(),
            frames: StandardScrollFrames));

        // ─── 7. MyPlaylists View (Sidebar Playlist Switch) ───
        report.AddScenario(host.MeasurePageSwitch(
            "ColdSwitch",
            "-> MyPlaylistsView (300 songs)",
            () =>
            {
                host.MyPlaylists.SelectedPlaylist = host.MyPlaylists.Items[0];
                host.MyPlaylists.IsShowingSongs = true;
                host.Navigation.Navigate(host.MyPlaylists);
            }));
        host.SettleAsyncTasks(120);

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "MyPlaylistsView Song List (300)",
            host.FindActivePageScrollViewer(),
            frames: StandardScrollFrames));

        // ─── 8. Deep Jumps (OnlineCollectionDetail, Singer, DiscoverTag) ───
        var collectionVm = host.CollectionDetailFactory.CreatePlaylist(new SearchPlaylistItem
        {
            ListId = 9001,
            GlobalId = "perf_col_1",
            Name = "在线精选合集",
            CreatorName = "KA Music",
            SongCount = 300,
            Cover = host.Covers.GetRemoteCoverUrl(7)
        });
        DesktopPerfSeeder.SeedOnlineCollectionDetail(collectionVm, host.Covers);

        report.AddScenario(host.MeasurePageSwitch(
            "DeepJump",
            "-> OnlineCollectionDetail (300 songs)",
            () => host.Navigation.NavigateTransient(collectionVm)));
        host.SettleAsyncTasks(120);

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "OnlineCollectionDetail (300)",
            host.FindActivePageScrollViewer(),
            frames: 50));

        report.AddScenario(host.MeasurePageSwitch(
            "DeepJump",
            "<- Back from OnlineCollectionDetail",
            () => host.Navigation.GoBack()));

        // Singer View (300 songs + 36 albums)
        var singerVm = host.SingerFactory.Create("1000", "周杰伦");
        host.SettleAsyncTasks(80);
        DesktopPerfSeeder.SeedSinger(singerVm, host.Covers);

        report.AddScenario(host.MeasurePageSwitch(
            "DeepJump",
            "-> SingerView (300 songs + 36 albums)",
            () => host.Navigation.NavigateTransient(singerVm)));
        host.SettleAsyncTasks(120);

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "SingerView Songs (300)",
            host.FindActivePageScrollViewer(),
            frames: MediumScrollFrames));

        report.AddScenario(host.MeasurePageSwitch(
            "TabSwitch",
            "SingerView Songs -> Albums (36)",
            () =>
            {
                singerVm.IsAlbumBrowserVisible = true;
                singerVm.IsAlbumDetailVisible = false;
            }));
        host.SettleAsyncTasks(120);

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "SingerView Albums Grid (36)",
            host.FindActivePageScrollViewer(),
            frames: MediumScrollFrames));

        report.AddScenario(host.MeasurePageSwitch(
            "DeepJump",
            "<- Back from SingerView",
            () => host.Navigation.GoBack()));

        // DiscoverTag View (60 playlists)
        var tagVm = host.DiscoverTagFactory.Create();
        host.SettleAsyncTasks(80);
        DesktopPerfSeeder.SeedDiscoverTag(tagVm, host.Covers);

        report.AddScenario(host.MeasurePageSwitch(
            "DeepJump",
            "-> DiscoverTagView (60 playlists)",
            () => host.Navigation.NavigateTransient(tagVm)));
        host.SettleAsyncTasks(120);

        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "DiscoverTagView Playlists (60)",
            host.FindActivePageScrollViewer(),
            frames: MediumScrollFrames));

        host.Navigation.GoBack();
        host.PumpFrame();

        report.AddCheckpoint(PerfReportBuilder.CaptureCheckpoint(
            "03. After Online+DeepJumps", host.ImageLoaderInstance, measureAfterGc: false));

        // ─── 9. Settings View (All Categories) + EQ Settings ───
        report.AddScenario(host.MeasurePageSwitch(
            "ColdSwitch",
            "-> SettingView",
            () => host.MainVm.OpenSettings("general")));
        host.SettleAsyncTasks(100);

        report.AddScenario(host.MeasureActionFrames(
            "TabSwitch",
            "SettingView Cycle All Categories + Lyric Tabs",
            "general/appearance/playback/shortcuts/lyrics(2)/account/about",
            step =>
            {
                var cats = host.Settings.Categories;
                if (step < cats.Length)
                {
                    host.Settings.SelectedCategory = cats[step];
                }
                else
                {
                    host.Settings.SelectedCategory = cats.First(c => c.Id == "lyrics");
                    var lyricIdx = (step - cats.Length) % host.Settings.LyricSections.Length;
                    host.Settings.SelectedLyricSection = host.Settings.LyricSections[lyricIdx];
                }
            },
            frames: host.Settings.Categories.Length + host.Settings.LyricSections.Length));

        // Scroll Appearance section (heavy controls/cards)
        host.Settings.SelectedCategory = host.Settings.Categories.First(c => c.Id == "appearance");
        host.PumpFrame();
        var settingScroll = host.Window.GetVisualDescendants().OfType<SettingView>().FirstOrDefault()
                                ?.FindControl<ScrollViewer>("ContentScroll")
                            ?? host.FindActivePageScrollViewer();
        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "SettingView Appearance",
            settingScroll,
            frames: 30));

        // EQ Settings View + Curve redraw
        report.AddScenario(host.MeasurePageSwitch(
            "DeepJump",
            "SettingView -> EqSettingsView",
            () => host.Navigation.Navigate(host.EqSettings)));
        host.PumpFrame();

        report.AddScenario(host.MeasureActionFrames(
            "Interactive",
            "EqSettingsView 10-Band Curve Drag",
            "Live EqualizerCurveControl redraw",
            step =>
            {
                if (host.EqSettings.Bands.Count > 0)
                {
                    var band = host.EqSettings.Bands[step % host.EqSettings.Bands.Count];
                    band.Value = (float)(Math.Sin(step * 0.45) * 9.0);
                }
            },
            frames: 24));

        host.Navigation.GoBack();
        host.PumpFrame();

        // ─── 10. Search Overlay Palette ───
        host.Navigation.NavigateRoot(host.DailyRecommend);
        host.PumpFrame();

        report.AddScenario(host.MeasurePageSwitch(
            "Overlay",
            "Open SearchPalette (200 songs + 3 tabs)",
            () => host.Search.IsOpen = true));
        host.SettleAsyncTasks(100);

        var searchOverlay = host.Window.GetVisualDescendants().OfType<SearchOverlayContent>().FirstOrDefault();
        var searchSongScroll = searchOverlay?.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(sv => sv.IsEffectivelyVisible && sv.Extent.Height > sv.Viewport.Height);
        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "SearchPalette Songs (200)",
            searchSongScroll,
            frames: MediumScrollFrames));

        report.AddScenario(host.MeasureActionFrames(
            "TabSwitch",
            "SearchPalette Tab Cycle (Song/Playlist/Album/Singer)",
            "4 search tabs x 2 passes (pre-seeded offline results)",
            step => host.Search.CurrentSearchType = (SearchType)(step % 4),
            frames: 8));

        host.Search.CurrentSearchType = SearchType.Playlist;
        host.PumpFrame();
        var searchPlScroll = searchOverlay?.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(sv => sv.IsEffectivelyVisible && sv.Extent.Height > sv.Viewport.Height);
        report.AddScenario(host.MeasureScroll(
            "Scroll",
            "SearchPalette Playlists Grid (40)",
            searchPlScroll,
            frames: 30));

        host.Search.CurrentSearchType = SearchType.Song;
        host.Search.IsOpen = false;
        host.PumpFrame();

        // ─── 11. Playback Queue Drawer (200 songs) ───
        var drawerHost = host.Window.FindControl<VelaDrawerHost>("DrawerHost");
        if (drawerHost is not null)
        {
            report.AddScenario(host.MeasurePageSwitch(
                "Overlay",
                "Open PlaybackQueue Drawer (200 songs)",
                () =>
                {
                    var queueControl = new PlaybackQueueControl { DataContext = host.MainVm };
                    _ = drawerHost.ShowAsync(queueControl, new VelaDrawerOptions
                    {
                        Title = "播放列表",
                        Side = VelaDrawerSide.Right,
                        Width = 380,
                        Material = host.MainVm.BottomPlaybackBarMaterial == VelaSurfaceMaterial.Solid
                            ? VelaSurfaceMaterial.Solid
                            : VelaSurfaceMaterial.Frosted,
                        ShowHeader = true,
                        WrapInScrollViewer = false,
                        BodyPadding = new Thickness(0),
                        CloseOnBackdropClick = true
                    });
                }));
            host.SettleAsyncTasks(100);

            var queueControlVis = drawerHost.GetVisualDescendants().OfType<PlaybackQueueControl>().FirstOrDefault();
            var queueScroll = queueControlVis?.GetVisualDescendants().OfType<ScrollViewer>()
                .FirstOrDefault(sv => sv.IsEffectivelyVisible);
            report.AddScenario(host.MeasureScroll(
                "Scroll",
                "PlaybackQueue Drawer (200 songs)",
                queueScroll,
                frames: MediumScrollFrames));

            drawerHost.Close();
            host.PumpFrame();
        }

        // ─── 12. NowPlayingView (Standard KRC + Pendolo 2D) ───
        host.NowPlaying.FoliaBackgroundMode = FoliaVisualizerBackgroundMode.BlurredCover;
        host.NowPlaying.SelectedThemePreset = NowPlayingThemePreset.Standard;

        report.AddScenario(host.MeasurePageSwitch(
            "Overlay",
            "Open NowPlayingView (Standard + BlurredCover)",
            () => host.NowPlaying.OpenCommand.Execute(null),
            settleFrames: 4));
        host.SettleAsyncTasks(400);

        report.AddScenario(host.MeasureActionFrames(
            "Animation",
            "NowPlaying Standard KRC Word-by-Word Lyrics",
            "80 lines x 12 words, 60 frames advancing 12s",
            step =>
            {
                var sec = 0.5 + step * 0.2;
                host.Player.CurrentPositionSeconds = sec;
                host.Lyrics.SyncLyrics(sec * 1000.0);
            },
            frames: StandardScrollFrames,
            warmupFrames: 4));

        report.AddScenario(host.MeasurePageSwitch(
            "ThemeSwitch",
            "NowPlaying Standard -> Pendolo (Skia 2D)",
            () => host.NowPlaying.SelectedThemePreset = NowPlayingThemePreset.Pendolo,
            settleFrames: 4));
        host.SettleAsyncTasks(120);

        report.AddScenario(host.MeasureActionFrames(
            "Animation",
            "NowPlaying Pendolo 2D Visualizer + Lyrics",
            "40 frames advancing 8s",
            step =>
            {
                var sec = 14.0 + step * 0.2;
                host.Player.CurrentPositionSeconds = sec;
                host.Lyrics.SyncLyrics(sec * 1000.0);
            },
            frames: MediumScrollFrames,
            warmupFrames: 4));

        report.AddScenario(host.MeasurePageSwitch(
            "Overlay",
            "Close NowPlayingView",
            () => host.NowPlaying.CloseCommand.Execute(null),
            settleFrames: 4));
        host.NowPlaying.SelectedThemePreset = NowPlayingThemePreset.Standard;
        host.PumpFrame();

        // ─── 13. Warm KeepAlive Re-Switch Loop ───
        PageViewModelBase[] hotPages =
        [
            host.DailyRecommend,
            host.History,
            host.LocalLibrary,
            host.Discover,
            host.UserCloud,
            host.MyPlaylists,
            host.Settings
        ];

        report.AddScenario(host.MeasureActionFrames(
            "WarmSwitch",
            "KeepAlive Hot Page Switch (7 pages x 3 rounds)",
            "VelaNavigationView PageCacheMode=KeepAlive",
            step =>
            {
                var target = hotPages[step % hotPages.Length];
                if (ReferenceEquals(target, host.Settings) || ReferenceEquals(target, host.MyPlaylists))
                    host.Navigation.Navigate(target);
                else
                    host.Navigation.NavigateRoot(target);
            },
            frames: hotPages.Length * 3,
            warmupFrames: hotPages.Length));

        host.Navigation.NavigateRoot(host.DailyRecommend);
        host.PumpFrame();

        report.AddCheckpoint(PerfReportBuilder.CaptureCheckpoint(
            "04. End of Full Journey (Pre/Post GC)", host.ImageLoaderInstance, measureAfterGc: true));

        return report;
    }

    private static string RunMemorySoakTest()
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Memory Soak & Leak Check (3 Consecutive Full-App Tours, LiquidGlass)");
        sb.AppendLine();
        sb.AppendLine("| Tour Stage | PageDeck Cached Views | Heap MB (Pre-GC) | Heap MB (Post-GC) | Delta vs Baseline MB | WorkingSet MB | Img Encoded MB | Img Cover MB | GC (0/1/2) |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :---: |");

        using var host = new DesktopPerfHost(PlaybackBarMaterial.LiquidGlass);
        host.History.SelectedRangeIndex = 3;
        _ = host.History.RefreshAsync();
        _ = host.LocalLibrary.LoadLocalLibraryCommand.ExecuteAsync(null);
        host.SettleAsyncTasks(300);

        // Warmup tour 0 so caches and KeepAlive pages reach steady-state baseline.
        RunOneTourPass(host);
        var baseline = PerfReportBuilder.CaptureCheckpoint("Baseline (After Warmup Tour 0)", host.ImageLoaderInstance, measureAfterGc: true);
        AppendSoakRow(sb, baseline, baseline.ManagedAfterGcMb, host.GetPageDeckChildCount());

        for (var pass = 1; pass <= 3; pass++)
        {
            RunOneTourPass(host);
            var cp = PerfReportBuilder.CaptureCheckpoint($"After Tour Pass {pass}", host.ImageLoaderInstance, measureAfterGc: true);
            AppendSoakRow(sb, cp, baseline.ManagedAfterGcMb, host.GetPageDeckChildCount());
        }

        // Also test memory trim behavior (simulating minimize-to-tray / background pressure).
        host.ImageLoaderInstance.TrimMemory(MemoryTrimSeverity.Moderate);
        var postTrim = PerfReportBuilder.CaptureCheckpoint("After ImageCache TrimMemory(Moderate)", host.ImageLoaderInstance, measureAfterGc: true);
        AppendSoakRow(sb, postTrim, baseline.ManagedAfterGcMb, host.GetPageDeckChildCount());

        return sb.ToString();
    }

    private static void RunOneTourPass(DesktopPerfHost host)
    {
        PageViewModelBase[] roots =
        [
            host.DailyRecommend,
            host.History,
            host.LocalLibrary,
            host.Discover,
            host.UserCloud
        ];

        foreach (var page in roots)
        {
            host.Navigation.NavigateRoot(page);
            host.PumpFrame();
            var sv = host.FindActivePageScrollViewer();
            if (sv is not null && sv.Extent.Height > sv.Viewport.Height + 50)
            {
                sv.Offset = new Vector(0, Math.Min(600, sv.Extent.Height - sv.Viewport.Height));
                host.PumpFrame();
                sv.Offset = new Vector(0, 0);
                host.PumpFrame();
            }
        }

        // Transient detail pages push + pop (must dispose cleanly!)
        var col = host.CollectionDetailFactory.CreatePlaylist(new SearchPlaylistItem
        {
            ListId = 9999,
            GlobalId = "soak_col",
            Name = "Soak 合集",
            Cover = host.Covers.GetRemoteCoverUrl(3)
        });
        DesktopPerfSeeder.SeedOnlineCollectionDetail(col, host.Covers);
        host.Navigation.NavigateTransient(col);
        host.PumpFrame();
        host.Navigation.GoBack();
        host.PumpFrame();

        var singer = host.SingerFactory.Create("1000", "周杰伦");
        DesktopPerfSeeder.SeedSinger(singer, host.Covers);
        host.Navigation.NavigateTransient(singer);
        host.PumpFrame();
        host.Navigation.GoBack();
        host.PumpFrame();

        // Overlay open + close
        host.Search.IsOpen = true;
        host.PumpFrame();
        host.Search.IsOpen = false;
        host.PumpFrame();

        // NowPlaying open + 6 frames + close
        host.NowPlaying.SelectedThemePreset = NowPlayingThemePreset.Standard;
        host.NowPlaying.OpenCommand.Execute(null);
        for (var i = 0; i < 6; i++)
        {
            host.Player.CurrentPositionSeconds = 1.0 + i * 0.4;
            host.PumpFrame();
        }

        host.NowPlaying.CloseCommand.Execute(null);
        host.PumpFrame();

        host.Navigation.NavigateRoot(host.DailyRecommend);
        host.PumpFrame();
    }

    private static void AppendSoakRow(StringBuilder sb, MemoryCheckpoint cp, double baselinePostGcMb, int pageDeckChildren)
    {
        var delta = cp.ManagedAfterGcMb - baselinePostGcMb;
        var sign = delta >= 0 ? "+" : "";
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {cp.Label} | {pageDeckChildren} | {cp.ManagedMb:F2} | {cp.ManagedAfterGcMb:F2} | {sign}{delta:F2} | {cp.WorkingSetMb:F2} | {cp.ImageEncodedMb:F2} | {cp.ImageDecodedCoverMb:F2} | {cp.Gen0Total}/{cp.Gen1Total}/{cp.Gen2Total} |"));
    }

    private static string BuildComparisonMarkdown(
        double processColdStartupMs,
        bool warmupWindowCollected,
        PerfReportBuilder liquid,
        PerfReportBuilder solid,
        string soakMarkdown)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# KA Music Desktop Headless Performance Report");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Generated (UTC)**: `{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Runtime**: `{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}` / `{System.Runtime.InteropServices.RuntimeInformation.OSDescription}` ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine("- **Renderer**: Avalonia Headless + **CPU Skia (`UseHeadlessDrawing = false`, 1-frame `ForceRenderTimerTick(1) + GetLastRenderedFrame`)**, Window `1160x760`, `ReducedMotion = false`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Process-Cold First MainWindow Frame (incl. JIT/Shader compile)**: `{processColdStartupMs:F2} ms` | **Warmup MainWindow Collected After Dispose+GC**: `{warmupWindowCollected}`");
        sb.AppendLine("- **Dataset**: 600 local SQLite tracks / 40 albums / 30 artists / 6 manual playlists + 320 history events (70d) + 60 daily + 60 discover playlists + 300 cloud + 300 online playlist + 300 collection + 300 singer + 200 search + 200 queue + 80 KRC lyric lines + 48 procedural 256×256 PNG covers");
        sb.AppendLine();

        sb.AppendLine("## Side-by-Side Comparison: `LiquidGlass` vs `Solid` Bottom Bar");
        sb.AppendLine();
        sb.AppendLine("| Category | Scenario | LiquidGlass Avg ms | Solid Avg ms | Delta ms | LiquidGlass P95 ms | Solid P95 ms | LiquidGlass Est FPS | Solid Est FPS | LiquidGlass Alloc KB/f |");
        sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

        var solidByName = solid.Scenarios.ToDictionary(s => (s.Category, s.Name));
        foreach (var lg in liquid.Scenarios)
        {
            if (!solidByName.TryGetValue((lg.Category, lg.Name), out var so))
                continue;

            var delta = lg.AvgMs - so.AvgMs;
            var sign = delta >= 0 ? "+" : "";
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {lg.Category} | {lg.Name} | {lg.AvgMs:F2} | {so.AvgMs:F2} | {sign}{delta:F2} | {lg.P95Ms:F2} | {so.P95Ms:F2} | {lg.EstFps:F1} | {so.EstFps:F1} | {lg.AllocKbPerFrame:F1} |"));
        }

        sb.AppendLine();
        sb.AppendLine(liquid.ToMarkdown());
        sb.AppendLine();
        sb.AppendLine(solid.ToMarkdown());
        sb.AppendLine();
        sb.AppendLine(soakMarkdown);
        return sb.ToString();
    }

    private static string ResolveReportOutputPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "KugouMusic.NET.slnx")))
            dir = dir.Parent;

        var repoRoot = dir?.FullName ?? AppContext.BaseDirectory;
        return Path.Combine(repoRoot, "artifacts", "desktop-perf", "headless-perf-report.md");
    }

    [AvaloniaFact]
    [Trait("Category", "Regression")]
    public void NowPlaying_DisablesIdleBackdropBlur_AndPendoloCachesDialTickGeometries()
    {
        var pendolo = new PendoloVisualizerControl();
        var first = pendolo.GetDialTickGeometries(319.201);
        var second = pendolo.GetDialTickGeometries(319.204);
        Assert.Same(first.MajorTicks, second.MajorTicks);
        Assert.Same(first.MinorTicks, second.MinorTicks);
        Assert.Same(first.InnerEvenTicks, second.InnerEvenTicks);
        Assert.Same(first.InnerOddTicks, second.InnerOddTicks);
        Assert.Equal(1, pendolo.CachedDialGeometryCount);

        var resized = pendolo.GetDialTickGeometries(400.0);
        Assert.NotSame(first.MajorTicks, resized.MajorTicks);
        Assert.Equal(2, pendolo.CachedDialGeometryCount);

        for (var i = 0; i < 16; i++)
            _ = pendolo.GetDialTickGeometries(200.0 + i * 10.0);

        Assert.InRange(pendolo.CachedDialGeometryCount, 1, 8);

        using var host = new DesktopPerfHost(PlaybackBarMaterial.LiquidGlass);
        host.NowPlaying.SelectedThemePreset = NowPlayingThemePreset.Standard;
        host.NowPlaying.OpenCommand.Execute(null);
        host.PumpFrame();
        host.PumpFrame();

        var nowPlayingView = host.Window.GetVisualDescendants().OfType<NowPlayingView>().Single();
        var visibleGlassCards = nowPlayingView.GetVisualDescendants().OfType<VelaGlassCard>().ToList();
        Assert.NotEmpty(visibleGlassCards);
        Assert.All(visibleGlassCards, card => Assert.False(card.BlurBackground));

        var glassMenus = nowPlayingView.GetVisualDescendants().OfType<VelaGlassMenu>().ToList();
        Assert.NotEmpty(glassMenus);
        Assert.All(glassMenus, menu =>
        {
            Assert.False(menu.IsOpen);
            Assert.False(menu.BlurBackground);
            Assert.Equal(16.0, menu.BlurRadius);
        });

        // Opening a glass menu enables its 16px backdrop blur on demand.
        var firstMenu = glassMenus[0];
        firstMenu.Open();
        host.PumpFrame();
        Assert.True(firstMenu.BlurBackground);
        firstMenu.Close();
        host.PumpFrame();
        Assert.False(firstMenu.BlurBackground);

        // Full-screen NowPlayingView occludes AppNav after the 320ms open fade and restores it immediately on close.
        var appNav = host.Window.FindControl<VelaNavigationView>("AppNav")!;
        var waitedMs = 0;
        while (appNav.IsVisible && waitedMs < 1500)
        {
            host.SettleAsyncTasks(50);
            host.PumpFrame();
            waitedMs += 50;
        }
        Assert.False(appNav.IsVisible);

        host.NowPlaying.CloseCommand.Execute(null);
        host.PumpFrame();
        Assert.True(appNav.IsVisible);
    }

    private static bool WaitForCollection<T>(WeakReference<T> weakRef, int maxWaitMs = 2000) where T : class
    {
        var waitedMs = 0;
        while (true)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            for (var i = 0; i < 3; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            if (!weakRef.TryGetTarget(out _))
                return true;

            if (waitedMs >= maxWaitMs)
                return false;

            Thread.Sleep(100);
            waitedMs += 100;
        }
    }

    private static void WaitForHostGc(DesktopPerfHost host, Func<bool> condition, int maxWaitMs)
    {
        var waitedMs = 0;
        while (true)
        {
            ForceFullGc();
            if (condition() || waitedMs >= maxWaitMs)
                return;

            host.SettleAsyncTasks(100);
            host.PumpFrame();
            waitedMs += 100;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (double StartupFirstFrameMs, WeakReference<MainWindow> WindowRef) RunWarmupWindow()
    {
        using var warmupHost = new DesktopPerfHost(PlaybackBarMaterial.LiquidGlass);
        return (warmupHost.StartupFirstFrameMs, new WeakReference<MainWindow>(warmupHost.Window));
    }

    [AvaloniaFact]
    [Trait("Category", "Regression")]
    public void SongListAndQueue_RecycleRowControlsWithoutReinstantiation_AndMainWindowIsCollected()
    {
        var mainWindowRef = RunRowRecyclingChecks();

        // Verify MainWindow is GC-collected after Close() and Dispose() once brief startup async tasks settle.
        Assert.True(
            WaitForCollection(mainWindowRef, maxWaitMs: 2000),
            "MainWindow should be garbage-collected after Close() and Dispose().");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference<MainWindow> RunRowRecyclingChecks()
    {
        using var host = new DesktopPerfHost(PlaybackBarMaterial.Solid);
        var mainWindowRef = new WeakReference<MainWindow>(host.Window);

        // 1. Verify SongCollectionDetailView (MyPlaylists, 300 songs) recycles SongListItemControl instances in-place.
        host.Navigation.Navigate(host.MyPlaylists);
        host.SettleAsyncTasks(120);
        for (var i = 0; i < 4; i++) host.PumpFrame();

        var songList = host.Window.GetVisualDescendants().OfType<ListBox>()
            .First(lb => lb.IsEffectivelyVisible && lb.ItemCount >= 100);
        var songSv = host.FindActivePageScrollViewer()!;

        var seenSongRows = new HashSet<SongListItemControl>(ReferenceEqualityComparer.Instance);
        foreach (var c in songList.GetRealizedContainers())
            foreach (var row in c.GetVisualDescendants().OfType<SongListItemControl>())
                seenSongRows.Add(row);

        var preparedSongRows = 0;
        var newSongRowsDuringScroll = 0;
        songList.ContainerPrepared += (_, e) =>
        {
            preparedSongRows++;
            var row = e.Container.GetVisualDescendants().OfType<SongListItemControl>().FirstOrDefault();
            if (row is null || !seenSongRows.Add(row))
                return;
            newSongRowsDuringScroll++;
        };

        for (var w = 1; w <= 3; w++)
        {
            songSv.Offset = new Vector(0, w * 140);
            host.PumpFrame();
        }

        preparedSongRows = 0;
        newSongRowsDuringScroll = 0;
        long totalSongAlloc = 0;
        for (var i = 0; i < 30; i++)
        {
            songSv.Offset = new Vector(0, (i + 4) * 140);
            totalSongAlloc += host.PumpFrame().AllocatedBytes;
        }

        var avgSongAllocKb = totalSongAlloc / 30.0 / 1024.0;
        output.WriteLine($"[RECYCLE-SONG] prepared={preparedSongRows}, newRows={newSongRowsDuringScroll}, poolSize={seenSongRows.Count}, avgAlloc={avgSongAllocKb:F1}KB/f");
        Assert.True(seenSongRows.Count >= 5, $"Expected realized SongListItemControl pool >= 5, got {seenSongRows.Count}");
        Assert.True(preparedSongRows >= 40, $"Expected >= 40 recycled prepares, got {preparedSongRows}");
        Assert.True(newSongRowsDuringScroll <= 2, $"Expected recycled SongListItemControls without rebuilds, got {newSongRowsDuringScroll} new instances");
        Assert.True(avgSongAllocKb < 1050.0, $"Expected song scroll alloc < 1050 KB/f after recycling (was ~1330 KB/f), got {avgSongAllocKb:F1} KB/f");

        // 2. Verify HistoryView TimelineList recycles SongListItemControl across day headers & song rows.
        host.Navigation.NavigateRoot(host.History);
        host.SettleAsyncTasks(120);
        for (var i = 0; i < 4; i++) host.PumpFrame();

        var histList = host.Window.GetVisualDescendants().OfType<ListBox>()
            .First(lb => lb.IsEffectivelyVisible && lb.Name == "TimelineList");
        var histSv = host.FindActivePageScrollViewer()!;
        for (var w = 1; w <= 3; w++)
        {
            histSv.Offset = new Vector(0, w * 140);
            host.PumpFrame();
        }

        var seenHistRows = new HashSet<SongListItemControl>(ReferenceEqualityComparer.Instance);
        foreach (var c in histList.GetRealizedContainers())
            foreach (var row in c.GetVisualDescendants().OfType<SongListItemControl>())
                seenHistRows.Add(row);

        var newHistRows = 0;
        histList.ContainerPrepared += (_, e) =>
        {
            var row = e.Container.GetVisualDescendants().OfType<SongListItemControl>().FirstOrDefault();
            if (row is not null && seenHistRows.Add(row))
                newHistRows++;
        };

        long totalHistAlloc = 0;
        for (var i = 0; i < 25; i++)
        {
            histSv.Offset = new Vector(0, (i + 4) * 140);
            totalHistAlloc += host.PumpFrame().AllocatedBytes;
        }

        var avgHistAllocKb = totalHistAlloc / 25.0 / 1024.0;
        output.WriteLine($"[RECYCLE-HISTORY] newRows={newHistRows}, poolSize={seenHistRows.Count}, avgAlloc={avgHistAllocKb:F1}KB/f");
        Assert.True(seenHistRows.Count >= 5, $"Expected realized History SongListItemControl pool >= 5, got {seenHistRows.Count}");
        Assert.True(newHistRows <= 3, $"Expected History Timeline to recycle row templates, got {newHistRows} new instances");

        // 3. Verify PlaybackQueueControl recycles QueueItemRoot Borders without rebuilds.
        var drawerHost = host.Window.FindControl<VelaDrawerHost>("DrawerHost")!;
        var queueCtrl = new PlaybackQueueControl { DataContext = host.MainVm };
        _ = drawerHost.ShowAsync(queueCtrl, new VelaDrawerOptions
        {
            Title = "播放列表",
            Side = VelaDrawerSide.Right,
            Width = 380,
            Material = VelaSurfaceMaterial.Solid,
            ShowHeader = true,
            WrapInScrollViewer = false,
            BodyPadding = new Thickness(0),
            CloseOnBackdropClick = true
        });
        host.SettleAsyncTasks(80);
        for (var i = 0; i < 4; i++) host.PumpFrame();

        var queueList = queueCtrl.FindControl<ListBox>("QueueListBox")!;
        var queueSv = queueCtrl.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.IsEffectivelyVisible);
        for (var w = 1; w <= 3; w++)
        {
            queueSv.Offset = new Vector(0, w * 140);
            host.PumpFrame();
        }

        var seenQueueRows = new HashSet<Border>(ReferenceEqualityComparer.Instance);
        foreach (var c in queueList.GetRealizedContainers())
            foreach (var row in c.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "QueueItemRoot"))
                seenQueueRows.Add(row);

        var newQueueRows = 0;
        queueList.ContainerPrepared += (_, e) =>
        {
            var row = e.Container.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "QueueItemRoot");
            if (row is not null && seenQueueRows.Add(row))
                newQueueRows++;
        };

        long totalQueueAlloc = 0;
        for (var i = 0; i < 25; i++)
        {
            queueSv.Offset = new Vector(0, (i + 4) * 140);
            totalQueueAlloc += host.PumpFrame().AllocatedBytes;
        }

        var avgQueueAllocKb = totalQueueAlloc / 25.0 / 1024.0;
        output.WriteLine($"[RECYCLE-QUEUE] newRows={newQueueRows}, poolSize={seenQueueRows.Count}, avgAlloc={avgQueueAllocKb:F1}KB/f");
        Assert.True(seenQueueRows.Count >= 5, $"Expected realized QueueItemRoot pool >= 5, got {seenQueueRows.Count}");
        Assert.True(newQueueRows <= 2, $"Expected PlaybackQueue to recycle QueueItemRoot borders, got {newQueueRows} new instances");
        Assert.True(avgQueueAllocKb < 1000.0, $"Expected queue scroll alloc < 1000 KB/f after recycling (was ~1330 KB/f), got {avgQueueAllocKb:F1} KB/f");

        drawerHost.Close();
        host.PumpFrame();
        return mainWindowRef;
    }
}
