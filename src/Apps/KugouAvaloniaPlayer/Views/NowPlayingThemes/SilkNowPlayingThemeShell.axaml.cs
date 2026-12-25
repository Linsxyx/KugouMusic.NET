using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Backgrounds;
using AvaloniaSilkEffects.Engine;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

// 通用 Silk 特效主题壳子：单 OpenGL 上下文托管前景场景与内联 IBackdropPass、悬浮控制条，并按 INowPlayingThemeDescriptor 动态渲染主题设置项

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public partial class SilkNowPlayingThemeShell : UserControl
{
    public static readonly StyledProperty<NowPlayingThemePreset> PresetProperty =
        AvaloniaProperty.Register<SilkNowPlayingThemeShell, NowPlayingThemePreset>(nameof(Preset), NowPlayingThemePreset.Sonnet);

    private readonly NowPlayingImmersiveFlyoutGuard _settingsFlyoutGuard;
    private readonly LatentBackdropPass _latentBackdrop = new();
    private NowPlayingViewModel? _subscribedVm;
    private PlayerViewModel? _subscribedPlayer;
    private IReadOnlyList<EffectColor> _coverColors = [];
    private int _coverGeneration;
    private bool _attached;
    private bool _initialized;

    public NowPlayingThemePreset Preset
    {
        get => GetValue(PresetProperty);
        set => SetValue(PresetProperty, value);
    }

    public SilkEffectControl Surface => EffectSurface;
    public Grid Viewport => EffectViewport;
    public Border DiagnosticOverlay => DiagnosticOverlayControl;
    public TextBlock DiagnosticText => DiagnosticTextControl;

    public SilkNowPlayingThemeShell()
    {
        InitializeComponent();
        _settingsFlyoutGuard = new NowPlayingImmersiveFlyoutGuard(SettingsButton);
        DataContextChanged += OnDataContextChanged;
        BackdropCoverProbe.PropertyChanged += OnCoverProbePropertyChanged;
        _initialized = true;
        ApplyDescriptor();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        HookViewModel();
        _settingsFlyoutGuard.Attach(_subscribedVm);
        RebuildDynamicOptions();
        RefreshUnifiedBackdrop();
        ExtractCoverPaletteAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _coverGeneration++;
        UnhookViewModel();
        EffectSurface.BackdropPass = null;
        _settingsFlyoutGuard.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        UnhookViewModel();
        if (_attached)
            HookViewModel();
        _settingsFlyoutGuard.Attach(DataContext as NowPlayingViewModel);
        if (_initialized)
        {
            RebuildDynamicOptions();
            RefreshUnifiedBackdrop();
            ExtractCoverPaletteAsync();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_initialized && change.Property == PresetProperty)
            ApplyDescriptor();
    }

    private void HookViewModel()
    {
        var vm = DataContext as NowPlayingViewModel;
        if (ReferenceEquals(_subscribedVm, vm)) return;

        _subscribedVm = vm;
        if (_subscribedVm is not null)
            _subscribedVm.PropertyChanged += OnViewModelPropertyChanged;

        _subscribedPlayer = vm?.Player;
        if (_subscribedPlayer is not null)
        {
            _subscribedPlayer.VisualizerUpdated += UpdateBackdropAudio;
            _subscribedPlayer.PropertyChanged += OnPlayerPropertyChanged;
        }
    }

    private void UnhookViewModel()
    {
        if (_subscribedPlayer is not null)
        {
            _subscribedPlayer.VisualizerUpdated -= UpdateBackdropAudio;
            _subscribedPlayer.PropertyChanged -= OnPlayerPropertyChanged;
            _subscribedPlayer = null;
        }
        if (_subscribedVm is not null)
        {
            _subscribedVm.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedVm = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NowPlayingViewModel.FoliaBackgroundMode) or nameof(NowPlayingViewModel.IsFoliaLatentMaterialActive))
        {
            RefreshUnifiedBackdrop();
            ExtractCoverPaletteAsync();
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.IsPlayingAudio))
            UpdateBackdropAudio();
    }

    private void OnCoverProbePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Image.SourceProperty)
            ExtractCoverPaletteAsync();
    }

    private void ApplyDescriptor()
    {
        var descriptor = NowPlayingThemeCatalog.Get(Preset);
        foreach (var entry in NowPlayingThemeCatalog.All)
            ControlBar.Classes.Remove(entry.ControlBarStyleClass);
        ControlBar.Classes.Add(descriptor.ControlBarStyleClass);

        SettingsTitle.Text = descriptor.SettingsTitle;
        SettingsSubtitle.Text = descriptor.SettingsSubtitle;
        ToolTip.SetTip(SettingsButton, descriptor.SettingsTitle);
        RebuildDynamicOptions();
        RefreshUnifiedBackdrop();
    }

    /// <summary>
    /// 单 OpenGL 上下文背景编排：若当前主题声明使用动态背景且处于动态材质模式，直接将 LatentBackdropPass
    /// 挂入前景同一个 SilkEffectControl 的 Render Graph，零额外 OpenGL 上下文。
    /// </summary>
    private void RefreshUnifiedBackdrop()
    {
        var descriptor = NowPlayingThemeCatalog.Get(Preset);
        var useInlineLatent = _attached &&
                              descriptor.UsesFoliaBackdrop &&
                              _subscribedVm?.FoliaBackgroundMode == FoliaVisualizerBackgroundMode.LatentMaterial;

        if (useInlineLatent)
        {
            UpdateBackdropPalette();
            UpdateBackdropAudio();
            if (!ReferenceEquals(EffectSurface.BackdropPass, _latentBackdrop))
                EffectSurface.BackdropPass = _latentBackdrop;
        }
        else if (EffectSurface.BackdropPass is not null)
        {
            EffectSurface.BackdropPass = null;
        }
    }

    private void UpdateBackdropPalette()
    {
        var theme = Preset == NowPlayingThemePreset.Sonnet
            ? LatentPalette.Midnight
            : new LatentPalette(
                new EffectColor(0.031f, 0.047f, 0.086f),
                new EffectColor(242 / 255f, 235 / 255f, 221 / 255f),
                new EffectColor(98 / 255f, 126 / 255f, 145 / 255f),
                new EffectColor(214 / 255f, 169 / 255f, 31 / 255f),
                []);
        _latentBackdrop.Palette = theme with { Cover = _coverColors, UseCoverColorsOnly = true };
    }

    private void UpdateBackdropAudio()
    {
        if (!ReferenceEquals(EffectSurface.BackdropPass, _latentBackdrop))
            return;

        var player = _subscribedPlayer;
        var bars = player?.NowPlayingVisualizerBars;
        float Band(int start, int end)
        {
            if (bars == null || bars.Length == 0) return 0;
            var sum = 0f;
            var count = 0;
            for (var i = start; i < Math.Min(end, bars.Length); i++)
            {
                sum += (float)Math.Clamp((bars[i].Height - 6) / 170, 0, 1);
                count++;
            }
            return count == 0 ? 0 : sum / count;
        }

        var n = bars?.Length ?? 0;
        _latentBackdrop.Audio = new LatentAudio(
            Band(0, n), Band(0, n / 5), Band(n / 5, n * 2 / 5),
            Band(n * 2 / 5, n * 3 / 5), Band(n * 3 / 5, n * 4 / 5), Band(n * 4 / 5, n),
            player?.IsPlayingAudio != true);
    }

    private async void ExtractCoverPaletteAsync()
    {
        var generation = ++_coverGeneration;
        _coverColors = [];
        UpdateBackdropPalette();
        if (!_attached || !NowPlayingThemeCatalog.Get(Preset).UsesFoliaBackdrop || BackdropCoverProbe.Source is not Bitmap bitmap)
            return;

        try
        {
            var snapshot = StaticImageBlurProcessor.CapturePixels(bitmap, maxWidth: 128, maxHeight: 128);
            var colors = await Task.Run(() =>
            {
                var rgba = StaticImageBlurProcessor.SampleUnpremulRgba(snapshot, 50, 50);
                return rgba.Length == 0 ? Array.Empty<EffectColor>() : PaletteExtractor.Extract(rgba);
            });
            if (_attached && generation == _coverGeneration)
            {
                _coverColors = colors;
                UpdateBackdropPalette();
                EffectSurface.RenderOnce();
            }
        }
        catch
        {
            // 封面解码失败时保留默认主题色板，不影响播放渲染
        }
    }

    /// <summary>根据主题描述符声明的 Schema 动态构建分段控制、开关与滑块控件，彻底告别主题专属 XAML 硬编码。</summary>
    private void RebuildDynamicOptions()
    {
        ThemeOptionsHost.Children.Clear();
        var descriptor = NowPlayingThemeCatalog.Get(Preset);
        var options = descriptor.BuildSettingsOptions(DataContext as NowPlayingViewModel);
        ThemeOptionsHost.IsVisible = options.Count > 0;

        foreach (var option in options)
        {
            Control? control = option switch
            {
                ThemeSegmentedOption segmented => CreateSegmentedControl(segmented),
                ThemeToggleOption toggle => CreateToggleControl(toggle),
                ThemeSliderOption slider => CreateSliderControl(slider),
                _ => null,
            };
            if (control is not null)
                ThemeOptionsHost.Children.Add(control);
        }
    }

    private static Control CreateSegmentedControl(ThemeSegmentedOption option)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = option.Label,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.Parse("#DDE8ECF3")),
        });

        var segmented = new VelaSegmentedControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        foreach (var choice in option.Choices)
            segmented.Items.Add(new VelaSegmentedItem { Content = choice });

        segmented.SelectedIndex = Math.Clamp(option.GetSelectedIndex(), 0, Math.Max(0, option.Choices.Count - 1));
        segmented.PropertyChanged += (_, args) =>
        {
            if (args.Property == VelaSegmentedControl.SelectedIndexProperty && segmented.SelectedIndex >= 0)
                option.SetSelectedIndex(segmented.SelectedIndex);
        };

        panel.Children.Add(segmented);
        return panel;
    }

    private static Control CreateToggleControl(ThemeToggleOption option)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
        };

        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock
        {
            Text = option.Label,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.Parse("#DDE8ECF3")),
        });
        if (!string.IsNullOrWhiteSpace(option.Subtitle))
        {
            labels.Children.Add(new TextBlock
            {
                Text = option.Subtitle,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.Parse("#8FE8ECF3")),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        grid.Children.Add(labels);

        var toggle = new ToggleSwitch
        {
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = option.GetValue(),
        };
        toggle.IsCheckedChanged += (_, _) => option.SetValue(toggle.IsChecked == true);
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(toggle);

        return grid;
    }

    private static Control CreateSliderControl(ThemeSliderOption option)
    {
        var panel = new StackPanel { Spacing = 4 };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = option.Label,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.Parse("#DDE8ECF3")),
        });

        var current = Math.Clamp(option.GetValue(), option.Minimum, option.Maximum);
        var readout = new TextBlock
        {
            Text = option.FormatValue?.Invoke(current) ?? current.ToString("0.0"),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.Parse("#B8E8ECF3")),
        };
        Grid.SetColumn(readout, 1);
        header.Children.Add(readout);
        panel.Children.Add(header);

        if (!string.IsNullOrWhiteSpace(option.Subtitle))
        {
            panel.Children.Add(new TextBlock
            {
                Text = option.Subtitle,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.Parse("#8FE8ECF3")),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var slider = new Slider
        {
            Minimum = option.Minimum,
            Maximum = option.Maximum,
            SmallChange = option.Step,
            LargeChange = option.Step * 2,
            TickFrequency = option.Step,
            IsSnapToTickEnabled = true,
            Value = current,
        };
        slider.PropertyChanged += (_, args) =>
        {
            if (args.Property == Slider.ValueProperty)
            {
                var v = Math.Clamp(slider.Value, option.Minimum, option.Maximum);
                readout.Text = option.FormatValue?.Invoke(v) ?? v.ToString("0.0");
                option.SetValue(v);
            }
        };
        panel.Children.Add(slider);

        return panel;
    }
}
