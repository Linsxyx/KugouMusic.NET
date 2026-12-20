using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using ZLinq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Controls;
using Vela.Avalonia.Controls;
using Size = Avalonia.Size;

namespace KugouAvaloniaPlayer.Views;

public partial class MainWindow : KugouWindow
{
    private PixelPoint? _lastNormalPosition;
    private Size? _lastNormalSize;
    private bool _isDialogOpen;
    private readonly double _baseMinWidth;
    private readonly double _baseMinHeight;
    private double _appliedUiScale = 1;
    private readonly Dictionary<PageViewModelBase, VelaNavItem> _pageNavItems = new();
    private bool _syncingNavSelection;

#if KUGOU_WINDOWS
    private WindowsTaskbarThumbnailToolbar? _taskbarToolbar;
    private bool _taskbarButtonsInitialized;
    private PlayerViewModel? _taskbarPlayer;
#endif


    public MainWindow()
    {
        InitializeComponent();
        _baseMinWidth = MinWidth;
        _baseMinHeight = MinHeight;
        InitializeWindowChrome(TitleBar, MaximizeButton, MainGrid);
        ApplyLinuxSystemWindowDecorationsFallback();
        RestoreWindowState();
/*#if DEBUG
        RendererDiagnostics.DebugOverlays = RendererDebugOverlays.Fps
                                            | RendererDebugOverlays.LayoutTimeGraph
                                            | RendererDebugOverlays.RenderTimeGraph;
#endif*/

        PositionChanged += (_, _) =>
        {
            CaptureNormalBounds();
            if (UiScale.Normalize(SettingsManager.Settings.UiScale) == UiScale.Auto)
                ApplyUiScale();
        };
        ScalingChanged += (_, _) => ApplyUiScale();
    }

    public bool CanClose { get; set; }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        // Let focused controls handle shortcuts first.
        if (e.Handled || e.KeyModifiers != KeyModifiers.None ||
            DataContext is not MainWindowViewModel vm)
            return;

        if (e.Key is Key.Oem4 or Key.Oem6 or Key.Oem5 &&
            !_isDialogOpen && !SearchPalette.IsPaletteOpen && !IsTextInputFocused())
        {
            var player = vm.Player;
            if (e.Key == Key.Oem4)
                player.SetSegmentStart(player.CurrentPositionSeconds);
            else if (e.Key == Key.Oem6)
                player.SetSegmentEnd(player.CurrentPositionSeconds);
            else
                player.ClearSegmentLoopCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.I)
        {
            if (!_isDialogOpen &&
                !SearchPalette.IsPaletteOpen &&
                vm.NowPlaying.IsOpen &&
                !IsTextInputFocused() &&
                vm.NowPlaying.ToggleImmersiveModeCommand.CanExecute(null))
            {
                vm.NowPlaying.ToggleImmersiveModeCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        if (e.Key != Key.Escape)
            return;

        if (_isDialogOpen)
        {
            // Use the existing cancel action so pending results and cleanup run as usual.
            // Consume Escape even when cancellation is disabled or unavailable (e.g. progress dialogs).
            e.Handled = true;
            foreach (var visual in DialogHost.GetVisualDescendants())
            {
                if (visual is not Button { IsEffectivelyVisible: true } button ||
                    !button.Classes.Contains("EscapeDialogCancelButton"))
                    continue;

                if (button.IsEffectivelyEnabled)
                {
                    if (button.Command is { } command)
                    {
                        if (command.CanExecute(button.CommandParameter))
                            command.Execute(button.CommandParameter);
                    }
                    else
                    {
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                }

                return;
            }

            return;
        }

        if (vm.NowPlaying.IsOpen)
        {
            if (vm.NowPlaying.CloseCommand.CanExecute(null))
                vm.NowPlaying.CloseCommand.Execute(null);
            e.Handled = true;
            return;
        }

        foreach (var visual in this.GetVisualDescendants())
        {
            if (visual is Button { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } button &&
                button.Classes.Contains("EscapeBackButton") &&
                button.Command is { } command && command.CanExecute(button.CommandParameter))
            {
                e.Handled = true;
                command.Execute(button.CommandParameter);
                return;
            }
        }
    }

    private bool IsTextInputFocused()
    {
        return FocusManager?.GetFocusedElement() is TextBox;
    }

    private void ApplyLinuxSystemWindowDecorationsFallback()
    {
#if KUGOU_LINUX
        ApplyLinuxWindowDecorations(SettingsManager.Settings.LinuxUseFullWindowDecorations);
#endif
    }

    public void ApplyLinuxWindowDecorations(bool useFullDecorations)
    {
#if KUGOU_LINUX
        ConfigureLinuxDecorations(useFullDecorations);
#endif
    }

    /// <summary>
    ///     按设置（或窗口所在屏幕）应用主界面缩放。
    /// </summary>
    public void ApplyUiScale()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var scale = UiScale.Resolve(SettingsManager.Settings.UiScale, screen);
        if (Math.Abs(scale - _appliedUiScale) < 0.001)
            return;

        _appliedUiScale = scale;
        var isScaled = Math.Abs(scale - 1) >= 0.001;
        UiScaleHost.LayoutTransform = isScaled ? new ScaleTransform(scale, scale) : null;
        UiScale.Current = scale;
        UpdateMinimumSize(screen, scale);
    }

    private void UpdateMinimumSize(Screen? screen, double scale)
    {
        // 放大后的最小尺寸不能超过屏幕工作区，否则小屏上窗口会放不下。
        var maxWidth = double.PositiveInfinity;
        var maxHeight = double.PositiveInfinity;
        if (screen is { Scaling: > 0 })
        {
            maxWidth = screen.WorkingArea.Width / screen.Scaling;
            maxHeight = screen.WorkingArea.Height / screen.Scaling;
        }

        MinWidth = Math.Max(_baseMinWidth, Math.Min(_baseMinWidth * scale, maxWidth));
        MinHeight = Math.Max(_baseMinHeight, Math.Min(_baseMinHeight * scale, maxHeight));
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
#if KUGOU_MACOS
        if (!CanClose)
        {
            e.Cancel = true;
            SaveWindowState();
            Hide();
            return;
        }
#else
        var behavior = SettingsManager.Settings.CloseBehavior;
        if (behavior == CloseBehavior.MinimizeToTray && !CanClose)
        {
            e.Cancel = true;
            SaveWindowState();
            Hide();
            return;
        }
#endif

        if (DataContext is MainWindowViewModel vm) vm.ForceCloseDesktopLyric();

        SaveWindowState();

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            UnsubscribeDialogEvents(vm);

#if KUGOU_WINDOWS
        if (_taskbarPlayer != null)
        {
            _taskbarPlayer.PropertyChanged -= OnTaskbarPlayerPropertyChanged;
            _taskbarPlayer = null;
        }

        _taskbarToolbar?.Dispose();
        _taskbarToolbar = null;
#endif

        _newPlaylistMenu?.Close();
        _newPlaylistMenu = null;

        base.OnClosed(e);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ApplyUiScale();
#if KUGOU_WINDOWS
        InitializeTaskbarThumbnailToolbar();
#endif
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == DataContextProperty)
        {
            if (change.OldValue is MainWindowViewModel oldViewModel)
                UnsubscribeDialogEvents(oldViewModel);
            _isDialogOpen = false;
            SearchPalette.CloseOnEscape = true;
            SearchPalette.EnableGlobalShortcut = true;
            if (change.NewValue is MainWindowViewModel newViewModel)
            {
                newViewModel.ToastManager.AttachHost(ToastHost);
                newViewModel.DialogManager.AttachHost(DialogHost);
                newViewModel.DialogManager.OnDialogShown += OnDialogShown;
                newViewModel.DialogManager.OnDialogDismissed += OnDialogDismissed;
                newViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
                newViewModel.Search.PropertyChanged += OnSearchViewModelPropertyChanged;
                PopulateNavigationItems(newViewModel);
                SyncSelectedNavItem(newViewModel.SelectedMenuPage);
            }
        }

        if (change.Property == BoundsProperty || change.Property == WindowStateProperty)
            CaptureNormalBounds();
    }

    private VelaContextMenu? _newPlaylistMenu;

    private void OnSidebarToggleClick(object? sender, RoutedEventArgs e)
    {
        AppNav.IsPaneOpen = !AppNav.IsPaneOpen;
    }

    private void OnNewPlaylistMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control button || DataContext is not MainWindowViewModel vm)
            return;

        _newPlaylistMenu?.Close();
        var menu = new VelaContextMenu
        {
            Placement = PlacementMode.TopEdgeAlignedLeft,
            VerticalOffset = -6,
            MenuMinWidth = 212
        };
        _newPlaylistMenu = menu;

        menu.Items.Add(new VelaMenuItem
        {
            Header = "新建歌单...",
            Icon = KugouIcons.PlaylistAdd,
            Command = vm.PlaylistsViewModel.ShowCreatePlaylistDialogCommand
        });
        menu.Items.Add(new VelaMenuItem
        {
            Header = "导入其他平台歌单链接...",
            Icon = KugouIcons.Link,
            Command = vm.PlaylistsViewModel.ImportExternalPlaylistCommand
        });

        menu.ShowAt(button, showAtPointer: false);
    }

    private void PopulateNavigationItems(MainWindowViewModel vm)
    {
        // Remove any previously inserted nav headers/items while keeping PlaylistsSectionPanel
        for (var i = AppNav.Items.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(AppNav.Items[i], PlaylistsSectionPanel))
                AppNav.Items.RemoveAt(i);
        }

        _pageNavItems.Clear();

        var insertIndex = 0;
        AppNav.Items.Insert(insertIndex++, new VelaNavSectionHeader { Header = "发现与音乐" });

        foreach (var page in vm.Pages)
        {
            var navItem = new VelaNavItem
            {
                Header = page.DisplayName,
                Icon = KugouIcons.ResolveNavIcon(page.Icon),
                Tag = page,
            };

            navItem.Click += (_, _) =>
            {
                if (_syncingNavSelection || DataContext is not MainWindowViewModel currentVm)
                    return;

                if (ReferenceEquals(currentVm.SelectedMenuPage, page) &&
                    ReferenceEquals(currentVm.ActivePage, page))
                {
                    if (currentVm.ReclickMenuPageCommand.CanExecute(page))
                        currentVm.ReclickMenuPageCommand.Execute(page);
                    return;
                }

                currentVm.SelectedMenuPage = page;
            };

            _pageNavItems[page] = navItem;
            AppNav.Items.Insert(insertIndex++, navItem);
        }
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.SelectedMenuPage) &&
            sender is MainWindowViewModel vm)
        {
            SyncSelectedNavItem(vm.SelectedMenuPage);
        }
    }

    private void OnSearchViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SearchViewModel.CurrentSearchType) && SearchPalette.IsPaletteOpen)
            SearchPalette.FocusSearchBox();
    }

    private void SyncSelectedNavItem(PageViewModelBase? selectedPage)
    {
        _syncingNavSelection = true;
        try
        {
            if (selectedPage is not null && _pageNavItems.TryGetValue(selectedPage, out var navItem))
                AppNav.SelectedItem = navItem;
            else
                AppNav.SelectedItem = null;
        }
        finally
        {
            _syncingNavSelection = false;
        }
    }

    private void OnDialogShown(object? sender, KugouDialogManagerEventArgs e)
    {
        _isDialogOpen = true;
        SearchPalette.CloseOnEscape = false;
        SearchPalette.EnableGlobalShortcut = false;
    }

    private void OnDialogDismissed(object? sender, KugouDialogManagerEventArgs e)
    {
        _isDialogOpen = false;
        SearchPalette.CloseOnEscape = true;
        SearchPalette.EnableGlobalShortcut = true;
    }

    private void UnsubscribeDialogEvents(MainWindowViewModel vm)
    {
        vm.PropertyChanged -= OnMainViewModelPropertyChanged;
        vm.Search.PropertyChanged -= OnSearchViewModelPropertyChanged;
        vm.ToastManager.DetachHost(ToastHost);
        vm.DialogManager.DetachHost(DialogHost);
        vm.DialogManager.OnDialogShown -= OnDialogShown;
        vm.DialogManager.OnDialogDismissed -= OnDialogDismissed;
    }

    private void SaveWindowState()
    {
        var settings = SettingsManager.Settings.MainWindowState;
        var state = WindowState;

        settings.State = state == WindowState.Maximized
            ? SavedMainWindowState.Maximized
            : SavedMainWindowState.Normal;

        if (state == WindowState.Normal)
        {
            StoreBounds(settings, Position, ClientSize);
        }
        else
        {
            StoreBounds(
                settings,
                _lastNormalPosition ?? Position,
                _lastNormalSize ?? ClientSize);
        }

        SettingsManager.Save();
    }

    private void RestoreWindowState()
    {
        var settings = SettingsManager.Settings.MainWindowState;
        if (!settings.HasValue || !IsValidSavedSize(settings))
            return;

        Width = Math.Max(settings.Width, MinWidth);
        Height = Math.Max(settings.Height, MinHeight);
        _lastNormalSize = new Size(Width, Height);

        var position = new PixelPoint(settings.X, settings.Y);
        if (IsVisibleOnAnyScreen(position))
        {
            Position = position;
            _lastNormalPosition = position;
        }

        if (settings.State == SavedMainWindowState.Maximized)
            WindowState = WindowState.Maximized;
    }

    private static bool IsValidSavedSize(MainWindowStateSettings settings)
    {
        return double.IsFinite(settings.Width)
               && double.IsFinite(settings.Height)
               && settings is { Width: > 0, Height: > 0 };
    }

    private bool IsVisibleOnAnyScreen(PixelPoint position)
    {
        return Screens.All.AsValueEnumerable().Any(screen =>
            screen.Bounds.Contains(position) || screen.WorkingArea.Contains(position));
    }

    private void CaptureNormalBounds()
    {
        var position = Position;
        var size = ClientSize;
        if (WindowState != WindowState.Normal
            || position is { X: 0, Y: 0 }
            || !IsValidSize(size.Width, size.Height))
            return;

        _lastNormalPosition = position;
        _lastNormalSize = size;
    }

    private void StoreBounds(MainWindowStateSettings settings, PixelPoint position, Size size)
    {
        // Ignore transient origin coordinates and invalid layout sizes, preserving the saved bounds.
        if (position is { X: 0, Y: 0 } || !IsValidSize(size.Width, size.Height))
            return;

        settings.Width = Math.Max(size.Width, MinWidth);
        settings.Height = Math.Max(size.Height, MinHeight);
        settings.X = position.X;
        settings.Y = position.Y;
        settings.HasValue = true;
    }

    private static bool IsValidSize(double width, double height)
    {
        return double.IsFinite(width)
               && double.IsFinite(height)
               && width > 0
               && height > 0;
    }

#if KUGOU_WINDOWS
    private void InitializeTaskbarThumbnailToolbar()
    {
        if (!OperatingSystem.IsWindows())
            return;

        if (_taskbarButtonsInitialized)
            return;

        var platformHandle = TryGetPlatformHandle();
        if (platformHandle is null)
            return;

        if (platformHandle.HandleDescriptor != "HWND")
            return;

        var hwnd = platformHandle.Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var baseDir = AppContext.BaseDirectory;
        var previousIconPath = Path.Combine(baseDir, "Assets", "prev.ico");
        var playIconPath = Path.Combine(baseDir, "Assets", "play.ico");
        var pauseIconPath = Path.Combine(baseDir, "Assets", "pause.ico");
        var nextIconPath = Path.Combine(baseDir, "Assets", "next.ico");
        var heartGreyIconPath = Path.Combine(baseDir, "Assets", "heart_grey.ico");
        var heartRedIconPath = Path.Combine(baseDir, "Assets", "heart_red.ico");

        _taskbarToolbar = new WindowsTaskbarThumbnailToolbar(
            this,
            hwnd,
            previousIconPath,
            playIconPath,
            pauseIconPath,
            nextIconPath,
            heartGreyIconPath,
            heartRedIconPath,
            HandleTaskbarThumbnailButtonClick);

        if (!_taskbarToolbar.Initialize()) return;
        if (DataContext is MainWindowViewModel { Player: { } player })
        {
            _taskbarPlayer = player;
            _taskbarPlayer.PropertyChanged += OnTaskbarPlayerPropertyChanged;
            _taskbarToolbar.UpdatePlayPause(player.IsPlayingAudio);
            _taskbarToolbar.UpdateLike(player.IsLiked, player.CurrentPlayingSong != null);
        }

        _taskbarButtonsInitialized = true;
    }

    private void OnTaskbarPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_taskbarToolbar == null || _taskbarPlayer == null)
            return;

        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.IsPlayingAudio):
                _taskbarToolbar.UpdatePlayPause(_taskbarPlayer.IsPlayingAudio);
                return;
            case nameof(PlayerViewModel.IsLiked) or nameof(PlayerViewModel.CurrentPlayingSong):
                _taskbarToolbar.UpdateLike(_taskbarPlayer.IsLiked, _taskbarPlayer.CurrentPlayingSong != null);
                break;
        }
    }

    private void HandleTaskbarThumbnailButtonClick(uint buttonId)
    {
        var playbackCommands = _taskbarPlayer as IPlaybackCommands;
        switch (buttonId)
        {
            case WindowsTaskbarThumbnailToolbar.PreviousButtonId:
                if (playbackCommands != null)
                    _ = playbackCommands.PlayPreviousAsync();
                break;

            case WindowsTaskbarThumbnailToolbar.PlayPauseButtonId:
                playbackCommands?.TogglePlayPause();
                break;

            case WindowsTaskbarThumbnailToolbar.NextButtonId:
                if (playbackCommands != null)
                    _ = playbackCommands.PlayNextAsync();
                break;
            case WindowsTaskbarThumbnailToolbar.LikeButtonId:
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow.DataContext: MainWindowViewModel { Player: { } player } })
                    player.ToggleLikeCommand.Execute(null);
                break;
        }
    }

#endif
}
