using Avalonia;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Extended;

public partial class MobileHistoryView : UserControl
{
    private HistoryViewModel? _history;

    public MobileHistoryView()
    {
        InitializeComponent();
        TimelineRefresh.RefreshCommand = new AsyncRelayCommand(
            () => (DataContext as HistoryViewModel)?.RefreshAsync() ?? Task.CompletedTask);
    }

    private void OnHeatmapScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // Start with the current week in view. Leave manual horizontal scrolling alone.
        if (sender is ScrollViewer scroll && (e.ExtentDelta.X != 0 || e.ViewportDelta.X != 0))
            scroll.Offset = new Vector(Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width), 0);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _history = DataContext as HistoryViewModel;
        _history?.Activate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _history?.Deactivate();
        _history = null;
        base.OnDetachedFromVisualTree(e);
    }
}
