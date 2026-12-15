using Avalonia;
using Avalonia.Controls;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

/// <summary>凝彩: Folia's screentone lyric PV (flat tone compositions, hatch, type that inverts against the artwork).</summary>
public partial class TemperaNowPlayingThemeView : UserControl
{
    private readonly TemperaPlayback _playback;

    public TemperaNowPlayingThemeView()
    {
        InitializeComponent();
        _playback = new TemperaPlayback(
            this, ThemeShell.Surface, ThemeShell.DiagnosticOverlay, ThemeShell.DiagnosticText);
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
}
