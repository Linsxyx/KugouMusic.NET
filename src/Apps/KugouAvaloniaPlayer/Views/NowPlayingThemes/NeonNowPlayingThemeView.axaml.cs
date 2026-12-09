using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Backgrounds;
using AvaloniaSilkEffects.Neon;
using KugouAvaloniaPlayer.ViewModels;

// 霓虹主题视图：原生 C# + OpenGL 3D 透视日系电音 MAD 主题，统一协调播放时钟、实时多频段频谱与封面霓虹色板提取

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

/// <summary>霓虹: Native C# + OpenGL 3D perspective Japanese EDM MAD visualizer (3D camera choreography, SDF glyphs, neon tunnel).</summary>
public partial class NeonNowPlayingThemeView : UserControl
{
    private readonly SilkThemePlaybackCoordinator _coordinator;
    private readonly float[] _spectrumBuffer = new float[24];
    private NeonEffectScene? _scene;
    private IReadOnlyList<EffectColor> _coverColors = [];
    private uint _currentSongSeed = 1337u;
    private int _coverGeneration;
    private bool _attached;

    public NeonNowPlayingThemeView()
    {
        InitializeComponent();
        ThemeShell.Surface.ClearColor = Color.Parse("#FF050712");
        CoverSamplerImage.PropertyChanged += OnCoverSamplerPropertyChanged;
        _coordinator = new SilkThemePlaybackCoordinator(
            this,
            ThemeShell.Surface,
            "霓虹",
            ThemeShell.DiagnosticOverlay,
            ThemeShell.DiagnosticText,
            RebuildScene,
            OnVisualizerUpdated);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _coordinator.OnAttachedToVisualTree();
        ExtractCoverColors();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _coverGeneration++;
        _coordinator.OnDetachedFromVisualTree();
        _scene = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnCoverSamplerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Image.SourceProperty)
            ExtractCoverColors();
    }

    private void RebuildScene(PlayerViewModel player, NowPlayingViewModel viewModel)
    {
        var song = player.DisplayedPlayingSong ?? player.CurrentPlayingSong;
        var identity = NowPlayingThemeHelper.ResolveTrackIdentity(song, "neon");
        _currentSongSeed = HashSeed(identity);
        var duration = player.TotalDurationSeconds > 0 ? player.TotalDurationSeconds : (double?)null;
        var palette = BuildPalette(viewModel);
        var context = new NeonSongContext(
            identity,
            _coordinator.Lyrics.NeonLines,
            new NeonSongMetadata(song?.DisplayTitle, song?.Singer, song?.AlbumName),
            NowPlayingThemeHelper.ResolveFontFamily(),
            palette,
            duration);

        if (_scene is null)
        {
            _scene = new NeonEffectScene(context);
            ThemeShell.Surface.Scene = _scene;
        }
        else
        {
            _scene.SetSong(context);
        }

        _scene.Paused = !player.IsPlayingAudio;
        _coordinator.SynchronizePlaybackClock();
        OnVisualizerUpdated();
        ThemeShell.Surface.RenderOnce();
    }

    private void OnVisualizerUpdated()
    {
        var player = _coordinator.Player;
        if (_scene is null || player is null)
            return;

        _scene.Paused = !player.IsPlayingAudio;
        var bars = player.NowPlayingVisualizerBars;
        if (bars.Length == 0)
        {
            _scene.Audio = default;
            return;
        }

        var bassEnd = Math.Max(1, bars.Length / 4);
        var midStart = bassEnd;
        var midEnd = Math.Max(midStart + 1, bars.Length * 2 / 3);
        var highStart = Math.Min(bars.Length - 1, midEnd);

        for (var i = 0; i < _spectrumBuffer.Length; i++)
        {
            var src = Math.Clamp(i * bars.Length / _spectrumBuffer.Length, 0, bars.Length - 1);
            _spectrumBuffer[i] = (float)Math.Clamp((bars[src].Height - 6.0) / 165.0, 0.0, 1.0);
        }

        _scene.Audio = new NeonAudioFrame(
            (float)NowPlayingThemeHelper.AverageBandEnergy(bars, 0, bars.Length),
            (float)NowPlayingThemeHelper.AverageBandEnergy(bars, 0, bassEnd),
            (float)NowPlayingThemeHelper.AverageBandEnergy(bars, midStart, midEnd),
            (float)NowPlayingThemeHelper.AverageBandEnergy(bars, highStart, bars.Length),
            _spectrumBuffer);
    }

    private NeonPalette BuildPalette(NowPlayingViewModel? viewModel)
    {
        EffectColor? userAccent = null;
        if (viewModel is not null)
        {
            var c = viewModel.LyricColor;
            userAccent = new EffectColor(c.R / 255f, c.G / 255f, c.B / 255f, 1f);
        }
        return NeonPalette.FromCoverColors(_coverColors, userAccent, _currentSongSeed);
    }

    private async void ExtractCoverColors()
    {
        var generation = ++_coverGeneration;
        _coverColors = [];
        ApplyCurrentPalette();

        if (!_attached || CoverSamplerImage.Source is not Bitmap bitmap)
            return;

        try
        {
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            var encoded = stream.ToArray();
            var colors = await Task.Run(() => LatentCoverPalette.ExtractEncoded(encoded));
            if (_attached && generation == _coverGeneration)
            {
                _coverColors = colors;
                ApplyCurrentPalette();
                ThemeShell.Surface.RenderOnce();
            }
        }
        catch
        {
            if (_attached && generation == _coverGeneration)
                ApplyCurrentPalette();
        }
    }

    private void ApplyCurrentPalette()
    {
        if (_scene is null) return;
        _scene.UpdatePalette(BuildPalette(_coordinator.ViewModel));
    }

    private static uint HashSeed(string input)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var ch in input)
            {
                hash ^= ch;
                hash *= 16777619u;
            }
            return hash == 0 ? 1337u : hash;
        }
    }
}
