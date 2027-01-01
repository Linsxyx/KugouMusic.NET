using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using AvaloniaSilkEffects;
using AvaloniaSilkEffects.Backgrounds;
using AvaloniaSilkEffects.Engine;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

public partial class FumeNowPlayingThemeView : UserControl
{
    private static readonly LatentPalette FumeBasePalette = new(
        new EffectColor(0.031f, 0.047f, 0.086f),
        new EffectColor(242 / 255f, 235 / 255f, 221 / 255f),
        new EffectColor(98 / 255f, 126 / 255f, 145 / 255f),
        new EffectColor(214 / 255f, 169 / 255f, 31 / 255f),
        []);

    private readonly NowPlayingImmersiveFlyoutGuard _settingsFlyoutGuard;
    private readonly LatentBackdropPass _latentBackdrop = new();
    private NowPlayingViewModel? _subscribedVm;
    private PlayerViewModel? _subscribedPlayer;
    private IReadOnlyList<EffectColor> _coverColors = [];
    private int _coverGeneration;
    private bool _attached;

    public FumeNowPlayingThemeView()
    {
        InitializeComponent();
        _settingsFlyoutGuard = new NowPlayingImmersiveFlyoutGuard(SettingsButton);
        DataContextChanged += OnDataContextChanged;
        BackdropCoverProbe.PropertyChanged += OnCoverProbePropertyChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        HookViewModel();
        _settingsFlyoutGuard.Attach(_subscribedVm);
        RefreshUnifiedBackdrop();
        ExtractCoverPaletteAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _coverGeneration++;
        UnhookViewModel();
        FumeSurface.BackdropPass = null;
        _settingsFlyoutGuard.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        UnhookViewModel();
        if (_attached)
            HookViewModel();
        _settingsFlyoutGuard.Attach(DataContext as NowPlayingViewModel);
        RefreshUnifiedBackdrop();
        ExtractCoverPaletteAsync();
    }

    private void HookViewModel()
    {
        var vm = DataContext as NowPlayingViewModel;
        if (ReferenceEquals(_subscribedVm, vm))
            return;

        _subscribedVm = vm;
        if (_subscribedVm is not null)
            _subscribedVm.PropertyChanged += OnViewModelPropertyChanged;

        _subscribedPlayer = vm?.Player;
        if (_subscribedPlayer is not null)
        {
            _subscribedPlayer.VisualizerUpdated += UpdateBackdropAudio;
            _subscribedPlayer.PropertyChanged += OnPlayerPropertyChanged;
        }
    }

    private void UnhookViewModel()
    {
        if (_subscribedPlayer is not null)
        {
            _subscribedPlayer.VisualizerUpdated -= UpdateBackdropAudio;
            _subscribedPlayer.PropertyChanged -= OnPlayerPropertyChanged;
            _subscribedPlayer = null;
        }
        if (_subscribedVm is not null)
        {
            _subscribedVm.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedVm = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NowPlayingViewModel.IsFumeInlineLatentBackdropActive) or
            nameof(NowPlayingViewModel.FoliaBackgroundMode) or
            nameof(NowPlayingViewModel.IsOpen))
        {
            RefreshUnifiedBackdrop();
            ExtractCoverPaletteAsync();
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.IsPlayingAudio))
            UpdateBackdropAudio();
    }

    private void OnCoverProbePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Image.SourceProperty)
            ExtractCoverPaletteAsync();
    }

    private void RefreshUnifiedBackdrop()
    {
        var useInlineLatent = _attached && _subscribedVm?.IsFumeInlineLatentBackdropActive == true;
        if (useInlineLatent)
        {
            UpdateBackdropPalette();
            UpdateBackdropAudio();
            if (!ReferenceEquals(FumeSurface.BackdropPass, _latentBackdrop))
                FumeSurface.BackdropPass = _latentBackdrop;
        }
        else if (FumeSurface.BackdropPass is not null)
        {
            FumeSurface.BackdropPass = null;
        }
    }

    private void UpdateBackdropPalette()
    {
        _latentBackdrop.Palette = FumeBasePalette with { Cover = _coverColors, UseCoverColorsOnly = true };
    }

    private void UpdateBackdropAudio()
    {
        if (!ReferenceEquals(FumeSurface.BackdropPass, _latentBackdrop))
            return;

        var player = _subscribedPlayer;
        var bars = player?.NowPlayingVisualizerBars;
        float Band(int start, int end)
        {
            if (bars == null || bars.Length == 0) return 0;
            var sum = 0f;
            var count = 0;
            for (var i = start; i < Math.Min(end, bars.Length); i++)
            {
                sum += (float)Math.Clamp((bars[i].Height - 6) / 170, 0, 1);
                count++;
            }
            return count == 0 ? 0 : sum / count;
        }

        var n = bars?.Length ?? 0;
        _latentBackdrop.Audio = new LatentAudio(
            Band(0, n), Band(0, n / 5), Band(n / 5, n * 2 / 5),
            Band(n * 2 / 5, n * 3 / 5), Band(n * 3 / 5, n * 4 / 5), Band(n * 4 / 5, n),
            player?.IsPlayingAudio != true);
    }

    private async void ExtractCoverPaletteAsync()
    {
        var generation = ++_coverGeneration;
        _coverColors = [];
        UpdateBackdropPalette();
        if (!_attached || _subscribedVm?.IsFumeInlineLatentBackdropActive != true || BackdropCoverProbe.Source is not Bitmap bitmap)
            return;

        try
        {
            var snapshot = StaticImageBlurProcessor.CapturePixels(bitmap, maxWidth: 128, maxHeight: 128);
            var colors = await Task.Run(() =>
            {
                var rgba = StaticImageBlurProcessor.SampleUnpremulRgba(snapshot, 50, 50);
                return rgba.Length == 0 ? Array.Empty<EffectColor>() : PaletteExtractor.Extract(rgba);
            });
            if (_attached && generation == _coverGeneration)
            {
                _coverColors = colors;
                UpdateBackdropPalette();
                FumeSurface.RenderOnce();
            }
        }
        catch
        {
            // 封面解码失败时保留默认主题色板，不影响播放渲染
        }
    }
}
