using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ZLinq;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaLyrics;
using AvaloniaSilkEffects;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Controls;
using Vela.Avalonia.Controls;
using Size = Avalonia.Size;

namespace KugouAvaloniaPlayer.Views;

[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Avalonia Window cleans up _appNavOccludeCts and Windows _taskbarToolbar during OnClosed.")]
public partial class MainWindow : KugouWindow
{
    private static readonly TimeSpan WindowStateSaveDebounceDelay = TimeSpan.FromMilliseconds(450);

    private PixelPoint? _lastNormalPosition;
    private Size? _lastNormalSize;
    private DispatcherTimer? _windowStateSaveTimer;
    private bool _isDialogOpen;
    private bool _hasOpened;
    private bool _isClosed;
    private bool _isBackgroundSuspended;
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
            CaptureNormalBounds(schedulePersist: true);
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

        if (e.Key == Key.I)
        {
            if (!_isDialogOpen &&
                !SearchPalette.IsPaletteOpen &&
                vm.NowPlaying.IsOpen &&
                !IsInteractiveInputFocused(FocusManager?.GetFocusedElement(), e.Key) &&
                vm.NowPlaying.ToggleImmersiveModeCommand.CanExecute(null))
            {
                vm.NowPlaying.ToggleImmersiveModeCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        if (e.Key != Key.Escape)
        {
            if (!_isDialogOpen &&
                !SearchPalette.IsPaletteOpen &&
                !IsInteractiveInputFocused(FocusManager?.GetFocusedElement(), e.Key))
            {
                e.Handled = TryHandlePlaybackShortcut(vm, e.Key);
            }

            return;
        }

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

    private const double ShortcutSeekStepSeconds = 5.0;
    private const float ShortcutVolumeStep = 0.05f;

    private static bool TryHandlePlaybackShortcut(MainWindowViewModel vm, Key key)
    {
        switch (key)
        {
            case Key.Space:
                if (vm.Player.TogglePlayPauseCommand.CanExecute(null))
                {
                    vm.Player.TogglePlayPauseCommand.Execute(null);
                    return true;
                }
                return false;

            case Key.Left:
            case Key.Right:
                if (!vm.Player.HasDisplayPlaybackQueue && vm.Player.CurrentPlayingSong is null)
                    return false;
                if (vm.Player.TotalDurationSeconds <= 0)
                    return false;

                var delta = key == Key.Right ? ShortcutSeekStepSeconds : -ShortcutSeekStepSeconds;
                var target = Math.Clamp(vm.Player.CurrentPositionSeconds + delta, 0, vm.Player.TotalDurationSeconds);
                vm.Player.SeekToLyricLineCommand.Execute(TimeSpan.FromSeconds(target));
                return true;

            case Key.Up:
                vm.Player.MusicVolume = Math.Clamp(vm.Player.MusicVolume + ShortcutVolumeStep, 0f, 1f);
                return true;

            case Key.Down:
                vm.Player.MusicVolume = Math.Clamp(vm.Player.MusicVolume - ShortcutVolumeStep, 0f, 1f);
                return true;

            case Key.M:
                vm.Player.ToggleMute();
                return true;

            default:
                return false;
        }
    }

    internal static bool IsInteractiveInputFocused(IInputElement? focused, Key key)
    {
        if (focused is null)
            return false;

        if (IsDirectInteractiveControl(focused, key))
            return true;

        if (focused is Visual visual)
        {
            for (var current = visual.GetVisualParent(); current is not null && current is not Window; current = current.GetVisualParent())
            {
                if (IsDirectInteractiveControl(current, key))
                    return true;
            }
        }

        return false;
    }

    private static bool IsDirectInteractiveControl(object control, Key key)
    {
        if (control is TextBox
            or VelaScrubInput
            or ComboBox
            or VelaComboBox
            or ComboBoxItem
            or VelaColorPicker
            or Slider
            or VelaElasticSlider
            or RangeBase
            or VelaSegmentedControl
            or VelaSegmentedItem
            or ToggleSwitch
            or CheckBox
            or RadioButton
            or HoldToClearButton
            or MenuBase
            or MenuItem
            or DatePicker
            or TimePicker
            or AutoCompleteBox
            or NumericUpDown)
        {
            return true;
        }

        if (control is Control styledControl && styledControl.Classes.Contains("Keycap"))
            return true;

        if (key == Key.Space && control is Button)
            return true;

        if (key is Key.Left or Key.Right or Key.Up or Key.Down &&
            control is ListBoxItem or ListBox or ScrollBar or TreeViewItem or TabItem)
        {
            return true;
        }

        return false;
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
        var minSize = MainWindowLayoutHelper.ResolveMinimumSize(
            scale,
            _baseMinWidth,
            _baseMinHeight,
            GetWorkingAreaLogicalSize(screen));

        MinWidth = minSize.Width;
        MinHeight = minSize.Height;
    }

    private static Size? GetWorkingAreaLogicalSize(Screen? screen)
    {
        if (screen is not { Scaling: > 0 })
            return null;

        return new Size(
            screen.WorkingArea.Width / screen.Scaling,
            screen.WorkingArea.Height / screen.Scaling);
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
        if (!e.Cancel)
        {
            // Detach visual/logical children while TopLevel is still live so Avalonia/Vela
            // detach hooks release all Application/TopLevel subscriptions cleanly for GC.
            AppNav.Content = null;
            AppNav.ClearInactivePageCache();
            AppNav.Items.Clear();
            _pageNavItems.Clear();
            MainGrid.Children.Clear();
            Content = null;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        CancelAppNavOcclude();
        DisposeWindowStateSaveTimer();
        ApplyBackgroundSuspensionState(shouldSuspend: false, DataContext as MainWindowViewModel);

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

        // Release cached KeepAlive page trees, nav item closures, and logical tree subscriptions on teardown.
        AppNav.Content = null;
        AppNav.ClearInactivePageCache();
        AppNav.Items.Clear();
        _pageNavItems.Clear();
        DataContext = null;
        MainGrid.Children.Clear();
        Content = null;

        base.OnClosed(e);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ApplyUiScale();
        _hasOpened = true;
        CaptureNormalBounds(schedulePersist: false);
        UpdateBackgroundSuspensionState();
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
                newViewModel.NowPlaying.PropertyChanged += OnNowPlayingPropertyChanged;
                if (newViewModel.NowPlaying.IsOpen)
                {
                    AttachNowPlaying(newViewModel.NowPlaying);
                    SyncAppNavOcclusionForNowPlaying(newViewModel.NowPlaying, immediate: true);
                }
                else
                {
                    newViewModel.NowPlaying.PropertyChanging += OnNowPlayingOpening;
                    SyncAppNavOcclusionForNowPlaying(newViewModel.NowPlaying, immediate: true);
                }
                PopulateNavigationItems(newViewModel);
                SyncSelectedNavItem(newViewModel.SelectedMenuPage);
            }
        }

        if (change.Property == BoundsProperty)
        {
            CaptureNormalBounds(schedulePersist: true);
        }
        else if (change.Property == WindowStateProperty)
        {
            CaptureNormalBounds(schedulePersist: true);
            if (_hasOpened && !_isClosed && IsVisible &&
                WindowState is WindowState.Normal or WindowState.Maximized)
            {
                ScheduleWindowStateSave();
            }
        }

        if (change.Property == WindowStateProperty ||
            change.Property == IsVisibleProperty ||
            change.Property == DataContextProperty)
        {
            UpdateBackgroundSuspensionState();
        }
    }

    private void UpdateBackgroundSuspensionState()
    {
        if (_isClosed)
            return;

        var shouldSuspend = !IsVisible || WindowState == WindowState.Minimized;
        ApplyBackgroundSuspensionState(shouldSuspend, DataContext as MainWindowViewModel);
    }

    private void ApplyBackgroundSuspensionState(bool shouldSuspend, MainWindowViewModel? vm)
    {
        var enteredBackground = shouldSuspend && !_isBackgroundSuspended;
        _isBackgroundSuspended = shouldSuspend;

        // Vela 已按窗口暂停动画。全局暂停会让独立的托盘菜单停在透明的入场首帧。
        SilkEffectControl.SetApplicationBackgrounded(shouldSuspend);

        var hasFloatingLyrics = vm?.IsDesktopLyricEnabled == true;
        var hasTaskbarLyrics = vm?.IsTaskbarLyricsEnabled == true;
        LyricRenderingState.SetBackgroundSuspended(shouldSuspend && !hasFloatingLyrics);

        vm?.Player.SetBackgroundExecutionState(
            isInBackground: shouldSuspend,
            isScreenInteractive: true,
            hasActiveFloatingLyrics: hasFloatingLyrics,
            hasBackgroundInterpolatedLyricConsumer: hasTaskbarLyrics);

        if (enteredBackground && ImageLoader.AsyncImageLoader is BoundedDiskCachedWebImageLoader imageLoader)
            imageLoader.TrimMemory(MemoryTrimSeverity.UiHidden);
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
        else if (e.PropertyName is nameof(MainWindowViewModel.IsDesktopLyricEnabled)
                 or nameof(MainWindowViewModel.IsTaskbarLyricsEnabled))
        {
            UpdateBackgroundSuspensionState();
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

    private static readonly TimeSpan AppNavOccludeDelay = TimeSpan.FromMilliseconds(350);

    private NowPlayingView? _nowPlayingView;
    private CancellationTokenSource? _appNavOccludeCts;

    private void OnNowPlayingOpening(object? sender, PropertyChangingEventArgs e)
    {
        // Attach before IsOpen changes so the first open runs the same transitions as later opens.
        if (e.PropertyName == nameof(NowPlayingViewModel.IsOpen) && sender is NowPlayingViewModel vm)
            AttachNowPlaying(vm);
    }

    private void OnNowPlayingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NowPlayingViewModel.IsOpen) && sender is NowPlayingViewModel vm)
            SyncAppNavOcclusionForNowPlaying(vm, immediate: false);
    }

    private void SyncAppNavOcclusionForNowPlaying(NowPlayingViewModel vm, bool immediate)
    {
        CancelAppNavOcclude();

        if (!vm.IsOpen)
        {
            AppNav.IsVisible = true;
            return;
        }

        if (immediate)
        {
            AppNav.IsVisible = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _appNavOccludeCts = cts;
        _ = OccludeAppNavAfterOpenFadeAsync(vm, cts);
    }

    private async Task OccludeAppNavAfterOpenFadeAsync(NowPlayingViewModel vm, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(AppNavOccludeDelay, cts.Token);
            if (cts.IsCancellationRequested || _isClosed)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_isClosed && ReferenceEquals(_appNavOccludeCts, cts) && vm.IsOpen)
                    AppNav.IsVisible = false;
            });
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_appNavOccludeCts, cts))
                _appNavOccludeCts = null;
            cts.Dispose();
        }
    }

    private void CancelAppNavOcclude()
    {
        var cts = _appNavOccludeCts;
        _appNavOccludeCts = null;
        cts?.Cancel();
    }

    private void AttachNowPlaying(NowPlayingViewModel vm)
    {
        vm.PropertyChanging -= OnNowPlayingOpening;
        _nowPlayingView = new NowPlayingView { DataContext = vm, ZIndex = 300 };
        MainGrid.Children.Add(_nowPlayingView);
    }

    private void UnsubscribeDialogEvents(MainWindowViewModel vm)
    {
        CancelAppNavOcclude();
        AppNav.IsVisible = true;
        vm.NowPlaying.PropertyChanging -= OnNowPlayingOpening;
        vm.NowPlaying.PropertyChanged -= OnNowPlayingPropertyChanged;
        if (_nowPlayingView != null)
        {
            MainGrid.Children.Remove(_nowPlayingView);
            _nowPlayingView.DataContext = null;
            _nowPlayingView = null;
        }

        vm.PropertyChanged -= OnMainViewModelPropertyChanged;
        vm.Search.PropertyChanged -= OnSearchViewModelPropertyChanged;
        vm.ToastManager.DetachHost(ToastHost);
        vm.DialogManager.DetachHost(DialogHost);
        vm.DialogManager.OnDialogShown -= OnDialogShown;
        vm.DialogManager.OnDialogDismissed -= OnDialogDismissed;
    }

    private void SaveWindowState()
    {
        StopWindowStateSaveTimer();
        if (!_hasOpened)
            return;

        var settings = SettingsManager.Settings.MainWindowState;
        MainWindowLayoutHelper.TryUpdateSavedState(
            settings,
            WindowState,
            Position,
            ClientSize,
            _lastNormalPosition,
            _lastNormalSize,
            MinWidth,
            MinHeight,
            allowTransientStates: true);

        SettingsManager.Save();
    }

    private void ScheduleWindowStateSave()
    {
        if (!_hasOpened || _isClosed)
            return;

        if (_windowStateSaveTimer is null)
        {
            _windowStateSaveTimer = new DispatcherTimer
            {
                Interval = WindowStateSaveDebounceDelay
            };
            _windowStateSaveTimer.Tick += OnWindowStateSaveTimerTick;
        }

        _windowStateSaveTimer.Stop();
        _windowStateSaveTimer.Start();
    }

    private void StopWindowStateSaveTimer()
    {
        _windowStateSaveTimer?.Stop();
    }

    private void DisposeWindowStateSaveTimer()
    {
        if (_windowStateSaveTimer is null)
            return;

        _windowStateSaveTimer.Stop();
        _windowStateSaveTimer.Tick -= OnWindowStateSaveTimerTick;
        _windowStateSaveTimer = null;
    }

    private void OnWindowStateSaveTimerTick(object? sender, EventArgs e)
    {
        StopWindowStateSaveTimer();
        if (!_hasOpened || _isClosed || !IsVisible)
            return;

        if (WindowState == WindowState.Normal &&
            Screens.All.Count > 0 &&
            !IsVisibleOnAnyScreen(Position))
        {
            return;
        }

        var settings = SettingsManager.Settings.MainWindowState;
        var changed = MainWindowLayoutHelper.TryUpdateSavedState(
            settings,
            WindowState,
            Position,
            ClientSize,
            _lastNormalPosition,
            _lastNormalSize,
            MinWidth,
            MinHeight,
            allowTransientStates: false);

        if (changed)
            SettingsManager.ScheduleSave(TimeSpan.Zero);
    }

    private void RestoreWindowState()
    {
        var settings = SettingsManager.Settings.MainWindowState;
        if (!settings.HasValue || !IsValidSavedSize(settings))
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            var scale = UiScale.Resolve(SettingsManager.Settings.UiScale, screen);
            var defaultSize = MainWindowLayoutHelper.ResolveDefaultSize(
                scale,
                _baseMinWidth,
                _baseMinHeight,
                GetWorkingAreaLogicalSize(screen));

            Width = defaultSize.Width;
            Height = defaultSize.Height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        Width = Math.Max(settings.Width, MinWidth);
        Height = Math.Max(settings.Height, MinHeight);
        _lastNormalSize = new Size(Width, Height);

        var position = new PixelPoint(settings.X, settings.Y);
        if (IsVisibleOnAnyScreen(position))
        {
            Position = position;
            _lastNormalPosition = position;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (settings.State == SavedMainWindowState.Maximized)
            WindowState = WindowState.Maximized;
    }

    private static bool IsValidSavedSize(MainWindowStateSettings settings)
    {
        return MainWindowLayoutHelper.IsValidSize(settings.Width, settings.Height);
    }

    private bool IsVisibleOnAnyScreen(PixelPoint position)
    {
        return Screens.All.AsValueEnumerable().Any(screen =>
            screen.Bounds.Contains(position) || screen.WorkingArea.Contains(position));
    }

    private void CaptureNormalBounds(bool schedulePersist)
    {
        if (!_hasOpened || _isClosed || !IsVisible || WindowState != WindowState.Normal)
            return;

        var position = Position;
        var size = ClientSize;
        if (!MainWindowLayoutHelper.IsValidSize(size.Width, size.Height))
            return;

        if (Screens.All.Count > 0 && !IsVisibleOnAnyScreen(position))
            return;

        var changed = _lastNormalPosition != position
                      || _lastNormalSize is not { } previousSize
                      || Math.Abs(size.Width - previousSize.Width) >= 0.5d
                      || Math.Abs(size.Height - previousSize.Height) >= 0.5d;

        _lastNormalPosition = position;
        _lastNormalSize = size;

        if (schedulePersist && changed)
            ScheduleWindowStateSave();
    }

    internal static bool TryStoreBounds(
        MainWindowStateSettings settings,
        PixelPoint position,
        Size size,
        double minWidth,
        double minHeight)
    {
        return MainWindowLayoutHelper.TryStoreBounds(settings, position, size, minWidth, minHeight);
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

        try
        {
            if (!_taskbarToolbar.Initialize()) return;
        }
        catch (Exception ex) when (WindowsVcRedistHelper.IsNativeDependencyException(ex))
        {
            Serilog.Log.Warning(ex, "初始化 Windows 任务栏缩略图工具栏失败，跳过该功能。");
            WindowsVcRedistHelper.TryPromptOnNativeLoadFailure(
                ex,
                "Windows 任务栏控制条",
                (DataContext as MainWindowViewModel)?.DialogManager);
            _taskbarToolbar.Dispose();
            _taskbarToolbar = null;
            return;
        }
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
