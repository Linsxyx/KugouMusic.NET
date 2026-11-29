using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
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
    private PlaybackQueueControl? _queueControl;
    private NowPlayingViewModel? _nowPlayingVm;
    private CancellationTokenSource? _miniPlayerHideCts;

    public BottomPlaybackControl()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookNowPlaying();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        HookNowPlaying();
    }

    private void HookNowPlaying()
    {
        var next = (DataContext as MainWindowViewModel)?.NowPlaying;
        if (ReferenceEquals(_nowPlayingVm, next))
        {
            SyncMiniPlayerVisibility(immediate: true);
            return;
        }

        if (_nowPlayingVm is not null)
            _nowPlayingVm.PropertyChanged -= OnNowPlayingPropertyChanged;

        _nowPlayingVm = next;
        if (_nowPlayingVm is not null)
            _nowPlayingVm.PropertyChanged += OnNowPlayingPropertyChanged;

        SyncMiniPlayerVisibility(immediate: true);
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

        _queueControl ??= new PlaybackQueueControl();
        _queueControl.DataContext = vm;

        _ = drawerHost.ShowAsync(_queueControl, new VelaDrawerOptions
        {
            Title = "播放列表",
            Side = VelaDrawerSide.Right,
            Width = 380,
            Material = VelaSurfaceMaterial.GlassCard,
            ShowHeader = true,
            WrapInScrollViewer = false,
            BodyPadding = new Thickness(0),
            CloseOnBackdropClick = true
        });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelMiniPlayerHide();
        if (_nowPlayingVm is not null)
        {
            _nowPlayingVm.PropertyChanged -= OnNowPlayingPropertyChanged;
            _nowPlayingVm = null;
        }
        if (_queueControl is not null)
        {
            _queueControl.DataContext = null;
            _queueControl = null;
        }
        _speedMenu?.Close();
        _speedMenu = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void PlaybackSpeedButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control button || DataContext is not MainWindowViewModel vm)
            return;

        _speedMenu ??= new VelaContextMenu
        {
            Placement = PlacementMode.Top,
            VerticalOffset = -8,
            MenuMinWidth = 124
        };

        _speedMenu.Items.Clear();
        var currentSpeed = vm.Player.PlaybackSpeedSelection;
        foreach (var option in PlaybackSpeedOptions)
        {
            _speedMenu.Items.Add(new VelaMenuItem
            {
                Header = option,
                IsChecked = string.Equals(currentSpeed, option, StringComparison.OrdinalIgnoreCase),
                Command = vm.Player.SetPlaybackSpeedOptionCommand,
                CommandParameter = option
            });
        }

        _speedMenu.ShowAt(button, showAtPointer: false);
    }

    private void VolumeButton_OnPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Button button)
            return;
        FlyoutBase.ShowAttachedFlyout(button);
        VolumeSlider.Focus();
    }

    private void VolumeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;
        vm.Player.ToggleMute();
        e.Handled = true;
    }

    private void VolumeSlider_OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;
        vm.Player.MusicVolume = Math.Clamp((float)(vm.Player.MusicVolume + 0.01f * e.Delta.Y), 0f, 1f);
    }

    private void VolumeButton_OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;
        vm.Player.MusicVolume = Math.Clamp((float)(vm.Player.MusicVolume + 0.05f * e.Delta.Y), 0f, 1f);
    }
}
