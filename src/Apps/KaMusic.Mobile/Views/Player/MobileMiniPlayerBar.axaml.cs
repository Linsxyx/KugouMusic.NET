using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Player;

public partial class MobileMiniPlayerBar : UserControl
{
    private IPointer? _pointer;
    private Point _origin;
    private bool _swiping;

    public MobileMiniPlayerBar()
    {
        InitializeComponent();
        // Leave room for the title between the two orbs. The full player
        // keeps the queue action available on compact phones.
        SizeChanged += (_, e) => Queue.IsVisible = e.NewSize.Width >= 260;
        AddHandler(PointerPressedEvent, OnPress, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnMove, RoutingStrategies.Tunnel);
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
