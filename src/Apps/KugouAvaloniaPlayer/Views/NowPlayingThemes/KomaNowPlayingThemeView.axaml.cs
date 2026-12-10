using System;
using Avalonia;
using Avalonia.Controls;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Engine;
using AvaloniaSilkEffects.Koma;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

// 帧画 (Koma) 主题视图：原生 C# + OpenGL 3.3 非直条平面排版 MAD 场景宿主，直连 ThemeSettingsStore 实时响应主题专属参数

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public partial class KomaNowPlayingThemeView : UserControl
{
    private readonly SilkThemePlaybackCoordinator _coordinator;
    private KomaEffectScene? _scene;
    private float[] _spectrumBuffer = [];

    public KomaNowPlayingThemeView()
    {
        InitializeComponent();
        _coordinator = new SilkThemePlaybackCoordinator(
            this,
            ThemeShell.Surface,
            "帧画",
            ThemeShell.DiagnosticOverlay,
            ThemeShell.DiagnosticText,
            RebuildScene,
            OnVisualizerUpdated);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ThemeSettingsStore.OptionChanged += OnThemeOptionChanged;
        _coordinator.OnAttachedToVisualTree();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ThemeSettingsStore.OptionChanged -= OnThemeOptionChanged;
        _coordinator.OnDetachedFromVisualTree();
        _scene = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeOptionChanged(string themeId, string key)
    {
        if (!string.Equals(themeId, NowPlayingThemeCatalog.KomaThemeId, StringComparison.Ordinal))
            return;

        if (_scene is not null && _coordinator.ViewModel is { } vm)
        {
            _scene.UpdateTheme(BuildKomaTheme(vm));
            ThemeShell.Surface.RenderOnce();
        }
    }

    private static KomaTheme BuildKomaTheme(NowPlayingViewModel viewModel)
    {
        var lyricColor = viewModel.LyricColor;
        var accent = new EffectColor(lyricColor.R / 255f, lyricColor.G / 255f, lyricColor.B / 255f, 1f);
        var colorIdx = ThemeSettingsStore.GetInt(NowPlayingThemeCatalog.KomaThemeId, NowPlayingThemeCatalog.KomaColorModeKey, 0, 0, 1);
        var colorMode = colorIdx == 1 ? KomaColorMode.CharcoalInk : KomaColorMode.PaperWhite;
        var cameraIntensity = (float)ThemeSettingsStore.GetDouble(NowPlayingThemeCatalog.KomaThemeId, NowPlayingThemeCatalog.KomaCameraIntensityKey, 1.0, 0.3, 1.5);
        var polarityFlip = ThemeSettingsStore.GetBool(NowPlayingThemeCatalog.KomaThemeId, NowPlayingThemeCatalog.KomaPolarityFlipKey, true);
        var kineticFx = ThemeSettingsStore.GetBool(NowPlayingThemeCatalog.KomaThemeId, NowPlayingThemeCatalog.KomaKineticFxKey, true);

        return new KomaTheme(
            FontFamily: NowPlayingThemeHelper.ResolveFontFamily(),
            ColorMode: colorMode,
            AccentColor: accent,
            EnablePolarityFlips: polarityFlip,
            CameraIntensity: cameraIntensity,
            EnableKineticFx: kineticFx);
    }

    private void RebuildScene(PlayerViewModel player, NowPlayingViewModel viewModel)
    {
        var song = player.DisplayedPlayingSong ?? player.CurrentPlayingSong;
        var identity = NowPlayingThemeHelper.ResolveTrackIdentity(song, "koma");
        var metadata = new KomaSongMetadata(song?.DisplayTitle, song?.Singer, song?.AlbumName);
        var lines = _coordinator.Lyrics.KomaLines;
        var program = KomaProgramCompiler.Compile(
            lines.Count > 0 ? lines : KomaProgramCompiler.InstrumentalLines(metadata),
            identity);

        var context = new KomaSongContext(identity, program, BuildKomaTheme(viewModel), metadata);

        if (_scene is null)
        {
            _scene = new KomaEffectScene(context);
            ThemeShell.Surface.Scene = _scene;
        }
        else
        {
            _scene.SetSong(context);
        }

        _coordinator.SynchronizePlaybackClock();
        OnVisualizerUpdated();
        ThemeShell.Surface.RenderOnce();
    }

    private void OnVisualizerUpdated()
    {
        if (_scene is null || _coordinator.Player is not { } player)
            return;

        var bars = player.NowPlayingVisualizerBars;
        if (bars.Length == 0)
        {
            _scene.AudioInput = default;
            return;
        }

        if (_spectrumBuffer.Length != bars.Length)
            _spectrumBuffer = new float[bars.Length];

        for (var i = 0; i < bars.Length; i++)
            _spectrumBuffer[i] = (float)NowPlayingThemeHelper.NormalizeBarHeight(bars[i].Height);

        var bassEnd = Math.Max(1, bars.Length / 4);
        var vocalStart = Math.Min(bars.Length - 1, bars.Length / 4);
        var vocalEnd = Math.Max(vocalStart + 1, (bars.Length * 3) / 4);

        _scene.AudioInput = new MusicVisualInput(
            Energy: (float)NowPlayingThemeHelper.AverageBandEnergy(bars, 0, bars.Length),
            Bass: (float)NowPlayingThemeHelper.AverageBandEnergy(bars, 0, bassEnd),
            Vocal: (float)NowPlayingThemeHelper.AverageBandEnergy(bars, vocalStart, vocalEnd),
            SpectrumBins: _spectrumBuffer);
    }
}
