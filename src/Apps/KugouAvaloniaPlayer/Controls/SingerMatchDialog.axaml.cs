using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Controls;

public partial class SingerMatchDialog : UserControl
{
    public SingerMatchDialog()
    {
        InitializeComponent();
    }

    private void OnSingerTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual sourceVisual ||
            DataContext is not SingerMatchDialogViewModel viewModel)
            return;

        var container = sourceVisual as VelaListBoxItem ?? sourceVisual.FindAncestorOfType<VelaListBoxItem>();
        if (container?.DataContext is SearchAuthorItem singer &&
            viewModel.SelectCommand.CanExecute(singer))
        {
            viewModel.SelectCommand.Execute(singer);
            e.Handled = true;
        }
    }

    private void OnSingerItemInvoked(object? sender, VelaDataItemEventArgs e)
    {
        if (DataContext is SingerMatchDialogViewModel viewModel &&
            e.Item is SearchAuthorItem singer &&
            viewModel.SelectCommand.CanExecute(singer))
        {
            viewModel.SelectCommand.Execute(singer);
        }
    }
}
