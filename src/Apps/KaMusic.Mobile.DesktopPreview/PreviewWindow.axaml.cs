using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using KaMusic.Mobile.Views;
using Vela.Avalonia;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;

namespace KaMusic.Mobile.DesktopPreview;

public partial class PreviewWindow : Window
{
    private sealed record Device(string Name, int Width, int Height, int Top, int Bottom);
    private static readonly Device[] Presets =
    [
        new("iPhone 16 Pro", 393, 852, 59, 34),
        new("Pixel 9", 412, 915, 44, 24),
        new("Compact", 360, 780, 32, 16),
        new("Tablet", 768, 1024, 24, 20)
    ];

    public PreviewWindow(MobileMainView view) : this()
    {
        Screen.Content = view;
        var tabs = view.GetControl<VelaBottomTabBar>("BottomTabBar");
        var sheet = view.GetControl<VelaExpandableSheet>("PlayerSheet");
        ToggleTabs[!IsEnabledProperty] = tabs[!IsVisibleProperty];
        ToggleTabs.Click += (_, _) => tabs.SetCurrentValue(VelaBottomTabBar.IsMinimizedProperty, !tabs.IsMinimized);
        TogglePlayer[!IsEnabledProperty] = sheet[!VelaExpandableSheet.IsSheetVisibleProperty];
        TogglePlayer.Click += (_, _) => sheet.Toggle();
    }

    public PreviewWindow()
    {
        InitializeComponent();
        Devices.ItemsSource = Presets.Select(preset => preset.Name).ToArray();
        Devices.SelectedIndex = 0;
        Devices.SelectionChanged += (_, _) => ApplyViewport();
        Landscape.IsCheckedChanged += (_, _) => ApplyViewport();
        SafeAreas.IsCheckedChanged += (_, _) => ApplyViewport();
        Keyboard.IsCheckedChanged += (_, _) => ApplyViewport();
        HardwareBack.Click += (_, _) => RaiseEvent(new RoutedEventArgs(BackRequestedEvent));
        var app = (MobileApp)Application.Current!;
        DarkMode.IsChecked = app.ActualThemeVariant == ThemeVariant.Dark;
        DarkMode.IsCheckedChanged += (_, _) => app.RequestedThemeVariant =
            DarkMode.IsChecked == true ? ThemeVariant.Dark : ThemeVariant.Light;
        var theme = app.Styles.OfType<VelaTheme>().Single();
        Accents.ItemsSource = Enum.GetValues<VelaAccent>();
        Accents.SelectedItem = theme.Accent;
        Accents.SelectionChanged += (_, _) =>
        {
            if (Accents.SelectedItem is VelaAccent accent)
                theme.Accent = accent;
        };
        ApplyViewport();
    }

    private void ApplyViewport()
    {
        if (Devices.SelectedIndex < 0)
            return;
        var device = Presets[Devices.SelectedIndex];
        var wide = Landscape.IsChecked == true;
        Viewport.Width = wide ? device.Height : device.Width;
        Viewport.Height = wide ? device.Width : device.Height;
        var safe = SafeAreas.IsChecked == true;
        var top = safe && !wide ? device.Top : 0;
        var side = safe && wide ? device.Top : 0;
        var bottom = safe ? (wide ? 20 : device.Bottom) : 0;
        Dimensions.Text = $"{Viewport.Width} × {Viewport.Height}   ·   " +
            (wide ? $"两侧 {side}   下 {bottom}" : $"上 {top}   下 {bottom}");
        VelaSafeArea.SetSimulatedInsets(Viewport, new Thickness(side, top, side, bottom));
        VelaSafeArea.SetSimulatedKeyboardHeight(Viewport, Keyboard.IsChecked == true ? 300 : 0);
        Camera.IsVisible = safe && Devices.SelectedIndex < 2;
        Camera.HorizontalAlignment = wide ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Center;
        Camera.VerticalAlignment = wide ? Avalonia.Layout.VerticalAlignment.Center : Avalonia.Layout.VerticalAlignment.Top;
        Camera.Margin = wide ? new Thickness(12, 0, 0, 0) : new Thickness(0, 12, 0, 0);
        Camera.Width = Devices.SelectedIndex == 0 ? (wide ? 30 : 112) : 20;
        Camera.Height = Devices.SelectedIndex == 0 ? (wide ? 112 : 30) : 20;
        HomeIndicator.IsVisible = safe;
        KeyboardOverlay.IsVisible = Keyboard.IsChecked == true;
    }
}
