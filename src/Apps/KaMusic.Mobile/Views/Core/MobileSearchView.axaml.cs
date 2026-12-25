using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileSearchView : UserControl
{
    private MobileToastManager? _toastManager;
    private SearchViewModel? _boundVm;

    public MobileSearchView() => InitializeComponent();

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
        _boundVm = DataContext as SearchViewModel;
        if (_boundVm is not null)
            _boundVm.PropertyChanged += OnVmChanged;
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
            _boundVm.PropertyChanged -= OnVmChanged;
            _boundVm = null;
        }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is not null && e.PropertyName is nameof(SearchViewModel.IsSearching) or nameof(SearchViewModel.CurrentResultCount))
        {
            if (_boundVm.IsSearching || _boundVm.CurrentResultCount > 0)
                SearchErrorBanner.IsVisible = false;
        }
    }

    private void OnToastQueued(NotificationType type, string? title, string? message)
    {
        if (type != NotificationType.Error || !IsEffectivelyVisible)
            return;

        SearchErrorBanner.Title = string.IsNullOrWhiteSpace(title) ? "搜索请求失败" : title;
        SearchErrorBanner.Message = string.IsNullOrWhiteSpace(message) ? "请检查网络连接后重试" : message;
        SearchErrorBanner.IsVisible = true;
    }

    private void OnErrorBannerRetry(object? sender, RoutedEventArgs e) =>
        SearchErrorBanner.IsVisible = false;

    private void ClearKeyword(object? sender, RoutedEventArgs e)
    {
        SearchErrorBanner.IsVisible = false;
        Keyword.Clear();
        Keyword.Focus();
    }
}
