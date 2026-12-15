using Avalonia;
using Avalonia.Controls;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public partial class KomaNowPlayingThemeView : UserControl
{
    private readonly KomaPlayback _playback;

    public KomaNowPlayingThemeView()
    {
        InitializeComponent();
        _playback = new KomaPlayback(this, ThemeShell.Surface, ThemeShell.DiagnosticOverlay, ThemeShell.DiagnosticText);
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
