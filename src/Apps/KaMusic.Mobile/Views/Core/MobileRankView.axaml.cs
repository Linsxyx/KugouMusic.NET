using Avalonia.Controls;
using Avalonia.Interactivity;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileRankView : UserControl
{
    public MobileRankView() => InitializeComponent();

    private void OnErrorBannerRetry(object? sender, RoutedEventArgs e)
    {
        if (DataContext is RankViewModel vm)
            vm.ClearLoadError();
    }
}
