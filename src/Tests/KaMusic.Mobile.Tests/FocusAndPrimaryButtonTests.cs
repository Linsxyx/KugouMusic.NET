using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Core;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KaMusic.Mobile.Views.Player;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class FocusAndPrimaryButtonTests
{
    [AvaloniaTheory]
    [InlineData(VelaAccent.Violet, false)]
    [InlineData(VelaAccent.Blue, false)]
    [InlineData(VelaAccent.Green, false)]
    [InlineData(VelaAccent.Amber, false)]
    [InlineData(VelaAccent.Coral, true)]
    [InlineData(VelaAccent.Orange, true)]
    [InlineData(VelaAccent.Rose, true)]
    [InlineData(VelaAccent.Neutral, true)]
    public void MobilePrimaryButtonFollowsAccentPaletteWithOrWithoutCoreStyles(VelaAccent accent, bool isDark)
    {
        var app = Assert.IsType<MobileTestApp>(Application.Current);
        var theme = app.Styles.OfType<VelaTheme>().Single();
        var originalAccent = theme.Accent;
        var originalVariant = app.RequestedThemeVariant;

        var window = new Window { Width = 393, Height = 852 };
        try
        {
            app.RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
            theme.Accent = accent;

            var standaloneButton = new Button
            {
                Classes = { "primary" },
                Content = new StackPanel
                {
                    Children =
                    {
                        new PathIcon { Data = Geometry.Parse("M1 1L13 8L1 15Z") },
                        new TextBlock { Text = "登录" },
                    },
                },
            };

            var coreStyledButton = new Button
            {
                Classes = { "primary" },
                Content = new StackPanel
                {
                    Children =
                    {
                        new PathIcon { Data = Geometry.Parse("M1 1L13 8L1 15Z") },
                        new TextBlock { Text = "播放全部" },
                    },
                },
            };

            var coreHost = new StackPanel { Children = { coreStyledButton } };
            coreHost.Styles.Add(new StyleInclude(new Uri("avares://KaMusic.Mobile/"))
            {
                Source = new Uri("avares://KaMusic.Mobile/Controls/Core/CoreStyles.axaml"),
            });

            window.Content = new StackPanel { Children = { standaloneButton, coreHost } };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var palette = VelaAccentPalettes.Get(accent, isDark);

            foreach (var button in new[] { standaloneButton, coreStyledButton })
            {
                var actualBg = Assert.IsAssignableFrom<ISolidColorBrush>(button.Background).Color;
                var actualBorder = Assert.IsAssignableFrom<ISolidColorBrush>(button.BorderBrush).Color;
                var actualFg = Assert.IsAssignableFrom<ISolidColorBrush>(button.Foreground).Color;

                Assert.Equal(palette.Accent, actualBg);
                Assert.Equal(palette.Accent, actualBorder);
                Assert.Equal(palette.AccentForeground, actualFg);

                var icon = Assert.Single(button.GetVisualDescendants().OfType<PathIcon>());
                var iconFg = Assert.IsAssignableFrom<ISolidColorBrush>(icon.Foreground).Color;
                Assert.Equal(palette.AccentForeground, iconFg);
                Assert.NotEqual(actualBg, iconFg);

                // Pointer hover must keep the accent fill instead of flashing back to Vela's monochrome foreground.
                var center = button.TranslatePoint(
                    new Point(button.Bounds.Width / 2, button.Bounds.Height / 2),
                    window);
                Assert.NotNull(center);
                window.MouseMove(center.Value);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.True(button.IsPointerOver);
                var border = Assert.Single(
                    button.GetVisualDescendants().OfType<Border>(),
                    b => b.Name == "PART_Border");
                Assert.Equal(palette.Accent, Assert.IsAssignableFrom<ISolidColorBrush>(border.Background).Color);
                Assert.Equal(palette.Accent, Assert.IsAssignableFrom<ISolidColorBrush>(border.BorderBrush).Color);
            }
        }
        finally
        {
            window.Close();
            theme.Accent = originalAccent;
            app.RequestedThemeVariant = originalVariant;
        }
    }

    [AvaloniaTheory]
    [InlineData(VelaAccent.Green, false)]
    [InlineData(VelaAccent.Amber, false)]
    [InlineData(VelaAccent.Blue, true)]
    public void MobileViewsPrimaryButtonIconsMatchAccentForeground(VelaAccent accent, bool isDark)
    {
        var app = Assert.IsType<MobileTestApp>(Application.Current);
        app.Shutdown();
        MobileApp.ConfigurePlatform(MobileTestApp.DefaultPlatform);
        var theme = app.Styles.OfType<VelaTheme>().Single();
        var originalAccent = theme.Accent;
        var originalVariant = app.RequestedThemeVariant;

        var shell = app.EnsureRootInitialized().ShellViewModel;
        var view = new MobileMainView { DataContext = shell };
        var window = new Window { Width = 393, Height = 852, Content = view };
        try
        {
            app.RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
            theme.Accent = accent;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var palette = VelaAccentPalettes.Get(accent, isDark);
            var expectedBg = palette.Accent;
            var expectedFg = palette.AccentForeground;

            // Check MobilePersonalFmView primary buttons & their PathIcons
            shell.SelectedTabIndex = 1;
            var channel = new DiscoverTopCard { Title = "漫游频道" };
            channel.Songs.Add(new SongItem { Name = "漫游歌曲", Singer = "歌手", Hash = "fm-1" });
            shell.Discover.TopCards.Add(channel);
            shell.Discover.ActiveTopCard = channel;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var fm = Assert.Single(view.GetVisualDescendants().OfType<MobilePersonalFmView>());
            var fmPlay = fm.GetControl<Button>("FmPlayPauseButton");
            Assert.Equal(expectedBg, Assert.IsAssignableFrom<ISolidColorBrush>(fmPlay.Background).Color);
            Assert.Equal(expectedFg, Assert.IsAssignableFrom<ISolidColorBrush>(fmPlay.Foreground).Color);
            var fmPlayIcon = Assert.IsType<PathIcon>(fmPlay.Content);
            Assert.Equal(expectedFg, Assert.IsAssignableFrom<ISolidColorBrush>(fmPlayIcon.Foreground).Color);

            var channelPlay = Assert.Single(
                fm.GetVisualDescendants().OfType<Button>(),
                b => b.Classes.Contains("primary") && b.Classes.Contains("player-icon"));
            Assert.Equal(expectedBg, Assert.IsAssignableFrom<ISolidColorBrush>(channelPlay.Background).Color);
            Assert.Equal(expectedFg, Assert.IsAssignableFrom<ISolidColorBrush>(channelPlay.Foreground).Color);
            var channelPlayIcon = Assert.IsType<PathIcon>(channelPlay.Content);
            Assert.Equal(expectedFg, Assert.IsAssignableFrom<ISolidColorBrush>(channelPlayIcon.Foreground).Color);

            // Check MobileDailyRecommendView PlayAll primary button & its PathIcon
            shell.DailyRecommend.Songs.Add(new SongItem { Name = "测试", Singer = "歌手", Hash = "h1" });
            shell.Navigation.PushPage(shell.DailyRecommend);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var daily = Assert.Single(view.GetVisualDescendants().OfType<MobileDailyRecommendView>());
            var playAll = daily.GetControl<Button>("PlayAll");
            Assert.Equal(expectedBg, Assert.IsAssignableFrom<ISolidColorBrush>(playAll.Background).Color);
            Assert.Equal(expectedFg, Assert.IsAssignableFrom<ISolidColorBrush>(playAll.Foreground).Color);
            var playAllIcon = Assert.Single(playAll.GetVisualDescendants().OfType<PathIcon>());
            Assert.Equal(expectedFg, Assert.IsAssignableFrom<ISolidColorBrush>(playAllIcon.Foreground).Color);

            // Check MobileTrackList default primary PlayAll button & its PathIcon
            var trackList = new MobileTrackList();
            window.Content = trackList;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var trackPlayAll = Assert.Single(trackList.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("primary"));
            Assert.Equal(expectedBg, Assert.IsAssignableFrom<ISolidColorBrush>(trackPlayAll.Background).Color);
            Assert.Equal(expectedFg, Assert.IsAssignableFrom<ISolidColorBrush>(trackPlayAll.Foreground).Color);
            var trackIcon = Assert.Single(trackPlayAll.GetVisualDescendants().OfType<PathIcon>());
            Assert.Equal(expectedFg, Assert.IsAssignableFrom<ISolidColorBrush>(trackIcon.Foreground).Color);
        }
        finally
        {
            window.Close();
            app.Shutdown();
            theme.Accent = originalAccent;
            app.RequestedThemeVariant = originalVariant;
        }
    }

    [AvaloniaFact]
    public void GlobalKeyboardFocusAdornerShowsOnTabNavigationAndHidesOnPointerFocus()
    {
        var app = Assert.IsType<MobileTestApp>(Application.Current);
        var theme = app.Styles.OfType<VelaTheme>().Single();
        var originalAccent = theme.Accent;
        var originalVariant = app.RequestedThemeVariant;

        var button = new Button { Content = "操作", Classes = { "primary" } };
        var toggle = new ToggleButton { Content = "切换" };
        var checkBox = new CheckBox { Content = "勾选" };
        var toggleSwitch = new ToggleSwitch { Content = "开关" };
        var radioButton = new RadioButton { Content = "单选" };
        var comboBox = new ComboBox { ItemsSource = new[] { "Standard", "High" }, SelectedIndex = 0 };
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = 50, Width = 120 };
        var elasticSlider = new VelaElasticSlider { Minimum = 0, Maximum = 100, Value = 40, Width = 120 };
        var segmented = new VelaSegmentedControl
        {
            ItemsSource = new[] { "A", "B" },
        };
        var listBox = new ListBox
        {
            ItemsSource = new[] { "Item 1", "Item 2" },
        };

        var panel = new StackPanel
        {
            Spacing = 8,
            Children = { button, toggle, checkBox, toggleSwitch, radioButton, comboBox, slider, elasticSlider, segmented, listBox },
        };
        var window = new Window { Width = 400, Height = 700, Content = panel };
        try
        {
            app.RequestedThemeVariant = ThemeVariant.Light;
            theme.Accent = VelaAccent.Blue;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var adornerLayer = AdornerLayer.GetAdornerLayer(button);
            Assert.NotNull(adornerLayer);
            Assert.NotNull(adornerLayer.DefaultFocusAdorner);

            var segmentedItem = Assert.IsType<VelaSegmentedItem>(segmented.ContainerFromIndex(0));
            var listBoxItem = Assert.IsType<ListBoxItem>(listBox.ContainerFromIndex(0));

            Control[] focusables =
            [
                button,
                toggle,
                checkBox,
                toggleSwitch,
                radioButton,
                comboBox,
                slider,
                elasticSlider,
                segmentedItem,
                listBoxItem,
            ];

            var expectedAccent = VelaAccentPalettes.Get(VelaAccent.Blue, isDark: false).Accent;

            foreach (var control in focusables)
            {
                // Pointer focus must NOT show keyboard focus adorner
                window.FocusManager?.Focus(null);
                Assert.True(control.Focus(NavigationMethod.Pointer), $"Pointer focus failed for {control.GetType().Name}");
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.DoesNotContain(":focus-visible", control.Classes);
                Assert.DoesNotContain(adornerLayer.Children, c => AdornerLayer.GetAdornedElement(c) == control);

                // Keyboard Tab focus MUST set :focus-visible and attach the accent focus adorner
                window.FocusManager?.Focus(null);
                Assert.True(control.Focus(NavigationMethod.Tab), $"Tab focus failed for {control.GetType().Name}");
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Contains(":focus-visible", control.Classes);
                var adorner = Assert.Single(adornerLayer.Children, c => AdornerLayer.GetAdornedElement(c) == control);
                var outerRing = Assert.IsType<Border>(adorner);
                Assert.Equal(expectedAccent, Assert.IsAssignableFrom<ISolidColorBrush>(outerRing.BorderBrush).Color);
                Assert.Equal(new Thickness(2), outerRing.BorderThickness);
                Assert.False(outerRing.IsHitTestVisible);
            }

            // Switching to Dark theme updates the active focus adorner brush dynamically
            app.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var expectedDarkAccent = VelaAccentPalettes.Get(VelaAccent.Blue, isDark: true).Accent;
            var activeAdorner = Assert.Single(adornerLayer.Children, c => AdornerLayer.GetAdornedElement(c) == listBoxItem);
            Assert.Equal(expectedDarkAccent, Assert.IsAssignableFrom<ISolidColorBrush>(Assert.IsType<Border>(activeAdorner).BorderBrush).Color);
        }
        finally
        {
            window.Close();
            theme.Accent = originalAccent;
            app.RequestedThemeVariant = originalVariant;
        }
    }

    [AvaloniaFact]
    public void VelaDialogHostAndDrawerHostOverlaysTrapTabNavigation()
    {
        var backgroundBtn = new Button { Content = "Background" };
        var dialogBtn1 = new Button { Content = "Dialog 1" };
        var dialogBtn2 = new Button { Content = "Dialog 2" };
        var drawerBtn1 = new Button { Content = "Drawer 1" };
        var drawerBtn2 = new Button { Content = "Drawer 2" };

        var drawerHost = new VelaDrawerHost { Content = backgroundBtn };
        var dialogHost = new VelaDialogHost { Content = drawerHost };
        var window = new Window { Width = 600, Height = 500, Content = dialogHost };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 1. Open dialog and check overlay TabNavigation == Cycle + Tab cycling stays inside dialog
            _ = dialogHost.ShowAsync<object?>(
                new StackPanel { Children = { dialogBtn1, dialogBtn2 } },
                new VelaDialogOptions { Title = "Test Dialog", ShowCloseButton = false });
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var dialogOverlay = dialogHost.GetVisualDescendants()
                .OfType<Grid>()
                .FirstOrDefault(g => g.ZIndex == 1000);
            Assert.NotNull(dialogOverlay);
            Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(dialogOverlay));

            Assert.True(dialogBtn1.Focus(NavigationMethod.Tab));
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(dialogBtn2, window.FocusManager?.GetFocusedElement());

            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(dialogBtn1, window.FocusManager?.GetFocusedElement());
            Assert.NotSame(backgroundBtn, window.FocusManager?.GetFocusedElement());

            dialogHost.Close();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 2. Open drawer and check overlay TabNavigation == Cycle + Tab cycling stays inside drawer
            _ = drawerHost.ShowAsync(
                new StackPanel { Children = { drawerBtn1, drawerBtn2 } },
                new VelaDrawerOptions { ShowHeader = false, WrapInScrollViewer = false });
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var drawerOverlay = drawerHost.GetVisualDescendants()
                .OfType<Grid>()
                .FirstOrDefault(g => g.ZIndex == 950);
            Assert.NotNull(drawerOverlay);
            Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(drawerOverlay));

            Assert.True(drawerBtn1.Focus(NavigationMethod.Tab));
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(drawerBtn2, window.FocusManager?.GetFocusedElement());

            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(drawerBtn1, window.FocusManager?.GetFocusedElement());
            Assert.NotSame(backgroundBtn, window.FocusManager?.GetFocusedElement());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FocusableContainerWithNullFocusAdornerDoesNotSuppressChildFocusRingsAndCyclesTab()
    {
        var obscuredBtn = new Button { Name = "ObscuredBtn", Content = "Obscured" };
        var obscuredHost = new Grid { Children = { obscuredBtn } };
        var overlayBtn1 = new Button { Name = "OverlayBtn1", Content = "Overlay 1" };
        var overlayBtn2 = new Button { Name = "OverlayBtn2", Content = "Overlay 2" };

        var overlayRootGrid = new Grid
        {
            Children = { new StackPanel { Children = { overlayBtn1, overlayBtn2 } } },
        };
        KeyboardNavigation.SetTabNavigation(overlayRootGrid, KeyboardNavigationMode.Cycle);

        var overlaySurface = new UserControl
        {
            Focusable = true,
            IsTabStop = false,
            FocusAdorner = null,
            Content = overlayRootGrid,
        };
        KeyboardNavigation.SetTabNavigation(overlaySurface, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetTabNavigation(obscuredHost, KeyboardNavigationMode.None);

        var root = new Grid { Children = { obscuredHost, overlaySurface } };
        var window = new Window { Width = 600, Height = 500, Content = root };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Programmatic Focus() on the surface succeeds even with IsTabStop=False and creates no surface adorner
            Assert.True(overlaySurface.Focus());
            Dispatcher.UIThread.RunJobs();
            var adornerLayer = AdornerLayer.GetAdornerLayer(overlaySurface);
            Assert.NotNull(adornerLayer);
            Assert.DoesNotContain(adornerLayer.Children, c => AdornerLayer.GetAdornedElement(c) == overlaySurface);

            // Pressing Tab enters first child and shows child's focus adorner
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Same(overlayBtn1, window.FocusManager?.GetFocusedElement());
            Assert.Contains(adornerLayer.Children, c => AdornerLayer.GetAdornedElement(c) == overlayBtn1);

            // Tab moves to overlayBtn2 and cycles back to overlayBtn1 without landing on overlaySurface or obscuredBtn
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(overlayBtn2, window.FocusManager?.GetFocusedElement());

            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(overlayBtn1, window.FocusManager?.GetFocusedElement());
        }
        finally
        {
            window.Close();
        }
    }
}
