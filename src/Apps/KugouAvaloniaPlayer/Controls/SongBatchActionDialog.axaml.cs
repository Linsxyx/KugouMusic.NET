using System;
using System.ComponentModel;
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
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _subscribedViewModel = viewModel;

        if (_subscribedViewModel is not null)
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isSyncingSelection)
            return;

        if (e.PropertyName is nameof(SongBatchActionDialogViewModel.SelectedCount)
            or nameof(SongBatchActionDialogViewModel.HasFilteredSongs))
        {
            SyncListSelectionFromViewModel();
        }
    }

    private void OnSongSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection || DataContext is not SongBatchActionDialogViewModel viewModel)
            return;

        _isSyncingSelection = true;
        try
        {
            foreach (var item in e.AddedItems)
            {
                if (item is SelectableSongItemViewModel song)
                    song.IsSelected = true;
            }

            foreach (var item in e.RemovedItems)
            {
                if (item is SelectableSongItemViewModel song &&
                    viewModel.FilteredSongs.Contains(song))
                {
                    song.IsSelected = false;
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
        if (SongListBox is null || DataContext is not SongBatchActionDialogViewModel viewModel)
            return;

        _isSyncingSelection = true;
        try
        {
            SongListBox.Selection.BeginBatchUpdate();
            try
            {
                SongListBox.Selection.Clear();
                for (var i = 0; i < viewModel.FilteredSongs.Count; i++)
                {
                    if (viewModel.FilteredSongs[i].IsSelected)
                        SongListBox.Selection.Select(i);
                }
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
