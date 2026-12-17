using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace KaMusic.Mobile.Controls.Core;

/// <summary>
/// A lightweight virtualizing two-column grid panel for mobile card shelves (such as the library
/// playlist grid) that realizes only rows intersecting the effective viewport plus a buffer.
/// </summary>
public sealed class VirtualizingTwoColumnPanel : VirtualizingPanel
{
    public static readonly StyledProperty<int> ColumnsProperty =
        AvaloniaProperty.Register<VirtualizingTwoColumnPanel, int>(nameof(Columns), 2,
            validate: value => value >= 1);

    public int Columns
    {
        get => GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    private const double BufferMultiplier = 0.75;
    private const double DefaultEstimatedRowHeight = 220;

    private readonly Dictionary<int, Control> _realized = new();
    private readonly Stack<Control> _recyclePool = new();
    private Rect _viewport;
    private bool _hasViewport;
    private double _rowHeight = DefaultEstimatedRowHeight;
    private int _firstRealizedRow;
    private int _lastRealizedRow = -1;

    public VirtualizingTwoColumnPanel()
    {
        EffectiveViewportChanged += OnEffectiveViewportChanged;
    }

    static VirtualizingTwoColumnPanel()
    {
        AffectsMeasure<VirtualizingTwoColumnPanel>(ColumnsProperty);
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        var next = e.EffectiveViewport;
        if (_hasViewport &&
            Math.Abs(next.Y - _viewport.Y) < 1 &&
            Math.Abs(next.Height - _viewport.Height) < 1 &&
            Math.Abs(next.Width - _viewport.Width) < 1)
            return;

        _viewport = next;
        _hasViewport = true;
        InvalidateMeasure();
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        RecycleAll();
        InvalidateMeasure();
    }

    protected override void OnItemsControlChanged(ItemsControl? oldValue)
    {
        base.OnItemsControlChanged(oldValue);
        RecycleAll();
        InvalidateMeasure();
    }

    protected override Control? ContainerFromIndex(int index) =>
        _realized.TryGetValue(index, out var container) ? container : null;

    protected override int IndexFromContainer(Control container)
    {
        foreach (var pair in _realized)
        {
            if (ReferenceEquals(pair.Value, container))
                return pair.Key;
        }

        return -1;
    }

    protected override IEnumerable<Control> GetRealizedContainers() => _realized.Values;

    protected override Control? ScrollIntoView(int index)
    {
        var items = Items;
        if (index < 0 || index >= items.Count || !IsEffectivelyVisible)
            return null;

        var cols = Math.Max(1, Columns);
        var row = index / cols;
        var container = RealizeIndex(index, items[index]);
        if (container is not null)
        {
            var colWidth = Bounds.Width > 0 ? Bounds.Width / cols : 0;
            var col = index % cols;
            var rect = new Rect(col * colWidth, row * _rowHeight, colWidth, _rowHeight);
            container.BringIntoView(new Rect(rect.Size));
        }

        return container;
    }

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        if (from is not Control control)
            return null;

        var index = IndexFromContainer(control);
        if (index < 0)
            return null;

        var cols = Math.Max(1, Columns);
        var count = Items.Count;
        var target = direction switch
        {
            NavigationDirection.Left => index - 1,
            NavigationDirection.Right => index + 1,
            NavigationDirection.Up => index - cols,
            NavigationDirection.Down => index + cols,
            NavigationDirection.First => 0,
            NavigationDirection.Last => count - 1,
            _ => -1,
        };

        if (target < 0 || target >= count)
            return null;

        return ContainerFromIndex(target);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var items = Items;
        var count = items.Count;
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : 0;
        if (count == 0)
        {
            RecycleAll();
            return new Size(width, 0);
        }

        var cols = Math.Max(1, Columns);
        var totalRows = (count + cols - 1) / cols;
        var colWidth = width > 0 ? width / cols : (double.IsFinite(_viewport.Width) && _viewport.Width > 0 ? _viewport.Width / cols : 180);

        int firstRow;
        int lastRow;
        if (_hasViewport && _viewport.Height > 0 && double.IsFinite(_viewport.Height))
        {
            var buffer = _viewport.Height * BufferMultiplier;
            var top = Math.Max(0, _viewport.Top - buffer);
            var bottom = Math.Max(top + _viewport.Height, _viewport.Bottom + buffer);
            firstRow = Math.Clamp((int)Math.Floor(top / _rowHeight), 0, totalRows - 1);
            lastRow = Math.Clamp((int)Math.Ceiling(bottom / _rowHeight), firstRow, totalRows - 1);
        }
        else
        {
            // Initial pass before viewport notification: realize a modest first screen only.
            firstRow = 0;
            lastRow = Math.Min(totalRows - 1, 5);
        }

        var firstIndex = firstRow * cols;
        var lastIndex = Math.Min(count - 1, (lastRow + 1) * cols - 1);

        // Recycle containers outside the active window first so they can be reused immediately.
        List<int>? stale = null;
        foreach (var index in _realized.Keys)
        {
            if (index < firstIndex || index > lastIndex)
                (stale ??= []).Add(index);
        }

        if (stale is not null)
        {
            foreach (var index in stale)
                RecycleIndex(index);
        }

        double maxMeasuredRowHeight = 0;
        var cellConstraint = new Size(colWidth, double.PositiveInfinity);
        for (var i = firstIndex; i <= lastIndex; i++)
        {
            var container = RealizeIndex(i, items[i]);
            if (container is null)
                continue;

            container.Measure(cellConstraint);
            if (container.DesiredSize.Height > maxMeasuredRowHeight)
                maxMeasuredRowHeight = container.DesiredSize.Height;
        }

        if (maxMeasuredRowHeight > 1)
            _rowHeight = maxMeasuredRowHeight;

        _firstRealizedRow = firstRow;
        _lastRealizedRow = lastRow;
        return new Size(width, totalRows * _rowHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = Items.Count;
        if (count == 0 || _realized.Count == 0)
            return finalSize;

        var cols = Math.Max(1, Columns);
        var colWidth = finalSize.Width / cols;
        var firstIndex = _firstRealizedRow * cols;
        var lastIndex = Math.Min(count - 1, (_lastRealizedRow + 1) * cols - 1);

        for (var i = firstIndex; i <= lastIndex; i++)
        {
            if (!_realized.TryGetValue(i, out var container))
                continue;

            var row = i / cols;
            var col = i % cols;
            container.Arrange(new Rect(col * colWidth, row * _rowHeight, colWidth, _rowHeight));
        }

        return finalSize;
    }

    private Control? RealizeIndex(int index, object? item)
    {
        if (_realized.TryGetValue(index, out var existing))
            return existing;

        var generator = ItemContainerGenerator;
        if (generator is null)
            return null;

        Control container;
        var needsContainer = generator.NeedsContainer(item, index, out var recycleKey);
        if (!needsContainer && item is Control directControl)
        {
            container = directControl;
            if (container.Parent is null)
                AddInternalChild(container);
        }
        else if (_recyclePool.Count > 0)
        {
            container = _recyclePool.Pop();
            container.IsVisible = true;
            generator.PrepareItemContainer(container, item, index);
            generator.ItemContainerPrepared(container, item, index);
        }
        else
        {
            container = generator.CreateContainer(item, index, recycleKey);
            AddInternalChild(container);
            generator.PrepareItemContainer(container, item, index);
            generator.ItemContainerPrepared(container, item, index);
        }

        _realized[index] = container;
        return container;
    }

    private void RecycleIndex(int index)
    {
        if (!_realized.Remove(index, out var container))
            return;

        ItemContainerGenerator?.ClearItemContainer(container);
        container.IsVisible = false;
        _recyclePool.Push(container);
    }

    private void RecycleAll()
    {
        if (_realized.Count == 0)
            return;

        foreach (var container in _realized.Values)
        {
            ItemContainerGenerator?.ClearItemContainer(container);
            container.IsVisible = false;
            _recyclePool.Push(container);
        }

        _realized.Clear();
        _firstRealizedRow = 0;
        _lastRealizedRow = -1;
    }
}
