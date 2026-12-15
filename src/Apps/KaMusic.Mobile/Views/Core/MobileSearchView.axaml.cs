using Avalonia.Controls;
using Avalonia.Interactivity;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileSearchView : UserControl
{
    public MobileSearchView() => InitializeComponent();

    private void ClearKeyword(object? sender, RoutedEventArgs e)
    {
        Keyword.Clear();
        Keyword.Focus();
    }
}
