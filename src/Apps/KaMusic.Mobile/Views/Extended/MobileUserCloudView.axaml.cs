using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Extended;

public partial class MobileUserCloudView : UserControl
{
    private MobileProfileViewModel? _profile;
    private MobileToastManager? _toastManager;
    private UserCloudViewModel? _cloud;

    public MobileUserCloudView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var shell = this.FindAncestorOfType<MobileMainView>()?.Shell;
        _profile = shell?.Profile;
        _toastManager = shell?.ToastManager;
        _cloud = DataContext as UserCloudViewModel;
        if (_toastManager is not null)
            _toastManager.ToastQueued += OnToastQueued;
        if (_cloud is not null)
            _cloud.PropertyChanged += OnCloudChanged;
        if (_profile is null)
            return;
        _profile.PropertyChanged += OnAccountChanged;
        if (_profile.IsLoggedIn || _profile.Cloud.Songs.Count > 0)
            Reload();
        SyncErrorBannerFromSubtitle();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_toastManager is not null)
        {
            _toastManager.ToastQueued -= OnToastQueued;
            _toastManager = null;
        }
        if (_cloud is not null)
        {
            _cloud.PropertyChanged -= OnCloudChanged;
            _cloud = null;
        }
        if (_profile is not null)
            _profile.PropertyChanged -= OnAccountChanged;
        _profile = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAccountChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MobileProfileViewModel.IsLoggedIn))
            return;

        CloudErrorBanner.IsVisible = false;
        CloudQuery.Text = "";
        Reload();
    }

    private void OnCloudChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UserCloudViewModel.IsLoading) or nameof(UserCloudViewModel.Subtitle))
            SyncErrorBannerFromSubtitle();
    }

    private void SyncErrorBannerFromSubtitle()
    {
        if (_cloud is null)
            return;
        if (_cloud.IsLoading || _cloud.Songs.Count > 0)
        {
            CloudErrorBanner.IsVisible = false;
            return;
        }

        if (_cloud.Subtitle is "暂时无法读取云盘数据" or "云盘数据加载失败")
        {
            CloudErrorBanner.Title = "云盘数据加载失败";
            CloudErrorBanner.Message = _cloud.Subtitle;
            CloudErrorBanner.IsVisible = true;
        }
    }

    private void OnToastQueued(NotificationType type, string? title, string? message)
    {
        if (type != NotificationType.Error || !IsEffectivelyVisible)
            return;

        CloudErrorBanner.Title = string.IsNullOrWhiteSpace(title) ? "云盘数据加载失败" : title;
        CloudErrorBanner.Message = string.IsNullOrWhiteSpace(message) ? "请检查网络连接后重试" : message;
        CloudErrorBanner.IsVisible = true;
    }

    private void OnErrorBannerRetry(object? sender, RoutedEventArgs e) =>
        CloudErrorBanner.IsVisible = false;

    private void Reload()
    {
        if (DataContext is UserCloudViewModel cloud && cloud.LoadCloudCommand.CanExecute(null))
            cloud.LoadCloudCommand.Execute(null);
    }
}
