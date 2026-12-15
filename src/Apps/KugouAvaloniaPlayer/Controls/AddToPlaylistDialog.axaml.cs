using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Controls;

public partial class AddToPlaylistDialog : UserControl
{
    public AddToPlaylistDialog()
    {
        InitializeComponent();
    }

    private void OnPlaylistDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not AddToPlaylistDialogViewModel viewModel ||
            e.Source is not Visual source ||
            (source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>())?.DataContext
                is not PlaylistDialogPlaylistItemViewModel playlist ||
            viewModel.IsSubmitting)
            return;

        e.Handled = true;
        viewModel.SelectedPlaylist = playlist;
        if (viewModel.ConfirmCommand.CanExecute(null))
            viewModel.ConfirmCommand.Execute(null);
    }
}
