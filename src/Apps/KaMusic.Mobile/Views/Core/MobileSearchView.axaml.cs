using Avalonia.Controls;
using Avalonia.Interactivity;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileSearchView : UserControl
{
    public MobileSearchView() => InitializeComponent();

    private void OnErrorBannerRetry(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SearchViewModel vm)
            vm.ClearLoadError();
    }

    private void ClearKeyword(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SearchViewModel vm)
            vm.ClearLoadError();
        Keyword.Clear();
        Keyword.Focus();
    }
}
