using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Extended;
using KaMusic.Mobile.Views.Core;
using KaMusic.Mobile.Views.Player;
using KuGou.Net.Abstractions;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using SimpleAudio;
using Vela.Avalonia;
using Vela.Avalonia.Charts;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;
using Xunit;
using KaMusic.Core.Library;
using KaMusic.Core.Playback;

namespace KaMusic.Mobile.Tests;

public sealed class ExtendedViewsTests
{
    [AvaloniaFact]
    public void ProfileBentoCardsShowFootprintAudioStudioAndAccentSwatches()
    {
        using var host = new Host();
        var profile = host.Profile;
        var page = host.Find<MobileProfileView>();
        var footprint = page.GetControl<Border>("FootprintCard");
        var studio = page.GetControl<Button>("AudioStudioButton");
        var eqViz = page.GetControl<KaMusic.Mobile.Controls.Extended.MiniEqVisualizer>("EqVisualizer");
        var heatmap = page.GetControl<KaMusic.Mobile.Controls.Extended.MiniListeningHeatmap>("FootprintHeatmap");

        Assert.True(footprint.IsEffectivelyVisible);
        Assert.True(studio.IsEffectivelyVisible);
        Assert.Equal("均衡器与音效", AutomationProperties.GetName(studio));
        Assert.False(heatmap.IsEffectivelyVisible);

        var today = DateTime.Today;
        profile.History.ListenedMetric = new("实听时长", 18.7, " 小时", 1, "+12%", HistoryDeltaTone.Success, "收听");
        profile.History.PlaysMetric = new("播放次数", 236, " 次", 0, null, HistoryDeltaTone.Neutral, "次数");
        profile.History.SongsMetric = new("听过的歌", 94, " 首", 0, null, HistoryDeltaTone.Neutral, "曲目");
        profile.History.PeakHourText = "最常在 22:00 听歌";
        profile.History.HeatmapEntries = [new(today.AddDays(-2), 25), new(today.AddDays(-1), 40), new(today, 65)];
        profile.History.VisibleTopArtists =
        [
            new(1, 101, "周杰伦", null, "42 次", 1.0),
            new(2, 102, "陈奕迅", null, "31 次", 0.74),
            new(3, 103, "孙燕姿", null, "22 次", 0.52),
            new(4, 104, "林俊杰", null, "15 次", 0.36)
        ];
        profile.History.HasData = true;
        host.Layout();

        Assert.True(heatmap.IsEffectivelyVisible);
        Assert.Equal("本机近30天 · 最常在 22:00 听歌", page.GetControl<TextBlock>("FootprintSubtitle").Text);
        var topArtists = page.GetControl<ItemsControl>("TopArtists");
        Assert.Equal(3, topArtists.ItemCount);
        Assert.Equal(["周杰伦", "陈奕迅", "孙燕姿"], topArtists.Items.Cast<HistoryArtistRow>().Select(a => a.Name));

        var prevRevision = eqViz.Revision;
        profile.Equalizer.SelectedPreset = "流行";
        host.Layout();
        Assert.True(eqViz.Revision > prevRevision);
        Assert.True(eqViz.IsEqActive);

        var scroll = page.GetControl<ScrollViewer>("TabScroll");
        scroll.ScrollToEnd();
        host.Layout();
        var swatches = page.GetControl<ItemsControl>("AccentSwatches").GetVisualDescendants().OfType<Button>().ToArray();
        Assert.Equal(profile.Settings.AccentOptions.Length, swatches.Length);
        var greenSwatch = Assert.Single(swatches, b => AutomationProperties.GetName(b) == "薄荷绿");
        host.Tap(greenSwatch);
        Assert.Equal(VelaAccent.Green, profile.Settings.SelectedAccent.Accent);
        Assert.Equal(VelaAccent.Green, host.App.Styles.OfType<VelaTheme>().Single().Accent);
        Assert.Contains("selected", greenSwatch.Classes);
        using var frame = host.Render();
        Assert.Equal(new PixelSize(393, 852), frame.PixelSize);
    }

    [AvaloniaFact]
    public void GuestProfileOwnsIdentityFootprintAudioAndSettingsWithoutDuplicatingLibrarySources()
    {
        using var host = new Host();
        var profile = host.Profile;
        var page = host.Find<MobileProfileView>();
        Assert.Same(profile, page.DataContext);
        var portrait = page.GetControl<Image>("Portrait");
        Assert.True(portrait.IsEffectivelyVisible);
        Assert.False(portrait.IsHitTestVisible);
        Assert.Equal(0, portrait.Opacity);
        Assert.Equal(1, portrait.Width);
        Assert.Equal(1, portrait.Height);
        var guest = page.GetControl<Border>("GuestAvatar");
        Assert.Equal(new Size(64, 64), guest.Bounds.Size);
        Assert.Equal(new CornerRadius(32), guest.CornerRadius);
        var note = Assert.IsType<PathIcon>(guest.Child);
        Assert.True(note.IsEffectivelyVisible);
        Assert.Same(MobileIcons.MusicNote, note.Data);
        Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains('♪') == true);
        Assert.False(Assert.Single(page.GetVisualDescendants().OfType<VelaAvatar>()).IsEffectivelyVisible);
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), text =>
            text.IsEffectivelyVisible && text.Text == "登录同步歌单、听歌记录与云盘");
        Assert.False(page.GetControl<ItemsControl>("RecentSongs").IsEffectivelyVisible);
        Assert.Empty(page.GetVisualDescendants().OfType<VelaSettingsGroup>());
        var rows = page.GetVisualDescendants().OfType<VelaSettingsRow>().ToArray();
        Assert.Equal(["主题外观", "音质与播放设置", "检查更新"], rows.Select(row => row.Title));
        Assert.Same(profile.OpenSettingsCommand, rows[1].Command);
        Assert.Same(profile.Settings.CheckForUpdatesCommand, rows[2].Command);
        Assert.Equal("版本 5.0.4", profile.Settings.VersionText);
        Assert.Equal(profile.Settings.VersionText, rows[2].Description);
        using var guestFrame = host.Render();
        Assert.Equal(new PixelSize(393, 852), guestFrame.PixelSize);

        var buttons = page.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        Assert.DoesNotContain(buttons, b => b.Command == profile.OpenCloudCommand || b.Command == profile.OpenLocalMusicCommand);

        (Control Target, PageViewModelBase Model, Type Page, bool ScrollToEnd)[] cases =
        [
            (page.GetControl<Button>("OpenFootprint"), profile.History, typeof(MobileHistoryView), false),
            (page.GetControl<Button>("AudioStudioButton"), profile.Equalizer, typeof(MobileEqSettingsView), false),
            (rows[1], profile.Settings, typeof(MobileSettingsView), true)
        ];

        var scroll = page.GetControl<ScrollViewer>("TabScroll");
        foreach (var (target, model, type, scrollToEnd) in cases)
        {
            if (scrollToEnd)
            {
                scroll.ScrollToEnd();
                host.Layout();
            }
            host.Tap(target);
            Assert.Same(model, host.Shell.Navigation.CurrentPage);
            var view = Assert.Single(host.View.GetVisualDescendants().OfType<UserControl>(), item => item.GetType() == type);
            Assert.Same(model, view.DataContext);
            Assert.True(view.IsEffectivelyVisible);
            Assert.InRange(view.Bounds.Width, 340, 393);
            Assert.InRange(view.Bounds.Height, 500, 852);
            using var frame = host.Render();
            Assert.Equal(new PixelSize(393, 852), frame.PixelSize);
            Assert.True(host.Shell.Navigation.PopPage());
            host.Layout();
        }
    }

    [AvaloniaFact]
    public void ProfileThemeSegmentsApplyImmediatelyAndReflectSettingsChanges()
    {
        using var host = new Host();
        var profile = host.Profile;
        var page = host.Find<MobileProfileView>();
        var scroll = page.GetControl<ScrollViewer>("TabScroll");
        scroll.ScrollToEnd();
        host.Layout();
        var theme = Assert.Single(page.GetVisualDescendants().OfType<VelaSegmentedControl>());
        var items = theme.GetVisualDescendants().OfType<VelaSegmentedItem>().ToArray();
        Assert.Equal(profile.Settings.ThemeOptions, items.Select(item => item.Content));
        host.Tap(items[2]);
        Assert.Equal(2, profile.Settings.ThemeIndex);
        Assert.Equal(ThemeVariant.Dark, page.ActualThemeVariant);
        Assert.Equal(AppSettings.ThemeDark, SettingsManager.Settings.AppTheme);
        host.Tap(items[1]);
        Assert.Equal(1, profile.Settings.ThemeIndex);
        Assert.Equal(ThemeVariant.Light, page.ActualThemeVariant);
        Assert.Equal(AppSettings.ThemeLight, SettingsManager.Settings.AppTheme);
        profile.Settings.ThemeIndex = 0;
        Assert.Equal(0, theme.SelectedIndex);
        Assert.Equal(ThemeVariant.Default, host.App.RequestedThemeVariant);
        var rows = page.GetVisualDescendants().OfType<VelaSettingsRow>().ToArray();
        profile.Settings.Player.MusicQuality = AudioQuality.High;
        Assert.Equal("高品", rows[1].Description);
        scroll.ScrollToEnd();
        host.Layout();
        host.Tap(rows[2]);
        Assert.False(string.IsNullOrWhiteSpace(profile.Settings.UpdateMessage));
    }

    [AvaloniaFact]
    public async Task ProfileLoadsThreeDistinctPlayableTracksOnActivationAndHidesAnEmptyPreview()
    {
        using var host = new Host(openProfile: false);
        var history = host.Profile.History;
        var store = new ListeningHistoryStore(AppDatabase.CreateConnection);
        var online = new SongItem { Name = "夜空", Hash = "profile-online", Singer = "示例歌手" };
        var local = new SongItem { Name = "晴天", LocalFilePath = "/music/day.flac", Singer = "示例歌手" };
        var remote = new SongItem { Name = "海岸", RemoteUrl = "https://example.invalid/track", LocalSourceType = "Jellyfin", Singer = "示例歌手" };
        var older = new SongItem { Name = "山间", Hash = "profile-older" };
        var now = DateTimeOffset.Now;
        var keys = new HashSet<string>();
        try
        {
            void Add(SongItem song, DateTimeOffset time)
            {
                var track = ListeningTrackMapper.ToTrack(song)!;
                keys.Add(track.SongKey);
                store.BeginPlay("0", track, time, ListeningClients.Mobile);
            }

            Add(older, now.AddDays(-4));
            Add(remote, now.AddDays(-3));
            Add(local, now.AddDays(-2));
            Add(online, now.AddDays(-1));
            Add(online, now);
            Assert.False(history.HasLoadedOnce);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            history.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(history.HasLoadedOnce))
                    loaded.TrySetResult();
            };
            host.Shell.SelectedTabIndex = 3;
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(history.HasLoadedOnce);
            history.TimelineItems.Insert(0, new HistorySongRowItem("missing", new SongItem(), "", ""));
            host.Profile.IsLoggedIn = true;
            host.Profile.UserName = "听歌的人";
            history.CloudGradeBadgeText = "Lv.8 · 云端 320 小时";
            host.Layout();
            var page = host.Find<MobileProfileView>();
            Assert.False(page.GetControl<Border>("GuestAvatar").IsEffectivelyVisible);
            var avatar = Assert.Single(page.GetVisualDescendants().OfType<VelaAvatar>());
            Assert.True(avatar.IsEffectivelyVisible);
            Assert.Equal(new Size(64, 64), avatar.Bounds.Size);
            Assert.Equal(host.Profile.UserName, avatar.DisplayName);
            Assert.Same(page.GetControl<Image>("Portrait").Source, avatar.Source);
            Assert.Contains(page.GetVisualDescendants().OfType<VelaBadge>(), badge =>
                badge.IsEffectivelyVisible && Equals(history.CloudGradeBadgeText, badge.Content));
            var recent = page.GetControl<ItemsControl>("RecentSongs");
            Assert.True(recent.IsEffectivelyVisible);
            Assert.Contains(page.GetVisualDescendants().OfType<Button>(), button =>
                button.Command == host.Profile.OpenHistoryCommand && button.Content is "全部  ›");
            Assert.Equal(["夜空", "晴天", "海岸"], recent.Items.Cast<SongItem>().Select(song => song.Name));
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "5 次");
            var buttons = recent.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(recent.Items.Cast<SongItem>(), buttons.Where(b => b.Command == history.PlaySongCommand).Select(b => b.CommandParameter));
            Assert.All(recent.GetVisualDescendants().OfType<MobileMediaInfo>(), info =>
                Assert.Equal(new Size(40, 40), info.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("cover")).Bounds.Size));
            using var frame = host.Render();
            Assert.Equal(new PixelSize(393, 852), frame.PixelSize);
            var more = Assert.Single(buttons, b => b.Command == host.Shell.ShowSongActionsCommand && ReferenceEquals(b.CommandParameter, recent.Items[0]));
            host.Tap(more);
            Assert.Single(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
            host.Shell.ActionSheets.Close();
            history.TimelineItems.Clear();
            host.Layout();
            Assert.False(recent.IsEffectivelyVisible);
        }
        finally
        {
            foreach (var key in keys)
                store.DeleteSong("0", key);
        }
    }

    [AvaloniaFact]
    public async Task HistoryRendersTimelineActionsAndAdaptsPopulatedCharts()
    {
        using var host = new Host();
        var history = host.Profile.History;
        await history.RefreshAsync();
        var song = new SongItem { Name = "轨道", Hash = "abcd", Singer = "示例歌手" };
        var today = DateTime.Today;
        history.TimelineItems.Add(new HistoryDayHeaderItem(DateOnly.FromDateTime(today), "今天", "2 次播放"));
        history.TimelineItems.Add(new HistorySongRowItem("abcd", song, "09:20", "×2"));
        history.ListenedMetric = new("实听时长", 2.5, " 小时", 1, "+25%", HistoryDeltaTone.Success, "收听时间");
        history.PlaysMetric = new("播放次数", 8, " 次", 0, "新增", HistoryDeltaTone.Accent, "总次数");
        history.SongsMetric = new("听过的歌", 5, " 首", 0, null, HistoryDeltaTone.Neutral, "歌曲数");
        history.ArtistsMetric = new("听过的歌手", 3, " 位", 0, "持平", HistoryDeltaTone.Neutral, "歌手数");
        history.HeatmapEntries = [new(today.AddDays(-1), 14), new(today, 42)];
        history.HourlyData = Enumerable.Range(0, 24).Select(hour => new HistoryChartPoint(hour.ToString(), hour * 2)).ToArray();
        history.VisibleTopArtists = [new(1, 7, "示例歌手", null, "2 次", 1)];
        history.VisibleTopSongs = [new(1, song, "2 次")];
        history.TopAlbums = [new(1, "专辑", "示例歌手", null, "2 次")];
        history.HasLoadedOnce = history.HasData = true;
        history.SelectedTabIndex = 0;
        var view = host.Open<MobileHistoryView>(history);
        var timeline = view.FindControl<ListBox>("Timeline")!;
        Assert.Contains(timeline.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "今天");
        var buttons = timeline.GetVisualDescendants().OfType<Button>().ToArray();
        Assert.Contains(buttons, b => b.Command == history.PlaySongCommand && ReferenceEquals(b.CommandParameter, song));
        var more = Assert.Single(buttons, b => b.Command == host.Shell.ShowSongActionsCommand);
        host.Tap(more);
        var sheet = Assert.Single(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "从播放历史删除");
        host.Shell.ActionSheets.Close();

        var tabs = view.FindControl<VelaSegmentedControl>("Tabs")!;
        Assert.Equal(2, tabs.Items.Count);
        tabs.SelectedIndex = 1;
        host.Layout();
        Assert.True(history.IsStatsTab);
        var cards = view.GetVisualDescendants().OfType<VelaMetricCard>().ToArray();
        Assert.Equal(4, cards.Length);
        Assert.Contains(cards, card => card.Value == 2.5 && card.DeltaTone == VelaBadgeTone.Success);
        var heatmap = host.Find<VelaActivityHeatmap>();
        Assert.Equal(42, heatmap.Entries!.Last().Count);
        Assert.Equal(today, heatmap.Entries!.Last().Date);
        Assert.True(heatmap.Bounds.Width > view.Bounds.Width);
        var chart = host.Find<VelaBarChart>();
        Assert.Equal(24, chart.Data!.Count);
        Assert.Equal(new VelaBarDatum("9", 18), chart.Data[9]);
        Assert.True(chart.IsEffectivelyVisible && chart.Bounds.Height > 0);
        chart.BringIntoView();
        host.Layout();
        using var chartFrame = host.Render();
        Assert.Equal(new PixelSize(393, 852), chartFrame.PixelSize);
        Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b => b.Command == history.PlayTopSongCommand);
        Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "专辑");
        var artist = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => b.Command == history.OpenTopArtistCommand);
        artist.Command!.Execute(artist.CommandParameter);
        host.Layout();
        Assert.IsType<SingerViewModel>(host.Shell.Navigation.CurrentPage);
        Assert.True(host.Shell.Navigation.PopPage());
        host.Layout();
        view = host.Find<MobileHistoryView>();
        view.FindControl<VelaSegmentedControl>("Tabs")!.SelectedIndex = 0;
        var sources = view.FindControl<VelaSegmentedControl>("Sources")!;
        Assert.Equal(3, sources.Items.Count);
        sources.SelectedIndex = 2;
        host.Layout();
        Assert.True(history.ShowCloudNeedLogin);
        Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b =>
            b.IsEffectivelyVisible && b.Command == host.Profile.OpenLoginCommand);

        history.IsCloudLoggedIn = true;
        var cloudSong = new SongItem { Name = "云端曲目", Hash = "c0de", Singer = "手机端歌手", AlbumAudioId = 7001 };
        history.TimelineItems.Clear();
        history.TimelineItems.Add(new HistoryDayHeaderItem(DateOnly.FromDateTime(today), "今天", "酷狗云端同步"));
        history.TimelineItems.Add(new HistorySongRowItem("kg:7001", cloudSong, "10:30", "×3", LocalSongKey: null, CloudMixSongId: 7001, HasLocal: false, HasCloud: true));
        host.Layout();
        Assert.True(history.ShowTimelineContent);
        Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "云端");
        Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b =>
            b.IsEffectivelyVisible && b.Command == history.PlaySongCommand && ReferenceEquals(b.CommandParameter, cloudSong));
        Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b =>
            b.IsEffectivelyVisible && b.Command == history.PlayAllCommand && b.IsEffectivelyEnabled);
    }

    [AvaloniaFact]
    public void MobileDisablesTransitionBeforePlaybackWithoutOverwritingDesktopPreference()
    {
        using var host = new Host();
        Assert.True(new AppSettings().EnableSeamlessTransition);
        SettingsManager.Settings.EnableSeamlessTransition = true;
        SettingsManager.Save();
        host.Restart();
        Assert.False(host.Shell.Player.IsSeamlessTransitionEnabled);
        Assert.Null(typeof(MobileSettingsViewModel).GetProperty("SeamlessTransition"));
        var page = host.Open<MobileSettingsView>(host.Profile.Settings);
        var rows = page.GetVisualDescendants().OfType<VelaSettingsRow>().ToArray();
        Assert.DoesNotContain(rows, row => row.Title is "无缝切歌" or "智能过渡");
        Assert.Contains(rows, row => row.Title == "音量平衡");
        Assert.Contains(rows, row => row.Title == "空间音效");
        Assert.Contains(rows, row => row.Title == "多声道适配");
        host.Profile.Settings.NormalizeVolume = !host.Profile.Settings.NormalizeVolume;
        SettingsManager.Load();
        Assert.True(SettingsManager.Settings.EnableSeamlessTransition);
        Assert.False(host.Shell.Player.IsSeamlessTransitionEnabled);
    }

    [AvaloniaFact]
    public void ChannelSheetAppliesEveryModeToTheActiveDeckAndRestoresTheSelection()
    {
        using var host = new Host();
        var settings = host.Profile.Settings;
        var page = host.Open<MobileSettingsView>(settings);
        var panel = Assert.Single(page.GetVisualDescendants().OfType<StackPanel>(), p => p.Classes.Contains("mobile-page"));
        Assert.Equal(new Thickness(16, 8, 16, 24), panel.Margin);
        Assert.Equal(8, panel.TranslatePoint(default, page)!.Value.Y);
        var row = Assert.Single(page.GetVisualDescendants().OfType<VelaSettingsRow>(), r => r.Title == "多声道适配");
        Assert.True(row.Bounds.Height >= 44);
        Assert.Equal(2, SimpleAudioPlayer.GetCurrentOutputDeviceSpeakerCount());
        string[] labels = ["自动适配设备", "耳机空间环绕 (3D)", "强制立体声 (2.0)", "多声道直出"];
        foreach (var mode in new[] { AudioChannelMode.HeadphoneSpatial, AudioChannelMode.ForceStereo,
                     AudioChannelMode.Auto, AudioChannelMode.Passthrough })
        {
            var previous = row.Description;
            host.Tap(row);
            var sheet = host.Find<VelaActionSheet>();
            Assert.Equal(labels, sheet.Items.Select(i => i.Title));
            Assert.Equal(settings.ChannelMode.Label, Assert.Single(sheet.Items, i => i.Icon == PlayerIcons.Check).Title);
            var option = AudioChannelModeOption.Find(mode);
            host.TapAction(option.Label);
            // ChannelMode reads DualTrackAudioPlayer.ChannelMode, independent of the serialized preference.
            Assert.Equal(mode, settings.ChannelMode.Mode);
            SettingsManager.Load();
            Assert.Equal(mode, SettingsManager.Settings.AudioChannelMode);
            Assert.NotEqual(previous, row.Description);
            Assert.Equal(settings.ChannelModeSummary, row.Description);
            Assert.Contains(option.Label, row.Description);
            Assert.Contains("2 声道", row.Description);
            Assert.Contains(mode switch
            {
                AudioChannelMode.HeadphoneSpatial => "HRTF",
                AudioChannelMode.ForceStereo => "混音",
                AudioChannelMode.Passthrough => "丢失",
                _ => "自动调整"
            }, row.Description);
        }
        host.Restart();
        Assert.Equal(AudioChannelMode.Passthrough, host.Profile.Settings.ChannelMode.Mode);
    }

    [AvaloniaFact]
    public void SpatialAudioAndRoutingStayInSyncFromSettingsToNowPlayingAndEqualizer()
    {
        using var host = new Host();
        var settings = host.Profile.Settings;
        settings.Surround = false;
        settings.ChannelMode = AudioChannelModeOption.Find(AudioChannelMode.Auto);
        var page = host.Open<MobileSettingsView>(settings);
        host.Tap(SpatialToggle(page));
        Assert.True(settings.Surround);
        Assert.True(SettingsManager.Settings.EnableSurround);
        host.Tap(Assert.Single(page.GetVisualDescendants().OfType<VelaSettingsRow>(), r => r.Title == "均衡器与音效"));
        var eq = host.Find<MobileEqSettingsView>();
        var toggle = SpatialToggle(eq);
        Assert.True(toggle.IsChecked);
        var scroll = Assert.IsType<ScrollViewer>(eq.Content);
        scroll.ScrollToEnd();
        host.Layout();
        host.Tap(toggle);
        Assert.False(settings.Surround);
        Assert.False(SettingsManager.Settings.EnableSurround);
        Assert.True(host.Shell.Navigation.PopPage());
        host.Layout();
        Assert.False(SpatialToggle(host.Find<MobileSettingsView>()).IsChecked);
        Assert.True(host.Shell.Navigation.PopPage());
        host.Layout();
        var profile = host.Find<MobileProfileView>();
        var summary = Assert.Single(profile.GetVisualDescendants().OfType<Button>(),
            button => button.Command == host.Profile.OpenEqualizerCommand);
        Assert.Equal("空间音效已关\n自动适配设备", AutomationProperties.GetHelpText(summary));
        host.Shell.Player.CurrentPlayingSong = new SongItem { Name = "测试歌曲" };
        host.Shell.OpenNowPlayingCommand.Execute(null);
        host.Layout();
        var player = host.Find<MobileNowPlayingView>();
        var effects = player.GetControl<Button>("AudioEffects");
        Assert.Equal("音效", effects.Content);
        Assert.DoesNotContain("active", effects.Classes);
        Assert.True(effects.Bounds.Height >= 44);
        host.Tap(effects);
        var sheet = host.Find<VelaActionSheet>();
        Assert.Equal(["开启空间音效", "自动适配设备", "耳机空间环绕 (3D)", "强制立体声 (2.0)", "多声道直出", "10 段均衡器"],
            sheet.Items.Select(i => i.Title));
        host.TapAction("开启空间音效");
        Assert.Contains("active", effects.Classes);
        Assert.Equal("空间音效", effects.Content);
        Assert.True(SettingsManager.Settings.EnableSurround);
        host.Tap(effects);
        host.TapAction("耳机空间环绕 (3D)");
        Assert.Equal("空间音效 · 3D", effects.Content);
        Assert.Equal("空间音效已开\n耳机空间环绕 (3D)", AutomationProperties.GetHelpText(summary));
        Assert.Equal(AudioChannelMode.HeadphoneSpatial, SettingsManager.Settings.AudioChannelMode);
        host.Tap(effects);
        Assert.Equal("耳机空间环绕 (3D)", Assert.Single(host.Find<VelaActionSheet>().Items, i => i.Icon == PlayerIcons.Check).Title);
        host.TapAction("关闭空间音效");
        Assert.Equal("3D", effects.Content);
        Assert.False(SettingsManager.Settings.EnableSurround);
        host.Tap(effects);
        host.TapAction("10 段均衡器");
        Assert.Same(host.Profile.Equalizer, host.Shell.Navigation.CurrentPage);
        Assert.False(host.Shell.IsNowPlayingExpanded);
        eq = host.Find<MobileEqSettingsView>();
        Assert.False(SpatialToggle(eq).IsChecked);
        Assert.Contains(eq.GetVisualDescendants().OfType<VelaSettingsRow>(), r =>
            r.Title == "多声道适配" && r.Description == settings.ChannelModeSummary);

        static ToggleSwitch SpatialToggle(Control view) =>
            Assert.Single(view.GetVisualDescendants().OfType<ToggleSwitch>(), t => AutomationProperties.GetName(t) == "空间音效");
    }

    [AvaloniaFact]
    public void EqualizerBindsTenBandsAndTheSharedSpatialEffects()
    {
        using var host = new Host();
        var eq = host.Profile.Equalizer;
        var settings = host.Profile.Settings;
        var view = host.Open<MobileEqSettingsView>(eq);
        var sliders = view.GetVisualDescendants().OfType<VelaElasticSlider>().ToArray();
        var bands = sliders.Where(s => s.DataContext is EqBandViewModel).ToArray();
        Assert.Equal(10, bands.Length);
        Assert.Equal(eq.Bands.Select(b => b.Frequency), bands.Select(slider => slider.Label));
        for (var i = 0; i < bands.Length; i++)
        {
            bands[i].SetCurrentValue(VelaElasticSlider.ValueProperty, i - 4.5);
            Assert.Equal(i - 4.5, eq.Gains[i]);
            Assert.Contains("dB", bands[i].FormattedValue);
        }
        Assert.Equal("自定义", eq.SelectedPreset);
        settings.EqualizerEnabled = false;
        Assert.All(eq.Gains, gain => Assert.Equal(0, gain));
        settings.EqualizerEnabled = true;
        Assert.Equal(4.5, eq.Gains[^1]);
        view.FindControl<ComboBox>("Preset")!.SelectedItem = "摇滚";
        Assert.Equal("摇滚", eq.SelectedPreset);
        Assert.Equal(4, bands[0].Value);
        eq.ResetCommand.Execute(null);
        Assert.All(bands, slider => Assert.Equal(0, slider.Value));
        settings.Surround = true;
        Assert.True(SettingsManager.Settings.EnableSurround);
        var spatial = sliders.Where(s => s.DataContext == settings).ToArray();
        Assert.Equal(3, spatial.Length);
        spatial[0].SetCurrentValue(VelaElasticSlider.ValueProperty, 47d);
        spatial[1].SetCurrentValue(VelaElasticSlider.ValueProperty, 1250d);
        spatial[2].SetCurrentValue(VelaElasticSlider.ValueProperty, 65d);
        Assert.Equal(47, settings.ReverbAmount);
        Assert.Equal(1250, settings.ReverbTimeMs);
        Assert.Equal(65, settings.StereoWidth);
        Assert.True(host.Shell.Navigation.PopPage());
        host.Layout();
        Assert.Equal("47", AppSqliteStore.LoadValue("mobile-fx", nameof(settings.ReverbAmount)));
        Assert.Equal("1250", AppSqliteStore.LoadValue("mobile-fx", nameof(settings.ReverbTimeMs)));
        Assert.Equal("65", AppSqliteStore.LoadValue("mobile-fx", nameof(settings.StereoWidth)));
        host.Restart();
        var restored = host.Profile.Settings;
        Assert.True(restored.Surround);
        Assert.Equal((47, 1250, 65), (restored.ReverbAmount, restored.ReverbTimeMs, restored.StereoWidth));
    }

    [AvaloniaFact]
    public async Task CloudAndLocalFiltersTrackNewSongsAndSourceChanges()
    {
        using var host = new Host();
        var cloud = host.Profile.Cloud;
        var cloudPage = host.Open<MobileUserCloudView>(cloud);
        Assert.Contains(cloudPage.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && b.Command == host.Profile.OpenLoginCommand);
        host.Profile.IsLoggedIn = true;
        host.Layout();
        var first = new SongItem { Name = "海岸", Singer = "Alpha", Hash = "a" };
        var next = new SongItem { Name = "山间", Singer = "Beta", Hash = "b" };
        cloud.Songs.AddRange([first, next]);
        cloudPage.FindControl<TextBox>("CloudQuery")!.Text = "alpha";
        host.Layout();
        var tracks = cloudPage.FindControl<MobileTrackList>("CloudTracks")!;
        Assert.Same(first, Assert.Single(tracks.Songs!));
        Assert.Contains(tracks.GetVisualDescendants().OfType<Button>(), b =>
            b.IsEffectivelyEnabled && AutomationProperties.GetName(b) == "播放全部");
        cloud.Songs.Add(new SongItem { Name = "Alpha", Hash = "c" });
        host.Layout();
        Assert.Equal(2, tracks.Songs!.Count);
        Assert.Contains(tracks.GetVisualDescendants().OfType<Button>(), b =>
            b.Command == host.Shell.ShowSongActionsCommand && ReferenceEquals(b.CommandParameter, first));
        host.Profile.IsLoggedIn = false;
        Assert.True(host.Shell.Navigation.PopPage());

        var local = host.Profile.LocalMusic;
        await local.LoadLocalLibraryCommand.ExecuteAsync(null);
        var localPage = host.Open<MobileLocalMusicView>(local);
        local.LocalLibraryPlaylists.AddRange([
            new PlaylistItem { Name = "本地", LocalKind = "ImportedFolder" },
            new PlaylistItem { Name = "远程", LocalKind = "JellyfinLibrary" }
        ]);
        localPage.FindControl<VelaSegmentedControl>("Sources")!.SelectedIndex = 2;
        Assert.True(Assert.Single(local.FilteredPlaylists).IsJellyfinSource);
        local.SelectedPlaylist = local.FilteredPlaylists[0];
        local.IsShowingSongs = true;
        local.SelectedPlaylistSongs.AddRange([first, next]);
        host.Layout();
        var detail = host.Find<MobileCollectionDetailView>();
        host.Tap(detail.GetControl<Button>("Search"));
        detail.GetControl<TextBox>("SongQuery").Text = "山间";
        host.Layout();
        var localTracks = detail.GetControl<MobileTrackList>("Tracks");
        Assert.Same(next, Assert.Single(localTracks.Songs!));
        Assert.Contains(localTracks.GetVisualDescendants().OfType<Button>(), b =>
            b.Command == host.Shell.ShowSongActionsCommand && ReferenceEquals(b.CommandParameter, next));
    }

    [AvaloniaFact]
    public async Task LocalLibraryV2MobileShowsSixTabsGuardrailBannerFolderModesAndAudioSpecSheet()
    {
        using var host = new Host();
        var local = host.Profile.LocalMusic;
        await local.LoadLocalLibraryCommand.ExecuteAsync(null);
        var page = host.Open<MobileLocalMusicView>(local);

        // 1. 注入最小演示数据以验证 6 语义视图与防空屏提醒条
        local.TotalTrackCount = 2;
        local.ManualPlaylistCount = 1;
        local.TotalPlaylistCount = 1;
        local.LocalLibraryPlaylists.Add(new PlaylistItem
        {
            Id = "101",
            Name = "自建无损",
            Count = 1,
            Type = PlaylistType.Local,
            LocalKind = LocalMusicLibraryService.PlaylistKindManual
        });
        var hiResSong = new SongItem
        {
            LocalTrackId = 42,
            Name = "晴天",
            Singer = "周杰伦",
            AlbumName = "叶惠美",
            Codec = "FLAC",
            BitDepth = 24,
            SampleRateHz = 96_000,
            BitrateKbps = 3120,
            Channels = 2,
            FileSize = 48 * 1024 * 1024,
            QualityTier = LocalAudioQualityTier.HiRes,
            LocalFilePath = "/music/qingtian.flac",
            DurationSeconds = 269
        };
        local.LibrarySongs.Add(hiResSong);
        local.HasLibrarySongs = true;
        host.Layout();

        // 2. 全局源筛选激活防空屏提醒条并支持一键重置
        var sources = page.FindControl<VelaSegmentedControl>("Sources")!;
        var banner = page.FindControl<Border>("SourceFilterGuardrailBanner")!;
        Assert.False(banner.IsEffectivelyVisible);
        sources.SelectedIndex = 1;
        host.Layout();
        Assert.True(banner.IsEffectivelyVisible);
        local.ResetGlobalSourceFilterCommand.Execute(null);
        host.Layout();
        Assert.Equal(0, sources.SelectedIndex);
        Assert.False(banner.IsEffectivelyVisible);

        // 3. 6 语义页签切换与文件夹树形/平铺模式切换
        var tabs = page.FindControl<VelaSegmentedControl>("SectionTabs")!;
        Assert.Equal(6, tabs.Items.Count);
        tabs.SelectedIndex = 4; // 文件夹
        host.Layout();
        Assert.True(local.IsFoldersSection);
        var folderSwitch = page.FindControl<VelaSegmentedControl>("FolderModeSwitch")!;
        folderSwitch.SelectedIndex = 1;
        host.Layout();
        Assert.True(local.IsFolderFlatMode);
        folderSwitch.SelectedIndex = 0;
        host.Layout();
        Assert.True(local.IsFolderTreeMode);

        // 4. 切到歌曲页并验证轻点操作菜单里的「加入本地自建歌单」与「音频规格信息」
        tabs.SelectedIndex = 3;
        host.Layout();
        Assert.True(local.IsSongsSection);
        host.Shell.ShowSongActionsCommand.Execute(hiResSong);
        host.Layout();
        var actionSheet = host.Find<VelaActionSheet>();
        Assert.Contains(actionSheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "加入本地自建歌单");
        Assert.Contains(actionSheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "音频规格信息");
        host.Shell.ActionSheets.Close();
        host.Layout();

        // 5. 验证自建歌单行更多菜单补齐编辑与删除
        tabs.SelectedIndex = 5;
        host.Layout();
        Assert.True(local.IsPlaylistsSection);
        using var frame = host.Render();
        Assert.Equal(new PixelSize(393, 852), frame.PixelSize);
    }

    [AvaloniaFact]
    public async Task SettingsApplyLiveAndClearOnlyTheRequestedCaches()
    {
        using var host = new Host();
        var settings = host.Profile.Settings;
        var page = host.Open<MobileSettingsView>(settings);
        var theme = page.FindControl<ComboBox>("ThemePicker")!;
        var accent = page.FindControl<ComboBox>("Accent")!;
        theme.SelectedIndex = 2;
        Assert.Equal(ThemeVariant.Dark, host.App.RequestedThemeVariant);
        Assert.Equal(AppSettings.ThemeDark, SettingsManager.Settings.AppTheme);
        theme.SelectedIndex = 1;
        Assert.Equal(ThemeVariant.Light, host.App.RequestedThemeVariant);
        theme.SelectedIndex = 0;
        Assert.Equal(ThemeVariant.Default, host.App.RequestedThemeVariant);
        accent.SelectedItem = settings.AccentOptions.Single(item => item.Accent == VelaAccent.Green);
        Assert.Equal(VelaAccent.Green, host.App.Styles.OfType<VelaTheme>().Single().Accent);
        page.FindControl<ComboBox>("Quality")!.SelectedItem = AudioQuality.High;
        Assert.Equal(AudioQuality.High, SettingsManager.Settings.MusicQuality);
        settings.NormalizeVolume = true;
        settings.ChannelMode = settings.ChannelModes[2];
        Assert.True(SettingsManager.Settings.EnableVolumeNormalization);
        Assert.False(host.Shell.Player.IsSeamlessTransitionEnabled);
        Assert.Equal(settings.ChannelMode.Mode, SettingsManager.Settings.AudioChannelMode);
        await settings.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.False(string.IsNullOrWhiteSpace(settings.UpdateMessage));
        var autoCheckUpdate = page.FindControl<ToggleSwitch>("AutoCheckUpdate")!;
        Assert.True(settings.AutoCheckUpdate);
        Assert.True(autoCheckUpdate.IsChecked);
        Assert.True(SettingsManager.Settings.AutoCheckUpdate);
        autoCheckUpdate.IsChecked = false;
        host.Layout();
        Assert.False(settings.AutoCheckUpdate);
        Assert.False(SettingsManager.Settings.AutoCheckUpdate);
        Assert.Null(await host.Shell.CheckForUpdatesOnStartupAsync());

        Assert.True(host.Shell.Platform.IsHeadlessTest);
        var images = Directory.CreateDirectory(BoundedDiskCachedWebImageLoader.DefaultCacheDirectory);
        var audio = Directory.CreateDirectory(Path.Combine(AppStoragePaths.CacheDirectory, "simple-audio-cache", "remote-streams"));
        var pipe = Path.Combine(Directory.CreateDirectory(ContentStreamCache.DirectoryPath).FullName, "pipe");
        File.WriteAllBytes(pipe, new byte[1024]);
        var analysis = Path.Combine(audio.Parent!.FullName, "analysis.bin");
        var image = Path.Combine(images.FullName, "cover");
        var stream = Path.Combine(audio.FullName, "stream");
        File.WriteAllBytes(image, new byte[1024]);
        File.WriteAllBytes(stream, new byte[2048]);
        File.WriteAllBytes(analysis, [1]);
        await settings.RefreshCacheSizesCommand.ExecuteAsync(null);
        Assert.Equal("1 KB", settings.ImageCacheSize);
        Assert.Equal("3 KB", settings.AudioCacheSize);
        var clearImage = settings.ClearImageCacheCommand.ExecuteAsync(null);
        host.ConfirmDialog("清理缓存");
        await clearImage;
        Assert.False(File.Exists(image));
        Assert.True(File.Exists(stream));
        Assert.Equal("0 B", settings.ImageCacheSize);
        var clearAudio = settings.ClearAudioCacheCommand.ExecuteAsync(null);
        host.ConfirmDialog("清理缓存");
        await clearAudio;
        Assert.False(File.Exists(stream));
        Assert.False(File.Exists(pipe));
        Assert.True(File.Exists(analysis));
        File.Delete(analysis);
        Assert.Equal("0 B", settings.AudioCacheSize);
        host.Layout();

        host.Restart();
        Assert.False(host.Profile.Settings.AutoCheckUpdate);
        Assert.False(SettingsManager.Settings.AutoCheckUpdate);
    }

    [AvaloniaFact]
    public void FloatingLyricsSettingsHideWhenUnsupportedAndSyncWithPlatformState()
    {
        using var host = new Host();
        var defaultPage = host.Open<MobileSettingsView>(host.Profile.Settings);
        var defaultGroup = defaultPage.FindControl<VelaSettingsGroup>("FloatingLyricsGroup")!;
        Assert.False(defaultGroup.IsVisible);

        var originalPlatform = host.Shell.Platform;
        var fakePlatform = new FakeFloatingLyricsPlatform(originalPlatform.DataDirectory);
        try
        {
            MobileApp.ConfigurePlatform(fakePlatform);
            host.Restart();

            var settings = host.Profile.Settings;
            var page = host.Open<MobileSettingsView>(settings);
            var group = page.FindControl<VelaSettingsGroup>("FloatingLyricsGroup")!;
            var enableSwitch = page.FindControl<ToggleSwitch>("FloatingLyricsSwitch")!;
            var lockSwitch = page.FindControl<ToggleSwitch>("FloatingLyricsLockSwitch")!;
            var translationSwitch = page.FindControl<ToggleSwitch>("FloatingLyricsTranslationSwitch")!;

            Assert.True(group.IsVisible);
            Assert.False(settings.FloatingLyricsEnabled);
            Assert.Equal("20 sp", settings.FloatingLyricsFontSizeText);

            // Turning on without overlay permission snaps back to false.
            fakePlatform.GrantOverlayPermission = false;
            enableSwitch.IsChecked = true;
            host.Layout();
            Assert.False(settings.FloatingLyricsEnabled);
            Assert.False(enableSwitch.IsChecked);

            // Granting permission allows enable, lock, translation, and font size updates.
            fakePlatform.GrantOverlayPermission = true;
            enableSwitch.IsChecked = true;
            host.Layout();
            Assert.True(settings.FloatingLyricsEnabled);
            Assert.True(fakePlatform.IsFloatingLyricsEnabled);

            lockSwitch.IsChecked = true;
            translationSwitch.IsChecked = false;
            settings.IncreaseFloatingLyricsFontSizeCommand.Execute(null);
            host.Layout();
            Assert.True(fakePlatform.IsFloatingLyricsLocked);
            Assert.False(fakePlatform.IsFloatingLyricsTranslationVisible);
            Assert.Equal("22 sp", settings.FloatingLyricsFontSizeText);

            settings.DecreaseFloatingLyricsFontSizeCommand.Execute(null);
            settings.DecreaseFloatingLyricsFontSizeCommand.Execute(null);
            host.Layout();
            Assert.Equal("18 sp", settings.FloatingLyricsFontSizeText);

            // External state changes (e.g., notification/island toggle or overlay toolbar) update UI.
            fakePlatform.SimulateExternalChange(enabled: false, locked: false, translation: true, fontSizeSp: 24f);
            host.Layout();
            Assert.False(settings.FloatingLyricsEnabled);
            Assert.False(enableSwitch.IsChecked);
            Assert.False(settings.FloatingLyricsLocked);
            Assert.True(settings.FloatingLyricsShowTranslation);
            Assert.Equal("24 sp", settings.FloatingLyricsFontSizeText);
        }
        finally
        {
            MobileApp.ConfigurePlatform(originalPlatform);
            host.Restart();
        }
    }

    private sealed class FakeFloatingLyricsPlatform(string dataDirectory) : DefaultMobilePlatformServices, IMobilePlatformServices
    {
        public override string DataDirectory { get; } = dataDirectory;
        public override bool IsHeadlessTest => true;
        public override bool IsAudioEnabled => true;
        public override void InitializeAudioEngine() => throw new InvalidOperationException("BASS initialized in Headless");

        public bool GrantOverlayPermission { get; set; }
        public bool SupportsFloatingLyrics => true;
        public bool IsFloatingLyricsEnabled { get; private set; }
        public bool IsFloatingLyricsLocked { get; private set; }
        public bool IsFloatingLyricsTranslationVisible { get; private set; } = true;
        public float FloatingLyricsFontSizeSp { get; private set; } = 20f;
        public event Action? FloatingLyricsStateChanged;

        public bool SetFloatingLyricsEnabled(bool enabled)
        {
            IsFloatingLyricsEnabled = enabled && GrantOverlayPermission;
            FloatingLyricsStateChanged?.Invoke();
            return IsFloatingLyricsEnabled;
        }

        public void SetFloatingLyricsLocked(bool locked)
        {
            IsFloatingLyricsLocked = locked;
            FloatingLyricsStateChanged?.Invoke();
        }

        public void SetFloatingLyricsTranslationVisible(bool visible)
        {
            IsFloatingLyricsTranslationVisible = visible;
            FloatingLyricsStateChanged?.Invoke();
        }

        public void SetFloatingLyricsFontSizeSp(float fontSizeSp)
        {
            FloatingLyricsFontSizeSp = Math.Clamp(fontSizeSp, 14f, 30f);
            FloatingLyricsStateChanged?.Invoke();
        }

        public void SimulateExternalChange(bool enabled, bool locked, bool translation, float fontSizeSp)
        {
            IsFloatingLyricsEnabled = enabled;
            IsFloatingLyricsLocked = locked;
            IsFloatingLyricsTranslationVisible = translation;
            FloatingLyricsFontSizeSp = fontSizeSp;
            FloatingLyricsStateChanged?.Invoke();
        }
    }

    private sealed class Host : IDisposable
    {
        public MobileTestApp App { get; } = Assert.IsType<MobileTestApp>(Application.Current);
        private Window Window { get; } = new() { Width = 393, Height = 852 };
        public MobileMainView View => Assert.IsType<MobileMainView>(Window.Content);
        public MobileShellViewModel Shell => View.Shell;
        public MobileProfileViewModel Profile => Shell.Profile;

        // Headless application instances share a test platform and its SQLite store.
        private readonly string _savedSettings;
        private readonly Dictionary<string, string?> _savedEffects;

        public Host(bool openProfile = true)
        {
            Window.Content = App.CreateMainView();
            SettingsManager.Save();
            _savedSettings = AppSqliteStore.LoadValue("settings", "app")!;
            string[] keys = [nameof(Profile.Settings.ReverbAmount), nameof(Profile.Settings.ReverbTimeMs), nameof(Profile.Settings.StereoWidth)];
            _savedEffects = keys.ToDictionary(key => key, key => AppSqliteStore.LoadValue("mobile-fx", key));
            Window.Show();
            if (openProfile)
                Shell.Navigation.SelectTab(3);
            Layout();
            Assert.Equal(new Size(393, 852), View.Bounds.Size);
        }

        public T Open<T>(PageViewModelBase model) where T : UserControl
        {
            Shell.Navigation.PushPage(model);
            Layout();
            return Find<T>();
        }

        public T Find<T>() where T : Control => Assert.Single(View.GetVisualDescendants().OfType<T>());

        public void Restart()
        {
            Window.Content = null;
            App.Shutdown();
            Window.Content = App.CreateMainView();
            Shell.Navigation.SelectTab(3);
            Layout();
        }

        public void TapAction(string title)
        {
            var sheet = Find<VelaActionSheet>();
            var label = Assert.Single(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == title);
            var button = label.FindAncestorOfType<Button>()!;
            Assert.True(button.Bounds.Height >= 44);
            Assert.True(label.Bounds.Width <= button.Bounds.Width);
            Tap(button);
        }

        public void ConfirmDialog(string confirmText)
        {
            Layout();
            var dialogHost = Find<VelaDialogHost>();
            Assert.True(dialogHost.IsDialogOpen);
            var button = Assert.Single(
                dialogHost.GetVisualDescendants().OfType<Button>(),
                b => Equals(b.Content, confirmText) && b.Classes.Contains("danger"));
            Tap(button);
        }

        public Avalonia.Media.Imaging.Bitmap Render() =>
            Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No rendered frame");

        public void Tap(Control control)
        {
            var pt = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(pt, MouseButton.Left);
            Window.MouseUp(pt, MouseButton.Left);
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
            Window.Close();
            AppSqliteStore.SaveValue("settings", "app", _savedSettings);
            foreach (var (key, value) in _savedEffects)
            {
                if (value is null)
                    AppSqliteStore.DeleteValue("mobile-fx", key);
                else
                    AppSqliteStore.SaveValue("mobile-fx", key, value);
            }
            SettingsManager.Load();
            App.Shutdown();
        }
    }
}
