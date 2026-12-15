using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Player;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views.NowPlayingThemes;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Player;

public partial class MobileLandscapeView : UserControl
{
    private static readonly NowPlayingThemePreset[] Presets =
        [NowPlayingThemePreset.Koma, NowPlayingThemePreset.Pendolo, NowPlayingThemePreset.Standard];
    private static readonly IBrush Overlay = Brush.Parse("#BF171520");
    private NowPlayingThemePreset? _theme;
    private PlayerViewModel? _enabledVisualizer;

    public MobileLandscapeView() => InitializeComponent();

    internal void ShowTheme(NowPlayingViewModel model)
    {
        // A desktop-only selection is a display fallback, never a settings write.
        var theme = Presets.Contains(model.SelectedThemePreset) ? model.SelectedThemePreset : NowPlayingThemePreset.Standard;
        if (_theme == theme) return;
        _theme = theme;
        ThemeName.Text = NowPlayingThemePresetRegistry.Get(theme).DisplayName;
        Chrome.IsVisible = true;
        var classic = theme == NowPlayingThemePreset.Standard;
        Classic.IsVisible = classic;
        VisualStage.IsVisible = !classic;
        Header.Background = classic ? null : Overlay;
        Transport.Background = classic ? Brush.Parse("#24FFFFFF") : Overlay;
        Grid.SetColumn(Transport, classic ? 1 : 0);
        Grid.SetColumnSpan(Transport, classic ? 1 : 2);

        if (classic)
        {
            StopVisuals();
            return;
        }

        if (!model.Player.IsNowPlayingVisualizerEnabled)
        {
            _enabledVisualizer = model.Player;
            _enabledVisualizer.SetNowPlayingVisualizerEnabled(true);
        }

        var surface = theme == NowPlayingThemePreset.Koma
            ? new MobileKomaStage()
            : ((IDataTemplate)Resources["Pendolo"]!).Build(model)!;
        surface.IsHitTestVisible = false;
        VisualStage.Child = surface;
    }

    private void StopVisuals()
    {
        VisualStage.Child = null;
        _enabledVisualizer?.SetNowPlayingVisualizerEnabled(false);
        _enabledVisualizer = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopVisuals();
        _theme = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnStageTapped(object? sender, TappedEventArgs e)
    {
        Chrome.IsVisible = !Chrome.IsVisible;
        e.Handled = true;
    }

    private void OnThemeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not NowPlayingViewModel model ||
            this.FindAncestorOfType<MobileMainView>()?.Shell is not { } shell) return;

        var choices = Presets.Select(preset => new VelaActionSheetItem
        {
            Title = NowPlayingThemePresetRegistry.Get(preset).DisplayName,
            Icon = preset == _theme ? PlayerIcons.Check : null,
            OnClick = () => model.SelectedThemePreset = preset
        }).ToList();
        if (_theme == NowPlayingThemePreset.Koma)
        {
            var ink = ThemeSettingsStore.GetInt(KomaPlayback.KomaThemeId, KomaPlayback.KomaColorModeKey, 0, 0, 1) == 1;
            choices.Add(new VelaActionSheetItem
            {
                Title = ink ? "切换到纸白版画" : "切换到暗墨版画",
                OnClick = () => ThemeSettingsStore.SetInt(KomaPlayback.KomaThemeId, KomaPlayback.KomaColorModeKey, ink ? 0 : 1)
            });
        }
        shell.ActionSheets.ShowActionSheet(choices, new TextBlock { Text = "横屏主题", FontSize = 18 });
    }
}
