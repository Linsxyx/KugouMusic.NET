using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Extended;
using KuGou.Net.Abstractions;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Vela.Avalonia;
using Vela.Avalonia.Charts;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class ExtendedViewsTests
{
    [AvaloniaFact]
    public void GuestProfileHasOneShortcutPerFeatureAndOpensAllFiveDetails()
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
        var avatar = Assert.Single(page.GetVisualDescendants().OfType<VelaAvatar>());
        Assert.Equal(new Size(64, 64), avatar.Bounds.Size);
        Assert.Equal(profile.UserName, avatar.DisplayName);
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), text =>
            text.IsEffectivelyVisible && text.Text == "登录同步歌单、听歌记录与云盘");
        Assert.False(page.GetControl<ItemsControl>("RecentSongs").IsEffectivelyVisible);
        Assert.Empty(page.GetVisualDescendants().OfType<VelaSettingsGroup>());
        var rows = page.GetVisualDescendants().OfType<VelaSettingsRow>().ToArray();
        Assert.Equal(["主题外观", "音质与播放设置", "检查更新"], rows.Select(row => row.Title));
        Assert.Same(profile.OpenSettingsCommand, rows[1].Command);
        Assert.Same(profile.Settings.CheckForUpdatesCommand, rows[2].Command);
        Assert.Equal(profile.Settings.VersionText, rows[2].Description);
        using var guestFrame = host.Render();
        Assert.Equal(new PixelSize(393, 852), guestFrame.PixelSize);

        var buttons = page.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        (Control Target, PageViewModelBase Model, Type Page)[] cases =
        [
            (Assert.Single(buttons, b => b.Command == profile.OpenHistoryCommand), profile.History, typeof(MobileHistoryView)),
            (Assert.Single(buttons, b => b.Command == profile.OpenEqualizerCommand), profile.Equalizer, typeof(MobileEqSettingsView)),
            (Assert.Single(buttons, b => b.Command == profile.OpenCloudCommand), profile.Cloud, typeof(MobileUserCloudView)),
            (Assert.Single(buttons, b => b.Command == profile.OpenLocalMusicCommand), profile.LocalMusic, typeof(MobileLocalMusicView)),
            (rows[1], profile.Settings, typeof(MobileSettingsView))
        ];

        foreach (var (target, model, type) in cases)
        {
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
        Assert.Single(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        host.Shell.ActionSheets.Close();

        var tabs = view.FindControl<VelaSegmentedControl>("Tabs")!;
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
        view.FindControl<VelaSegmentedControl>("Tabs")!.SelectedIndex = 2;
        host.Layout();
        Assert.True(history.ShowCloudNeedLogin);
        Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b =>
            b.IsEffectivelyVisible && b.Command == host.Profile.OpenLoginCommand);

        history.IsCloudLoggedIn = true;
        history.CloudHistoryItems.Add(new HistorySongRowItem("abcd", song, "09:20", ""));
        history.HasCloudLoadedOnce = history.HasCloudData = true;
        host.Layout();
        Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b =>
            b.IsEffectivelyVisible && b.Command == history.PlayCloudSongCommand && ReferenceEquals(b.CommandParameter, song));
        Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b =>
            b.IsEffectivelyVisible && b.Command == history.PlayAllCommand && b.IsEffectivelyEnabled);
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
        settings.Surround = false;
        Assert.True(host.Shell.Navigation.PopPage());
        host.Layout();
        Assert.Equal("1250", AppSqliteStore.LoadValue("mobile-fx", nameof(settings.ReverbTimeMs)));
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
        localPage.FindControl<TextBox>("SongQuery")!.Text = "山间";
        host.Layout();
        var localTracks = localPage.FindControl<MobileTrackList>("LocalTracks")!;
        Assert.Same(next, Assert.Single(localTracks.Songs!));
        Assert.Contains(localTracks.GetVisualDescendants().OfType<Button>(), b =>
            b.Command == host.Shell.ShowSongActionsCommand && ReferenceEquals(b.CommandParameter, next));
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
        settings.SeamlessTransition = false;
        settings.ChannelMode = settings.ChannelModes[2];
        Assert.True(SettingsManager.Settings.EnableVolumeNormalization);
        Assert.False(SettingsManager.Settings.EnableSeamlessTransition);
        Assert.Equal(settings.ChannelMode.Mode, SettingsManager.Settings.AudioChannelMode);
        await settings.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.False(string.IsNullOrWhiteSpace(settings.UpdateMessage));

        Assert.True(host.Shell.Platform.IsHeadlessTest);
        var images = Directory.CreateDirectory(BoundedDiskCachedWebImageLoader.DefaultCacheDirectory);
        var audio = Directory.CreateDirectory(Path.Combine(AppStoragePaths.CacheDirectory, "simple-audio-cache", "remote-streams"));
        var analysis = Path.Combine(audio.Parent!.FullName, "analysis.bin");
        var image = Path.Combine(images.FullName, "cover");
        var stream = Path.Combine(audio.FullName, "stream");
        File.WriteAllBytes(image, new byte[1024]);
        File.WriteAllBytes(stream, new byte[2048]);
        File.WriteAllBytes(analysis, [1]);
        await settings.RefreshCacheSizesCommand.ExecuteAsync(null);
        Assert.Equal("1 KB", settings.ImageCacheSize);
        Assert.Equal("2 KB", settings.AudioCacheSize);
        await settings.ClearImageCacheCommand.ExecuteAsync(null);
        Assert.False(File.Exists(image));
        Assert.True(File.Exists(stream));
        Assert.Equal("0 B", settings.ImageCacheSize);
        await settings.ClearAudioCacheCommand.ExecuteAsync(null);
        Assert.False(File.Exists(stream));
        Assert.True(File.Exists(analysis));
        File.Delete(analysis);
        Assert.Equal("0 B", settings.AudioCacheSize);
        host.Layout();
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
