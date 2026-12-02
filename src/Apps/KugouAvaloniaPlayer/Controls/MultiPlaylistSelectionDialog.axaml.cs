using System;
using System.ComponentModel;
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
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _subscribedViewModel = viewModel;

        if (_subscribedViewModel is not null)
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isSyncingSelection)
            return;

        if (e.PropertyName is nameof(MultiPlaylistSelectionDialogViewModel.SelectedCount)
            or nameof(MultiPlaylistSelectionDialogViewModel.HasFilteredPlaylists))
        {
            SyncListSelectionFromViewModel();
        }
    }

    private void OnPlaylistSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection || DataContext is not MultiPlaylistSelectionDialogViewModel viewModel)
            return;

        _isSyncingSelection = true;
        try
        {
            foreach (var item in e.AddedItems)
            {
                if (item is PlaylistDialogPlaylistItemViewModel playlist)
                    playlist.IsSelected = true;
            }

            foreach (var item in e.RemovedItems)
            {
                if (item is PlaylistDialogPlaylistItemViewModel playlist &&
                    viewModel.FilteredPlaylists.Contains(playlist))
                {
                    playlist.IsSelected = false;
                }
            }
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
                for (var i = 0; i < viewModel.FilteredPlaylists.Count; i++)
                {
                    if (viewModel.FilteredPlaylists[i].IsSelected)
                        PlaylistListBox.Selection.Select(i);
                }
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
