using System.Linq;
using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class LocalMusicLibraryViewModel
{
    public AvaloniaList<LocalArtistItem> Artists { get; } = new();
    public AvaloniaList<LocalAlbumItem> SelectedArtistAlbums { get; } = new();
    public AvaloniaList<SongItem> SelectedArtistAppearsOnTracks { get; } = new();

    [ObservableProperty]
    public partial bool ShowAllTrackArtists { get; set; }

    [ObservableProperty]
    public partial bool HasArtists { get; set; }

    [ObservableProperty]
    public partial LocalArtistItem? SelectedArtistDetail { get; set; }

    [ObservableProperty]
    public partial bool HasArtistAlbums { get; set; }

    [ObservableProperty]
    public partial bool HasArtistAppearsOn { get; set; }

    partial void OnShowAllTrackArtistsChanged(bool value)
    {
        if (_suppressReload)
            return;

        _ = LoadArtistsAsync();
    }

    private async Task LoadArtistsAsync()
    {
        var summaries = await _localMusicLibraryService.GetArtistsAsync(
            SelectedGlobalSource,
            includeAllTrackArtists: ShowAllTrackArtists,
            keyword: FilterText);

        Artists.Clear();
        Artists.AddRange(summaries.Select(s => new LocalArtistItem(
            s.Id,
            s.Name,
            s.AlbumCount,
            s.TrackCount,
            GetImageSourceOrDefault(s.CoverPath, DefaultSongCover),
            s.SortBucket,
            s.IsAlbumArtist)));
        HasArtists = Artists.Count > 0;
    }

    [RelayCommand]
    private async Task OpenArtist(LocalArtistItem? artist)
    {
        if (artist is null)
            return;

        IsLoadingMore = true;
        try
        {
            var detail = await _localMusicLibraryService.GetArtistDetailAsync(artist.Id, SelectedGlobalSource);
            if (detail is null)
                return;

            SelectedArtistDetail = new LocalArtistItem(
                detail.Artist.Id,
                detail.Artist.Name,
                detail.Artist.AlbumCount,
                detail.Artist.TrackCount,
                GetImageSourceOrDefault(detail.Artist.CoverPath, DefaultSongCover),
                detail.Artist.SortBucket,
                detail.Artist.IsAlbumArtist);

            SelectedArtistAlbums.Clear();
            SelectedArtistAlbums.AddRange(detail.Albums.Select(ToAlbumItem));
            HasArtistAlbums = SelectedArtistAlbums.Count > 0;

            SelectedArtistAppearsOnTracks.Clear();
            SelectedArtistAppearsOnTracks.AddRange(detail.AppearsOnTracks.Select(ToSongItem));
            HasArtistAppearsOn = SelectedArtistAppearsOnTracks.Count > 0;

            IsShowingSongs = false;
            CurrentDetailKind = LocalDetailKind.Artist;
            IsShowingArtistDetail = true;
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task PlayArtistAllTracks()
    {
        if (SelectedArtistDetail is null)
            return;

        var allSongs = new System.Collections.Generic.List<SongItem>();
        foreach (var album in SelectedArtistAlbums)
        {
            var tracks = await _localMusicLibraryService.GetAlbumTracksAsync(album.AlbumKey);
            allSongs.AddRange(tracks.Select(ToSongItem));
        }

        allSongs.AddRange(SelectedArtistAppearsOnTracks);
        if (allSongs.Count > 0)
            await _playbackCommands.PlayCollectionAsync(allSongs);
    }

    [RelayCommand]
    private async Task PlayAppearsOnTrack(SongItem? song)
    {
        if (song is null)
            return;

        await _playbackCommands.PlayAsync(song, SelectedArtistAppearsOnTracks.ToList());
    }
}
