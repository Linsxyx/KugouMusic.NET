using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class SongBatchActionDialogViewModel : ObservableObject
{
    private readonly List<SelectableSongItemViewModel> _allSongs;
    private readonly HashSet<SelectableSongItemViewModel> _filteredSongSet;
    private readonly Func<IReadOnlyList<SongItem>, Task> _addToQueueAction;
    private readonly Func<IReadOnlyList<SongItem>, Task> _addToPlaylistAction;
    private readonly Action _cancelAction;
    private readonly Func<IReadOnlyList<SongItem>, Task> _playSelectedAction;
    private int _selectedCount;
    private bool _isBatchUpdatingSelection;

    [ObservableProperty]
    public partial string? FilterText { get; set; }

    [ObservableProperty]
    public partial bool IsSubmitting { get; set; }

    public event Action? SelectionSyncRequested;

    public SongBatchActionDialogViewModel(
        IEnumerable<SongItem> songs,
        bool allowAddToPlaylist,
        Func<IReadOnlyList<SongItem>, Task> addToQueueAction,
        Func<IReadOnlyList<SongItem>, Task> addToPlaylistAction,
        Func<IReadOnlyList<SongItem>, Task> playSelectedAction,
        Action cancelAction)
    {
        AllowAddToPlaylist = allowAddToPlaylist;
        _addToQueueAction = addToQueueAction;
        _addToPlaylistAction = addToPlaylistAction;
        _playSelectedAction = playSelectedAction;
        _cancelAction = cancelAction;
        _allSongs = songs.AsValueEnumerable()
            .Select(song => new SelectableSongItemViewModel(song))
            .ToList();
        _filteredSongSet = new HashSet<SelectableSongItemViewModel>(_allSongs.Count, ReferenceEqualityComparer.Instance);

        for (var i = 0; i < _allSongs.Count; i++)
        {
            var song = _allSongs[i];
            song.PropertyChanged += OnSongPropertyChanged;
            _filteredSongSet.Add(song);
        }

        if (_allSongs.Count > 0)
            FilteredSongs.AddRange(_allSongs);

        RefreshSelectionState();
    }

    public AvaloniaList<SelectableSongItemViewModel> FilteredSongs { get; } = new();

    public bool AllowAddToPlaylist { get; }
    public bool IsUpdatingFilter { get; private set; }
    public int TotalSongCount => _allSongs.Count;
    public bool HasSongs => _allSongs.Count > 0;
    public bool HasFilteredSongs => FilteredSongs.Count > 0;
    public int SelectedCount => _selectedCount;
    public bool CanExecuteBatchActions => _selectedCount > 0 && !IsSubmitting;

    partial void OnFilterTextChanged(string? value)
    {
        ApplyFilter(value);
    }

    partial void OnIsSubmittingChanged(bool value)
    {
        RefreshBatchActionState();
    }

    [RelayCommand]
    private void ToggleSongSelection(SelectableSongItemViewModel? song)
    {
        if (song is null || IsSubmitting)
            return;

        song.IsSelected = !song.IsSelected;
    }

    [RelayCommand]
    private void SelectAllFiltered()
    {
        if (IsSubmitting || FilteredSongs.Count == 0)
            return;

        var changed = false;
        _isBatchUpdatingSelection = true;
        try
        {
            for (var i = 0; i < FilteredSongs.Count; i++)
            {
                var song = FilteredSongs[i];
                if (!song.IsSelected)
                {
                    song.IsSelected = true;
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
            RefreshSelectionState();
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
            for (var i = 0; i < _allSongs.Count; i++)
            {
                var song = _allSongs[i];
                if (song.IsSelected)
                {
                    song.IsSelected = false;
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
            RefreshSelectionState();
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
                if (addedItems[i] is SelectableSongItemViewModel song && !song.IsSelected)
                {
                    song.IsSelected = true;
                    changed = true;
                }
            }

            for (var i = 0; i < removedItems.Count; i++)
            {
                if (removedItems[i] is SelectableSongItemViewModel song &&
                    song.IsSelected &&
                    _filteredSongSet.Contains(song))
                {
                    song.IsSelected = false;
                    changed = true;
                }
            }
        }
        finally
        {
            _isBatchUpdatingSelection = false;
        }

        if (changed)
            RefreshSelectionState();
    }

    [RelayCommand]
    private void Cancel()
    {
        if (IsSubmitting)
            return;

        _cancelAction();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteBatchActions))]
    private async Task AddToQueueAsync()
    {
        await ExecuteBatchActionAsync(_addToQueueAction);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteBatchActions))]
    private async Task AddToPlaylistAsync()
    {
        await ExecuteBatchActionAsync(_addToPlaylistAction);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteBatchActions))]
    private async Task PlaySelectedAsync()
    {
        await ExecuteBatchActionAsync(_playSelectedAction);
    }

    private async Task ExecuteBatchActionAsync(Func<IReadOnlyList<SongItem>, Task> action)
    {
        var selectedSongs = GetSelectedSongs();
        if (selectedSongs.Count == 0)
            return;

        try
        {
            IsSubmitting = true;
            await action(selectedSongs);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private List<SongItem> GetSelectedSongs()
    {
        if (_selectedCount == 0)
            return [];

        var result = new List<SongItem>(_selectedCount);
        for (var i = 0; i < _allSongs.Count; i++)
        {
            var song = _allSongs[i];
            if (song.IsSelected)
                result.Add(song.Song);
        }

        return result;
    }

    private void ApplyFilter(string? filter)
    {
        var keyword = filter?.Trim();
        List<SelectableSongItemViewModel> matches;

        if (string.IsNullOrWhiteSpace(keyword))
        {
            matches = _allSongs;
        }
        else
        {
            matches = new List<SelectableSongItemViewModel>();
            for (var i = 0; i < _allSongs.Count; i++)
            {
                var song = _allSongs[i];
                if (song.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    song.Singer.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    song.AlbumName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(song);
                }
            }
        }

        var hadFilteredSongs = HasFilteredSongs;
        IsUpdatingFilter = true;
        try
        {
            _filteredSongSet.Clear();
            if (matches.Count > 0)
            {
                _filteredSongSet.EnsureCapacity(matches.Count);
                for (var i = 0; i < matches.Count; i++)
                    _filteredSongSet.Add(matches[i]);
            }

            if (FilteredSongs.Count > 0)
                FilteredSongs.Clear();

            if (matches.Count > 0)
                FilteredSongs.AddRange(matches);
        }
        finally
        {
            IsUpdatingFilter = false;
        }

        if (hadFilteredSongs != HasFilteredSongs)
            OnPropertyChanged(nameof(HasFilteredSongs));

        SelectionSyncRequested?.Invoke();
    }

    private void OnSongPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SelectableSongItemViewModel.IsSelected) ||
            sender is not SelectableSongItemViewModel song)
            return;

        _selectedCount += song.IsSelected ? 1 : -1;
        if (!_isBatchUpdatingSelection)
        {
            RefreshSelectionState();
            SelectionSyncRequested?.Invoke();
        }
    }

    private void RefreshSelectionState()
    {
        OnPropertyChanged(nameof(SelectedCount));
        RefreshBatchActionState();
    }

    private void RefreshBatchActionState()
    {
        OnPropertyChanged(nameof(CanExecuteBatchActions));
        AddToQueueCommand.NotifyCanExecuteChanged();
        AddToPlaylistCommand.NotifyCanExecuteChanged();
        PlaySelectedCommand.NotifyCanExecuteChanged();
    }
}

public partial class SelectableSongItemViewModel : ObservableObject
{
    private readonly SongItem _song;

    public SelectableSongItemViewModel(SongItem song)
    {
        _song = song;
    }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public SongItem Song => _song;
    public string Name => _song.Name;
    public string Singer => _song.Singer;
    public string AlbumName => string.IsNullOrWhiteSpace(_song.AlbumName) ? "未知专辑" : _song.AlbumName;
    public string? Cover => _song.Cover;
    public double DurationSeconds => _song.DurationSeconds;
}
