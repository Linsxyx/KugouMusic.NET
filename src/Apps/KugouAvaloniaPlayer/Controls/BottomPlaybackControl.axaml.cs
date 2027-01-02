using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;

namespace KugouAvaloniaPlayer.Controls;

public partial class BottomPlaybackControl : UserControl
{
    private static readonly string[] PlaybackSpeedOptions = ["0.5x", "0.75x", "1x", "1.25x", "1.5x", "2x"];
    private static readonly TimeSpan MiniPlayerHideDelay = TimeSpan.FromMilliseconds(220);

    private VelaContextMenu? _speedMenu;
    private VelaContextMenu? _sleepMenu;
    private MainWindowViewModel? _mainWindowVm;
    private NowPlayingViewModel? _nowPlayingVm;
    private VelaSurfaceMaterial? _appliedMaterial;
    private CancellationTokenSource? _miniPlayerHideCts;

    public BottomPlaybackControl()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SyncMiniPlayerMaterial(VelaSurfaceMaterial.LiquidGlass);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookViewModels();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        HookViewModels();
    }

    private void HookViewModels()
    {
        var nextMain = DataContext as MainWindowViewModel;
        if (!ReferenceEquals(_mainWindowVm, nextMain))
        {
            if (_mainWindowVm is not null)
                _mainWindowVm.PropertyChanged -= OnMainWindowPropertyChanged;

            _mainWindowVm = nextMain;
            if (_mainWindowVm is not null)
                _mainWindowVm.PropertyChanged += OnMainWindowPropertyChanged;
        }

        SyncMiniPlayerMaterial(_mainWindowVm?.BottomPlaybackBarMaterial ?? VelaSurfaceMaterial.LiquidGlass);

        var nextNowPlaying = nextMain?.NowPlaying;
        if (ReferenceEquals(_nowPlayingVm, nextNowPlaying))
        {
            SyncMiniPlayerVisibility(immediate: true);
            return;
        }

        if (_nowPlayingVm is not null)
            _nowPlayingVm.PropertyChanged -= OnNowPlayingPropertyChanged;

        _nowPlayingVm = nextNowPlaying;
        if (_nowPlayingVm is not null)
            _nowPlayingVm.PropertyChanged += OnNowPlayingPropertyChanged;

        SyncMiniPlayerVisibility(immediate: true);
    }

    private void OnMainWindowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.BottomPlaybackBarMaterial) && _mainWindowVm is not null)
            SyncMiniPlayerMaterial(_mainWindowVm.BottomPlaybackBarMaterial);
    }

    private void SyncMiniPlayerMaterial(VelaSurfaceMaterial material)
    {
        if (_appliedMaterial == material)
            return;

        _appliedMaterial = material;

        switch (material)
        {
            case VelaSurfaceMaterial.LiquidGlass:
                LiquidGlassSurface.Classes.Set("frosted", false);
                LiquidGlassSurface.IsVisible = true;
                LiquidGlassSurface.BlurRadius = 12.0;
                GlassCardSurface.BlurBackground = false;
                GlassCardSurface.IsVisible = false;
                SolidSurface.IsVisible = false;
                break;

            case VelaSurfaceMaterial.Frosted:
                LiquidGlassSurface.Classes.Set("frosted", true);
                LiquidGlassSurface.IsVisible = true;
                LiquidGlassSurface.BlurRadius = 18.0;
                GlassCardSurface.BlurBackground = false;
                GlassCardSurface.IsVisible = false;
                SolidSurface.IsVisible = false;
                break;

            case VelaSurfaceMaterial.GlassCard:
                LiquidGlassSurface.BlurRadius = 0.0;
                LiquidGlassSurface.IsVisible = false;
                GlassCardSurface.IsVisible = true;
                GlassCardSurface.BlurBackground = true;
                SolidSurface.IsVisible = false;
                break;

            default:
                LiquidGlassSurface.BlurRadius = 0.0;
                LiquidGlassSurface.IsVisible = false;
                GlassCardSurface.BlurBackground = false;
                GlassCardSurface.IsVisible = false;
                SolidSurface.IsVisible = true;
                break;
        }
    }

    private void OnNowPlayingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NowPlayingViewModel.IsOpen))
            SyncMiniPlayerVisibility(immediate: false);
    }

    private void SyncMiniPlayerVisibility(bool immediate)
    {
        CancelMiniPlayerHide();

        var isOpen = _nowPlayingVm?.IsOpen == true;
        if (!isOpen)
        {
            MiniPlayer.IsVisible = true;
            return;
        }

        VolumeButton.Collapse(immediate);

        if (immediate)
        {
            MiniPlayer.IsVisible = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _miniPlayerHideCts = cts;
        _ = HideMiniPlayerAfterFadeAsync(cts);
    }

    private async Task HideMiniPlayerAfterFadeAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(MiniPlayerHideDelay, cts.Token);
            if (cts.IsCancellationRequested)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_miniPlayerHideCts, cts) && _nowPlayingVm?.IsOpen == true)
                    MiniPlayer.IsVisible = false;
            });
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_miniPlayerHideCts, cts))
                _miniPlayerHideCts = null;
            cts.Dispose();
        }
    }

    private void CancelMiniPlayerHide()
    {
        var cts = _miniPlayerHideCts;
        _miniPlayerHideCts = null;
        cts?.Cancel();
    }

    private void QueueButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        var drawerHost = this.FindAncestorOfType<VelaDrawerHost>();
        if (drawerHost is null)
            return;

        if (drawerHost.IsDrawerOpen)
        {
            drawerHost.Close();
            return;
        }

        var queueControl = new PlaybackQueueControl
        {
            DataContext = vm
        };

        _ = drawerHost.ShowAsync(queueControl, new VelaDrawerOptions
        {
            Title = "播放列表",
            Side = VelaDrawerSide.Right,
            Width = 380,
            Material = vm.BottomPlaybackBarMaterial == VelaSurfaceMaterial.Solid
                ? VelaSurfaceMaterial.Solid
                : VelaSurfaceMaterial.Frosted,
            ShowHeader = true,
            WrapInScrollViewer = false,
            BodyPadding = new Thickness(0),
            CloseOnBackdropClick = true
        });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelMiniPlayerHide();
        if (_mainWindowVm is not null)
        {
            _mainWindowVm.PropertyChanged -= OnMainWindowPropertyChanged;
            _mainWindowVm = null;
        }
        if (_nowPlayingVm is not null)
        {
            _nowPlayingVm.PropertyChanged -= OnNowPlayingPropertyChanged;
            _nowPlayingVm = null;
        }
        _speedMenu?.Close();
        _speedMenu = null;
        _sleepMenu?.Close();
        _sleepMenu = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void PlaybackSpeedButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control button || DataContext is not MainWindowViewModel vm)
            return;

        _speedMenu?.Close();
        var speedMenu = new VelaContextMenu
        {
            Placement = PlacementMode.Top,
            VerticalOffset = -8,
            MenuMinWidth = 124
        };
        _speedMenu = speedMenu;

        var currentSpeed = vm.Player.PlaybackSpeedSelection;
        foreach (var option in PlaybackSpeedOptions)
        {
            speedMenu.Items.Add(new VelaMenuItem
            {
                Header = option,
                IsChecked = string.Equals(currentSpeed, option, StringComparison.OrdinalIgnoreCase),
                Command = vm.Player.SetPlaybackSpeedOptionCommand,
                CommandParameter = option
            });
        }

        speedMenu.ShowAt(button, showAtPointer: false);
    }

    private void SleepTimerButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control button || DataContext is not MainWindowViewModel vm)
            return;

        _sleepMenu?.Close();
        var menu = new VelaContextMenu
        {
            Placement = PlacementMode.Top,
            VerticalOffset = -8,
            MenuMinWidth = 168
        };
        _sleepMenu = menu;

        int[] presets = [15, 30, 45, 60];
        foreach (var minutes in presets)
        {
            menu.Items.Add(new VelaMenuItem
            {
                Header = $"{minutes} 分钟后暂停",
                Command = vm.Player.SetSleepTimerMinutesCommand,
                CommandParameter = minutes
            });
        }

        menu.Items.Add(new VelaMenuItem
        {
            Header = "播完当前曲停止",
            IsChecked = vm.Player.CurrentSleepTimerMode == KaMusic.Core.Playback.SleepTimerMode.AfterCurrentTrack,
            Command = vm.Player.SetSleepTimerAfterCurrentTrackCommand
        });

        menu.Items.Add(new VelaMenuItem { IsSeparator = true });
        menu.Items.Add(new VelaMenuItem
        {
            Header = "尾声音量渐弱淡出",
            IsChecked = vm.Player.SleepTimerFadeOutEnabled,
            Command = vm.Player.ToggleSleepTimerFadeOutCommand
        });

        if (vm.Player.IsSleepTimerActive)
        {
            menu.Items.Add(new VelaMenuItem
            {
                Header = $"取消定时（{vm.Player.SleepTimerBadgeText}）",
                Command = vm.Player.CancelSleepTimerCommand
            });
        }

        menu.ShowAt(button, showAtPointer: false);
    }

    private void VolumeButton_OnMuteToggled(object? sender, EventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;
        vm.Player.ToggleMute();
    }
}
