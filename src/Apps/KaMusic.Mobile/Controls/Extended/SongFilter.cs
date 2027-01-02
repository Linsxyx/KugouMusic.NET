using Avalonia.Data.Converters;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Controls.Extended;

public static class SongFilter
{
    public static IMultiValueConverter MatchingAlbums { get; } =
        new FuncMultiValueConverter<object, IReadOnlyList<SingerAlbumItem>>(values =>
        {
            if (values.ToArray() is not [IReadOnlyList<SingerAlbumItem> albums, int, var search])
                return [];
            if (search is not string text || string.IsNullOrWhiteSpace(text))
                return albums;
            var query = text.Trim();
            return albums.Where(album => TrackListQuery.Matches(query, album.AlbumName, album.Subtitle)).ToArray();
        });

    // Bind the count as well as the collection so background cloud pages reapply the current query.
    public static IMultiValueConverter Matches { get; } =
        new FuncMultiValueConverter<object, IReadOnlyList<SongItem>>(values =>
        {
            if (values.ToArray() is not [IReadOnlyList<SongItem> songs, int, var search])
                return [];
            if (search is not string text || string.IsNullOrWhiteSpace(text))
                return songs;
            var query = text.Trim();
            return songs.Where(song => TrackListQuery.Matches(query, song.DisplayTitle, song.Singer, song.AlbumName)).ToArray();
        });
}
