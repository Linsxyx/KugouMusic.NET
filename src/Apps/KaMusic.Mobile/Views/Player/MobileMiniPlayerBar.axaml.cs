using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Player;

public partial class MobileMiniPlayerBar : UserControl
{
    private const double MinQueueWidth = 260;
    private const double MinProgressStepDip = 0.5;
    private const double MinimizeHideThreshold = 0.05;

    private IPointer? _pointer;
    private Point _origin;
    private bool _swiping;
    private PlayerViewModel? _player;
    private VelaExpandableSheet? _sheet;

    public MobileMiniPlayerBar()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateQueueVisibility();
        MiniProgress.SizeChanged += (_, _) => SyncProgress(force: true);
        AddHandler(PointerPressedEvent, OnPress, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnMove, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        MobileBackgroundLifecycle.SuspendedChanged += OnBackgroundSuspendedChanged;
        AttachSheet(this.FindAncestorOfType<VelaExpandableSheet>());
        AttachPlayer(DataContext as PlayerViewModel);
        UpdateQueueVisibility();
        SyncProgress(force: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        MobileBackgroundLifecycle.SuspendedChanged -= OnBackgroundSuspendedChanged;
        AttachSheet(null);
        AttachPlayer(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackgroundSuspendedChanged(bool suspended)
    {
        if (!suspended && this.IsAttachedToVisualTree())
            SyncProgress(force: true);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            AttachPlayer(DataContext as PlayerViewModel);
    }

    private void AttachSheet(VelaExpandableSheet? sheet)
    {
        if (ReferenceEquals(_sheet, sheet))
            return;
        if (_sheet is not null)
            _sheet.PropertyChanged -= OnSheetPropertyChanged;
        _sheet = sheet;
        if (_sheet is not null)
            _sheet.PropertyChanged += OnSheetPropertyChanged;
    }

    private void OnSheetPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == VelaExpandableSheet.MinimizeProgressProperty)
            UpdateQueueVisibility();
    }

    private void AttachPlayer(PlayerViewModel? player)
    {
        if (ReferenceEquals(_player, player))
            return;
        if (_player is not null)
            _player.PropertyChanged -= OnPlayerPropertyChanged;
        _player = player;
        if (_player is not null)
            _player.PropertyChanged += OnPlayerPropertyChanged;
        SyncProgress(force: true);
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.TotalDurationSeconds)
            or nameof(PlayerViewModel.CurrentPlayingSong)
            or nameof(PlayerViewModel.IsPlayingAudio))
            SyncProgress(force: true);
        else if (e.PropertyName == nameof(PlayerViewModel.CurrentPositionSeconds))
            SyncProgress(force: false);
    }

    // Hide the queue action as soon as minimize begins instead of snapping at 260 DIP mid-flight.
    private void UpdateQueueVisibility()
    {
        var visible = (_sheet is null || _sheet.MinimizeProgress <= MinimizeHideThreshold) && Bounds.Width >= MinQueueWidth;
        if (Queue.IsVisible != visible)
            Queue.IsVisible = visible;
    }

    // Coalesce 16ms playback ticks to visible 0.5 DIP steps so ProgressBar.Width doesn't thrash layout during scroll.
    // Sync Maximum before Value here so DataContext rebinds never clamp Value against RangeBase's default Maximum (100).
    private void SyncProgress(bool force)
    {
        if (_player is null)
        {
            if (MiniProgress.Maximum != 0)
                MiniProgress.Maximum = 0;
            if (MiniProgress.Value != 0)
                MiniProgress.Value = 0;
            return;
        }

        var duration = _player.TotalDurationSeconds;
        var safeDuration = double.IsFinite(duration) && duration > 0 ? duration : 0;
        if (MiniProgress.Maximum != safeDuration)
            MiniProgress.Maximum = safeDuration;

        var position = safeDuration > 0 ? Math.Clamp(_player.CurrentPositionSeconds, 0, safeDuration) : 0;
        var trackWidth = MiniProgress.Bounds.Width;
        if (force || !_player.IsPlayingAudio || safeDuration <= 0 || trackWidth <= 0 || position <= 0 || position >= safeDuration)
        {
            if (MiniProgress.Value != position)
                MiniProgress.Value = position;
            return;
        }

        var minStepSeconds = safeDuration * (MinProgressStepDip / trackWidth);
        if (Math.Abs(position - MiniProgress.Value) >= minStepSeconds)
            MiniProgress.Value = position;
    }

    private void OnPress(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _swiping = false;
        _pointer = e.Pointer;
        _origin = e.GetPosition(this);
    }

    private void OnMove(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pointer || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        // The expandable sheet owns vertical movement and taps. Wait for a clear horizontal intent.
        if (!_swiping)
        {
            var delta = e.GetPosition(this) - _origin;
            if (Math.Abs(delta.Y) >= 6 && Math.Abs(delta.Y) >= Math.Abs(delta.X))
            {
                _pointer = null;
                return;
            }
            if (Math.Abs(delta.X) < 10 || Math.Abs(delta.X) < 1.4 * Math.Abs(delta.Y))
                return;

            e.PreventGestureRecognition();
            e.Pointer.Capture(this);
            _swiping = true;
        }
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_swiping || e.Pointer != _pointer || e.Pointer.Captured != this)
            return;

        var delta = e.GetPosition(this) - _origin;
        _pointer = null;
        _swiping = false;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (Math.Abs(delta.X) < 48 || Math.Abs(delta.X) < 1.4 * Math.Abs(delta.Y) ||
            DataContext is not PlayerViewModel player)
            return;

        var command = delta.X < 0 ? player.PlayNextCommand : player.PlayPreviousCommand;
        if (command.CanExecute(null))
            command.Execute(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (e.Source == this)
            _pointer = null;
        base.OnPointerCaptureLost(e);
    }
}
