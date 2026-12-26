using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using ZLinq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services.DesktopLyric;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views;

namespace KugouAvaloniaPlayer.Services;

public interface IDesktopLyricWindowService
{
    bool IsOpen { get; }
    event Action<bool>? IsOpenChanged;
    void Toggle();
    void Close();
    void Unlock();
    void RefreshBackend();
}

public interface IDesktopMainWindowService : IMainWindowService
{
    Window? MainWindow { get; }
    void ApplyLinuxWindowDecorations(bool useFullDecorations);
    void ApplyUiScale();
}

internal static class MainWindowPresentationHelper
{
    public static void ShowAndActivate(Window? window)
    {
        if (window == null)
            return;

        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;

        if (!window.IsVisible)
            window.Show();

        window.Activate();
    }
}

public sealed class LoginDialogService(
    IKugouDialogManager dialogManager,
    IUiDispatcherService uiDispatcher,
    LoginClient loginClient,
    KgSessionManager sessionManager,
    IMessenger messenger) : ILoginDialogService
{
    public void ShowSessionExpiredDialog()
    {
        uiDispatcher.RunOrPost(() =>
        {
            var token = sessionManager.Session.Token;
            if (string.IsNullOrEmpty(token))
                return;

            // This warning must appear even if another dialog is already open.
            dialogManager.DismissDialog();
            dialogManager.CreateDialog()
                .OfType(NotificationType.Warning)
                .WithTitle("登录失效")
                .WithContent("登录已失效，请退出登录后重新登录。")
                .WithActionButton("退出登录", _ =>
                {
                    if (sessionManager.Session.Token != token)
                        return;

                    loginClient.LogOutAsync();
                    messenger.Send(new AuthStateChangedEvent(false));
                }, true, "Accent")
                .WithActionButton("取消", _ => { }, true, "Basic", "EscapeDialogCancelButton")
                .TryShow();
        });
    }

    public void ShowLoginDialog(LoginViewModel loginViewModel)
    {
        var showAction = () =>
        {
            var loginView = new LoginView
            {
                DataContext = loginViewModel
            };

            dialogManager.CreateDialog()
                .WithContent(loginView)
                .WithActionButton("关闭", _ => { }, true, "Basic", "EscapeDialogCancelButton")
                .TryShow();
        };

        uiDispatcher.RunOrPost(showAction);
    }
}

public sealed class DesktopLyricWindowService(
    IDesktopLyricViewModelFactory desktopLyricViewModelFactory,
    IDesktopLyricMousePassthroughService desktopLyricMousePassthroughService,
    IDesktopLyricWindowChromeService desktopLyricWindowChromeService,
    IUiDispatcherService uiDispatcher)
    : IDesktopLyricWindowService
{
    private const int CollapsedIconSize = 40;
    private const int CollapsedIconTopMargin = 12;

    private DesktopLyricWindow? _lyricWindow;
    private DesktopLyricLockOverlayWindow? _lockOverlayWindow;
    private bool _isSynchronizingWindowPositions;
    private DesktopLyricLayoutMode _activeLayoutMode;
#if KUGOU_LINUX
    private WaylandDesktopLyricSession? _waylandSession;
    private CancellationTokenSource? _waylandStartup;
#endif

    public bool IsOpen => _lyricWindow != null
#if KUGOU_LINUX
        || _waylandSession != null
#endif
        ;
    public event Action<bool>? IsOpenChanged;

    public void Toggle()
    {
        uiDispatcher.RunOrPost(ToggleCore);
    }

    public void Close()
    {
        uiDispatcher.RunOrPost(CloseCore);
    }

    public void Unlock()
    {
        uiDispatcher.RunOrPost(() =>
        {
#if KUGOU_LINUX
            _waylandSession?.Unlock();
#endif
            if (_lyricWindow?.DataContext is DesktopLyricViewModel lyricViewModel)
                lyricViewModel.Unlock();

            if (SettingsManager.Settings.DesktopLyricLocked)
            {
                SettingsManager.Settings.DesktopLyricLocked = false;
                SettingsManager.Save();
            }
        });
    }

    private void ToggleCore()
    {
#if KUGOU_LINUX
        if (_waylandStartup != null)
        {
            CloseCore();
            return;
        }
#endif
        if (!IsOpen)
            ShowCore();
        else
            CloseCore();
    }

    public void RefreshBackend()
    {
#if KUGOU_LINUX
        uiDispatcher.RunOrPost(() =>
        {
            if (!IsOpen && _waylandStartup == null) return;
            CloseCore();
            ShowCore();
        });
#endif
    }

    private void ShowCore()
    {
#if KUGOU_LINUX
        if (WaylandDesktopLyricSession.CanTryStart)
        {
            _ = ShowWaylandOrAvaloniaAsync();
            return;
        }
#endif
        ShowAvaloniaCore();
    }

#if KUGOU_LINUX
    private async Task ShowWaylandOrAvaloniaAsync()
    {
        using var startup = new CancellationTokenSource();
        _waylandStartup = startup;
        var viewModel = desktopLyricViewModelFactory.Create(canMousePassthrough: true);
        try
        {
            var session = await WaylandDesktopLyricSession.TryStartAsync(viewModel, uiDispatcher, startup.Token);
            if (startup.IsCancellationRequested)
            {
                session?.Dispose();
                if (session == null) viewModel.Dispose();
                return;
            }
            if (session == null)
            {
                viewModel.Dispose();
                ShowAvaloniaCore();
                return;
            }
            _waylandSession = session;
            session.Closed += () =>
            {
                if (!ReferenceEquals(_waylandSession, session)) return;
                _waylandSession = null;
                IsOpenChanged?.Invoke(false);
            };
            session.StartListening();
            IsOpenChanged?.Invoke(true);
        }
        finally
        {
            if (ReferenceEquals(_waylandStartup, startup)) _waylandStartup = null;
        }
    }
#endif

    private void ShowAvaloniaCore()
    {
        var lyricViewModel = desktopLyricViewModelFactory.Create();
        var lyricWindow = new DesktopLyricWindow
        {
            DataContext = lyricViewModel
        };
        _activeLayoutMode = lyricViewModel.LayoutMode;
        var initialScreen = GetTargetScreenForSavedPosition(lyricWindow, _activeLayoutMode);
        ApplyWindowSize(lyricWindow, lyricViewModel, initialScreen);
        if (RestoreLyricWindowPosition(lyricWindow, _activeLayoutMode) &&
            _activeLayoutMode == DesktopLyricLayoutMode.Horizontal)
        {
            ClampWindowToWorkingArea(lyricWindow);
        }

        PropertyChangedEventHandler onLyricViewModelPropertyChanged = (_, e) =>
        {
            if (e.PropertyName is nameof(DesktopLyricViewModel.IsLocked)
                or nameof(DesktopLyricViewModel.IsControlBarExpanded)
                or nameof(DesktopLyricViewModel.IsCollapsedLockIconHovered))
            {
                UpdateHitTestState(lyricWindow, lyricViewModel);
            }
            else if (e.PropertyName == nameof(DesktopLyricViewModel.AreControlsBelow))
            {
                // Keep the lyric row anchored while moving the reserved control row across it.
                _isSynchronizingWindowPositions = true;
                try
                {
                    var offset = (int)Math.Round(lyricViewModel.ControlBarHeight * lyricWindow.RenderScaling);
                    lyricWindow.Position = new PixelPoint(lyricWindow.Position.X,
                        lyricWindow.Position.Y + (lyricViewModel.AreControlsBelow ? offset : -offset));
                    ClampWindowToWorkingArea(lyricWindow);
                }
                finally
                {
                    _isSynchronizingWindowPositions = false;
                }
                CaptureLyricWindowPosition(lyricWindow, _activeLayoutMode);
                UpdateHitTestState(lyricWindow, lyricViewModel);
                SyncOverlayPositionFromLyricWindow();
            }
            else if (e.PropertyName == nameof(DesktopLyricViewModel.LayoutMode))
            {
                SwitchWindowLayout(lyricWindow, lyricViewModel);
            }
            else if (e.PropertyName is nameof(DesktopLyricViewModel.WindowHeight)
                     or nameof(DesktopLyricViewModel.VerticalDesiredWidth))
            {
                ApplyWindowSize(lyricWindow, lyricViewModel);
                UpdateHitTestState(lyricWindow, lyricViewModel);
                SyncOverlayPositionFromLyricWindow();
            }
        };

        lyricViewModel.PropertyChanged += onLyricViewModelPropertyChanged;

        lyricWindow.Opened += (_, _) =>
        {
            desktopLyricWindowChromeService.HideFromWindowSwitcher(lyricWindow);
            if (lyricViewModel.LayoutMode == DesktopLyricLayoutMode.Horizontal)
            {
                var previousWidth = lyricWindow.Width;
                ApplyWindowSize(lyricWindow, lyricViewModel);
                if (Math.Abs(lyricWindow.Width - previousWidth) > 1d)
                {
                    _isSynchronizingWindowPositions = true;
                    try
                    {
                        ClampWindowToWorkingArea(lyricWindow);
                    }
                    finally
                    {
                        _isSynchronizingWindowPositions = false;
                    }
                }
            }

            UpdateHitTestState(lyricWindow, lyricViewModel);
            SyncOverlayPositionFromLyricWindow();
        };
        lyricWindow.PositionChanged += (_, _) =>
        {
            if (_isSynchronizingWindowPositions) return;
            CaptureLyricWindowPosition(lyricWindow, _activeLayoutMode);
            SyncOverlayPositionFromLyricWindow();
        };

        lyricWindow.Closing += (_, _) =>
        {
            // Closed fires after Avalonia clears PlatformImpl, when Position returns (0, 0).
            CaptureLyricWindowPosition(lyricWindow, _activeLayoutMode);
        };

        lyricWindow.Closed += (_, _) =>
        {
            SettingsManager.Save();
            desktopLyricMousePassthroughService.Apply(lyricWindow, DesktopLyricHitTestLayout.FullWindow);
            CloseLockOverlayWindow();
            lyricViewModel.PropertyChanged -= onLyricViewModelPropertyChanged;
            lyricViewModel.Dispose();
            if (ReferenceEquals(_lyricWindow, lyricWindow))
                _lyricWindow = null;
            IsOpenChanged?.Invoke(false);
        };

        _lyricWindow = lyricWindow;
        lyricWindow.Show();
        IsOpenChanged?.Invoke(true);
    }

    private void CloseCore()
    {
#if KUGOU_LINUX
        _waylandStartup?.Cancel();
        _waylandStartup = null;
        if (_waylandSession != null)
        {
            _waylandSession.Dispose();
            _waylandSession = null;
            IsOpenChanged?.Invoke(false);
        }
#endif
        if (_lyricWindow == null) return;

        desktopLyricMousePassthroughService.Apply(_lyricWindow, DesktopLyricHitTestLayout.FullWindow);
        CloseLockOverlayWindow();
        _lyricWindow.Close();
    }

    private void UpdateHitTestState(Window lyricWindow, DesktopLyricViewModel lyricViewModel)
    {
        if (!desktopLyricMousePassthroughService.IsSupported)
            return;

        if (!lyricViewModel.IsLocked)
        {
            CloseLockOverlayWindow();
            desktopLyricMousePassthroughService.Apply(lyricWindow, DesktopLyricHitTestLayout.FullWindow);
            return;
        }

        if (desktopLyricMousePassthroughService.SupportsSelectiveHitTesting)
        {
            CloseLockOverlayWindow();
            desktopLyricMousePassthroughService.Apply(
                lyricWindow,
                DesktopLyricHitTestLayout.ForRegions(GetCollapsedIconRegion(lyricWindow)));
            return;
        }

        desktopLyricMousePassthroughService.Apply(lyricWindow, DesktopLyricHitTestLayout.Transparent);
        EnsureLockOverlayWindow(lyricViewModel);
        SyncOverlayPositionFromLyricWindow();
    }

    private void EnsureLockOverlayWindow(DesktopLyricViewModel lyricViewModel)
    {
        if (_lockOverlayWindow != null || _lyricWindow == null)
            return;

        var overlayWindow = new DesktopLyricLockOverlayWindow
        {
            DataContext = lyricViewModel,
            MoveTarget = _lyricWindow,
            Position = GetOverlayPosition(_lyricWindow)
        };

        overlayWindow.Closed += (_, _) =>
        {
            if (ReferenceEquals(_lockOverlayWindow, overlayWindow))
                _lockOverlayWindow = null;
        };
        overlayWindow.Opened += (_, _) => desktopLyricWindowChromeService.HideFromWindowSwitcher(overlayWindow);

        _lockOverlayWindow = overlayWindow;
        overlayWindow.Show();
    }

    private void CloseLockOverlayWindow()
    {
        if (_lockOverlayWindow == null)
            return;

        var overlayWindow = _lockOverlayWindow;
        _lockOverlayWindow = null;
        overlayWindow.Close();
    }

    private void SyncOverlayPositionFromLyricWindow()
    {
        if (_lyricWindow == null || _lockOverlayWindow == null)
            return;

        _isSynchronizingWindowPositions = true;
        try
        {
            _lockOverlayWindow.Position = GetOverlayPosition(_lyricWindow);
        }
        finally
        {
            _isSynchronizingWindowPositions = false;
        }
    }

    private static PixelRect GetCollapsedIconRegion(Window lyricWindow)
    {
        var effectiveWidth = double.IsFinite(lyricWindow.Width) && lyricWindow.Width > 0d
            ? lyricWindow.Width
            : lyricWindow.Bounds.Width;
        var width = (int)Math.Ceiling(effectiveWidth);
        var x = Math.Max((width - CollapsedIconSize) / 2, 0);
        var top = lyricWindow.DataContext is DesktopLyricViewModel { AreControlsBelow: true } vm
            ? Math.Max(0, (int)Math.Round(lyricWindow.Height - vm.ControlBarHeight + CollapsedIconTopMargin))
            : CollapsedIconTopMargin;
        return new PixelRect(x, top, CollapsedIconSize, CollapsedIconSize);
    }

    private static PixelPoint GetOverlayPosition(Window lyricWindow)
    {
        var region = GetCollapsedIconRegion(lyricWindow);
        return new PixelPoint(
            lyricWindow.Position.X + (int)Math.Round(region.X * lyricWindow.RenderScaling),
            lyricWindow.Position.Y + (int)Math.Round(region.Y * lyricWindow.RenderScaling));
    }

    private void SwitchWindowLayout(DesktopLyricWindow lyricWindow, DesktopLyricViewModel lyricViewModel)
    {
        if (_activeLayoutMode == lyricViewModel.LayoutMode)
            return;

        var previousCenter = new PixelPoint(
            lyricWindow.Position.X + (int)Math.Round(lyricWindow.Bounds.Width * lyricWindow.RenderScaling / 2d),
            lyricWindow.Position.Y + (int)Math.Round(lyricWindow.Bounds.Height * lyricWindow.RenderScaling / 2d));
        CaptureLyricWindowPosition(lyricWindow, _activeLayoutMode);
        _activeLayoutMode = lyricViewModel.LayoutMode;

        _isSynchronizingWindowPositions = true;
        try
        {
            var targetScreen = GetTargetScreenForSavedPosition(lyricWindow, _activeLayoutMode);
            ApplyWindowSize(lyricWindow, lyricViewModel, targetScreen);
            if (RestoreLyricWindowPosition(lyricWindow, _activeLayoutMode))
            {
                if (_activeLayoutMode == DesktopLyricLayoutMode.Horizontal)
                    ClampWindowToWorkingArea(lyricWindow);
            }
            else
            {
                lyricWindow.Position = new PixelPoint(
                    previousCenter.X - (int)Math.Round(lyricWindow.Width * lyricWindow.RenderScaling / 2d),
                    previousCenter.Y - (int)Math.Round(lyricWindow.Height * lyricWindow.RenderScaling / 2d));
                ClampWindowToWorkingArea(lyricWindow);
            }
        }
        finally
        {
            _isSynchronizingWindowPositions = false;
        }

        CaptureLyricWindowPosition(lyricWindow, _activeLayoutMode);
        UpdateHitTestState(lyricWindow, lyricViewModel);
        SyncOverlayPositionFromLyricWindow();
    }

    private static void ApplyWindowSize(
        DesktopLyricWindow lyricWindow,
        DesktopLyricViewModel lyricViewModel,
        Screen? preferredScreen = null)
    {
        var screen = preferredScreen ?? GetScreenForWindow(lyricWindow);
        var scaling = screen?.Scaling ?? lyricWindow.RenderScaling;
        if (!double.IsFinite(scaling) || scaling <= 0d)
            scaling = 1d;

        var workWidth = screen == null ? 1280d : screen.WorkingArea.Width / scaling;
        var workHeight = screen == null ? 900d : screen.WorkingArea.Height / scaling;

        if (lyricViewModel.LayoutMode == DesktopLyricLayoutMode.Horizontal)
        {
            lyricWindow.Width = DesktopLyricWindowLayoutHelper.CalculateHorizontalWindowWidth(workWidth);
            lyricWindow.Height = lyricViewModel.WindowHeight;
            return;
        }

        var maximumHeight = Math.Max(360d, workHeight - 48d);
        var targetHeight = Math.Clamp(workHeight * 0.78d, 520d, 800d);
        lyricWindow.Height = Math.Min(targetHeight, maximumHeight);
        lyricViewModel.ConfigureVerticalContentHeight(lyricWindow.Height - 140d);
        lyricWindow.Width = Math.Clamp(
            lyricViewModel.VerticalDesiredWidth,
            DesktopLyricViewModel.VerticalBaseWindowWidth,
            Math.Max(DesktopLyricViewModel.VerticalBaseWindowWidth, workWidth - 48d));
    }

    private static Screen? GetTargetScreenForSavedPosition(Window lyricWindow, DesktopLyricLayoutMode mode)
    {
        var position = GetPositionSettings(mode);
        if (position.HasValue)
        {
            var offset = lyricWindow.DataContext is DesktopLyricViewModel { AreControlsBelow: true }
                ? (int)Math.Round((mode == DesktopLyricLayoutMode.Vertical ? 112 : 64) * lyricWindow.RenderScaling)
                : 0;
            var savedPoint = new PixelPoint(position.X, position.Y + offset);
            foreach (var screen in lyricWindow.Screens.All)
            {
                if (screen.WorkingArea.Contains(savedPoint) || screen.Bounds.Contains(savedPoint))
                    return screen;
            }
        }

        return GetScreenForWindow(lyricWindow);
    }

    private static void CaptureLyricWindowPosition(Window lyricWindow, DesktopLyricLayoutMode mode)
    {
        var position = GetPositionSettings(mode);
        position.HasValue = true;
        position.X = lyricWindow.Position.X;
        // Preserve the legacy coordinate format: the top of a hypothetical controls-above window.
        // This anchors saved positions to the lyric row regardless of the current control placement.
        var offset = lyricWindow.DataContext is DesktopLyricViewModel { AreControlsBelow: true }
            ? (int)Math.Round((mode == DesktopLyricLayoutMode.Vertical ? 112 : 64) * lyricWindow.RenderScaling)
            : 0;
        position.Y = lyricWindow.Position.Y - offset;
    }

    private static bool RestoreLyricWindowPosition(Window lyricWindow, DesktopLyricLayoutMode mode)
    {
        var position = GetPositionSettings(mode);
        if (!position.HasValue)
            return false;

        var offset = lyricWindow.DataContext is DesktopLyricViewModel { AreControlsBelow: true }
            ? (int)Math.Round((mode == DesktopLyricLayoutMode.Vertical ? 112 : 64) * lyricWindow.RenderScaling)
            : 0;
        var savedPosition = new PixelPoint(position.X, position.Y + offset);
        if (IsVisibleOnAnyScreen(lyricWindow, savedPosition))
        {
            lyricWindow.Position = savedPosition;
            return true;
        }

        return false;
    }

    private static DesktopLyricWindowPositionSettings GetPositionSettings(DesktopLyricLayoutMode mode)
    {
        return mode == DesktopLyricLayoutMode.Vertical
            ? SettingsManager.Settings.VerticalDesktopLyricWindowPosition
            : SettingsManager.Settings.DesktopLyricWindowPosition;
    }

    private static void ClampWindowToWorkingArea(Window window)
    {
        var screen = GetScreenForWindow(window);
        if (screen == null)
            return;

        var width = (int)Math.Ceiling(window.Width * screen.Scaling);
        var height = (int)Math.Ceiling(window.Height * screen.Scaling);
        var area = screen.WorkingArea;
        window.Position = new PixelPoint(
            Math.Clamp(window.Position.X, area.X, Math.Max(area.X, area.Right - width)),
            Math.Clamp(window.Position.Y, area.Y, Math.Max(area.Y, area.Bottom - height)));
    }

    private static Screen? GetScreenForWindow(Window window)
    {
        foreach (var screen in window.Screens.All)
        {
            if (screen.WorkingArea.Contains(window.Position) || screen.Bounds.Contains(window.Position))
                return screen;
        }

        return window.Screens.Primary;
    }

    private static bool IsVisibleOnAnyScreen(Window window, PixelPoint position)
    {
        var scaling = window.RenderScaling;
        var width = Math.Max(1, (int)Math.Ceiling(window.Width * scaling));
        var height = Math.Max(1, (int)Math.Ceiling(window.Height * scaling));
        var right = (long)position.X + width;
        var bottom = (long)position.Y + height;

        return window.Screens.All.AsValueEnumerable().Any(screen =>
            position.X < screen.Bounds.Right &&
            right > screen.Bounds.X &&
            position.Y < screen.Bounds.Bottom &&
            bottom > screen.Bounds.Y);
    }
}

public sealed class MainWindowService(IUiDispatcherService uiDispatcher) : IDesktopMainWindowService
{
    public Window? MainWindow =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public void ShowMainWindow()
    {
        uiDispatcher.RunOrPost(() => MainWindowPresentationHelper.ShowAndActivate(MainWindow));
    }

    public void Minimize()
    {
        uiDispatcher.RunOrPost(() =>
        {
            if (MainWindow is { } window)
                window.WindowState = WindowState.Minimized;
        });
    }

    public void ToggleFullScreen()
    {
        uiDispatcher.RunOrPost(() =>
        {
            if (MainWindow is KugouWindow window)
                window.ToggleFullScreen();
        });
    }

    public void ToggleMaximize()
    {
        uiDispatcher.RunOrPost(() =>
        {
            if (MainWindow is KugouWindow window)
                window.ToggleMaximizeOrZoom();
        });
    }

    public void Close()
    {
        uiDispatcher.RunOrPost(() => MainWindow?.Close());
    }

    public void ApplyLinuxWindowDecorations(bool useFullDecorations)
    {
        uiDispatcher.RunOrPost(() =>
        {
            if (MainWindow is MainWindow window)
                window.ApplyLinuxWindowDecorations(useFullDecorations);
        });
    }

    public void ApplyUiScale()
    {
        uiDispatcher.RunOrPost(() =>
        {
            if (MainWindow is MainWindow window)
                window.ApplyUiScale();
        });
    }
}
