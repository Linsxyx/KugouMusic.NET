using System;
using Avalonia;
using Avalonia.Controls;
using AvaloniaSilkEffects;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

/// <summary>Shared canvas, diagnostics, player bar and background picker for the three Silk foregrounds.</summary>
public partial class SilkNowPlayingThemeShell : UserControl
{
    public static readonly StyledProperty<NowPlayingThemePreset> PresetProperty =
        AvaloniaProperty.Register<SilkNowPlayingThemeShell, NowPlayingThemePreset>(nameof(Preset), NowPlayingThemePreset.Sonnet);
    private readonly NowPlayingImmersiveFlyoutGuard _settingsFlyoutGuard;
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
        _initialized = true;
        ApplyPreset();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _settingsFlyoutGuard.Attach(DataContext as NowPlayingViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _settingsFlyoutGuard.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        _settingsFlyoutGuard.Attach(DataContext as NowPlayingViewModel);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_initialized && change.Property == PresetProperty) ApplyPreset();
    }

    private void ApplyPreset()
    {
        var (style, title) = Preset switch
        {
            NowPlayingThemePreset.Lumiere => ("Lumiere", "绘光 设置"),
            NowPlayingThemePreset.Tempera => ("Tempera", "凝彩 设置"),
            NowPlayingThemePreset.Koma => ("Koma", "帧画 设置"),
            _ => ("Sonnet", "Sonnet 设置"),
        };
        ControlBar.Classes.Remove("Lumiere");
        ControlBar.Classes.Remove("Tempera");
        ControlBar.Classes.Remove("Sonnet");
        ControlBar.Classes.Remove("Koma");
        ControlBar.Classes.Add(style);
        SettingsTitle.Text = title;
        ToolTip.SetTip(SettingsButton, title);

        if (Preset == NowPlayingThemePreset.Koma)
        {
            BackgroundModeLabel.Text = "版画基调";
            BackgroundModeOption0.Content = "纸白版画";
            BackgroundModeOption1.Content = "暗墨版画";
        }
        else
        {
            BackgroundModeLabel.Text = "背景材质";
            BackgroundModeOption0.Content = "动态材质";
            BackgroundModeOption1.Content = "模糊封面";
        }
    }
}
