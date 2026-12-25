using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Extended;

public partial class MobileUserCloudView : UserControl
{
    private MobileProfileViewModel? _profile;

    public MobileUserCloudView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _profile = this.FindAncestorOfType<MobileMainView>()?.Shell.Profile;
        if (_profile is null)
            return;
        _profile.PropertyChanged += OnAccountChanged;
        if (_profile.IsLoggedIn || _profile.Cloud.Songs.Count > 0)
            Reload();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_profile is not null)
            _profile.PropertyChanged -= OnAccountChanged;
        _profile = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAccountChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MobileProfileViewModel.IsLoggedIn))
            return;

        if (DataContext is UserCloudViewModel cloud)
            cloud.ClearLoadError();
        CloudQuery.Text = "";
        Reload();
    }

    private void OnErrorBannerRetry(object? sender, RoutedEventArgs e)
    {
        if (DataContext is UserCloudViewModel cloud)
            cloud.ClearLoadError();
    }

    private void Reload()
    {
        if (DataContext is UserCloudViewModel cloud && cloud.LoadCloudCommand.CanExecute(null))
            cloud.LoadCloudCommand.Execute(null);
    }
}
