using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Views;

public partial class HistoryView : UserControl
{
    public HistoryView()
    {
        InitializeComponent();
    }

    private HistoryViewModel? ViewModel => DataContext as HistoryViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ViewModel?.Activate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ViewModel?.Deactivate();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            ViewModel?.Activate();
    }

    private async void ClearRangeHold_OnConfirmed(object? sender, EventArgs e)
    {
        if (ViewModel is { } vm)
            await vm.ClearCurrentRangeAsync();
        FinishClear(sender);
    }

    private async void ClearAllHold_OnConfirmed(object? sender, EventArgs e)
    {
        if (ViewModel is { } vm)
            await vm.ClearAllAsync();
        FinishClear(sender);
    }

    /// <summary>清空完成后复位长按按钮并收起弹层。</summary>
    private void FinishClear(object? sender)
    {
        if (sender is VelaHoldToConfirm hold)
            hold.IsConfirmed = false;
        ClearButton.Flyout?.Hide();
    }
}
