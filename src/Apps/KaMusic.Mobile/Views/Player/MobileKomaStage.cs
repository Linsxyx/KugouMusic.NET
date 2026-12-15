using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaSilkEffects;
using KugouAvaloniaPlayer.Views.NowPlayingThemes;
using Serilog;

namespace KaMusic.Mobile.Views.Player;

internal sealed class MobileKomaStage : UserControl
{
    private readonly SilkEffectControl _surface = new() { TargetFrameRate = 60, CheckGlErrors = true };
    private readonly KomaPlayback _playback;
    private bool _reported;

    public MobileKomaStage()
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        var diagnostic = new Border
        {
            Child = text, IsVisible = false, Padding = new Thickness(18), CornerRadius = new CornerRadius(16),
            Background = Brush.Parse("#D2171520"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420
        };
        Content = new Grid
        {
            Children = { new Viewbox { Child = _surface, Stretch = Stretch.Fill }, diagnostic }
        };
        _playback = new KomaPlayback(this, _surface, diagnostic, text, ReportFirstFrame);
        _surface.InitializationFailed += (_, e) => Log.Warning(e.Exception, "Koma GL failure {Error}", e.Message);
        SizeChanged += (_, _) => ResizeSurface();
    }

    private void ResizeSurface()
    {
        // OpenGlControlBase allocates from arranged bounds, not ContentScale.
        // Scale both, then let composition stretch the smaller target to full bleed.
        var dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var scale = Math.Min(1, 1280 / Math.Max(1, Bounds.Width * dpi));
        SilkEffectControl.SetContentScale(_surface, scale);
        _surface.Width = Bounds.Width * scale;
        _surface.Height = Bounds.Height * scale;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _playback.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_reported) ReportFrames();
        _playback.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void ReportFirstFrame()
    {
        if (_reported || _surface.FrameStatistics.SubmittedFrames == 0) return;
        _reported = true;
        ReportFrames();
    }

    private void ReportFrames()
    {
        var stats = _surface.FrameStatistics;
        Log.Information("Koma {Version} Renderer={Renderer} Size={Size} SubmittedFrames={Frames} GLerrors={Errors}",
            stats.OpenGlVersion, stats.Renderer, stats.FramebufferSize, stats.SubmittedFrames, _surface.GlErrorCount);
    }
}
