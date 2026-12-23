using System;
using Avalonia;
using Avalonia.Controls;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Controls;

public partial class SongBatchActionDialog : UserControl
{
    private SongBatchActionDialogViewModel? _subscribedViewModel;
    private bool _isSyncingSelection;

    public SongBatchActionDialog()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachViewModel(DataContext as SongBatchActionDialogViewModel);
        SyncListSelectionFromViewModel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachViewModel(DataContext as SongBatchActionDialogViewModel);
        SyncListSelectionFromViewModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        AttachViewModel(null);
    }

    private void AttachViewModel(SongBatchActionDialogViewModel? viewModel)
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

    private void OnSongSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection ||
            DataContext is not SongBatchActionDialogViewModel viewModel ||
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
        if (SongListBox is null || DataContext is not SongBatchActionDialogViewModel viewModel)
            return;

        _isSyncingSelection = true;
        try
        {
            SongListBox.Selection.BeginBatchUpdate();
            try
            {
                SongListBox.Selection.Clear();
                var count = viewModel.FilteredSongs.Count;
                var rangeStart = -1;
                for (var i = 0; i < count; i++)
                {
                    if (viewModel.FilteredSongs[i].IsSelected)
                    {
                        if (rangeStart < 0)
                            rangeStart = i;
                    }
                    else if (rangeStart >= 0)
                    {
                        SongListBox.Selection.SelectRange(rangeStart, i - 1);
                        rangeStart = -1;
                    }
                }

                if (rangeStart >= 0)
                    SongListBox.Selection.SelectRange(rangeStart, count - 1);
            }
            finally
            {
                SongListBox.Selection.EndBatchUpdate();
            }
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }
}
