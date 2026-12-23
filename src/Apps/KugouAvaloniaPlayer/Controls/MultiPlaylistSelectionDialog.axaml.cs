using System;
using Avalonia;
using Avalonia.Controls;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Controls;

public partial class MultiPlaylistSelectionDialog : UserControl
{
    private MultiPlaylistSelectionDialogViewModel? _subscribedViewModel;
    private bool _isSyncingSelection;

    public MultiPlaylistSelectionDialog()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachViewModel(DataContext as MultiPlaylistSelectionDialogViewModel);
        SyncListSelectionFromViewModel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachViewModel(DataContext as MultiPlaylistSelectionDialogViewModel);
        SyncListSelectionFromViewModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        AttachViewModel(null);
    }

    private void AttachViewModel(MultiPlaylistSelectionDialogViewModel? viewModel)
    {
        if (ReferenceEquals(_subscribedViewModel, viewModel))
            return;

        if (_subscribedViewModel is not null)
            _subscribedViewModel.SelectionSyncRequested -= OnSelectionSyncRequested;

        _subscribedViewModel = viewModel;

        if (_subscribedViewModel is not null)
            _subscribedViewModel.SelectionSyncRequested += OnSelectionSyncRequested;
    }

    private void OnSelectionSyncRequested()
    {
        if (_isSyncingSelection)
            return;

        SyncListSelectionFromViewModel();
    }

    private void OnPlaylistSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection ||
            DataContext is not MultiPlaylistSelectionDialogViewModel viewModel ||
            viewModel.IsUpdatingFilter)
        {
            return;
        }

        _isSyncingSelection = true;
        try
        {
            viewModel.ApplySelectionChanges(e.AddedItems, e.RemovedItems);
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }

    private void SyncListSelectionFromViewModel()
    {
        if (PlaylistListBox is null || DataContext is not MultiPlaylistSelectionDialogViewModel viewModel)
            return;

        _isSyncingSelection = true;
        try
        {
            PlaylistListBox.Selection.BeginBatchUpdate();
            try
            {
                PlaylistListBox.Selection.Clear();
                var count = viewModel.FilteredPlaylists.Count;
                var rangeStart = -1;
                for (var i = 0; i < count; i++)
                {
                    if (viewModel.FilteredPlaylists[i].IsSelected)
                    {
                        if (rangeStart < 0)
                            rangeStart = i;
                    }
                    else if (rangeStart >= 0)
                    {
                        PlaylistListBox.Selection.SelectRange(rangeStart, i - 1);
                        rangeStart = -1;
                    }
                }

                if (rangeStart >= 0)
                    PlaylistListBox.Selection.SelectRange(rangeStart, count - 1);
            }
            finally
            {
                PlaylistListBox.Selection.EndBatchUpdate();
            }
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }
}
