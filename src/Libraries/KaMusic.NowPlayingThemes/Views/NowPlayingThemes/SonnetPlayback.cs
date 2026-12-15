using Avalonia.Controls;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Sonnet;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public sealed class SonnetPlayback : ISilkThemePlayback
{
    private static readonly SonnetTheme PlayerTheme = new(
        Background: new(0.051f, 0.071f, 0.208f, 1),
        Primary: new(1, 1, 1, 1),
        Accent: new(0.55f, 0.59f, 0.72f, 1),
        Secondary: new(0.42f, 0.45f, 0.57f, 1),
        FontFamily: NowPlayingThemeHelper.ResolveFontFamily(),
        FontWeight: 600,
        AnimationIntensity: EffectAnimationIntensity.Normal,
        Name: "Midnight Dream",
        Description: "SONNET / FOLIA v0.7.2");

    private readonly SilkEffectControl _surface;
    private readonly SilkThemePlaybackCoordinator _coordinator;
    private readonly float _textureResolution;
    private SonnetScene? _scene;

    public SonnetPlayback(UserControl view, SilkEffectControl surface, Border diagnosticOverlay, TextBlock diagnosticText,
        Action? onDiagnosticRefresh = null,
        float textureResolution = 1.5f)
    {
        _surface = surface;
        _textureResolution = textureResolution;
        _coordinator = new SilkThemePlaybackCoordinator(view, surface, "Sonnet", diagnosticOverlay, diagnosticText,
            RebuildScene, OnVisualizerUpdated, onDiagnosticRefresh);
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
        var identity = NowPlayingThemeHelper.ResolveTrackIdentity(song, "sonnet");
        var program = SonnetProgramCompiler.Compile(
            _coordinator.Lyrics.SonnetLines,
            identity);
        var color = viewModel.LyricColor;
        var theme = PlayerTheme with
        {
            Primary = new EffectColor(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f)
        };
        var context = new SonnetSongContext(
            identity,
            identity,
            program,
            theme,
            new(song?.DisplayTitle, song?.Singer, song?.AlbumName));

        if (_scene is null)
        {
            _scene = new SonnetScene(context, new SonnetSceneOptions
            {
                TransparentBackground = true,
                Tuning = new SonnetTuning
                {
                    TextureResolution = _textureResolution,
                    PostProcessEnabled = true,
                    PostProcessGrain = 0,
                    PostProcessVignette = 0,
                    ShowChromaticSplit = false,
                    PostProcessRgbShift = 0,
                    PostProcessLensDispersion = 0,
                },
            });
            _surface.Scene = _scene;
        }
        else
        {
            var mode = context.TrackIdentity == _scene.CurrentSong.TrackIdentity
                ? SonnetSongSwapMode.Immediate
                : SonnetSongSwapMode.Animated;
            _scene.SetSong(context, mode);
        }

        _coordinator.SynchronizePlaybackClock();
        OnVisualizerUpdated();
        _surface.RenderOnce();
    }

    private void OnVisualizerUpdated()
    {
        var player = _coordinator.Player;
        if (_scene is null || player is null)
            return;

        var bars = player.NowPlayingVisualizerBars;
        if (bars.Length == 0)
        {
            _scene.Audio = default;
            return;
        }

        var bassEnd = Math.Max(1, bars.Length / 3);
        var vocalStart = bars.Length / 3;
        var vocalEnd = Math.Max(vocalStart + 1, bars.Length * 2 / 3);
        _scene.Audio = new(
            (float)NowPlayingThemeHelper.AverageBandEnergy(bars, 0, bars.Length),
            (float)NowPlayingThemeHelper.AverageBandEnergy(bars, 0, bassEnd),
            (float)NowPlayingThemeHelper.AverageBandEnergy(bars, vocalStart, vocalEnd));
    }
}
