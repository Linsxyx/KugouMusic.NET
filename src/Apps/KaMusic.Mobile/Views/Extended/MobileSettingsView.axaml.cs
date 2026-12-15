using Avalonia;
using Avalonia.Controls;
using KaMusic.Mobile.ViewModels;

namespace KaMusic.Mobile.Views.Extended;

public partial class MobileSettingsView : UserControl
{
    public MobileSettingsView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is MobileSettingsViewModel settings && settings.RefreshCacheSizesCommand.CanExecute(null))
            settings.RefreshCacheSizesCommand.Execute(null);
    }
}
