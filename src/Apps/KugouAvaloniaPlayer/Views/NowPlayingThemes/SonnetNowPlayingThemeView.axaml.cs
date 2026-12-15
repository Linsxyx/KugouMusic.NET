using Avalonia;
using Avalonia.Controls;
using AvaloniaSilkEffects.Sonnet;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public partial class SonnetNowPlayingThemeView : UserControl
{
#if DEBUG
    private readonly TextBlock _presetDebugText = new()
    {
        FontSize = 18,
        FontWeight = Avalonia.Media.FontWeight.Bold,
        Foreground = Avalonia.Media.Brushes.Yellow,
    };
    private readonly Border _presetDebugOverlay;
#endif

    private readonly SonnetPlayback _playback;

    public SonnetNowPlayingThemeView()
    {
        InitializeComponent();
#if DEBUG
        _presetDebugOverlay = new Border
        {
            Child = _presetDebugText,
            Background = Avalonia.Media.Brushes.Black,
            BorderBrush = Avalonia.Media.Brushes.Yellow,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10),
            Margin = new Thickness(20, 64, 20, 20),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            IsHitTestVisible = false,
            IsVisible = false,
        };
        ThemeShell.Viewport.Children.Add(_presetDebugOverlay);
#endif
        _playback = new SonnetPlayback(
            this, ThemeShell.Surface, ThemeShell.DiagnosticOverlay, ThemeShell.DiagnosticText, RefreshPresetDebug);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _playback.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _playback.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void RefreshPresetDebug()
    {
#if DEBUG
        var presetLabel = (ThemeShell.Surface.Scene as SonnetScene)?.ActivePresetDebugLabel;
        _presetDebugOverlay.IsVisible = presetLabel is not null && string.IsNullOrWhiteSpace(ThemeShell.Surface.LastError);
        if (_presetDebugText.Text != presetLabel)
            _presetDebugText.Text = presetLabel;
#endif
    }
}
