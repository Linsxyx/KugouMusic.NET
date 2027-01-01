using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace KaMusic.Mobile.Controls.Extended;

/// <summary>
///     移动端右侧触控 A–Z / # 拼音快滚条 + 放大首字母气泡。
/// </summary>
public partial class MobileAzIndexBar : UserControl
{
    private static readonly string[] Buckets =
    [
        "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M",
        "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z", "#"
    ];

    private bool _dragging;
    private string? _lastBucket;

    public event Action<string>? BucketSelected;

    public MobileAzIndexBar()
    {
        InitializeComponent();
        foreach (var letter in Buckets)
        {
            LettersPanel.Children.Add(new TextBlock
            {
                Text = letter,
                FontSize = 9.5,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Height = 14,
                Opacity = 0.78
            });
        }
    }

    private void OnRailPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragging = true;
        e.Pointer.Capture(TrackRail);
        UpdateFromPointer(e.GetPosition(TrackRail).Y);
        e.Handled = true;
    }

    private void OnRailPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging)
            return;

        UpdateFromPointer(e.GetPosition(TrackRail).Y);
        e.Handled = true;
    }

    private void OnRailPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        EndDrag(e.Pointer);
        e.Handled = true;
    }

    private void OnRailPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _dragging = false;
        _lastBucket = null;
        Bubble.IsVisible = false;
    }

    private void EndDrag(IPointer pointer)
    {
        _dragging = false;
        _lastBucket = null;
        Bubble.IsVisible = false;
        if (ReferenceEquals(pointer.Captured, TrackRail))
            pointer.Capture(null);
    }

    private void UpdateFromPointer(double y)
    {
        var height = Math.Max(1, TrackRail.Bounds.Height);
        var ratio = Math.Clamp(y / height, 0, 0.9999);
        var index = (int)(ratio * Buckets.Length);
        var bucket = Buckets[Math.Clamp(index, 0, Buckets.Length - 1)];

        BubbleText.Text = bucket;
        Bubble.IsVisible = true;

        if (!string.Equals(bucket, _lastBucket, StringComparison.Ordinal))
        {
            _lastBucket = bucket;
            BucketSelected?.Invoke(bucket);
        }
    }
}
