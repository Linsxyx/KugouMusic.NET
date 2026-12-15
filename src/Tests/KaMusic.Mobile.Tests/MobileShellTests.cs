using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.DesktopPreview;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KaMusic.Mobile.Views.Extended;
using KaMusic.Mobile.Views.Player;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MobileShellTests
{
    [AvaloniaFact]
    public void TabsKeepTheirViewsAndModels()
    {
        using var host = new Host();
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        var deck = host.Get<VelaPageDeck>("PageDeck");
        var shell = host.Shell;
        Assert.Equal(["发现", "漫游", "曲库", "我的"], tabs.Items.Select(item => item.Header));
        Assert.Equal(VelaPageCacheMode.KeepAlive, deck.PageCacheMode);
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
        Assert.False(tabs.IsVisible);
        shell.Navigation.PushPage(shell.Profile.Settings);
        Assert.Equal(3, stack.Depth);
        Assert.True(host.Back());
        Assert.Equal(2, stack.Depth);
        Assert.Same(shell.Search, Assert.IsType<MobilePage>(shell.Navigation.CurrentPage).Model);
        Assert.True(shell.Navigation.PopPage());
        Assert.False(host.Back());
        Assert.False(shell.Search.IsOpen);
        Assert.True(tabs.IsVisible);
        shell.Navigation.PushPage(shell.Rank);
        shell.Navigation.PushPage(shell.DailyRecommend);
        Assert.True(shell.Navigation.PopToRoot());
        Assert.False(stack.CanGoBack);
        Assert.Same(shell.Discover, shell.Navigation.CurrentPage);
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
        foreach (var (model, view) in cases)
        {
            Assert.True(locator.Match(model));
            Assert.IsType(view, locator.Build(model));
            if (model is PageViewModelBase page && page != shell.Discover)
            {
                shell.Navigation.PushPage(page);
                host.Layout();
                Assert.Contains(host.View.GetVisualDescendants().OfType<Control>(),
                    control => control.GetType() == view && control.DataContext == page);
                Assert.True(shell.Navigation.PopPage());
            }
        }
        Assert.False(locator.Match(null));
        Assert.Null(locator.Build(new object()));
    }

    [AvaloniaFact]
    public void SafeAreaAndKeyboardReserveOnlyTheOccupiedSpace()
    {
        using var host = new Host();
        var stack = host.Get<VelaNavigationStack>("MainNavStack");
        var tabs = host.Get<VelaBottomTabBar>("BottomTabBar");
        VelaSafeArea.SetSimulatedInsets(host.View, new Thickness(0, 59, 0, 34));
        host.Layout();
        Assert.Equal(94, tabs.Bounds.Height);
        Assert.Equal(852 - 59 - 94, stack.Bounds.Height);
        host.Shell.OpenSearchCommand.Execute(null);
        host.Layout();
        Assert.Equal(852 - 59 - 34, stack.Bounds.Height);
        VelaSafeArea.SetSimulatedKeyboardHeight(host.View, 300);
        host.Layout();
        Assert.Equal(852 - 59 - 300, stack.Bounds.Height);
        VelaSafeArea.SetSimulatedKeyboardHeight(host.View, 0);
        VelaSafeArea.SetSimulatedInsets(host.View, new Thickness());
        host.Layout();
        Assert.Equal(852, stack.Bounds.Height);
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

    [AvaloniaFact]
    public void OldActivityCanBeCollectedWhileTheRootAndReplacementAreAlive()
    {
        using var host = new Host();
        var old = ReplaceView(host);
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
    private static WeakReference ReplaceView(Host host)
    {
        host.Shell.OpenSearchCommand.Execute(null);
        host.Shell.DialogManager.CreateDialog().WithTitle("测试").TryShow();
        host.Shell.ActionSheets.ShowSheet(new TextBlock());
        host.Shell.ToastManager.CreateToast().WithTitle("测试").Queue();
        host.Layout();
        var weak = new WeakReference(host.View);
        host.Window.Content = null;
        host.Recreate();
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

            preview.FindControl<ToggleSwitch>("SafeAreas")!.IsChecked = false;
            Assert.Equal(new Thickness(), VelaSafeArea.GetSimulatedInsets(view));
            preview.FindControl<ToggleSwitch>("Keyboard")!.IsChecked = true;
            Assert.Equal(300, VelaSafeArea.GetSimulatedKeyboardHeight(view));
            preview.FindControl<ToggleSwitch>("Keyboard")!.IsChecked = false;
            Assert.Equal(0, VelaSafeArea.GetSimulatedKeyboardHeight(view));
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
        var discover = Assert.Single(host.View.GetVisualDescendants().OfType<MobileDiscoverView>());
        var button = Assert.Single(discover.GetVisualDescendants().OfType<Button>(),
            candidate => candidate.Command == shell.OpenSearchCommand);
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
        Assert.Equal(5, actions.Items.Count);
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
}
