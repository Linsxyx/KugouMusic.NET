using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Library;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class MultiPlaylistSelectionDialogViewModel : ObservableObject
{
    private readonly List<PlaylistDialogPlaylistItemViewModel> _allPlaylists;
    private readonly HashSet<PlaylistDialogPlaylistItemViewModel> _filteredPlaylistSet;
    private readonly Action _cancelAction;
    private readonly Func<IReadOnlyList<PlaylistDialogPlaylistItemViewModel>, Task> _confirmAction;
    private int _selectedCount;
    private bool _isBatchUpdatingSelection;

    [ObservableProperty]
    public partial string? FilterText { get; set; }

    [ObservableProperty]
    public partial bool IsSubmitting { get; set; }

    public event Action? SelectionSyncRequested;

    public MultiPlaylistSelectionDialogViewModel(
        int songCount,
        IEnumerable<PlaylistDialogPlaylistItemViewModel> playlists,
        Func<IReadOnlyList<PlaylistDialogPlaylistItemViewModel>, Task> confirmAction,
        Action cancelAction)
    {
        SongCount = songCount;
        _confirmAction = confirmAction;
        _cancelAction = cancelAction;
        _allPlaylists = playlists.AsValueEnumerable().ToList();
        _filteredPlaylistSet = new HashSet<PlaylistDialogPlaylistItemViewModel>(_allPlaylists.Count, ReferenceEqualityComparer.Instance);

        for (var i = 0; i < _allPlaylists.Count; i++)
        {
            var playlist = _allPlaylists[i];
            if (playlist.IsSelected)
                _selectedCount++;
            playlist.PropertyChanged += OnPlaylistPropertyChanged;
            _filteredPlaylistSet.Add(playlist);
        }

        if (_allPlaylists.Count > 0)
            FilteredPlaylists.AddRange(_allPlaylists);
    }

    public int SongCount { get; }
    public AvaloniaList<PlaylistDialogPlaylistItemViewModel> FilteredPlaylists { get; } = new();
    public bool IsUpdatingFilter { get; private set; }
    public bool HasPlaylists => _allPlaylists.Count > 0;
    public bool HasFilteredPlaylists => FilteredPlaylists.Count > 0;
    public int SelectedCount => _selectedCount;
    public bool CanConfirm => _selectedCount > 0 && !IsSubmitting;

    partial void OnFilterTextChanged(string? value)
    {
        ApplyFilter(value);
    }

    partial void OnIsSubmittingChanged(bool value)
    {
        RefreshConfirmState();
    }

    [RelayCommand]
    private void TogglePlaylistSelection(PlaylistDialogPlaylistItemViewModel? playlist)
    {
        if (playlist is null || IsSubmitting)
            return;

        playlist.IsSelected = !playlist.IsSelected;
    }

    [RelayCommand]
    private void SelectAllFiltered()
    {
        if (IsSubmitting || FilteredPlaylists.Count == 0)
            return;

        var changed = false;
        _isBatchUpdatingSelection = true;
        try
        {
            for (var i = 0; i < FilteredPlaylists.Count; i++)
            {
                var playlist = FilteredPlaylists[i];
                if (!playlist.IsSelected)
                {
                    playlist.IsSelected = true;
                    changed = true;
                }
            }
        }
        finally
        {
            _isBatchUpdatingSelection = false;
        }

        if (changed)
        {
            RefreshState();
            SelectionSyncRequested?.Invoke();
        }
    }

    [RelayCommand]
    private void ClearSelection()
    {
        if (IsSubmitting || _selectedCount == 0)
            return;

        var changed = false;
        _isBatchUpdatingSelection = true;
        try
        {
            for (var i = 0; i < _allPlaylists.Count; i++)
            {
                var playlist = _allPlaylists[i];
                if (playlist.IsSelected)
                {
                    playlist.IsSelected = false;
                    changed = true;
                }
            }
        }
        finally
        {
            _isBatchUpdatingSelection = false;
        }

        if (changed)
        {
            RefreshState();
            SelectionSyncRequested?.Invoke();
        }
    }

    public void ApplySelectionChanges(IList addedItems, IList removedItems)
    {
        if (IsUpdatingFilter)
            return;

        var changed = false;
        _isBatchUpdatingSelection = true;
        try
        {
            for (var i = 0; i < addedItems.Count; i++)
            {
                if (addedItems[i] is PlaylistDialogPlaylistItemViewModel playlist && !playlist.IsSelected)
                {
                    playlist.IsSelected = true;
                    changed = true;
                }
            }

            for (var i = 0; i < removedItems.Count; i++)
            {
                if (removedItems[i] is PlaylistDialogPlaylistItemViewModel playlist &&
                    playlist.IsSelected &&
                    _filteredPlaylistSet.Contains(playlist))
                {
                    playlist.IsSelected = false;
                    changed = true;
                }
            }
        }
        finally
        {
            _isBatchUpdatingSelection = false;
        }

        if (changed)
            RefreshState();
    }

    [RelayCommand]
    private void Cancel()
    {
        if (IsSubmitting)
            return;

        _cancelAction();
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        if (_selectedCount == 0)
            return;

        var selectedPlaylists = new List<PlaylistDialogPlaylistItemViewModel>(_selectedCount);
        for (var i = 0; i < _allPlaylists.Count; i++)
        {
            var playlist = _allPlaylists[i];
            if (playlist.IsSelected)
                selectedPlaylists.Add(playlist);
        }

        if (selectedPlaylists.Count == 0)
            return;

        try
        {
            IsSubmitting = true;
            await _confirmAction(selectedPlaylists);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private void ApplyFilter(string? filter)
    {
        var keyword = filter?.Trim();
        List<PlaylistDialogPlaylistItemViewModel> matches;

        if (string.IsNullOrWhiteSpace(keyword))
        {
            matches = _allPlaylists;
        }
        else
        {
            matches = new List<PlaylistDialogPlaylistItemViewModel>();
            for (var i = 0; i < _allPlaylists.Count; i++)
            {
                var playlist = _allPlaylists[i];
                if (TrackListQuery.Matches(keyword, playlist.Name))
                    matches.Add(playlist);
            }
        }

        var hadFilteredPlaylists = HasFilteredPlaylists;
        IsUpdatingFilter = true;
        try
        {
            _filteredPlaylistSet.Clear();
            if (matches.Count > 0)
            {
                _filteredPlaylistSet.EnsureCapacity(matches.Count);
                for (var i = 0; i < matches.Count; i++)
                    _filteredPlaylistSet.Add(matches[i]);
            }

            if (FilteredPlaylists.Count > 0)
                FilteredPlaylists.Clear();

            if (matches.Count > 0)
                FilteredPlaylists.AddRange(matches);
        }
        finally
        {
            IsUpdatingFilter = false;
        }

        if (hadFilteredPlaylists != HasFilteredPlaylists)
            OnPropertyChanged(nameof(HasFilteredPlaylists));

        SelectionSyncRequested?.Invoke();
    }

    private void RefreshState()
    {
        OnPropertyChanged(nameof(SelectedCount));
        RefreshConfirmState();
    }

    private void RefreshConfirmState()
    {
        OnPropertyChanged(nameof(CanConfirm));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private void OnPlaylistPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlaylistDialogPlaylistItemViewModel.IsSelected) ||
            sender is not PlaylistDialogPlaylistItemViewModel playlist)
            return;

        _selectedCount += playlist.IsSelected ? 1 : -1;
        if (!_isBatchUpdatingSelection)
        {
            RefreshState();
            SelectionSyncRequested?.Invoke();
        }
    }
}
