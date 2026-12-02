using Avalonia.Controls;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Controls;

public partial class AddToPlaylistDialog : UserControl
{
    public AddToPlaylistDialog()
    {
        InitializeComponent();
    }

    private void OnPlaylistItemInvoked(object? sender, VelaDataItemEventArgs e)
    {
        if (DataContext is not AddToPlaylistDialogViewModel viewModel ||
            e.Item is not PlaylistDialogPlaylistItemViewModel playlist ||
            viewModel.IsSubmitting)
            return;

        viewModel.SelectedPlaylist = playlist;
        if (viewModel.ConfirmCommand.CanExecute(null))
            viewModel.ConfirmCommand.Execute(null);
    }
}
