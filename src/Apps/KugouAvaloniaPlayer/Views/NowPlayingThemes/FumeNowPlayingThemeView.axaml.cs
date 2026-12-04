using System;
using Avalonia;
using Avalonia.Controls;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public partial class FumeNowPlayingThemeView : UserControl
{
    private readonly NowPlayingImmersiveFlyoutGuard _settingsFlyoutGuard;

    public FumeNowPlayingThemeView()
    {
        InitializeComponent();
        _settingsFlyoutGuard = new NowPlayingImmersiveFlyoutGuard(SettingsButton);
        DataContextChanged += OnDataContextChanged;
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
}
