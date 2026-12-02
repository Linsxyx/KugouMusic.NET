using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Controls;

public partial class LocalMusicSearchDialog : UserControl
{
    public LocalMusicSearchDialog()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => SearchBox.Focus();
    }

    private void OnNestedPlaylistTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not VelaListBox listBox ||
            listBox.DataContext is not GroupedSearchResultItemViewModel groupViewModel ||
            e.Source is not Visual sourceVisual)
            return;

        var container = sourceVisual as VelaListBoxItem ?? sourceVisual.FindAncestorOfType<VelaListBoxItem>();
        if (container?.DataContext is PlaylistSummaryItem playlist &&
            groupViewModel.OpenPlaylistCommand.CanExecute(playlist))
        {
            groupViewModel.OpenPlaylistCommand.Execute(playlist);
            e.Handled = true;
        }
    }

    private void OnNestedPlaylistItemInvoked(object? sender, VelaDataItemEventArgs e)
    {
        if (sender is VelaListBox { DataContext: GroupedSearchResultItemViewModel groupViewModel } &&
            e.Item is PlaylistSummaryItem playlist &&
            groupViewModel.OpenPlaylistCommand.CanExecute(playlist))
        {
            groupViewModel.OpenPlaylistCommand.Execute(playlist);
        }
    }
}
