using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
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
    public async Task SavingOnPhoneActivatesDailySourceSwitcherAndHidingKeepsSubscription()
    {
        using var host = new Host();
        using var feedHttp = new HttpClient(new FeedStubHandler(new Dictionary<string, string?>
        {
            ["all"] = BuildFeedJson("聚合推荐", "ALL1", "聚合曲"),
            ["netease"] = BuildFeedJson("网易云日推", "NE1", "网易云曲"),
            ["qqmusic"] = BuildFeedJson("QQ 音乐日推", "QQ1", "QQ 音乐曲"),
            ["ytmusic"] = BuildEmptyFeedJson()
        }));
        CustomDailyClient(host.Shell.DailyRecommend) = new CustomDailyRecommendClient(feedHttp, disposeClient: false);
        DailyDiscoveryClient(host.Shell.DailyRecommend) = new RecommendClient(
            new RawDiscoveryApi(new StaticNativeTransport(BuildFeedJson("酷狗原生", "KG1", "酷狗曲"))),
            DailySessionManager(host.Shell.DailyRecommend));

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
        await host.WaitForAsync(() => host.Shell.DailyRecommend.ShowDailySourceSwitcher);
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
        Assert.Equal(["all", "netease", "qqmusic", "kugou"],
            host.Shell.DailyRecommend.AvailableDailySources.Select(static s => s.Key).ToArray());
        Assert.Equal(3, sources.SelectedIndex);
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

    [AvaloniaFact]
    public async Task DynamicDailySourcesOrderNeteaseAndQqFirstAndUseCacheOnTabSwitch()
    {
        using var host = new Host();
        var handler = new FeedStubHandler(new Dictionary<string, string?>
        {
            ["all"] = BuildFeedJson("聚合推荐", "ALL1", "聚合曲"),
            ["netease"] = BuildFeedJson("网易云日推", "NE1", "网易云曲"),
            ["qqmusic"] = BuildFeedJson("QQ 音乐日推", "QQ1", "QQ 音乐曲"),
            ["ytmusic"] = BuildEmptyFeedJson()
        });
        using var http = new HttpClient(handler);
        var vm = host.Shell.DailyRecommend;
        CustomDailyClient(vm) = new CustomDailyRecommendClient(http, disposeClient: false);
        DailyDiscoveryClient(vm) = new RecommendClient(
            new RawDiscoveryApi(new StaticNativeTransport(BuildFeedJson("酷狗原生", "KG1", "酷狗曲"))),
            DailySessionManager(vm));

        SettingsManager.Settings.CustomDailyRecommend = new CustomDailyRecommendSettings
        {
            Enabled = true,
            Url = "https://example.invalid/sub/order-test/all.json",
            DefaultSource = "all"
        };

        host.Shell.OpenDailyRecommendCommand.Execute(null);
        host.Layout();
        await vm.LoadContentAsync();
        host.Layout();

        Assert.Equal(["all", "netease", "qqmusic", "kugou"],
            vm.AvailableDailySources.Select(static s => s.Key).ToArray());
        Assert.Equal("all", vm.SelectedDailySource);
        Assert.Equal(0, vm.SelectedDailySourceIndex);
        Assert.Equal("聚合曲", Assert.Single(vm.Songs).Name);

        var daily = host.Find<MobileDailyRecommendView>();
        var sources = Assert.Single(daily.GetVisualDescendants().OfType<VelaSegmentedControl>());
        Assert.True(sources.IsEffectivelyVisible);
        Assert.Equal(0, sources.SelectedIndex);
        var labels = sources.GetVisualDescendants().OfType<VelaSegmentedItem>()
            .Select(static item => item.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text ?? string.Empty)
            .ToArray();
        Assert.Equal(["全部", "网易云", "QQ 音乐", "酷狗"], labels);

        var requestsBeforeSwitch = handler.RequestCount;
        sources.SelectedIndex = 2; // QQ 音乐
        await host.WaitForAsync(() => vm.Songs.Count == 1 && vm.Songs[0].Name == "QQ 音乐曲");
        Assert.Equal("qqmusic", vm.SelectedDailySource);
        Assert.Equal(requestsBeforeSwitch, handler.RequestCount);
    }

    [AvaloniaFact]
    public async Task SingleCustomPlatformHidesAllAggregateAndResolvesDefaultSource()
    {
        using var host = new Host();
        var handler = new FeedStubHandler(new Dictionary<string, string?>
        {
            ["all"] = BuildFeedJson("单平台聚合", "NE1", "网易云曲"),
            ["netease"] = BuildFeedJson("网易云日推", "NE1", "网易云曲"),
            ["qqmusic"] = BuildEmptyFeedJson(),
            ["ytmusic"] = BuildEmptyFeedJson()
        });
        using var http = new HttpClient(handler);
        var vm = host.Shell.DailyRecommend;
        CustomDailyClient(vm) = new CustomDailyRecommendClient(http, disposeClient: false);
        DailyDiscoveryClient(vm) = new RecommendClient(
            new RawDiscoveryApi(new StaticNativeTransport(BuildFeedJson("酷狗原生", "KG1", "酷狗曲"))),
            DailySessionManager(vm));

        SettingsManager.Settings.CustomDailyRecommend = new CustomDailyRecommendSettings
        {
            Enabled = true,
            Url = "https://example.invalid/sub/single-platform/all.json",
            DefaultSource = "all"
        };

        host.Shell.OpenDailyRecommendCommand.Execute(null);
        host.Layout();
        await vm.LoadContentAsync();
        host.Layout();

        Assert.Equal(["netease", "kugou"], vm.AvailableDailySources.Select(static s => s.Key).ToArray());
        Assert.Equal("netease", vm.SelectedDailySource);
        Assert.Equal(0, vm.SelectedDailySourceIndex);
        Assert.Equal("网易云曲", Assert.Single(vm.Songs).Name);

        var daily = host.Find<MobileDailyRecommendView>();
        var sources = Assert.Single(daily.GetVisualDescendants().OfType<VelaSegmentedControl>());
        Assert.True(sources.IsEffectivelyVisible);
        Assert.Equal(0, sources.SelectedIndex);
        var labels = sources.GetVisualDescendants().OfType<VelaSegmentedItem>()
            .Select(static item => item.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text ?? string.Empty)
            .ToArray();
        Assert.Equal(["网易云", "酷狗"], labels);
    }

    [AvaloniaFact]
    public async Task RefreshShrinksAvailableSourcesEvictsCacheAndKeepsSwitcherSelected()
    {
        using var host = new Host();
        var feeds = new Dictionary<string, string?>
        {
            ["all"] = BuildFeedJson("聚合推荐", "ALL1", "聚合曲"),
            ["netease"] = BuildFeedJson("网易云日推", "NE1", "网易云曲"),
            ["qqmusic"] = BuildFeedJson("QQ 音乐日推", "QQ1", "QQ 音乐曲"),
            ["ytmusic"] = BuildEmptyFeedJson()
        };
        var handler = new FeedStubHandler(feeds);
        using var http = new HttpClient(handler);
        var vm = host.Shell.DailyRecommend;
        CustomDailyClient(vm) = new CustomDailyRecommendClient(http, disposeClient: false);
        DailyDiscoveryClient(vm) = new RecommendClient(
            new RawDiscoveryApi(new StaticNativeTransport(BuildFeedJson("酷狗原生", "KG1", "酷狗曲"))),
            DailySessionManager(vm));

        const string url = "https://example.invalid/sub/refresh-shrink/all.json";
        SettingsManager.Settings.CustomDailyRecommend = new CustomDailyRecommendSettings
        {
            Enabled = true,
            Url = url,
            DefaultSource = "qqmusic"
        };

        host.Shell.OpenDailyRecommendCommand.Execute(null);
        host.Layout();
        await vm.LoadContentAsync();
        host.Layout();

        Assert.Equal(["all", "netease", "qqmusic", "kugou"],
            vm.AvailableDailySources.Select(static s => s.Key).ToArray());
        Assert.Equal("qqmusic", vm.SelectedDailySource);
        Assert.Equal(2, vm.SelectedDailySourceIndex);

        var cache = DailyCache(vm);
        var qqCacheKey = DailyRecommendCachePolicy.BuildCustomKey(url, "qqmusic");
        Assert.True(cache.TryGetFresh(qqCacheKey, out _));

        // 服务端移除 QQ 音乐，只剩网易云；刷新后应隐藏 QQ 音乐和多余的「全部聚合」，并自动切回网易云且选中索引 0。
        feeds["qqmusic"] = BuildEmptyFeedJson();
        await vm.RefreshDailyRecommendationsCommand.ExecuteAsync(null);
        host.Layout();

        Assert.Equal(["netease", "kugou"], vm.AvailableDailySources.Select(static s => s.Key).ToArray());
        Assert.Equal("netease", vm.SelectedDailySource);
        Assert.Equal(0, vm.SelectedDailySourceIndex);
        Assert.Equal("网易云曲", Assert.Single(vm.Songs).Name);
        Assert.False(cache.TryGetFresh(qqCacheKey, out _));

        var daily = host.Find<MobileDailyRecommendView>();
        var sources = Assert.Single(daily.GetVisualDescendants().OfType<VelaSegmentedControl>());
        Assert.Equal(0, sources.SelectedIndex);
    }

    [AvaloniaFact]
    public async Task AllEmptyCustomSourcesHideSwitcherAndFallbackToKuGouNative()
    {
        using var host = new Host();
        var handler = new FeedStubHandler(new Dictionary<string, string?>
        {
            ["all"] = BuildEmptyFeedJson(),
            ["netease"] = BuildEmptyFeedJson(),
            ["qqmusic"] = BuildEmptyFeedJson(),
            ["ytmusic"] = BuildEmptyFeedJson()
        });
        using var http = new HttpClient(handler);
        var vm = host.Shell.DailyRecommend;
        DailyCache(vm).Remove(DailyRecommendCachePolicy.BuildNativeKey(DailySessionManager(vm).Session.UserId));
        CustomDailyClient(vm) = new CustomDailyRecommendClient(http, disposeClient: false);
        DailyDiscoveryClient(vm) = new RecommendClient(
            new RawDiscoveryApi(new StaticNativeTransport(BuildFeedJson("酷狗原生", "KG1", "酷狗原生曲"))),
            DailySessionManager(vm));

        SettingsManager.Settings.CustomDailyRecommend = new CustomDailyRecommendSettings
        {
            Enabled = true,
            Url = "https://example.invalid/sub/all-empty/all.json",
            DefaultSource = "all"
        };

        host.Shell.OpenDailyRecommendCommand.Execute(null);
        host.Layout();
        await vm.LoadContentAsync();
        host.Layout();

        Assert.Equal(["kugou"], vm.AvailableDailySources.Select(static s => s.Key).ToArray());
        Assert.False(vm.ShowDailySourceSwitcher);
        Assert.Equal("kugou", vm.SelectedDailySource);
        Assert.Equal("酷狗原生曲", Assert.Single(vm.Songs).Name);
    }

    [Fact]
    public void BuildAvailableSourcesAndOptionOrderFollowExpectedRules()
    {
        Assert.Equal(["all", "netease", "qqmusic", "ytmusic", "kugou"],
            DailyRecommendSourceOption.All.Select(static s => s.Key).ToArray());

        Assert.Equal(["all", "netease", "qqmusic", "ytmusic", "kugou"],
            DailyRecommendViewModel.BuildAvailableSources(new HashSet<string> { "all", "ytmusic", "qqmusic", "netease" }).Select(static s => s.Key).ToArray());

        Assert.Equal(["all", "netease", "qqmusic", "kugou"],
            DailyRecommendViewModel.BuildAvailableSources(new HashSet<string> { "all", "netease", "qqmusic" }).Select(static s => s.Key).ToArray());

        Assert.Equal(["netease", "kugou"],
            DailyRecommendViewModel.BuildAvailableSources(new HashSet<string> { "all", "netease" }).Select(static s => s.Key).ToArray());

        Assert.Equal(["qqmusic", "kugou"],
            DailyRecommendViewModel.BuildAvailableSources(new HashSet<string> { "all", "qqmusic" }).Select(static s => s.Key).ToArray());

        Assert.Equal(["netease", "qqmusic", "kugou"],
            DailyRecommendViewModel.BuildAvailableSources(new HashSet<string> { "netease", "qqmusic" }).Select(static s => s.Key).ToArray());

        Assert.Equal(["all", "kugou"],
            DailyRecommendViewModel.BuildAvailableSources(new HashSet<string> { "all" }).Select(static s => s.Key).ToArray());

        Assert.Equal(["kugou"],
            DailyRecommendViewModel.BuildAvailableSources(new HashSet<string>()).Select(static s => s.Key).ToArray());
    }

    [AvaloniaFact]
    public async Task MultiPlatformDailyIsVisibleByDefaultAndMutuallyExclusiveWithLab()
    {
        using var host = new Host();
        var settings = host.Settings;
        var page = host.Find<MobileSettingsView>();

        // Before unlocking Lab: Lab is hidden, Multi-Platform Daily Recommend is open & visible by default
        Assert.False(page.GetControl<VelaSettingsGroup>("LabSettingsGroup").IsVisible);
        var openRow = page.GetControl<VelaSettingsRow>("MultiPlatformDailyRow");
        Assert.True(openRow.IsEffectivelyVisible);
        Assert.Equal("多平台每日推荐", openRow.Title);
        Assert.Equal("未开启", openRow.Description);

        // Open multi-platform binding page without unlocking Lab
        settings.OpenMultiPlatformDailySettingsCommand.Execute(null);
        host.Layout();
        var localView = host.Find<MobileMultiPlatformDailyView>();
        var localModel = Assert.IsType<MobileMultiPlatformDailyViewModel>(host.Shell.Navigation.CurrentPage);
        Assert.Same(localModel, localView.DataContext);
        Assert.False(localModel.MultiPlatformDailyEnabled);

        localModel.MultiPlatformDailyEnabled = true;
        host.Layout();
        Assert.True(SettingsManager.Settings.CustomDailyRecommend.IsLocalActive);
        Assert.False(SettingsManager.Settings.CustomDailyRecommend.IsRemoteActive);
        Assert.Equal("已开启 · 全部聚合", settings.MultiPlatformDailySummary);
        Assert.Equal("未开启", settings.CustomDailySummary);

        // Paste panel mounts on demand & validates empty input
        localModel.LocalDailyBinding.OpenNeteasePasteCommand.Execute(null);
        host.Layout();
        Assert.True(localModel.LocalDailyBinding.HasActivePaste);
        await localModel.LocalDailyBinding.ActivePaste!.SubmitCommand.ExecuteAsync(null);
        Assert.True(localModel.LocalDailyBinding.ActivePaste.HasErrorMessage);
        localModel.LocalDailyBinding.ActivePaste.CancelCommand.Execute(null);
        host.Layout();
        Assert.False(localModel.LocalDailyBinding.HasActivePaste);

        // Navigate back, unlock Lab, and turn ON Lab mode -> must automatically disable Multi-Platform mode
        Assert.True(host.Shell.Navigation.GoBack());
        host.Layout();
        for (var i = 0; i < 5; i++)
            settings.TapVersionCommand.Execute(null);
        host.Layout();
        settings.OpenCustomDailySettingsCommand.Execute(null);
        host.Layout();
        var labModel = Assert.IsType<MobileCustomDailySettingsViewModel>(host.Shell.Navigation.CurrentPage);
        Assert.False(labModel.CustomDailyRecommendEnabled);

        labModel.CustomDailyRecommendEnabled = true;
        host.Layout();
        Assert.True(SettingsManager.Settings.CustomDailyRecommend.IsRemoteActive);
        Assert.False(SettingsManager.Settings.CustomDailyRecommend.IsLocalActive);
        Assert.Equal("未开启", settings.MultiPlatformDailySummary);
        Assert.Equal("已开启 · 全部聚合", settings.CustomDailySummary);

        // Navigate back to Multi-Platform page -> toggle reflects OFF; turning it ON disables Lab again
        Assert.True(host.Shell.Navigation.GoBack());
        host.Layout();
        settings.OpenMultiPlatformDailySettingsCommand.Execute(null);
        host.Layout();
        Assert.False(localModel.MultiPlatformDailyEnabled);

        localModel.MultiPlatformDailyEnabled = true;
        host.Layout();
        Assert.True(SettingsManager.Settings.CustomDailyRecommend.IsLocalActive);
        Assert.False(SettingsManager.Settings.CustomDailyRecommend.IsRemoteActive);
        Assert.Equal("已开启 · 全部聚合", settings.MultiPlatformDailySummary);
        Assert.Equal("未开启", settings.CustomDailySummary);
    }

    private static string BuildFeedJson(string subtitle, string hash, string name) =>
        JsonSerializer.Serialize(new
        {
            status = 1,
            error_code = 0,
            data = new
            {
                creation_date = "20261219",
                sub_title = subtitle,
                song_list = new[]
                {
                    new { songname = name, author_name = "测试歌手", hash, time_length = 200 }
                }
            }
        });

    private static string BuildEmptyFeedJson() =>
        """{"status":1,"error_code":0,"data":{"creation_date":"20261219","sub_title":"暂无数据","song_list":[]}}""";

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_customDailyRecommendClient")]
    private static extern ref CustomDailyRecommendClient CustomDailyClient(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_discoveryClient")]
    private static extern ref RecommendClient DailyDiscoveryClient(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dailyCache")]
    private static extern ref DailyRecommendCacheService DailyCache(DailyRecommendViewModel daily);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sessionManager")]
    private static extern ref KgSessionManager DailySessionManager(DailyRecommendViewModel daily);

    private sealed class FeedStubHandler(Dictionary<string, string?> responses) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            RequestCount++;
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var file = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "all.json";
            var source = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? file[..^5] : "all";
            if (!responses.TryGetValue(source, out var json) || json is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StaticNativeTransport(string json) : IKgTransport
    {
        public Task<JsonElement> SendAsync(KgRequest request)
        {
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(doc.RootElement.Clone());
        }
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

        public async Task WaitForAsync(Func<bool> predicate, int timeoutMs = 3000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                Layout();
                if (predicate())
                    return;
                await Task.Delay(15);
            }
            Layout();
            Assert.True(predicate(), "Timed out waiting for expected UI state.");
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
