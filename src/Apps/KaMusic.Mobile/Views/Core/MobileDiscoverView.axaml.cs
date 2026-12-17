using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileDiscoverView : UserControl
{
    // AppCore uses bundled placeholder covers for missing artwork. Let the feature gradients show instead.
    public static readonly IValueConverter HeroArtwork = new FuncValueConverter<string?, string?>(cover =>
        string.IsNullOrWhiteSpace(cover) || cover.StartsWith("avares://KaMusic.AppCore/Assets/", StringComparison.OrdinalIgnoreCase)
            ? null : BoundedDiskCachedWebImageLoader.ForThumbnailCover(cover, 384));

    private DiscoverTopCard[] _albumSources = [];

    public MobileDiscoverView()
    {
        InitializeComponent();
        ForYou.Observe<DailyRecommendViewModel>(model => model.Songs, ShowDailyPreview);
        this.Observe<DiscoverViewModel>(model => model.TopCards, ShowAlbums);
    }

    private void ShowDailyPreview(DailyRecommendViewModel model)
    {
        var preview = model.Songs.Take(5).ToArray();
        if (DailySongs.ItemsSource is SongItem[] previous && previous.SequenceEqual(preview, ReferenceEqualityComparer.Instance))
            return;

        DailyArtwork.DataContext = preview.FirstOrDefault();
        DailySongs.ItemsSource = preview;
    }

    private void ShowAlbums(DiscoverViewModel model)
    {
        // The navigation stack reattaches the deck on pop. Keep realized covers and horizontal offsets.
        if (_albumSources.SequenceEqual(model.TopCards))
            return;
        _albumSources = model.TopCards.ToArray();

        // The discovery feed carries album metadata on the recommended tracks.
        var albums = new List<SearchAlbumItem>();
        var ids = new HashSet<long>();
        foreach (var song in model.TopCards.SelectMany(card => card.Songs))
        {
            if (string.IsNullOrWhiteSpace(song.AlbumName) || !long.TryParse(song.AlbumId, out var id) ||
                id <= 0 || !ids.Add(id))
                continue;
            albums.Add(new SearchAlbumItem
            {
                AlbumId = id, Name = song.AlbumName, SingerName = song.Singer, Cover = song.Cover ?? ""
            });
            if (albums.Count == 12)
                break;
        }
        Albums.ItemsSource = albums;
    }

    private void OpenFm(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<MobileMainView>() is { } view)
            view.Shell.SelectedTabIndex = 1;
    }

    private void OpenProfile(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<MobileMainView>() is { } view)
            view.Shell.SelectedTabIndex = 3;
    }
}
