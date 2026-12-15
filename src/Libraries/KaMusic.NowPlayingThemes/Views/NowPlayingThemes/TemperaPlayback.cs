using Avalonia.Controls;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Tempera;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public sealed class TemperaPlayback : ISilkThemePlayback
{
    private static readonly TemperaTheme PlayerTheme = TemperaTheme.MidnightDefault with { FontFamily = NowPlayingThemeHelper.ResolveFontFamily() };

    private readonly SilkEffectControl _surface;
    private readonly SilkThemePlaybackCoordinator _coordinator;
    private TemperaEffectScene? _scene;

    public TemperaPlayback(UserControl view, SilkEffectControl surface, Border diagnosticOverlay, TextBlock diagnosticText,
        Action? onDiagnosticRefresh = null)
    {
        _surface = surface;
        _coordinator = new SilkThemePlaybackCoordinator(view, surface, "凝彩", diagnosticOverlay, diagnosticText,
            RebuildScene, null, onDiagnosticRefresh);
    }

    public void Attach() => _coordinator.OnAttachedToVisualTree();

    public void Detach()
    {
        _coordinator.OnDetachedFromVisualTree();
        _scene = null;
    }

    private void RebuildScene(PlayerViewModel player, NowPlayingViewModel viewModel)
    {
        var song = player.DisplayedPlayingSong ?? player.CurrentPlayingSong;
        var identity = NowPlayingThemeHelper.ResolveTrackIdentity(song, "tempera");
        var lines = _coordinator.Lyrics.LumiereLines;
        // Like Folia, a track without lyrics runs on virtual ♪ lines so the compositions keep cutting.
        var program = TemperaProgramCompiler.Compile(lines.Count > 0 ? lines : TemperaProgramCompiler.InstrumentalLines(), identity);
        var color = viewModel.LyricColor;
        var theme = PlayerTheme with { Primary = new TemperaRgb(color.R, color.G, color.B) };
        var context = new TemperaSongContext(identity, program, theme,
            new TemperaSongMetadata(song?.DisplayTitle, song?.Singer, song?.AlbumName));

        if (_scene is null)
        {
            _scene = new TemperaEffectScene(context);
            _surface.Scene = _scene;
        }
        else
            _scene.SetSong(context);

        _coordinator.SynchronizePlaybackClock();
        _surface.RenderOnce();
    }
}
