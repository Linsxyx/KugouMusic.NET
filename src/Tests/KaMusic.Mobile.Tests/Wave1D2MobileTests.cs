using System.Globalization;
using System.Net.Http;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KaMusic.Mobile.Views.Extended;
using KaMusic.Mobile.Views.Player;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Vela.Avalonia;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class Wave1D2MobileTests
{
    [AvaloniaFact]
    public void LandscapeThemePickerUsesFourColumnVelaActionSheetWithoutTemplateOverride()
    {
        using var host = new Host();
        host.SetTrack();
        host.Shell.NowPlaying.SelectedThemePreset = NowPlayingThemePreset.Standard;
        host.Resize(844, 390);
        host.Sheet.Expand();
        host.Layout();

        var landscape = Assert.Single(host.View.GetVisualDescendants().OfType<MobileLandscapeView>());
        host.Click(landscape.GetControl<Button>("ThemePicker"));

        var actionSheet = Assert.Single(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        Assert.Equal(4, actionSheet.Columns);
        Assert.Contains(":grid", actionSheet.Classes);
        var grid = Assert.Single(actionSheet.GetVisualDescendants().OfType<UniformGrid>());
        Assert.Equal(4, grid.Columns);
        var cancel = Assert.Single(actionSheet.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_Cancel");
        Assert.Equal("取消", cancel.Content);
        host.Click(cancel);
        Assert.Empty(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
    }

    [AvaloniaTheory]
    [InlineData(VelaAccent.Green, false)]
    [InlineData(VelaAccent.Blue, false)]
    [InlineData(VelaAccent.Amber, false)]
    [InlineData(VelaAccent.Coral, true)]
    [InlineData(VelaAccent.Orange, true)]
    public void NonVioletAccentEliminatesVioletClashAcrossDiscoverAndPersonalFm(VelaAccent accent, bool isDark)
    {
        using var host = new Host();
        var theme = host.App.Styles.OfType<VelaTheme>().Single();
        var originalAccent = theme.Accent;
        var originalVariant = host.App.RequestedThemeVariant;
        try
        {
            host.App.RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
            theme.Accent = accent;
            var expected = VelaAccentPalettes.Get(accent, isDark);

            // Populate Discover with spotlight track and rank card
            var dailySong = new SongItem { Name = "精选曲目", Singer = "歌手", Hash = "spot-1" };
            host.Shell.DailyRecommend.Songs.Add(dailySong);
            var rankCard = new DiscoverRankCard { Name = "飙升榜", RankId = 6666 };
            rankCard.TopSongs.Add(new DiscoverRankSongPreview { Index = 1, Name = "榜首曲目" });
            host.Shell.Discover.RankCards.Add(rankCard);
            host.Layout();

            var discover = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDiscoverView>());
            var spotlight = discover.GetControl<Border>("DailySpotlight");
            var rankBadge = discover.GetControl<Border>("RankUpdateBadge");
            var rankLabel = discover.GetControl<TextBlock>("RankUpdateLabel");
            var dailyWash = discover.GetControl<Border>("DailyHeroAccentWash");

            Assert.Equal(expected.AccentSubtle, Assert.IsType<SolidColorBrush>(spotlight.Background).Color);
            Assert.Equal(expected.ControlOnSubtle, Assert.IsType<SolidColorBrush>(spotlight.BorderBrush).Color);
            Assert.Equal(expected.AccentSubtle, Assert.IsType<SolidColorBrush>(rankBadge.Background).Color);
            Assert.Equal(expected.AccentStrong, Assert.IsType<SolidColorBrush>(rankLabel.Foreground).Color);
            Assert.Equal(expected.Accent, Assert.IsType<SolidColorBrush>(dailyWash.Background).Color);

            // Switch to Personal FM tab and verify dynamic accent brushes
            host.Shell.SelectedTabIndex = 1;
            host.Layout();
            var fm = Assert.Single(host.View.GetVisualDescendants().OfType<MobilePersonalFmView>());
            var crateSpotlight = fm.GetControl<Border>("CrateAccentSpotlight");
            var fmLyric = fm.GetControl<TextBlock>("FmLyric");
            var channelHint = fm.GetControl<TextBlock>("ChannelTrackHint");

            Assert.Equal(expected.Accent, Assert.IsType<SolidColorBrush>(crateSpotlight.Background).Color);
            Assert.Equal(expected.AccentStrong, Assert.IsType<SolidColorBrush>(fmLyric.Foreground).Color);
            Assert.Equal(expected.AccentStrong, Assert.IsType<SolidColorBrush>(channelHint.Foreground).Color);
        }
        finally
        {
            theme.Accent = originalAccent;
            host.App.RequestedThemeVariant = originalVariant;
        }
    }

    [AvaloniaFact]
    public async Task CommentsSheetUsesVirtualizedItemsRepeaterWithoutHiddenImageProxies()
    {
        using var host = new Host();
        var token = TestContext.Current.CancellationToken;
        using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg"));
        using var buffer = new MemoryStream();
        await asset.CopyToAsync(buffer, token);
        var handler = new StaticImageHandler(buffer.ToArray());
        using var http = new HttpClient(handler);
        var previousLoader = ImageLoader.AsyncImageLoader;
        var cacheDir = Directory.CreateTempSubdirectory();

        try
        {
            using var loader = new BoundedDiskCachedWebImageLoader(cacheDir.FullName, TimeSpan.FromDays(1), http);
            ImageLoader.AsyncImageLoader = loader;

            var onlineSong = new SongItem
            {
                Name = "虚拟化评论测试",
                Singer = "测试歌手",
                Hash = "virt-cmt-1",
                AlbumAudioId = 99001
            };
            host.Shell.Player.CurrentPlayingSong = onlineSong;
            var comments = host.Shell.Comments;
            comments.OpenForSong(onlineSong);
            comments.IsLoading = false;
            comments.HasLoadedOnce = true;
            comments.StarComments.Clear();
            comments.Comments.Clear();

            comments.StarComments.Add(new CommentItemViewModel(
                new MusicCommentItem
                {
                    Id = 1,
                    CommentIdText = "1",
                    UserId = 10,
                    UserName = "歌手本人",
                    UserPic = "http://img.kugou.com/100/star.jpg",
                    Content = "谢谢大家",
                    IsStar = true
                },
                "sp-1",
                currentUserId: 100));

            for (var i = 1; i <= 150; i++)
            {
                comments.Comments.Add(new CommentItemViewModel(
                    new MusicCommentItem
                    {
                        Id = i + 10,
                        CommentIdText = (i + 10).ToString(CultureInfo.InvariantCulture),
                        UserId = 100 + i,
                        UserName = $"乐迷{i}",
                        UserPic = $"http://img.kugou.com/100/user{i}.jpg",
                        Content = $"第 {i} 条测试评论内容"
                    },
                    "sp-1",
                    currentUserId: 100));
            }
            comments.HasStarComments = true;
            comments.HasComments = true;

            host.Shell.OpenCommentsCommand.Execute(null);
            host.Layout();

            var sheet = Assert.Single(host.View.GetVisualDescendants().OfType<MobileSongCommentsSheet>());
            var starRepeater = sheet.GetControl<ItemsRepeater>("StarCommentsList");
            var commentsRepeater = sheet.GetControl<ItemsRepeater>("CommentsList");
            Assert.IsType<StackLayout>(starRepeater.Layout);
            Assert.IsType<StackLayout>(commentsRepeater.Layout);

            // Virtualization: 150 items must NOT realize all 150 visual rows at once
            var realizedAvatars = commentsRepeater.GetVisualDescendants().OfType<VelaAvatar>().ToArray();
            Assert.NotEmpty(realizedAvatars);
            Assert.True(realizedAvatars.Length < 40, $"Expected virtualized subset (<40) of 150 rows, got {realizedAvatars.Length}");

            // Zero hidden <Image IsVisible="False"> proxy elements outside VelaAvatar's own PART_Image template
            Assert.DoesNotContain(
                sheet.GetVisualDescendants().OfType<Image>(),
                img => img.FindAncestorOfType<VelaAvatar>() is null && !img.IsVisible);
            Assert.DoesNotContain(
                commentsRepeater.GetVisualDescendants().OfType<Image>(),
                img => img.FindAncestorOfType<VelaAvatar>() is null);

            // AvatarImageLoaderBehavior loads bitmap directly onto VelaAvatar.Source
            var firstAvatar = realizedAvatars[0];
            Assert.False(string.IsNullOrWhiteSpace(AvatarImageLoaderBehavior.GetSourceUrl(firstAvatar)));
            for (var i = 0; i < 100 && firstAvatar.Source is null; i++)
            {
                await Task.Delay(15, token);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.NotNull(firstAvatar.Source);
        }
        finally
        {
            ImageLoader.AsyncImageLoader = previousLoader;
            cacheDir.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ClearQueueRequiresConfirmationAndSupportsUndoSnapshotRestore()
    {
        using var host = new Host();
        var player = host.Shell.Player;
        var s1 = new SongItem { Name = "第一首", Singer = "A", Hash = "q-1" };
        var s2 = new SongItem { Name = "第二首", Singer = "B", Hash = "q-2" };
        var s3 = new SongItem { Name = "第三首", Singer = "C", Hash = "q-3" };
        player.PlaybackQueue.AddRange([s1, s2, s3]);
        player.CurrentPlayingSong = s2;

        host.Shell.OpenQueueCommand.Execute(null);
        host.Layout();

        var sheet = Assert.Single(host.View.GetVisualDescendants().OfType<MobilePlaybackQueueSheet>());
        var dialog = host.View.GetControl<VelaDialogHost>("DialogHost");
        var clearButton = sheet.GetControl<Button>("ClearQueueButton");

        // 1. Tapping Clear opens confirmation dialog and does NOT wipe queue immediately
        host.Click(clearButton);
        Assert.True(dialog.IsDialogOpen);
        Assert.Equal(3, player.DisplayPlaybackQueueCount);

        // 2. Canceling keeps queue intact
        host.Click(Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Content is "取消"));
        Assert.False(dialog.IsDialogOpen);
        Assert.Equal(3, player.DisplayPlaybackQueueCount);

        // 3. Confirming clears queue and reveals inline Undo banner
        host.Click(clearButton);
        Assert.True(dialog.IsDialogOpen);
        host.Click(Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Content is "清空"));
        Assert.False(dialog.IsDialogOpen);
        Assert.Equal(0, player.DisplayPlaybackQueueCount);

        var undoBanner = sheet.GetControl<Border>("UndoClearBanner");
        var undoButton = sheet.GetControl<Button>("UndoClearButton");
        Assert.True(undoBanner.IsEffectivelyVisible);
        Assert.True(undoButton.Bounds.Height >= 44);
        Assert.Contains("3", sheet.GetControl<TextBlock>("UndoClearText").Text);

        // 4. Tapping Undo restores all 3 songs and active song identity
        host.Click(undoButton);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
        host.Layout();

        Assert.False(undoBanner.IsVisible);
        Assert.Equal(3, player.DisplayPlaybackQueueCount);
        Assert.Equal(["q-1", "q-2", "q-3"], player.DisplayPlaybackQueue.Select(s => s.Hash).ToArray());
        Assert.Same(s2, player.CurrentPlayingSong);
    }

    [AvaloniaFact]
    public void InlineDialogsExposeCancelEmptyStatesAndBatchSearchFilter()
    {
        using var host = new Host();
        var dialogs = host.Shell.DialogManager;
        var sheetHost = host.View.GetControl<VelaBottomSheetHost>("SheetHost");
        var dialogHost = host.View.GetControl<VelaDialogHost>("DialogHost");

        // 1. AddToPlaylistDialogViewModel: empty state + Cancel button
        var addCancelled = false;
        var addVm = new AddToPlaylistDialogViewModel("夜曲", "周杰伦", null, [],
            _ => Task.CompletedTask, () => { addCancelled = true; dialogs.DismissDialog(); });
        Assert.True(dialogs.CreateDialog().WithContent(addVm).TryShow());
        host.Layout();
        Assert.Contains(sheetHost.GetVisualDescendants().OfType<VelaEmptyState>(), e => e.IsEffectivelyVisible);
        host.Click(Assert.Single(sheetHost.GetVisualDescendants().OfType<Button>(), b => b.Content is "取消"));
        Assert.True(addCancelled);
        Assert.False(sheetHost.IsSheetOpen);

        // 2. MultiPlaylistSelectionDialogViewModel: filter empty state + Cancel button
        var multiCancelled = false;
        var multiItem = new PlaylistDialogPlaylistItemViewModel { ListId = "1", Name = "晨跑歌单", Cover = "" };
        var multiVm = new MultiPlaylistSelectionDialogViewModel(2, [multiItem],
            _ => Task.CompletedTask, () => { multiCancelled = true; dialogs.DismissDialog(); });
        Assert.True(dialogs.CreateDialog().WithContent(multiVm).TryShow());
        host.Layout();
        multiVm.FilterText = "不存在的关键词";
        host.Layout();
        Assert.Contains(sheetHost.GetVisualDescendants().OfType<VelaEmptyState>(), e => e.IsEffectivelyVisible && e.Title == "没有匹配的歌单");
        host.Click(Assert.Single(sheetHost.GetVisualDescendants().OfType<Button>(), b => b.Content is "取消"));
        Assert.True(multiCancelled);
        Assert.False(sheetHost.IsSheetOpen);

        // 3. SongBatchActionDialogViewModel: search/filter TextBox + empty state + Cancel button
        var batchCancelled = false;
        var batchVm = new SongBatchActionDialogViewModel(
            [new SongItem { Name = "晴天", Singer = "周杰伦", Hash = "b1" }, new SongItem { Name = "稻香", Singer = "周杰伦", Hash = "b2" }],
            allowAddToPlaylist: true,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            () => { batchCancelled = true; dialogs.DismissDialog(); });
        Assert.True(dialogs.CreateDialog().WithContent(batchVm).TryShow());
        host.Layout();
        var filterBox = Assert.Single(sheetHost.GetVisualDescendants().OfType<TextBox>(), tb => tb.Name == "BatchSongFilter");
        filterBox.Text = "稻香";
        host.Layout();
        Assert.Equal("稻香", batchVm.FilterText);
        Assert.Single(batchVm.FilteredSongs);
        filterBox.Text = "无匹配内容";
        host.Layout();
        Assert.Contains(sheetHost.GetVisualDescendants().OfType<VelaEmptyState>(), e => e.IsEffectivelyVisible && e.Title == "没有匹配的歌曲");
        host.Click(Assert.Single(sheetHost.GetVisualDescendants().OfType<Button>(), b => b.Content is "取消"));
        Assert.True(batchCancelled);
        Assert.False(sheetHost.IsSheetOpen);

        var localLibrary = host.App.EnsureHeadlessPlaybackRootInitialized().Runtime.LocalLibrary;

        // 4. LocalMusicSearchDialogViewModel: prompt state + Cancel button
        var localCancelled = false;
        using var localVm = new LocalMusicSearchDialogViewModel(
            localLibrary,
            _ => Task.CompletedTask,
            () => { localCancelled = true; dialogs.DismissDialog(); });
        Assert.True(dialogs.CreateDialog().WithTitle("搜索本地音乐").WithContent(localVm).TryShow());
        host.Layout();
        Assert.Contains(dialogHost.GetVisualDescendants().OfType<VelaEmptyState>(), e => e.IsEffectivelyVisible);
        host.Click(Assert.Single(dialogHost.GetVisualDescendants().OfType<Button>(), b => b.Content is "取消"));
        Assert.True(localCancelled);

        // 5. TrackPlaylistSearchDialogViewModel: empty state + Cancel button
        var trackCancelled = false;
        using var trackVm = new TrackPlaylistSearchDialogViewModel(
            localLibrary,
            new SongItem { Name = "本地歌曲", Singer = "歌手", LocalTrackId = 42 },
            _ => Task.CompletedTask,
            () => { trackCancelled = true; dialogs.DismissDialog(); });
        Assert.True(dialogs.CreateDialog().WithTitle("所在歌单").WithContent(trackVm).TryShow());
        host.Layout();
        Dispatcher.UIThread.RunJobs();
        host.Layout();
        Assert.Contains(dialogHost.GetVisualDescendants().OfType<VelaEmptyState>(), e => e.IsEffectivelyVisible);
        host.Click(Assert.Single(dialogHost.GetVisualDescendants().OfType<Button>(), b => b.Content is "取消"));
        Assert.True(trackCancelled);
    }

    [AvaloniaFact]
    public void NetworkViewsDisplayInlineErrorBannersWith44dpRetryButtons()
    {
        using var host = new Host();
        var toasts = host.Shell.ToastManager;

        // 1. MobileDiscoverView
        var discover = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDiscoverView>());
        toasts.CreateToast().OfType(NotificationType.Error).WithTitle("网络不可用").WithContent("请检查连接").Queue();
        host.Layout();
        var discoverBanner = discover.GetControl<MobileErrorBanner>("DiscoverErrorBanner");
        Assert.True(discoverBanner.IsEffectivelyVisible);
        Assert.True(discoverBanner.GetControl<Button>("RetryButton").Bounds.Height >= 44);
        host.Click(discoverBanner.GetControl<Button>("RetryButton"));
        Assert.False(discoverBanner.IsVisible);

        // 2. MobileSearchView
        host.Shell.OpenSearchCommand.Execute(null);
        host.Layout();
        var search = Assert.Single(host.View.GetVisualDescendants().OfType<MobileSearchView>());
        toasts.CreateToast().OfType(NotificationType.Error).WithTitle("搜索超时").Queue();
        host.Layout();
        var searchBanner = search.GetControl<MobileErrorBanner>("SearchErrorBanner");
        Assert.True(searchBanner.IsEffectivelyVisible);
        Assert.True(searchBanner.GetControl<Button>("RetryButton").Bounds.Height >= 44);

        // 3. MobileRankView
        host.Shell.Navigation.PushPage(host.Shell.Rank);
        host.Layout();
        var rank = Assert.Single(host.View.GetVisualDescendants().OfType<MobileRankView>());
        toasts.CreateToast().OfType(NotificationType.Warning).WithTitle("获取排行榜失败").Queue();
        host.Layout();
        var rankBanner = rank.GetControl<MobileErrorBanner>("RankErrorBanner");
        Assert.True(rankBanner.IsEffectivelyVisible);
        Assert.True(rankBanner.GetControl<Button>("RetryButton").Bounds.Height >= 44);

        // 4. MobileDailyRecommendView
        host.Shell.Navigation.PushPage(host.Shell.DailyRecommend);
        host.Layout();
        var daily = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDailyRecommendView>());
        toasts.CreateToast().OfType(NotificationType.Error).WithTitle("日推请求失败").Queue();
        host.Layout();
        var dailyBanner = daily.GetControl<MobileErrorBanner>("DailyErrorBanner");
        Assert.True(dailyBanner.IsEffectivelyVisible);
        Assert.True(dailyBanner.GetControl<Button>("RetryButton").Bounds.Height >= 44);

        // 5. MobileCollectionDetailView (pop back to Discover tab first so OpenTopCard pushes detail)
        while (host.Shell.Navigation.CanGoBack)
            host.Shell.Navigation.PopPage();
        host.Layout();
        var card = new DiscoverTopCard { Title = "测试频道" };
        card.Songs.Add(new SongItem { Name = "频道歌曲", Singer = "歌手", Hash = "card-1" });
        host.Shell.Discover.OpenTopCardCommand.Execute(card);
        host.Layout();
        var collection = Assert.Single(host.View.GetVisualDescendants().OfType<MobileCollectionDetailView>());
        toasts.CreateToast().OfType(NotificationType.Error).WithTitle("加载歌曲失败").Queue();
        host.Layout();
        var collectionBanner = collection.GetControl<MobileErrorBanner>("CollectionErrorBanner");
        Assert.True(collectionBanner.IsEffectivelyVisible);
        Assert.True(collectionBanner.GetControl<Button>("RetryButton").Bounds.Height >= 44);

        // 6. MobileUserCloudView
        host.Shell.Profile.IsLoggedIn = true;
        host.Shell.Navigation.PushPage(host.Shell.Profile.Cloud);
        host.Layout();
        var cloud = Assert.Single(host.View.GetVisualDescendants().OfType<MobileUserCloudView>());
        host.Shell.Profile.Cloud.Subtitle = "云盘数据加载失败";
        host.Layout();
        var cloudBanner = cloud.GetControl<MobileErrorBanner>("CloudErrorBanner");
        Assert.True(cloudBanner.IsEffectivelyVisible);
        Assert.True(cloudBanner.GetControl<Button>("RetryButton").Bounds.Height >= 44);
    }

    [AvaloniaFact]
    public void KeyInteractiveTargetsMeet44dpMinimumTouchSize()
    {
        using var host = new Host();

        // Discover: FeaturedPlaylistPlay
        host.Shell.Discover.Playlists.Add(new DiscoverPlaylist { Name = "精选歌单", CreatorName = "官方" });
        host.Layout();
        var discover = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDiscoverView>());
        var featuredPlay = discover.GetControl<Button>("FeaturedPlaylistPlay");
        Assert.True(featuredPlay.Bounds.Width >= 44 && featuredPlay.Bounds.Height >= 44);

        // Profile: Accent swatches + CTA + artist chips
        host.Shell.SelectedTabIndex = 3;
        host.Layout();
        var profile = Assert.Single(host.View.GetVisualDescendants().OfType<MobileProfileView>());
        var cta = Assert.Single(profile.GetVisualDescendants().OfType<Button>(), b => b.Content is "去发现好歌");
        Assert.True(cta.Bounds.Height >= 44);
        var swatches = profile.GetControl<ItemsControl>("AccentSwatches").GetVisualDescendants().OfType<Button>().ToArray();
        Assert.Equal(host.Shell.Profile.Settings.AccentOptions.Length, swatches.Length);
        Assert.All(swatches, swatch =>
        {
            Assert.True(swatch.Bounds.Width >= 44, $"Swatch {AutomationProperties.GetName(swatch)} width {swatch.Bounds.Width} < 44");
            Assert.True(swatch.Bounds.Height >= 44, $"Swatch {AutomationProperties.GetName(swatch)} height {swatch.Bounds.Height} < 44");
        });

        // Daily Recommend: hero-circle, PlayAll, Shuffle, Batch
        host.Shell.Navigation.PushPage(host.Shell.DailyRecommend);
        host.Layout();
        var daily = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDailyRecommendView>());
        Assert.True(daily.GetControl<Button>("Back").Bounds.Height >= 44);
        Assert.True(daily.GetControl<Button>("PlayAll").Bounds.Height >= 44);
        Assert.True(daily.GetControl<Button>("Shuffle").Bounds.Width >= 44);
        Assert.True(daily.GetControl<Button>("Shuffle").Bounds.Height >= 44);
        Assert.True(daily.GetControl<Button>("Batch").Bounds.Height >= 44);
    }

    [AvaloniaFact]
    public async Task HeadlessPlaybackRootInitializesWithoutUiShellAndUpgradesSeamlessly()
    {
        var app = Assert.IsType<MobileTestApp>(Application.Current);
        var fakePlatform = new FakeHeadlessPlatform();
        app.Shutdown();
        try
        {
            MobileApp.ConfigurePlatform(fakePlatform);

            Assert.False(app.IsHeadlessPlaybackRootInitialized);
            Assert.False(app.IsUiRootInitialized);

            // Cold start headless widget playback preparation must NOT build the full UI shell graph
            var hasTrack = await app.EnsureHeadlessPlaybackReadyAsync();
            Assert.False(hasTrack);
            Assert.True(app.IsHeadlessPlaybackRootInitialized);
            Assert.False(app.IsUiRootInitialized);
            Assert.Equal(1, fakePlatform.MediaSessionInitCount);

            var headlessRoot = app.EnsureHeadlessPlaybackRootInitialized();
            var headlessPlayer = headlessRoot.Player;
            Assert.True(headlessPlayer.IsBackgroundSuspended);

            // Fallback playback path also stays on the headless root without creating UI VMs
            await app.TryStartWidgetFallbackPlaybackAsync();
            Assert.False(app.IsUiRootInitialized);

            // Populate a track on the headless player, then simulate user opening the app UI
            var activeSong = new SongItem { Name = "无头起播", Singer = "小组件", Hash = "headless-1" };
            headlessPlayer.PlaybackQueue.Add(activeSong);
            headlessPlayer.CurrentPlayingSong = activeSong;

            var uiRoot = app.EnsureRootInitialized();
            Assert.True(app.IsUiRootInitialized);
            // Must reuse the exact same PlayerViewModel and MediaSession singletons without reinitializing
            Assert.Same(headlessPlayer, uiRoot.ShellViewModel.Player);
            Assert.Same(headlessRoot.MediaSession, uiRoot.MediaSession);
            Assert.Equal(1, fakePlatform.MediaSessionInitCount);
            Assert.Same(activeSong, uiRoot.ShellViewModel.Player.CurrentPlayingSong);
            Assert.Single(uiRoot.ShellViewModel.Player.DisplayPlaybackQueue);
        }
        finally
        {
            app.Shutdown();
            MobileApp.ConfigurePlatform(MobileTestApp.DefaultPlatform);
        }
    }

    private sealed class Host : IDisposable
    {
        public MobileTestApp App { get; }
        public MobileShellViewModel Shell { get; }
        public MobileMainView View { get; }
        public Window Window { get; }
        public VelaExpandableSheet Sheet => View.GetControl<VelaExpandableSheet>("PlayerSheet");

        public Host()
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

        public SongItem SetTrack()
        {
            var song = new SongItem { Name = "测试曲目", Singer = "测试歌手", Hash = "track-1", DurationSeconds = 210 };
            Shell.Player.CurrentPlayingSong = song;
            Layout();
            return song;
        }

        public void Resize(double width, double height)
        {
            Window.Width = width;
            Window.Height = height;
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public void Click(Button button)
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
            Layout();
        }

        public void Dispose()
        {
            Window.Close();
            App.Shutdown();
        }
    }

    private sealed class StaticImageHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            });
    }

    private sealed class FakeHeadlessPlatform : DefaultMobilePlatformServices, IMobilePlatformServices
    {
        public override string DataDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        public override bool IsHeadlessTest => true;
        public override bool IsAudioEnabled => true;
        public bool IsForegroundHostActive => false;
        public bool IsHomeScreenWidgetActive => true;
        public int MediaSessionInitCount { get; private set; }

        public override ISystemMediaSessionService CreateSystemMediaSessionService() => new CountingSession(this);

        private sealed class CountingSession(FakeHeadlessPlatform owner) : ISystemMediaSessionService
        {
            public bool IsSupported => true;
            public void Initialize(object? platformHost, PlayerViewModel playerViewModel) => owner.MediaSessionInitCount++;
            public Task UpdateSongAsync(SongItem? song) => Task.CompletedTask;
            public void UpdatePlaybackState(bool isPlaying) { }
            public void UpdateTimeline(double positionSeconds, double durationSeconds) { }
            public void Shutdown() { }
            public void Dispose() { }
        }
    }
}
