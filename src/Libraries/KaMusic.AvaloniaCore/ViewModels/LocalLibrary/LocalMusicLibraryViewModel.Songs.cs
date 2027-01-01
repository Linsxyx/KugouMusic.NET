using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.Services;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class LocalMusicLibraryViewModel
{
    public AvaloniaList<SongItem> LibrarySongs { get; } = new();
    public AvaloniaList<FocusChipItem> QualityFocusChips { get; } = new();
    public AvaloniaList<FocusChipItem> CodecFocusChips { get; } = new();
    public AvaloniaList<FocusChipItem> GenreFocusChips { get; } = new();
    public AvaloniaList<FocusChipItem> DecadeFocusChips { get; } = new();

    public IReadOnlyList<LocalSongSortOption> SongSortOptions => LocalSongSortOption.All;

    [ObservableProperty]
    public partial bool IsFocusBarExpanded { get; set; }

    [ObservableProperty]
    public partial LocalSongSortOption SelectedSongSortOption { get; set; } = LocalSongSortOption.All[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SongSortDirectionText))]
    public partial bool SongSortDescending { get; set; }

    [ObservableProperty]
    public partial bool HasLibrarySongs { get; set; }

    [ObservableProperty]
    public partial int ActiveFocusFilterCount { get; set; }

    [ObservableProperty]
    public partial bool HasActiveFocusFilters { get; set; }

    [ObservableProperty]
    public partial bool HasGenreFacets { get; set; }

    [ObservableProperty]
    public partial bool HasDecadeFacets { get; set; }

    [ObservableProperty]
    public partial bool HasCodecFacets { get; set; }

    public string SongSortDirectionText => SongSortDescending ? "降序" : "升序";

    partial void OnSelectedSongSortOptionChanged(LocalSongSortOption value)
    {
        if (_suppressReload || value is null)
            return;

        if (SettingsManager.Settings.LocalLibrarySongSortField != value.Field)
        {
            SettingsManager.Settings.LocalLibrarySongSortField = value.Field;
            SettingsManager.Save();
        }

        _ = LoadSongsAsync();
    }

    partial void OnSongSortDescendingChanged(bool value)
    {
        if (_suppressReload)
            return;

        if (SettingsManager.Settings.LocalLibrarySongSortDescending != value)
        {
            SettingsManager.Settings.LocalLibrarySongSortDescending = value;
            SettingsManager.Save();
        }

        _ = LoadSongsAsync();
    }

    [RelayCommand]
    private void ToggleFocusBar()
    {
        IsFocusBarExpanded = !IsFocusBarExpanded;
    }

    [RelayCommand]
    private void ToggleSongSortDirection()
    {
        SongSortDescending = !SongSortDescending;
    }

    [RelayCommand]
    private async Task CycleFocusChip(FocusChipItem? chip)
    {
        if (chip is null)
            return;

        chip.CycleState();
        RecalculateFocusFilterCount();
        await LoadSongsAsync();
    }

    [RelayCommand]
    private async Task ResetFocusFiltersAsync()
    {
        ClearFocusFilters();
        await LoadSongsAsync();
    }

    private void ClearFocusFilters()
    {
        foreach (var chip in EnumerateAllFocusChips())
            chip.State = FocusChipState.Off;
        RecalculateFocusFilterCount();
    }

    private async Task LoadFacetsAsync()
    {
        var facets = await _localMusicLibraryService.GetFacetsAsync(SelectedGlobalSource);

        var prevStates = EnumerateAllFocusChips()
            .ToDictionary(c => (c.Category, c.Value), c => c.State);

        QualityFocusChips.Clear();
        foreach (var tier in new[] { LocalAudioQualityTier.Dsd, LocalAudioQualityTier.HiRes, LocalAudioQualityTier.Lossless, LocalAudioQualityTier.Lossy })
        {
            var label = tier switch
            {
                LocalAudioQualityTier.Dsd => "DSD",
                LocalAudioQualityTier.HiRes => "Hi-Res",
                LocalAudioQualityTier.Lossless => "无损 SQ",
                _ => "标准有损"
            };
            var value = tier.ToString();
            QualityFocusChips.Add(new FocusChipItem
            {
                Category = FocusChipCategory.Quality,
                Value = value,
                Label = label,
                QualityTier = tier,
                State = prevStates.GetValueOrDefault((FocusChipCategory.Quality, value))
            });
        }

        CodecFocusChips.Clear();
        foreach (var codec in facets.Codecs)
        {
            CodecFocusChips.Add(new FocusChipItem
            {
                Category = FocusChipCategory.Codec,
                Value = codec,
                Label = codec,
                State = prevStates.GetValueOrDefault((FocusChipCategory.Codec, codec))
            });
        }
        HasCodecFacets = CodecFocusChips.Count > 0;

        GenreFocusChips.Clear();
        foreach (var genre in facets.Genres.Take(24))
        {
            GenreFocusChips.Add(new FocusChipItem
            {
                Category = FocusChipCategory.Genre,
                Value = genre,
                Label = genre,
                State = prevStates.GetValueOrDefault((FocusChipCategory.Genre, genre))
            });
        }
        HasGenreFacets = GenreFocusChips.Count > 0;

        DecadeFocusChips.Clear();
        foreach (var decade in facets.Decades)
        {
            DecadeFocusChips.Add(new FocusChipItem
            {
                Category = FocusChipCategory.Decade,
                Value = decade,
                Label = decade,
                State = prevStates.GetValueOrDefault((FocusChipCategory.Decade, decade))
            });
        }
        HasDecadeFacets = DecadeFocusChips.Count > 0;

        RecalculateFocusFilterCount();
    }

    private async Task LoadSongsAsync()
    {
        var query = new LocalTrackQuery
        {
            SourceFilter = SelectedGlobalSource,
            Keyword = FilterText,
            IncludedQualityTiers = QualityFocusChips.Where(c => c.IsIncluded && c.QualityTier.HasValue).Select(c => c.QualityTier!.Value).ToList(),
            ExcludedQualityTiers = QualityFocusChips.Where(c => c.IsExcluded && c.QualityTier.HasValue).Select(c => c.QualityTier!.Value).ToList(),
            IncludedCodecs = CodecFocusChips.Where(c => c.IsIncluded).Select(c => c.Value).ToList(),
            ExcludedCodecs = CodecFocusChips.Where(c => c.IsExcluded).Select(c => c.Value).ToList(),
            IncludedGenres = GenreFocusChips.Where(c => c.IsIncluded).Select(c => c.Value).ToList(),
            ExcludedGenres = GenreFocusChips.Where(c => c.IsExcluded).Select(c => c.Value).ToList(),
            IncludedDecades = DecadeFocusChips.Where(c => c.IsIncluded).Select(c => c.Value).ToList(),
            ExcludedDecades = DecadeFocusChips.Where(c => c.IsExcluded).Select(c => c.Value).ToList(),
            SortField = SelectedSongSortOption?.Field ?? LocalTrackSortField.Title,
            Descending = SongSortDescending
        };

        var tracks = await _localMusicLibraryService.GetTracksAsync(query);
        LibrarySongs.Clear();
        LibrarySongs.AddRange(tracks.Select(ToSongItem));
        HasLibrarySongs = LibrarySongs.Count > 0;
    }

    [RelayCommand]
    private async Task PlayAllLibrarySongs()
    {
        if (LibrarySongs.Count == 0)
            return;

        await _playbackCommands.PlayCollectionAsync(LibrarySongs.ToList());
    }

    [RelayCommand]
    private async Task PlayLibrarySong(SongItem? song)
    {
        if (song is null)
            return;

        await _playbackCommands.PlayAsync(song, LibrarySongs.ToList());
    }

    [RelayCommand]
    private void AddSongToNext(SongItem? song)
    {
        if (song is null)
            return;

        _playbackCommands.AddToNext(song);
    }

    private IEnumerable<FocusChipItem> EnumerateAllFocusChips()
    {
        foreach (var c in QualityFocusChips) yield return c;
        foreach (var c in CodecFocusChips) yield return c;
        foreach (var c in GenreFocusChips) yield return c;
        foreach (var c in DecadeFocusChips) yield return c;
    }

    private void RecalculateFocusFilterCount()
    {
        var count = EnumerateAllFocusChips().Count(c => c.IsActive);
        ActiveFocusFilterCount = count;
        HasActiveFocusFilters = count > 0;
    }
}
