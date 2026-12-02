using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Controls;

public partial class TrackPlaylistSearchDialog : UserControl
{
    public TrackPlaylistSearchDialog()
    {
        InitializeComponent();
    }

    private void OnPlaylistTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual sourceVisual ||
            DataContext is not TrackPlaylistSearchDialogViewModel viewModel)
            return;

        var container = sourceVisual as VelaListBoxItem ?? sourceVisual.FindAncestorOfType<VelaListBoxItem>();
        if (container?.DataContext is TrackPlaylistItem item &&
            viewModel.OpenPlaylistCommand.CanExecute(item))
        {
            viewModel.OpenPlaylistCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnPlaylistItemInvoked(object? sender, VelaDataItemEventArgs e)
    {
        if (DataContext is TrackPlaylistSearchDialogViewModel viewModel &&
            e.Item is TrackPlaylistItem item &&
            viewModel.OpenPlaylistCommand.CanExecute(item))
        {
            viewModel.OpenPlaylistCommand.Execute(item);
        }
    }
}
