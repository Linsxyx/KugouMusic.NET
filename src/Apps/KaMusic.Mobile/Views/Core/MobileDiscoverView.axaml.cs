using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileDiscoverView : UserControl
{
    public MobileDiscoverView()
    {
        InitializeComponent();
        Day.Text = DateTime.Today.ToString("dd");
        this.Observe<DiscoverViewModel>(model => model.TopCards, ShowAlbums);
    }

    private void ShowAlbums(DiscoverViewModel model)
    {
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
