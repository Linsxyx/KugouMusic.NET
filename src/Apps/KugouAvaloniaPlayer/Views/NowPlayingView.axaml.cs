using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaSilkEffects;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views.NowPlayingThemes;
using Serilog;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Views;

[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Avalonia UserControl disposes _snapLayoutAttachment during DetachHostWindow/OnDetachedFromVisualTree.")]
public partial class NowPlayingView : UserControl
{
    private static readonly TimeSpan ThemeUnloadDelay = TimeSpan.FromMilliseconds(480);

    private NowPlayingViewModel? _nowPlayingViewModel;
    private CancellationTokenSource? _themeUnloadCancellation;
    private CancellationTokenSource? _backgroundBlurCancellation;
    private Bitmap? _cachedBlurredBackground;
    private BgraPixelSnapshot? _backgroundSourceSnapshot;
    private Control? _cachedMainGrid;
    private TranslateTransform? _sharedBackgroundTransform;
    private NowPlayingThemePreset? _loadedThemePreset;
    private Size _lastSharedBackgroundSize;
    private Point _lastSharedBackgroundOffset;
    private Window? _hostWindow;
    private WindowsSnapLayoutScope? _snapLayoutAttachment;
    private string? _lastLoggedFoliaError;
    private bool _isAttached;

    private const double Epsilon = 1e-6; 

    public NowPlayingView()
    {
        InitializeComponent();
        Root.IsVisible = false;
        InitializePerformanceDiagnostics();
        DataContextChanged += OnDataContextChanged;
        BackgroundSourceImage.PropertyChanged += OnBackgroundSourceImagePropertyChanged;
        FoliaBackground.PropertyChanged += OnFoliaBackgroundPropertyChanged;
        FoliaBackground.InitializationFailed += OnFoliaBackgroundInitializationFailed;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        _cachedMainGrid = FindMainGridAncestor();
        AttachHostWindow();
        ThemeSettingsStore.OptionChanged += OnThemeOptionChanged;
        HookViewModel();
        SynchronizeThemeContent(immediate: true);
        UpdateKomaChromeContrast();
        UpdateVisualizerConsumerState();
        LayoutUpdated += OnLayoutUpdated;
        UpdateSharedBackgroundFrame();
        _performanceTimer?.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        _performanceTimer?.Stop();
        ThemeSettingsStore.OptionChanged -= OnThemeOptionChanged;
        DetachHostWindow();
        CancelPendingThemeUnload();
        CancelPendingBackgroundBlur();
        ClearCachedBackground();
        SetVisualizerInactiveFor(_nowPlayingViewModel);
        UnhookViewModel();
        ClearThemeContent();
        LayoutUpdated -= OnLayoutUpdated;
        _cachedMainGrid = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (!IsVisible || !Root.IsVisible)
            return;

        UpdateSharedBackgroundFrame();
    }

    private Control? FindMainGridAncestor()
    {
        foreach (var ancestor in this.GetVisualAncestors())
        {
            if (ancestor is Control control && control.Name == "MainGrid")
                return control;
        }

        return null;
    }

    private void UpdateSharedBackgroundFrame()
    {
        if (_nowPlayingViewModel?.IsSharedCoverBackdropActive != true)
            return;

        var target = _cachedMainGrid;
        if (target == null || !target.IsAttachedToVisualTree())
            target = _cachedMainGrid = FindMainGridAncestor();

        if (target == null || target.Bounds.Width <= 0 || target.Bounds.Height <= 0)
            return;

        // Measure MainGrid in this view's coordinates: the main window applies a UI scale
        // to MainGrid and the inverse scale to this view.
        var topLeft = target.TranslatePoint(new Point(0, 0), this);
        var bottomRight = target.TranslatePoint(new Point(target.Bounds.Width, target.Bounds.Height), this);
        if (topLeft is null || bottomRight is null)
            return;

        var offset = new Point(-topLeft.Value.X, -topLeft.Value.Y);
        var size = new Size(bottomRight.Value.X - topLeft.Value.X, bottomRight.Value.Y - topLeft.Value.Y);
        if (_lastSharedBackgroundSize == size && _lastSharedBackgroundOffset == offset)
            return;

       
        var widthChanged = Math.Abs(_lastSharedBackgroundSize.Width - size.Width) > Epsilon;
        _lastSharedBackgroundSize = size;
        _lastSharedBackgroundOffset = offset;
        SharedBackgroundFrame.Width = size.Width;
        SharedBackgroundFrame.Height = size.Height;
        if (_sharedBackgroundTransform == null)
        {
            _sharedBackgroundTransform = new TranslateTransform(-offset.X, -offset.Y);
            SharedBackgroundFrame.RenderTransform = _sharedBackgroundTransform;
        }
        else
        {
            _sharedBackgroundTransform.X = -offset.X;
            _sharedBackgroundTransform.Y = -offset.Y;
        }

        if (widthChanged)
            QueueBackgroundBlur();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        CancelPendingThemeUnload();
        SetVisualizerInactiveFor(_nowPlayingViewModel);
        UnhookViewModel();
        ClearThemeContent();
        HookViewModel();
        SynchronizeThemeContent();
        UpdateKomaChromeContrast();
        UpdateVisualizerConsumerState();
    }

    private void HookViewModel()
    {
        var viewModel = DataContext as NowPlayingViewModel;
        if (ReferenceEquals(_nowPlayingViewModel, viewModel))
            return;

        _nowPlayingViewModel = viewModel;
        if (_nowPlayingViewModel != null)
            _nowPlayingViewModel.PropertyChanged += OnNowPlayingPropertyChanged;
    }

    private void UnhookViewModel()
    {
        if (_nowPlayingViewModel != null)
            _nowPlayingViewModel.PropertyChanged -= OnNowPlayingPropertyChanged;
        _nowPlayingViewModel = null;
        _snapLayoutAttachment?.SetEnabled(false);
    }

    private void OnNowPlayingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NowPlayingViewModel.BackgroundBlurRadius))
        {
            QueueBackgroundBlur();
            return;
        }

        if (e.PropertyName == nameof(NowPlayingViewModel.IsOpen))
        {
            if (_nowPlayingViewModel?.IsOpen != true)
            {
                CancelPendingBackgroundBlur();
                ClearCachedBackground();
            }

            SynchronizeThemeContent();
            UpdateKomaChromeContrast();
            UpdateVisualizerConsumerState();
            return;
        }

        if (e.PropertyName == nameof(NowPlayingViewModel.IsImmersiveModeEnabled))
        {
            if (_nowPlayingViewModel is { IsOpen: true, IsImmersiveModeEnabled: true })
                RequestSurfaceFocus();
            return;
        }

        if (e.PropertyName == nameof(NowPlayingViewModel.SelectedThemePreset))
        {
            if (_nowPlayingViewModel?.IsOpen == true)
                LoadThemeContent();
            UpdateKomaChromeContrast();
            return;
        }

        if (e.PropertyName == nameof(NowPlayingViewModel.IsSharedCoverBackdropActive))
        {
            if (_nowPlayingViewModel?.IsSharedCoverBackdropActive != true)
            {
                CancelPendingBackgroundBlur();
                ClearCachedBackground();
            }
            else
            {
                UpdateSharedBackgroundFrame();
                if (_cachedBlurredBackground is null && BackgroundSourceImage.Source is Bitmap bitmap)
                {
                    try
                    {
                        _backgroundSourceSnapshot = StaticImageBlurProcessor.CapturePixels(
                            bitmap,
                            maxWidth: StaticImageBlurProcessor.MaxOutputWidth);
                        QueueBackgroundBlur(debounce: false);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    private void AttachHostWindow()
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (ReferenceEquals(_hostWindow, window))
        {
            SyncHostWindowChromeState();
            return;
        }

        DetachHostWindow();
        _hostWindow = window;
        if (_hostWindow is null)
            return;

        _hostWindow.PropertyChanged += OnHostWindowPropertyChanged;
        if (OperatingSystem.IsWindows())
        {
            _snapLayoutAttachment = new WindowsSnapLayoutScope(
                _hostWindow,
                NowPlayingMaximizeButton,
                VelaWindow.AttachWindowsSnapLayout,
                isEnabled: _nowPlayingViewModel?.IsOpen == true);
        }
        SyncHostWindowChromeState();
    }

    private void DetachHostWindow()
    {
        _snapLayoutAttachment?.Dispose();
        _snapLayoutAttachment = null;

        if (_hostWindow is not null)
        {
            _hostWindow.PropertyChanged -= OnHostWindowPropertyChanged;
            _hostWindow = null;
        }
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == IsVisibleProperty)
        {
            SyncHostWindowChromeState();
            UpdateVisualizerConsumerState();
        }
    }

    private void SyncHostWindowChromeState()
    {
        var state = _hostWindow?.WindowState ?? WindowState.Normal;
        var isFullScreen = state == WindowState.FullScreen;
        var isMaximized = state == WindowState.Maximized;

        NowPlayingMaximizeButton.IsVisible = !isFullScreen;
        NowPlayingMaximizeIcon.Data = isMaximized
            ? KugouIcons.WindowRestore
            : KugouIcons.WindowMaximize;
        ToolTip.SetTip(NowPlayingMaximizeButton, isMaximized ? "还原" : "最大化");
        AutomationProperties.SetName(NowPlayingMaximizeButton, isMaximized ? "还原窗口" : "最大化窗口");

        NowPlayingFullScreenIcon.Data = isFullScreen
            ? KugouIcons.WindowFullScreenOff
            : KugouIcons.WindowFullScreen;
        ToolTip.SetTip(NowPlayingFullScreenButton, isFullScreen ? "退出全屏" : "全屏");
        AutomationProperties.SetName(NowPlayingFullScreenButton, isFullScreen ? "退出全屏" : "切换全屏");
    }

    private void UpdateVisualizerConsumerState()
    {
        var vm = _nowPlayingViewModel;
        if (vm is null)
            return;

        var windowActive = _hostWindow is null ||
                           (_hostWindow.IsVisible && _hostWindow.WindowState != WindowState.Minimized);
        var isActive = _isAttached && vm.IsOpen && windowActive;
        vm.Player.SetVisualizerConsumerActive(isActive);
    }

    private static void SetVisualizerInactiveFor(NowPlayingViewModel? viewModel)
    {
        viewModel?.Player.SetVisualizerConsumerActive(false);
    }

    private void OnThemeOptionChanged(string themeId, string key)
    {
        if (!string.Equals(themeId, KomaPlayback.KomaThemeId, StringComparison.Ordinal) ||
            !string.Equals(key, KomaPlayback.KomaColorModeKey, StringComparison.Ordinal))
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
            UpdateKomaChromeContrast();
        else
            Dispatcher.UIThread.Post(UpdateKomaChromeContrast);
    }

    private void UpdateKomaChromeContrast()
    {
        var isKomaPaperWhite = _nowPlayingViewModel is { IsOpen: true, SelectedThemePreset: NowPlayingThemePreset.Koma } &&
                               ThemeSettingsStore.GetInt(KomaPlayback.KomaThemeId, KomaPlayback.KomaColorModeKey, 0, 0, 1) == 0;
        NowPlayingForeground.Classes.Set("paper-light", isKomaPaperWhite);
        ThemePicker.Classes.Set("paper-light", isKomaPaperWhite);
    }

    private void OnFoliaBackgroundPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != SilkEffectControl.LastErrorProperty)
            return;

        LogFoliaError(e.NewValue as string);
    }

    private void OnFoliaBackgroundInitializationFailed(object? sender, EffectInitializationFailedEventArgs e)
    {
        LogFoliaError(e.Message);
    }

    private void LogFoliaError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error) ||
            string.Equals(_lastLoggedFoliaError, error, StringComparison.Ordinal))
        {
            return;
        }

        _lastLoggedFoliaError = error;
        Log.Warning("NowPlaying Folia/Latent 背景渲染异常: {Error}", error);
    }

    private void OnBackgroundSourceImagePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Image.SourceProperty)
            return;

        CancelPendingBackgroundBlur();
        _backgroundSourceSnapshot = null;

        if (_nowPlayingViewModel?.IsSharedCoverBackdropActive != true)
        {
            ClearCachedBackground();
            return;
        }

        if (e.NewValue is not Bitmap bitmap)
        {
            // Image loaders clear Source before applying a replacement. Keep the last
            // completed background visible during that gap instead of exposing black.
            if (_nowPlayingViewModel?.IsOpen != true)
                ClearCachedBackground();

            return;
        }

        try
        {
            _backgroundSourceSnapshot = StaticImageBlurProcessor.CapturePixels(
                bitmap,
                maxWidth: StaticImageBlurProcessor.MaxOutputWidth);
            QueueBackgroundBlur(debounce: false);
        }
        catch
        {
            // A failed replacement must not discard the last usable background.
            if (_nowPlayingViewModel?.IsOpen != true)
                ClearCachedBackground();
        }
    }

    private async void QueueBackgroundBlur(bool debounce = true)
    {
        var source = _backgroundSourceSnapshot;
        var viewModel = _nowPlayingViewModel;
        if (source is null || viewModel?.IsSharedCoverBackdropActive != true)
            return;

        CancelPendingBackgroundBlur();
        var cancellation = new CancellationTokenSource();
        _backgroundBlurCancellation = cancellation;

        try
        {
            if (debounce)
                await Task.Delay(TimeSpan.FromMilliseconds(120), cancellation.Token);

            var radius = viewModel.BackgroundBlurRadius;
            var displayWidth = Math.Max(1, SharedBackgroundFrame.Bounds.Width);
            var blurred = await Task.Run(
                () => StaticImageBlurProcessor.CreateBlurredPixels(source, radius, displayWidth),
                cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();

            if (cancellation.IsCancellationRequested ||
                !ReferenceEquals(_backgroundBlurCancellation, cancellation))
                return;

            var bitmap = StaticImageBlurProcessor.CreateWriteableBitmap(blurred);
            var previous = _cachedBlurredBackground;
            _cachedBlurredBackground = bitmap;
            CachedBackgroundImage.Source = bitmap;
            previous?.Dispose();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Keep the previous successfully generated background if a replacement fails.
        }
        finally
        {
            if (ReferenceEquals(_backgroundBlurCancellation, cancellation))
                _backgroundBlurCancellation = null;
            cancellation.Dispose();
        }
    }

    private void CancelPendingBackgroundBlur()
    {
        var cancellation = _backgroundBlurCancellation;
        _backgroundBlurCancellation = null;
        cancellation?.Cancel();
    }

    private void ClearCachedBackground()
    {
        _backgroundSourceSnapshot = null;
        CachedBackgroundImage.Source = null;
        _cachedBlurredBackground?.Dispose();
        _cachedBlurredBackground = null;
    }

    private void SynchronizeThemeContent(bool immediate = false)
    {
        var isOpen = _nowPlayingViewModel?.IsOpen == true;
        _snapLayoutAttachment?.SetEnabled(isOpen);

        if (isOpen)
        {
            CancelPendingThemeUnload();
            Root.IsVisible = true;
            LoadThemeContent();
            UpdateSharedBackgroundFrame();
            RequestSurfaceFocus();
            return;
        }

        if (immediate)
        {
            CancelPendingThemeUnload();
            ClearThemeContent();
            Root.IsVisible = false;
            return;
        }

        ScheduleThemeUnload();
    }

    private void LoadThemeContent()
    {
        var viewModel = _nowPlayingViewModel;
        if (viewModel == null)
        {
            ClearThemeContent();
            return;
        }

        var preset = viewModel.SelectedThemePreset;
        if (_loadedThemePreset == preset && ThemeContentHost.Children.Count > 0)
            return;

        ClearThemeContent();

        var content = NowPlayingThemeCatalog.Get(preset).CreateView();

        content.DataContext = viewModel;
        ThemeContentHost.Children.Add(content);
        _loadedThemePreset = preset;
    }

    private void ScheduleThemeUnload() => _ = ScheduleThemeUnloadAsync();

    private async Task ScheduleThemeUnloadAsync()
    {
        CancelPendingThemeUnload();

        var cancellation = new CancellationTokenSource();
        _themeUnloadCancellation = cancellation;

        try
        {
            await Task.Delay(ThemeUnloadDelay, cancellation.Token);
            if (cancellation.IsCancellationRequested)
                return;

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_themeUnloadCancellation, cancellation) &&
                    _nowPlayingViewModel?.IsOpen != true)
                {
                    ClearThemeContent();
                    Root.IsVisible = false;
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "延迟卸载 NowPlaying 主题视图失败");
        }
        finally
        {
            if (ReferenceEquals(_themeUnloadCancellation, cancellation))
                _themeUnloadCancellation = null;

            cancellation.Dispose();
        }
    }

    private void CancelPendingThemeUnload()
    {
        var cancellation = _themeUnloadCancellation;
        _themeUnloadCancellation = null;
        cancellation?.Cancel();
    }

    private void RequestSurfaceFocus()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_nowPlayingViewModel?.IsOpen == true && IsEffectivelyVisible)
                Focus();
        }, Avalonia.Threading.DispatcherPriority.Input);
    }

    private void ClearThemeContent()
    {
        foreach (var child in ThemeContentHost.Children)
            child.DataContext = null;

        ThemeContentHost.Children.Clear();
        _loadedThemePreset = null;
    }

}
