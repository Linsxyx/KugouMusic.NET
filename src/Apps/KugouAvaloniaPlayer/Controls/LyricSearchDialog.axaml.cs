using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Controls;

public partial class LyricSearchDialog : UserControl
{
    public LyricSearchDialog()
    {
        InitializeComponent();
    }

    private void CandidateList_OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not LyricSearchDialogViewModel viewModel ||
            e.Source is not Visual visual ||
            visual.FindAncestorOfType<ListBoxItem>() is null)
            return;

        if (viewModel.ApplySelectedCommand.CanExecute(null))
            viewModel.ApplySelectedCommand.Execute(null);
    }
}
