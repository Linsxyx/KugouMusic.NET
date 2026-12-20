using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Backgrounds;
using AvaloniaSilkEffects.Engine;
using AvaloniaSilkEffects.Lumiere;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views.NowPlayingThemes;
using Serilog;

namespace KaMusic.Mobile.Views.Player;

/// <summary>One bounded GL surface per mounted landscape theme, including its optional backdrop.</summary>
internal sealed class MobileSilkStage : UserControl
{
    private readonly NowPlayingViewModel _model;
    private readonly NowPlayingThemePreset _theme;
    private readonly SilkEffectControl _surface;
    private readonly ISilkThemePlayback? _playback;
    private readonly LatentBackdropPass? _latent;
    private readonly DispatcherTimer? _fumeDiagnostics;
    private TopLevel? _topLevel;
    private Image? _cover;
    private int _coverGeneration;
    private bool _reported;
    private bool _palettePending;

    public MobileSilkStage(NowPlayingViewModel model, FumeVisualizerControl? fume = null)
    {
        _model = model;
        _theme = model.SelectedThemePreset;
        _surface = fume ?? new SilkEffectControl();
        _surface.TargetFrameRate = 120;
        _surface.PaceExplicitRedraws = true;
#if DEBUG
        _surface.CheckGlErrors = true;
#else
        _surface.CheckGlErrors = false;
#endif
        if (NowPlayingThemePresetRegistry.Get(_theme).UsesFoliaBackdrop)
            _latent = new LatentBackdropPass();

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
        _playback = _theme switch
        {
            NowPlayingThemePreset.Koma => new KomaPlayback(this, _surface, diagnostic, text, ReportFirstFrame),
            NowPlayingThemePreset.Tempera => new TemperaPlayback(this, _surface, diagnostic, text, ReportFirstFrame),
            NowPlayingThemePreset.Lumiere => new LumierePlayback(this, _surface, diagnostic, text, ReportFirstFrame),
            NowPlayingThemePreset.Sonnet => new SonnetPlayback(this, _surface, diagnostic, text, ReportFirstFrame, textureResolution: 1f),
            // Fume publishes its own camera frames and manages its own player subscriptions.
            NowPlayingThemePreset.Fume when fume is not null => null,
            _ => throw new ArgumentOutOfRangeException(nameof(model))
        };
        if (fume is not null)
        {
            _fumeDiagnostics = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _fumeDiagnostics.Tick += (_, _) =>
            {
                ReportFirstFrame();
                diagnostic.IsVisible = fume.LastError is not null || fume.FrameStatistics.SubmittedFrames == 0;
                if (diagnostic.IsVisible)
                    text.Text = fume.LastError ?? "浮名尚未获得 OpenGL 渲染上下文。请尝试切换播放主题。";
            };
        }
        _surface.InitializationFailed += (_, e) => Log.Warning(e.Exception, "{Theme} GL failure {Error}", _theme, e.Message);
        SizeChanged += ResizeSurface;
    }

    private void ResizeSurface(object? sender, EventArgs e)
    {
        // OpenGlControlBase allocates from arranged bounds, not ContentScale.
        // Scale both, then let composition stretch the smaller target to full bleed.
        var dpi = _topLevel?.RenderScaling ?? 1;
        var scale = Math.Min(1, 1280 / Math.Max(1, Math.Max(Bounds.Width, Bounds.Height) * dpi));
        SilkEffectControl.SetContentScale(_surface, scale);
        _surface.Width = Bounds.Width * scale;
        _surface.Height = Bounds.Height * scale;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null) _topLevel.ScalingChanged += ResizeSurface;
        _surface.RenderingActivityChanged += OnSurfaceRenderingActivityChanged;
        _playback?.Attach();
        SyncFumeDiagnosticsTimer();
        if (_latent is null) return;
        _cover = this.FindAncestorOfType<MobileMainView>()?.TrackCover;
        if (_cover is not null) _cover.PropertyChanged += OnCoverChanged;
        _model.PropertyChanged += OnModelChanged;
        _model.Player.PropertyChanged += OnPlayerChanged;
        _model.Player.VisualizerUpdated += UpdateAudio;
        UpdateBackdrop();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReportFrames("detach");
        _surface.RenderingActivityChanged -= OnSurfaceRenderingActivityChanged;
        _fumeDiagnostics?.Stop();
        _palettePending = false;
        _playback?.Detach();
        if (_topLevel is not null) _topLevel.ScalingChanged -= ResizeSurface;
        _topLevel = null;
        _coverGeneration++;
        if (_cover is not null) _cover.PropertyChanged -= OnCoverChanged;
        _cover = null;
        _model.PropertyChanged -= OnModelChanged;
        _model.Player.PropertyChanged -= OnPlayerChanged;
        _model.Player.VisualizerUpdated -= UpdateAudio;
        _surface.BackdropPass = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnSurfaceRenderingActivityChanged(object? sender, EventArgs e)
    {
        SyncFumeDiagnosticsTimer();
        if (!_surface.IsEffectivelyRendering)
            return;

        UpdateAudio();
        if (_palettePending)
        {
            _palettePending = false;
            UpdatePalette();
        }
    }

    private void SyncFumeDiagnosticsTimer()
    {
        if (_fumeDiagnostics is null)
            return;

        if (_surface.IsEffectivelyRendering && this.IsAttachedToVisualTree())
        {
            if (!_fumeDiagnostics.IsEnabled)
                _fumeDiagnostics.Start();
        }
        else if (_fumeDiagnostics.IsEnabled)
        {
            _fumeDiagnostics.Stop();
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NowPlayingViewModel.FoliaBackgroundMode)) UpdateBackdrop();
    }

    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlayerViewModel.IsPlayingAudio)) return;
        if (_surface.Scene is LumiereEffectScene lumiere) lumiere.Paused = !_model.Player.IsPlayingAudio;
        UpdateAudio();
    }

    private void OnCoverChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Image.SourceProperty) UpdatePalette();
    }

    private void UpdateBackdrop()
    {
        // With no pass the transparent foreground reveals Now Playing's existing AmbientCover.
        _surface.BackdropPass = _model.IsLatentMaterialBackground ? _latent : null;
        UpdateAudio();
        UpdatePalette();
    }

    private void UpdateAudio()
    {
        if (!_surface.IsEffectivelyRendering || _surface.BackdropPass is not LatentBackdropPass pass) return;
        var player = _model.Player;
        var bars = player.NowPlayingVisualizerBars;
        float Band(int start, int end) => (float)NowPlayingThemeHelper.AverageBandEnergy(bars, start, end);
        var n = bars.Length;
        pass.Audio = new LatentAudio(Band(0, n), Band(0, n / 5), Band(n / 5, n * 2 / 5),
            Band(n * 2 / 5, n * 3 / 5), Band(n * 3 / 5, n * 4 / 5), Band(n * 4 / 5, n), !player.IsPlayingAudio);
    }

    private async void UpdatePalette()
    {
        var generation = ++_coverGeneration;
        if (_surface.BackdropPass is not LatentBackdropPass pass)
        {
            _palettePending = false;
            return;
        }
        if (!_surface.IsEffectivelyRendering)
        {
            _palettePending = true;
            return;
        }
        _palettePending = false;
        pass.Palette = LatentPalette.Midnight;
        if (_cover?.Source is not Bitmap bitmap) return;
        try
        {
            using var preview = bitmap.CreateScaledBitmap(new PixelSize(64, 64), BitmapInterpolationMode.LowQuality);
            var colors = await Task.Run(() =>
            {
                using var data = new MemoryStream();
                preview.Save(data, PngBitmapEncoderOptions.Default);
                return LatentCoverPalette.ExtractEncoded(data.ToArray());
            });
            if (generation != _coverGeneration) return;
            pass.Palette = LatentPalette.Midnight with { Cover = colors, UseCoverColorsOnly = colors.Count > 0 };
            _surface.RenderOnce();
        }
        catch (Exception error)
        {
            Log.Debug(error, "无法提取动态材质封面色板");
        }
    }

    private void ReportFirstFrame()
    {
        if (_reported || _surface.FrameStatistics.SubmittedFrames == 0) return;
        _reported = true;
        ReportFrames("active");
    }

    private void ReportFrames(string state)
    {
        var stats = _surface.FrameStatistics;
        Log.Information("{Theme} {State} {Version} Renderer={Renderer} Size={Size} TargetFrameRate={Cap} SubmittedFrames={Frames} GLerrors={Errors} LastError={Error} Backdrop={Backdrop}",
            _theme, state, stats.OpenGlVersion, stats.Renderer, stats.FramebufferSize, _surface.TargetFrameRate,
            stats.SubmittedFrames, _surface.GlErrorCount, _surface.LastError ?? "none", _surface.BackdropPass?.GetType().Name ?? "none");
    }
}
