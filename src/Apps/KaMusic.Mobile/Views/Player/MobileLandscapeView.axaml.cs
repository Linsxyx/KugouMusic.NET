using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaSilkEffects;
using KaMusic.Mobile.Controls.Player;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views.NowPlayingThemes;
using Serilog;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Player;

public partial class MobileLandscapeView : UserControl
{
    // Metal has no GL context for Silk. Keep both non-GL stages available on iOS.
    private static readonly NowPlayingThemePreset[] Presets = OperatingSystem.IsIOS()
        ? [NowPlayingThemePreset.Pendolo, NowPlayingThemePreset.Standard]
        :
    [
        NowPlayingThemePreset.Koma, NowPlayingThemePreset.Tempera, NowPlayingThemePreset.Lumiere,
        NowPlayingThemePreset.Sonnet, NowPlayingThemePreset.Fume, NowPlayingThemePreset.Pendolo,
        NowPlayingThemePreset.Standard
    ];
    private static readonly IBrush Overlay = Brush.Parse("#BF171520");
    private NowPlayingThemePreset? _theme;
    private PlayerViewModel? _enabledVisualizer;

    private readonly DispatcherTimer _hideChrome = new() { Interval = TimeSpan.FromSeconds(5) };
    private PlayerViewModel? _player;
    private VelaBottomSheetHost? _sheets;
    private VelaActionSheet? _themeSheet;
    private bool _pointerDown;

    public MobileLandscapeView()
    {
        InitializeComponent();
        _hideChrome.Tick += (_, _) =>
        {
            _hideChrome.Stop();
            if (CanAutoHide) Chrome.IsVisible = false;
        };
        AddHandler(PointerPressedEvent, (_, _) =>
        {
            _pointerDown = true;
            _hideChrome.Stop();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPointerEnd, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnPointerEnd, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private bool CanHideChrome => _theme is not null and not NowPlayingThemePreset.Standard &&
        _player is { IsPlayingAudio: true, IsDraggingProgress: false } && _sheets?.IsSheetOpen != true;

    private bool CanAutoHide => CanHideChrome && !_pointerDown;

    private void OnPointerEnd(object? sender, RoutedEventArgs e)
    {
        _pointerDown = false;
        ResetAutoHide();
    }

    private void ResetAutoHide()
    {
        _hideChrome.Stop();
        if (Chrome.IsVisible && CanAutoHide) _hideChrome.Start();
    }

    private void OnPlaybackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(PlayerViewModel.IsPlayingAudio) or nameof(PlayerViewModel.IsDraggingProgress)))
            return;
        Chrome.IsVisible = true;
        ResetAutoHide();
    }

    private void OnSheetChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != VelaBottomSheetHost.IsSheetOpenProperty) return;
        if (e.NewValue is false) _themeSheet = null;
        Chrome.IsVisible = true;
        ResetAutoHide();
    }

    internal void ShowTheme(NowPlayingViewModel model)
    {
        var theme = NowPlayingThemePresetRegistry.Normalize(model.SelectedThemePreset);
        if (!Presets.Contains(theme)) theme = NowPlayingThemePreset.Standard;
        if (_theme == theme) return;
        if (_player is null)
        {
            _player = model.Player;
            _player.PropertyChanged += OnPlaybackChanged;
            _sheets = this.FindAncestorOfType<VelaBottomSheetHost>();
            if (_sheets is not null) _sheets.PropertyChanged += OnSheetChanged;
        }
        _theme = theme;
        ThemeName.Text = NowPlayingThemePresetRegistry.Get(theme).DisplayName;
        Chrome.IsVisible = true;
        ResetAutoHide();
        var classic = theme == NowPlayingThemePreset.Standard;
        Classic.IsVisible = classic;
        VisualStage.IsVisible = !classic;
        Header.Background = classic ? null : Overlay;
        Transport.Background = classic ? Brush.Parse("#24FFFFFF") : Overlay;
        Grid.SetColumn(Transport, classic ? 1 : 0);
        Grid.SetColumnSpan(Transport, classic ? 1 : 2);

        if (classic || theme == NowPlayingThemePreset.Tempera)
            StopVisuals();
        else if (!model.Player.IsNowPlayingVisualizerEnabled)
        {
            _enabledVisualizer = model.Player;
            _enabledVisualizer.SetNowPlayingVisualizerEnabled(true);
        }
        if (classic) return;

        Control Build(string key) => ((IDataTemplate)Resources[key]!).Build(model)!;
        Control surface = theme switch
        {
            NowPlayingThemePreset.Pendolo => Build("Pendolo"),
            NowPlayingThemePreset.Fume => new MobileSilkStage(model, (FumeVisualizerControl)Build("Fume")),
            _ => new MobileSilkStage(model)
        };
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
        _hideChrome.Stop();
        _pointerDown = false;
        if (_player is not null) _player.PropertyChanged -= OnPlaybackChanged;
        if (_sheets is not null) _sheets.PropertyChanged -= OnSheetChanged;
        if (_themeSheet?.IsAttachedToVisualTree() == true) _sheets?.Close();
        _themeSheet = null;
        _sheets = null;
        StopVisuals();
        Log.Information("Landscape detached ActiveGLSurfaces={Count} VisualizerEnabled={Enabled}",
            this.GetVisualDescendants().OfType<SilkEffectControl>().Count(), _player?.IsNowPlayingVisualizerEnabled);
        _player = null;
        _theme = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnStageTapped(object? sender, TappedEventArgs e)
    {
        Chrome.IsVisible = !CanHideChrome || !Chrome.IsVisible;
        ResetAutoHide();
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
        else if (model.IsFoliaThemeActive && _theme == model.SelectedThemePreset)
        {
            var latent = model.IsLatentMaterialBackground;
            choices.Add(new VelaActionSheetItem
            {
                Title = latent ? "切换到模糊封面" : "切换到动态材质",
                OnClick = () => model.FoliaBackgroundModeIndex = latent ? 1 : 0
            });
        }
        var sheet = (VelaActionSheet)((IDataTemplate)Resources["ThemeSheet"]!).Build(model)!;
        foreach (var choice in choices) sheet.Items.Add(choice);
        _themeSheet = sheet;
        shell.ActionSheets.ShowSheet(sheet, new VelaBottomSheetOptions { Detents = [VelaSheetDetent.Auto] });
    }
}
