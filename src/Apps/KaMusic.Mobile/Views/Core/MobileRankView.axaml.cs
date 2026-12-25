using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileRankView : UserControl
{
    private MobileToastManager? _toastManager;
    private RankViewModel? _boundVm;

    public MobileRankView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Connect();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Disconnect();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            Connect();
    }

    private void Connect()
    {
        Disconnect();
        _toastManager = this.FindAncestorOfType<MobileMainView>()?.Shell.ToastManager;
        if (_toastManager is not null)
            _toastManager.ToastQueued += OnToastQueued;
        _boundVm = DataContext as RankViewModel;
        if (_boundVm is not null)
        {
            _boundVm.RankSections.CollectionChanged += OnRankSectionsChanged;
            if (_boundVm.RankSections.Count > 0)
                RankErrorBanner.IsVisible = false;
        }
    }

    private void Disconnect()
    {
        if (_toastManager is not null)
        {
            _toastManager.ToastQueued -= OnToastQueued;
            _toastManager = null;
        }
        if (_boundVm is not null)
        {
            _boundVm.RankSections.CollectionChanged -= OnRankSectionsChanged;
            _boundVm = null;
        }
    }

    private void OnRankSectionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_boundVm is { RankSections.Count: > 0 })
            RankErrorBanner.IsVisible = false;
    }

    private void OnToastQueued(NotificationType type, string? title, string? message)
    {
        if (type is not (NotificationType.Error or NotificationType.Warning) || !IsEffectivelyVisible)
            return;

        RankErrorBanner.Title = string.IsNullOrWhiteSpace(title) ? "获取排行榜失败" : title;
        RankErrorBanner.Message = string.IsNullOrWhiteSpace(message) ? "请检查网络连接后重试" : message;
        RankErrorBanner.IsVisible = true;
    }

    private void OnErrorBannerRetry(object? sender, RoutedEventArgs e) =>
        RankErrorBanner.IsVisible = false;
}
