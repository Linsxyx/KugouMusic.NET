using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class LocalMusicLibraryViewModel
{
    public AvaloniaList<LocalAlbumItem> Albums { get; } = new();
    public AvaloniaList<LocalDiscGroup> SelectedAlbumDiscGroups { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAlbumGridView))]
    [NotifyPropertyChangedFor(nameof(IsAlbumListView))]
    [NotifyPropertyChangedFor(nameof(IsAlbumHybridView))]
    public partial int SelectedAlbumViewModeIndex { get; set; }

    [ObservableProperty]
    public partial LocalAlbumItem? SelectedAlbum { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShowingMultiDiscAlbum))]
    [NotifyPropertyChangedFor(nameof(IsShowingStandardSongDetail))]
    public partial bool HasMultipleDiscs { get; set; }

    [ObservableProperty]
    public partial bool HasAlbums { get; set; }

    public bool IsAlbumGridView => SelectedAlbumViewModeIndex == (int)LocalLibraryAlbumViewMode.Grid;
    public bool IsAlbumListView => SelectedAlbumViewModeIndex == (int)LocalLibraryAlbumViewMode.List;
    public bool IsAlbumHybridView => SelectedAlbumViewModeIndex == (int)LocalLibraryAlbumViewMode.AlbumWithTracks;

    partial void OnSelectedAlbumViewModeIndexChanged(int value)
    {
        if (_suppressReload)
            return;

        var mode = (LocalLibraryAlbumViewMode)Math.Clamp(value, 0, 2);
        if (SettingsManager.Settings.LocalLibraryAlbumViewMode != mode)
        {
            SettingsManager.Settings.LocalLibraryAlbumViewMode = mode;
            SettingsManager.Save();
        }

        if (mode == LocalLibraryAlbumViewMode.AlbumWithTracks)
            _ = EnsureHybridAlbumTracksLoadedAsync();
    }

    private async Task LoadAlbumsAsync()
    {
        var summaries = await _localMusicLibraryService.GetAlbumsAsync(SelectedGlobalSource, FilterText);
        var items = summaries.Select(ToAlbumItem).ToList();

        Albums.Clear();
        Albums.AddRange(items);
        HasAlbums = Albums.Count > 0;

        if (IsAlbumHybridView)
            await EnsureHybridAlbumTracksLoadedAsync();
    }

    private async Task EnsureHybridAlbumTracksLoadedAsync()
    {
        // MusicBee 式封面+内联曲目混合视图：按需加载前 40 张专辑的内联曲目（滚动时也可单独触发 EnsureAlbumInlineTracksAsync）
        var targets = Albums.Take(40).Where(a => !a.TracksLoaded).ToList();
        foreach (var album in targets)
            await EnsureAlbumInlineTracksAsync(album);
    }

    public async Task EnsureAlbumInlineTracksAsync(LocalAlbumItem? album)
    {
        if (album is null || album.TracksLoaded)
            return;

        var tracks = await _localMusicLibraryService.GetAlbumTracksAsync(album.AlbumKey);
        album.InlineTracks.Clear();
        album.InlineTracks.AddRange(tracks.Select(ToSongItem));
        album.TracksLoaded = true;
    }

    [RelayCommand]
    private async Task OpenAlbum(LocalAlbumItem? album)
    {
        if (album is null)
            return;

        IsLoadingMore = true;
        try
        {
            var tracks = await _localMusicLibraryService.GetAlbumTracksAsync(album.AlbumKey);
            var songs = tracks.Select(ToSongItem).ToList();

            SelectedAlbum = album;
            IsShowingArtistDetail = false;
            CurrentDetailKind = LocalDetailKind.Album;
            SelectedPlaylist = new PlaylistItem
            {
                Id = album.AlbumKey,
                Name = album.Title,
                Subtitle = album.SpecHeaderText,
                Count = songs.Count,
                Cover = album.Cover,
                Type = PlaylistType.Local,
                LocalKind = album.IsJellyfin ? LocalMusicLibraryService.PlaylistKindJellyfinLibrary : "Album"
            };

            _selectedPlaylistSongsDefaultOrder.Clear();
            _selectedPlaylistSongsDefaultOrder.AddRange(songs);
            SelectedPlaylistSongs.Clear();
            SelectedPlaylistSongs.AddRange(songs);

            BuildDiscGroups(songs);
            IsShowingSongs = true;
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task PlayAlbum(LocalAlbumItem? album)
    {
        if (album is null)
            return;

        var tracks = await _localMusicLibraryService.GetAlbumTracksAsync(album.AlbumKey);
        if (tracks.Count == 0)
            return;

        var songs = tracks.Select(ToSongItem).ToList();
        await _playbackCommands.PlayCollectionAsync(songs);
    }

    [RelayCommand]
    private async Task PlayAlbumTrack(SongItem? song)
    {
        if (song is null)
            return;

        var parentAlbum = Albums.FirstOrDefault(a => a.InlineTracks.Contains(song));
        if (parentAlbum is not null && parentAlbum.InlineTracks.Count > 0)
            await _playbackCommands.PlayAsync(song, parentAlbum.InlineTracks.ToList());
        else if (SelectedPlaylistSongs.Count > 0)
            await _playbackCommands.PlayAsync(song, SelectedPlaylistSongs.ToList());
        else
            await _playbackCommands.PlayAsync(song);
    }

    [RelayCommand]
    private async Task AddAlbumToLocalPlaylist(LocalAlbumItem? album)
    {
        if (album is null)
            return;

        var tracks = await _localMusicLibraryService.GetAlbumTracksAsync(album.AlbumKey);
        if (tracks.Count == 0)
            return;

        await AddSongsToLocalPlaylistAsync(tracks.Select(ToSongItem).ToList());
    }

    private void BuildDiscGroups(IReadOnlyList<SongItem> songs)
    {
        SelectedAlbumDiscGroups.Clear();
        if (songs.Count == 0)
        {
            HasMultipleDiscs = false;
            return;
        }

        var groups = songs
            .GroupBy(s => s.DiscNumber <= 0 ? 1 : s.DiscNumber)
            .OrderBy(g => g.Key)
            .ToList();

        var hasAnySubtitle = songs.Any(s => !string.IsNullOrWhiteSpace(s.DiscSubtitle));
        HasMultipleDiscs = groups.Count > 1 || hasAnySubtitle;

        foreach (var g in groups)
        {
            var subtitle = g.Select(s => s.DiscSubtitle).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            var header = string.IsNullOrWhiteSpace(subtitle)
                ? $"Disc {g.Key}"
                : $"Disc {g.Key} · {subtitle}";
            SelectedAlbumDiscGroups.Add(new LocalDiscGroup(g.Key, header, HasMultipleDiscs, g.ToList()));
        }
    }

    private static LocalAlbumItem ToAlbumItem(LocalAlbumSummary summary)
    {
        var isJellyfin = string.Equals(summary.SourceType, LocalMusicLibraryService.SourceTypeJellyfin, StringComparison.Ordinal);
        var cover = isJellyfin
            ? string.IsNullOrWhiteSpace(summary.CoverPath) ? DefaultCover : summary.CoverPath
            : GetImageSourceOrDefault(summary.CoverPath, DefaultCover);

        return new LocalAlbumItem
        {
            Summary = summary,
            Cover = cover
        };
    }
}
