using Avalonia;
using Avalonia.Controls;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

/// <summary>绘光: Folia's stage-lighting lyric visualizer (volumetric light, fog, line art, lyrics lit by the beams).</summary>
public partial class LumiereNowPlayingThemeView : UserControl
{
    private readonly LumierePlayback _playback;

    public LumiereNowPlayingThemeView()
    {
        InitializeComponent();
        _playback = new LumierePlayback(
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
