using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KaMusic.Mobile.Views.Extended;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Vela.Avalonia.Controls;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class CustomDailySettingsTests
{
    private const string Subscription = "https://example.invalid/sub/test/all.json";

    [AvaloniaFact]
    public void OnlyVersionRowTapsCountTowardsUnlock()
    {
        using var host = new Host();
        var page = host.Find<MobileSettingsView>();
        var group = page.GetControl<VelaSettingsGroup>("LabSettingsGroup");
        Assert.False(group.IsVisible);
        var version = page.GetControl<VelaSettingsRow>("VersionRow");
        Assert.Equal("KaMusic", version.Title);
        Assert.Equal(host.Settings.VersionText, version.Description);
        Assert.Same(host.Settings.TapVersionCommand, version.Command);
        var update = Assert.IsType<Button>(version.Content);
        Assert.Equal("检查更新", update.Content);
        Assert.Same(host.Settings.CheckForUpdatesCommand, update.Command);

        host.Tap(version);
        host.Tap(version);
        host.Tap(update);
        Assert.False(string.IsNullOrWhiteSpace(host.Settings.UpdateMessage));
        Assert.False(host.Settings.HasLabUnlockHint);
        host.Tap(version);
        AssertHint("再点击 2 次解锁实验室入口");
        host.Tap(version);
        AssertHint("再点击 1 次解锁实验室入口");
        Assert.False(group.IsVisible);
        host.Tap(version);
        Assert.True(group.IsEffectivelyVisible);
        Assert.Contains("已解锁", host.Settings.LabUnlockHint);
        SettingsManager.Load();
        Assert.True(SettingsManager.Settings.CustomDailyRecommend.LabUnlocked);
        host.Tap(version);
        AssertHint("实验室入口已解锁，可在下方「实验室」进入配置。");

        void AssertHint(string hint)
        {
            Assert.Equal(hint, host.Settings.LabUnlockHint);
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == hint);
        }
    }

    [AvaloniaFact]
    public void SavingOnPhoneActivatesDailySourceSwitcherAndHidingKeepsSubscription()
    {
        using var host = new Host();
        var settings = host.Settings;
        for (var i = 0; i < 5; i++)
            settings.TapVersionCommand.Execute(null);
        host.Layout();
        var page = host.Find<MobileSettingsView>();
        Assert.IsType<ScrollViewer>(page.Content).ScrollToEnd();
        host.Layout();
        var entry = Assert.Single(page.GetVisualDescendants().OfType<VelaSettingsRow>(),
            row => row.Title == "自定义每日推荐");
        Assert.Equal("未开启", entry.Description);
        host.Tap(entry);
        var view = host.Find<MobileCustomDailySettingsView>();
        var model = Assert.IsType<MobileCustomDailySettingsViewModel>(host.Shell.Navigation.CurrentPage);
        Assert.Same(model, view.DataContext);
        host.Tap(Assert.Single(view.GetVisualDescendants().OfType<ToggleSwitch>()));
        Assert.True(SettingsManager.Settings.CustomDailyRecommend.Enabled);
        Assert.Equal("已开启 · 全部聚合", settings.CustomDailySummary);

        var link = Assert.Single(view.GetVisualDescendants().OfType<TextBox>());
        Assert.InRange(link.Bounds.Width, 300, 361);
        Assert.True(link.Bounds.Height >= 44);
        link.Text = $"  {Subscription}  ";
        // Keep the shared daily VM on its offline native transport during this UI test.
        var picker = Assert.Single(view.GetVisualDescendants().OfType<ComboBox>());
        picker.SelectedItem = DailyRecommendSourceOption.Find("kugou");
        host.Layout();
        Assert.Equal("已开启 · 酷狗原生", settings.CustomDailySummary);
        Assert.Equal("kugou", SettingsManager.Settings.CustomDailyRecommend.DefaultSource);
        Assert.Empty(SettingsManager.Settings.CustomDailyRecommend.Url);
        Assert.False(host.Shell.DailyRecommend.IsCustomDailySourceEnabled);

        var buttons = view.GetVisualDescendants().OfType<Button>().ToArray();
        var save = Assert.Single(buttons, b => b.Command == model.SaveCustomDailyRecommendSettingsCommand);
        var test = Assert.Single(buttons, b => b.Command == model.TestCustomDailyRecommendCommand);
        Assert.True(save.Bounds.Height >= 44 && test.Bounds.Height >= 44);
        host.Tap(save);
        Assert.Equal("已保存并应用到每日推荐。", model.CustomDailyRecommendStatus);
        Assert.Equal(Subscription, link.Text);
        Assert.True(host.Shell.DailyRecommend.IsCustomDailySourceEnabled);
        SettingsManager.Load();
        var saved = SettingsManager.Settings.CustomDailyRecommend;
        Assert.True(saved.Enabled);
        Assert.Equal(Subscription, saved.Url);
        Assert.Equal("kugou", saved.DefaultSource);
        Assert.Equal("existing-token", saved.BearerToken);
        using var frame = host.Render();
        Assert.Equal(new PixelSize(393, 852), frame.PixelSize);

        host.Tap(Assert.Single(view.GetVisualDescendants().OfType<VelaSettingsRow>(),
            row => row.Command == model.HideCustomDailyLabCommand));
        Assert.Same(settings, host.Shell.Navigation.CurrentPage);
        Assert.False(host.Find<MobileSettingsView>().GetControl<VelaSettingsGroup>("LabSettingsGroup").IsVisible);
        Assert.False(settings.HasLabUnlockHint);
        SettingsManager.Load();
        Assert.False(SettingsManager.Settings.CustomDailyRecommend.LabUnlocked);
        Assert.True(SettingsManager.Settings.CustomDailyRecommend.Enabled);
        host.Shell.OpenDailyRecommendCommand.Execute(null);
        host.Layout();
        var daily = host.Find<MobileDailyRecommendView>();
        var sources = Assert.Single(daily.GetVisualDescendants().OfType<VelaSegmentedControl>());
        Assert.True(sources.IsEffectivelyVisible);
        Assert.Equal(4, sources.SelectedIndex);
    }

    [AvaloniaFact]
    public void InvalidUrlDoesNotReplaceSubscriptionAndReopeningDiscardsDraft()
    {
        using var host = new Host();
        var cfg = SettingsManager.Settings.CustomDailyRecommend;
        cfg.LabUnlocked = cfg.Enabled = true;
        cfg.Url = Subscription;
        cfg.DefaultSource = "netease";
        SettingsManager.Save();
        host.Settings.OpenCustomDailySettingsCommand.Execute(null);
        host.Layout();
        var model = Assert.IsType<MobileCustomDailySettingsViewModel>(host.Shell.Navigation.CurrentPage);
        model.CustomDailyRecommendUrl = "ftp://bad";
        model.SaveCustomDailyRecommendSettingsCommand.Execute(null);
        host.Layout();
        Assert.Contains("http/https", model.CustomDailyRecommendStatus);
        Assert.Contains(host.Find<MobileCustomDailySettingsView>().GetVisualDescendants().OfType<TextBlock>(),
            t => t.IsEffectivelyVisible && t.Text == model.CustomDailyRecommendStatus);
        Assert.Equal(Subscription, cfg.Url);
        SettingsManager.Load();
        Assert.Equal(Subscription, SettingsManager.Settings.CustomDailyRecommend.Url);
        Assert.True(host.Shell.Navigation.GoBack());
        host.Layout();
        host.Settings.OpenCustomDailySettingsCommand.Execute(null);
        host.Layout();
        Assert.Same(model, host.Shell.Navigation.CurrentPage);
        Assert.Equal(Subscription, model.CustomDailyRecommendUrl);
        Assert.Equal("netease", model.SelectedCustomDailyRecommendSource.Key);
        Assert.False(model.HasCustomDailyRecommendStatus);
    }

    [AvaloniaFact]
    public async Task ChangesNotifyImmediatelyAndProbeUsesStoredTokenWithoutSavingDraft()
    {
        using var host = new Host();
        using var http = new HttpClient(new ProbeHandler());
        var messenger = new WeakReferenceMessenger();
        var changes = 0;
        messenger.Register<CustomDailyRecommendSettingsChangedEvent>(this, (_, _) => changes++);
        var model = new MobileCustomDailySettingsViewModel(host.Shell.Navigation,
            new CustomDailyRecommendClient(http), messenger, host.Shell.ToastManager);
        model.LoadFromSettings();
        Assert.Equal(0, changes);
        await model.TestCustomDailyRecommendCommand.ExecuteAsync(null);
        Assert.Equal("请先填写自定义日推服务地址。", model.CustomDailyRecommendStatus);
        model.CustomDailyRecommendEnabled = true;
        Assert.Equal(1, changes);
        model.SelectedCustomDailyRecommendSource = DailyRecommendSourceOption.Find("kugou");
        Assert.Equal(2, changes);
        SettingsManager.Load();
        Assert.True(SettingsManager.Settings.CustomDailyRecommend.Enabled);
        Assert.Equal("kugou", SettingsManager.Settings.CustomDailyRecommend.DefaultSource);
        model.CustomDailyRecommendUrl = "https://example.invalid";
        await model.TestCustomDailyRecommendCommand.ExecuteAsync(null);
        Assert.False(model.IsTestingCustomDailyRecommend);
        Assert.Equal("连接成功：获取到 1 首推荐歌曲（测试）", model.CustomDailyRecommendStatus);
        Assert.Empty(SettingsManager.Settings.CustomDailyRecommend.Url);
        Assert.Equal(2, changes);
        model.SaveCustomDailyRecommendSettingsCommand.Execute(null);
        Assert.Equal(3, changes);
        model.CustomDailyRecommendUrl = "ftp://bad";
        model.SaveCustomDailyRecommendSettingsCommand.Execute(null);
        Assert.Equal(3, changes);
        await model.TestCustomDailyRecommendCommand.ExecuteAsync(null);
        Assert.StartsWith("连接失败：", model.CustomDailyRecommendStatus);
        Assert.False(model.IsTestingCustomDailyRecommend);
    }

    private sealed class ProbeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("Bearer existing-token", request.Headers.Authorization?.ToString());
            Assert.Equal("?source=all", request.RequestUri?.Query);
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""
                    {"status":1,"data":{"sub_title":"测试","song_list":[{"hash":"abcd"}]}}
                    """)
            });
        }
    }

    private sealed class Host : IDisposable
    {
        private readonly MobileTestApp _app = Assert.IsType<MobileTestApp>(Application.Current);
        private readonly Window _window = new() { Width = 393, Height = 852 };
        private readonly CustomDailyRecommendSettings _original;
        public MobileShellViewModel Shell => Assert.IsType<MobileMainView>(_window.Content).Shell;
        public MobileSettingsViewModel Settings => Shell.Profile.Settings;

        public Host()
        {
            _window.Content = _app.CreateMainView();
            _original = SettingsManager.Settings.CustomDailyRecommend;
            SettingsManager.Settings.CustomDailyRecommend = new() { BearerToken = "existing-token" };
            _window.Show();
            Shell.Navigation.SelectTab(3);
            Shell.Navigation.PushPage(Settings);
            Layout();
            Assert.IsType<ScrollViewer>(Find<MobileSettingsView>().Content).ScrollToEnd();
            Layout();
        }

        public T Find<T>() where T : Control => Assert.Single(_window.GetVisualDescendants().OfType<T>());

        public void Tap(Control control)
        {
            var pt = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), _window)!.Value;
            _window.MouseDown(pt, MouseButton.Left);
            _window.MouseUp(pt, MouseButton.Left);
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        public Avalonia.Media.Imaging.Bitmap Render() =>
            _window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No rendered frame");

        public void Dispose()
        {
            _window.Close();
            SettingsManager.Settings.CustomDailyRecommend = _original;
            SettingsManager.Save();
            _app.Shutdown();
        }
    }
}
