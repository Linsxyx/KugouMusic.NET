using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.ViewModels;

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
        if (sender is not ListBox listBox ||
            listBox.DataContext is not GroupedSearchResultItemViewModel groupViewModel ||
            e.Source is not Visual sourceVisual)
            return;

        var container = sourceVisual as ListBoxItem ?? sourceVisual.FindAncestorOfType<ListBoxItem>();
        if (container?.DataContext is PlaylistSummaryItem playlist &&
            groupViewModel.OpenPlaylistCommand.CanExecute(playlist))
        {
            groupViewModel.OpenPlaylistCommand.Execute(playlist);
            e.Handled = true;
        }
    }
}
