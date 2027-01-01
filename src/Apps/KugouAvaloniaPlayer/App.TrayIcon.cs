using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Tokens;

namespace KugouAvaloniaPlayer;

partial class App
{
    // Frame the face and ears inside the 16 DIP tray slot.
    private static readonly Rect TrayLogoBounds = new(-4, -2, 24, 24);

    private PlayerViewModel? _playerViewModel;
    private MainWindowViewModel? _trayMainViewModel;
    private IMainWindowService? _trayMainWindowService;
    private VelaTrayIcon? _trayIcon;
    private TrayPlaybackPanel? _trayPlaybackPanel;
    private WindowIcon? _idleTrayIcon;
    private WindowIcon? _playingTrayIcon;
    private VelaMenuItem? _playPauseTrayItem;
    private VelaMenuItem? _desktopLyricTrayItem;

    private void InitializeTrayIcon(PlayerViewModel player, IClassicDesktopStyleApplicationLifetime desktop,
        MainWindowViewModel mainWindowViewModel, IMainWindowService mainWindowService)
    {
        _playerViewModel = player;
        _trayMainViewModel = mainWindowViewModel;
        _trayMainWindowService = mainWindowService;
        var playbackCommands = (IPlaybackCommands)player;
        var isLinux = OperatingSystem.IsLinux();
        var isMacOS = OperatingSystem.IsMacOS();
        var useNativeMenu = isLinux || isMacOS;

        var showItem = new VelaMenuItem
        {
            Header = "显示主界面",
            Icon = KugouIcons.Home
        };
        showItem.Click += (_, _) => mainWindowService.ShowMainWindow();

        _desktopLyricTrayItem = new VelaMenuItem
        {
            Header = "桌面歌词",
            Icon = KugouIcons.Lyrics,
            IsChecked = mainWindowViewModel.IsDesktopLyricEnabled
        };
        _desktopLyricTrayItem.Click += (_, _) =>
        {
            if (mainWindowViewModel.ToggleDesktopLyricCommand.CanExecute(null))
                mainWindowViewModel.ToggleDesktopLyricCommand.Execute(null);
        };

        var exitItem = new VelaMenuItem
        {
            Header = "退出",
            Icon = KugouIcons.WindowClose,
            IsDestructive = true
        };
        exitItem.Click += (_, _) =>
        {
            if (desktop.MainWindow is MainWindow mainWindowInstance)
                mainWindowInstance.CanClose = true;
            desktop.Shutdown();
        };

        _trayIcon = new VelaTrayIcon
        {
            ToolTipText = "KA Music",
            IsVisible = true,
            TargetWindow = desktop.MainWindow,
            CloseToTray = false,
            MinimizeToTray = false,
            Presentation = useNativeMenu ? VelaTrayPresentation.Native : VelaTrayPresentation.VelaMenu,
            SurfaceMaterial = VelaSurfaceMaterial.Solid,
            FlyoutMinWidth = 280,
            FlyoutMaxWidth = 304,
            FlyoutPadding = new Thickness(8),
            IconThemeMode = isMacOS ? VelaTrayIconThemeMode.Template : VelaTrayIconThemeMode.Original
        };

        if (isMacOS)
        {
            _trayIcon.IconPathData = KugouIcons.MacTrayCatHeadphonesPathData;
        }
        else
        {
            var logoUri = new Uri("avares://KugouAvaloniaPlayer/Assets/ka-logo.png");
            using var logoStream = AssetLoader.Open(logoUri);

            // Match the primary Windows display. Linux panels resize the supplied 64px pixmap.
            var scale = isLinux ? 4 : (desktop.MainWindow?.Screens.Primary?.Scaling ?? 1);
            var logoWidth = (int)Math.Round(TrayLogoBounds.Width * scale);
            using var logo = Bitmap.DecodeToWidth(logoStream, logoWidth, BitmapInterpolationMode.HighQuality);
            _idleTrayIcon = CreateTrayIcon(logo, scale, isPlaying: false);
            _trayIcon.Icon = _idleTrayIcon;

            if (isLinux)
                _trayIcon.Command = new RelayCommand(mainWindowService.ShowMainWindow);
            else
                _playingTrayIcon = CreateTrayIcon(logo, scale, isPlaying: true);
        }

        if (useNativeMenu)
        {
            var prevItem = new VelaMenuItem
            {
                Header = "上一首",
                Icon = KugouIcons.SkipPrevious
            };
            prevItem.Click += (_, _) => _ = playbackCommands.PlayPreviousAsync();

            _playPauseTrayItem = new VelaMenuItem
            {
                Header = "播放",
                Icon = KugouIcons.Play
            };
            _playPauseTrayItem.Click += (_, _) => playbackCommands.TogglePlayPause();

            var nextItem = new VelaMenuItem
            {
                Header = "下一首",
                Icon = KugouIcons.SkipNext
            };
            nextItem.Click += (_, _) => _ = playbackCommands.PlayNextAsync();

            _trayIcon.MenuItems.Add(showItem);
            _trayIcon.MenuItems.Add(_desktopLyricTrayItem);
            _trayIcon.MenuItems.Add(new VelaMenuItem { IsSeparator = true });
            _trayIcon.MenuItems.Add(prevItem);
            _trayIcon.MenuItems.Add(_playPauseTrayItem);
            _trayIcon.MenuItems.Add(nextItem);
            _trayIcon.MenuItems.Add(new VelaMenuItem { IsSeparator = true });
            _trayIcon.MenuItems.Add(exitItem);
        }
        else
        {
            _trayIcon.FlyoutOpening += OnTrayFlyoutOpening;
            _trayIcon.FlyoutClosed += OnTrayFlyoutClosed;
            _trayIcon.MenuItems.Add(showItem);
            _trayIcon.MenuItems.Add(_desktopLyricTrayItem);
            _trayIcon.MenuItems.Add(new VelaMenuItem { IsSeparator = true });
            _trayIcon.MenuItems.Add(exitItem);
        }

        _trayIcon.Attach(this);

        player.PropertyChanged += OnPlayerPropertyChanged;
        mainWindowViewModel.PropertyChanged += OnTrayMainViewModelPropertyChanged;

        UpdateTrayPlaybackState();
    }

    // Vela adds padding to both IconBitmap and badged icons. Supply the finished
    // WindowIcon for each state so the portrait stays the same size during playback.
    private static WindowIcon CreateTrayIcon(Bitmap logo, double scale, bool isPlaying)
    {
        var size = (int)Math.Round(16 * scale);
        using var icon = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96 * scale, 96 * scale));
        using (var context = icon.CreateDrawingContext())
        {
            var bounds = new Rect(icon.Size);
            using (context.PushClip(new RoundedRect(bounds, 3.5)))
                context.DrawImage(logo, TrayLogoBounds);

            var outline = new Pen(new SolidColorBrush(0x70904461), 0.5);
            context.DrawRectangle(null, outline, bounds.Deflate(0.25), 3.25, 3.25);

            if (isPlaying)
            {
                var center = new Point(13, 3);
                context.DrawEllipse(Brushes.White, null, center, 3, 3);
                context.DrawEllipse(Brushes.SeaGreen, null, center, 2.5, 2.5);
            }
        }

        return new WindowIcon(icon);
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.IsPlayingAudio)
            or nameof(PlayerViewModel.DisplayedPlayingSong))
        {
            UpdateTrayPlaybackState();
        }
    }

    private void OnTrayMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsDesktopLyricEnabled))
            UpdateDesktopLyricMenuState();
    }

    private void UpdateTrayPlaybackState()
    {
        if (_playerViewModel is null || _trayIcon is null)
            return;

        Dispatcher.Post(() =>
        {
            if (_playerViewModel is null || _trayIcon is null)
                return;

            var isPlaying = _playerViewModel.IsPlayingAudio;

            if (_playPauseTrayItem is not null)
            {
                _playPauseTrayItem.Header = isPlaying ? "暂停" : "播放";
                _playPauseTrayItem.Icon = isPlaying ? KugouIcons.Pause : KugouIcons.Play;
            }

            if (_playingTrayIcon is not null)
                _trayIcon.Icon = isPlaying ? _playingTrayIcon : _idleTrayIcon;

            var song = _playerViewModel.DisplayedPlayingSong;
            if (song is not null && !string.IsNullOrWhiteSpace(song.DisplayTitle))
            {
                var status = isPlaying ? "正在播放" : "已暂停";
                var artist = string.IsNullOrWhiteSpace(song.Singer) ? string.Empty : $" - {song.Singer}";
                _trayIcon.ToolTipText = $"{status}: {song.DisplayTitle}{artist} · KA Music";
            }
            else
            {
                _trayIcon.ToolTipText = "KA Music";
            }
        });
    }

    private void UpdateDesktopLyricMenuState()
    {
        if (_desktopLyricTrayItem is null || _trayMainViewModel is null)
            return;

        Dispatcher.Post(() =>
        {
            if (_desktopLyricTrayItem is not null && _trayMainViewModel is not null)
                _desktopLyricTrayItem.IsChecked = _trayMainViewModel.IsDesktopLyricEnabled;
        });
    }

    private void OnTrayFlyoutOpening(object? sender, EventArgs e)
    {
        if (_trayIcon is null || _trayMainViewModel is null)
            return;

        DetachTrayPlaybackPanel();

        var panel = new TrayPlaybackPanel
        {
            DataContext = _trayMainViewModel
        };
        panel.ShowMainWindowRequested += OnTrayShowMainWindowRequested;
        _trayPlaybackPanel = panel;
        _trayMainViewModel.Player.SetTrayPlaybackPanelActive(true);
        _trayIcon.FlyoutHeader = panel;
    }

    private void OnTrayFlyoutClosed(object? sender, EventArgs e)
    {
        if (_trayIcon is not null)
            _trayIcon.FlyoutHeader = null;

        DetachTrayPlaybackPanel();
    }

    private void DetachTrayPlaybackPanel()
    {
        if (_trayPlaybackPanel is null)
            return;

        _trayPlaybackPanel.ShowMainWindowRequested -= OnTrayShowMainWindowRequested;
        _trayPlaybackPanel.DataContext = null;
        _trayPlaybackPanel = null;
        _trayMainViewModel?.Player.SetTrayPlaybackPanelActive(false);
    }

    private void OnTrayShowMainWindowRequested(object? sender, EventArgs e)
    {
        _trayIcon?.HideFlyout();
        _trayMainWindowService?.ShowMainWindow();
    }

    private void ShutdownTrayIcon()
    {
        DetachTrayPlaybackPanel();

        if (_playerViewModel is not null)
        {
            _playerViewModel.PropertyChanged -= OnPlayerPropertyChanged;
            _playerViewModel = null;
        }

        if (_trayMainViewModel is not null)
        {
            _trayMainViewModel.PropertyChanged -= OnTrayMainViewModelPropertyChanged;
            _trayMainViewModel = null;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.FlyoutOpening -= OnTrayFlyoutOpening;
            _trayIcon.FlyoutClosed -= OnTrayFlyoutClosed;
            _trayIcon.FlyoutHeader = null;
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _trayMainWindowService = null;
        _idleTrayIcon = null;
        _playingTrayIcon = null;
        _playPauseTrayItem = null;
        _desktopLyricTrayItem = null;
    }
}
