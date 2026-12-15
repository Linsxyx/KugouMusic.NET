using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileLibraryView : UserControl
{
    public MobileLibraryView()
    {
        InitializeComponent();
        this.Observe<MyPlaylistsViewModel>(model => model.Items, RefreshPlaylists);
    }

    private void OnSectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MyPlaylistsViewModel model)
            RefreshPlaylists(model);
    }

    private void RefreshPlaylists(MyPlaylistsViewModel model)
    {
        var liked = model.Items.FirstOrDefault(item => item.IsLikePlaylist);
        Liked.CommandParameter = liked;
        LikedCount.Text = liked is null ? "同步我的收藏" : $"{liked.Count} 首歌曲";
        var created = LibraryTabs.SelectedIndex == 0;
        EmptyTitle.Text = created ? "还没有创建歌单" : "还没有收藏歌单或专辑";
        var playlists = model.Items.Where(item => !item.IsLikePlaylist &&
            (created ? item.Type == PlaylistType.Online && item.UserPlaylistType == 0
                     : item.Type == PlaylistType.Album || item.Type == PlaylistType.Online && item.UserPlaylistType != 0))
            .ToArray();
        if (Playlists.ItemsSource is not PlaylistItem[] previous || !previous.SequenceEqual(playlists))
            Playlists.ItemsSource = playlists;
    }

    private async void OpenLiked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MyPlaylistsViewModel model)
            return;
        if (Liked.CommandParameter is PlaylistItem liked)
            await model.OpenPlaylistCommand.ExecuteAsync(liked);
        else if (this.FindAncestorOfType<MobileMainView>() is { Shell.Profile.IsLoggedIn: false } view)
            view.Shell.Profile.OpenLoginCommand.Execute(null);
        else
            await model.LoadAllPlaylistsCommand.ExecuteAsync(null);
    }
}
