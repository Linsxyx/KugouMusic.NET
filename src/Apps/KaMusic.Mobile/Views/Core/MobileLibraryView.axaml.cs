using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileLibraryView : UserControl
{
    private MobileShellViewModel? Shell => this.FindAncestorOfType<MobileMainView>()?.Shell;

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

    private void ToggleView(object? sender, RoutedEventArgs e)
    {
        var list = Playlists.Classes.Contains("tiles");
        Playlists.Classes.Set("tiles", !list);
        Playlists.Classes.Set("results", list);
        GridIcon.IsVisible = list;
        ListIcon.IsVisible = !list;
    }

    private void GoDiscover(object? sender, RoutedEventArgs e)
    {
        if (Shell is { } shell)
            shell.SelectedTabIndex = 0;
    }

    private void RefreshPlaylists(MyPlaylistsViewModel model)
    {
        var liked = model.Items.FirstOrDefault(item => item.IsLikePlaylist);
        Liked.CommandParameter = liked;
        LikedCount.DataContext = liked;
        var created = model.Items.Where(item => !item.IsLikePlaylist && item.Type == PlaylistType.Online &&
                                                item.UserPlaylistType == 0).ToArray();
        var collected = model.Items.Where(item => !item.IsLikePlaylist && (item.Type == PlaylistType.Album ||
                                                item.Type == PlaylistType.Online && item.UserPlaylistType != 0)).ToArray();
        Created.Content = created.Length > 0 ? $"自建 {created.Length}" : "自建歌单";
        Collected.Content = collected.Length > 0 ? $"收藏 {collected.Length}" : "收藏歌单";
        var showCreated = LibraryTabs.SelectedIndex == 0;
        EmptyTitle.Text = showCreated ? "还没有自建歌单" : "还没有收藏歌单或专辑";
        var playlists = showCreated ? created : collected;
        if (Playlists.ItemsSource is not PlaylistItem[] previous || !previous.SequenceEqual(playlists))
            Playlists.ItemsSource = playlists;
    }

    private async void OpenLiked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MyPlaylistsViewModel model || Shell is not { } shell)
            return;
        if (Liked.CommandParameter is not PlaylistItem && !shell.Profile.IsLoggedIn)
        {
            shell.Profile.OpenLoginCommand.Execute(null);
            return;
        }
        if (Liked.CommandParameter is not PlaylistItem)
        {
            var load = model.LoadAllPlaylistsCommand;
            await (load.ExecutionTask is { IsCompleted: false } pending ? pending : load.ExecuteAsync(null));
        }
        if (Liked.CommandParameter is not PlaylistItem liked || shell.Navigation.CurrentPage != model ||
            !model.OpenPlaylistCommand.CanExecute(liked))
            return;
        await model.OpenPlaylistCommand.ExecuteAsync(liked);
        if (sender == PlayLiked && model.SelectedPlaylist == liked && model.IsShowingSongs && model.SelectedPlaylistSongs.Count > 0)
            await shell.Player.ReplacePlaybackQueueAsync(model.SelectedPlaylistSongs.ToArray());
    }
}
