using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Koma;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

// 帧画 (Koma) 主题视图：原生 C# + OpenGL 3.3 非直条平面排版 MAD 场景宿主

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public partial class KomaNowPlayingThemeView : UserControl
{
    private readonly SilkThemePlaybackCoordinator _coordinator;
    private KomaEffectScene? _scene;
    private NowPlayingViewModel? _hookedVm;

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
        HookModeToggle();
        _coordinator.OnAttachedToVisualTree();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnhookModeToggle();
        _coordinator.OnDetachedFromVisualTree();
        _scene = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        UnhookModeToggle();
        HookModeToggle();
    }

    private void HookModeToggle()
    {
        if (DataContext is NowPlayingViewModel vm && !ReferenceEquals(_hookedVm, vm))
        {
            _hookedVm = vm;
            _hookedVm.PropertyChanged += OnViewModelModeChanged;
        }
    }

    private void UnhookModeToggle()
    {
        if (_hookedVm is not null)
        {
            _hookedVm.PropertyChanged -= OnViewModelModeChanged;
            _hookedVm = null;
        }
    }

    private void OnViewModelModeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NowPlayingViewModel.FoliaBackgroundMode))
            _coordinator.QueueSceneBuild();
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

        var lyricColor = viewModel.LyricColor;
        var accent = new EffectColor(lyricColor.R / 255f, lyricColor.G / 255f, lyricColor.B / 255f, 1f);
        var colorMode = viewModel.FoliaBackgroundMode == FoliaVisualizerBackgroundMode.BlurredCover
            ? KomaColorMode.CharcoalInk
            : KomaColorMode.PaperWhite;

        var theme = new KomaTheme(
            FontFamily: NowPlayingThemeHelper.ResolveFontFamily(),
            ColorMode: colorMode,
            AccentColor: accent,
            EnablePolarityFlips: true);

        var context = new KomaSongContext(identity, program, theme, metadata);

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
            _scene.Audio = default;
            return;
        }

        var bassEnd = Math.Max(1, bars.Length / 4);
        var vocalStart = Math.Min(bars.Length - 1, bars.Length / 4);
        var vocalEnd = Math.Max(vocalStart + 1, (bars.Length * 3) / 4);

        _scene.Audio = new KomaAudioFrame(
            Energy: (float)NowPlayingThemeHelper.AverageBandEnergy(bars, 0, bars.Length),
            Bass: (float)NowPlayingThemeHelper.AverageBandEnergy(bars, 0, bassEnd),
            Vocal: (float)NowPlayingThemeHelper.AverageBandEnergy(bars, vocalStart, vocalEnd));
    }
}
