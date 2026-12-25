using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileLibraryView : UserControl
{
    private LocalMusicLibraryViewModel? _localMusic;
    private MobileShellViewModel? Shell => this.FindAncestorOfType<MobileMainView>()?.Shell;

    public MobileLibraryView()
    {
        InitializeComponent();
        this.Observe<MyPlaylistsViewModel>(model => model.Items, RefreshPlaylists);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ConnectLocalMusic(Shell?.Profile.LocalMusic);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ConnectLocalMusic(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void ConnectLocalMusic(LocalMusicLibraryViewModel? local)
    {
        if (ReferenceEquals(_localMusic, local))
        {
            UpdateLocalBreakdown();
            return;
        }
        if (_localMusic is not null)
            _localMusic.PropertyChanged -= OnLocalMusicChanged;
        _localMusic = local;
        if (_localMusic is not null)
            _localMusic.PropertyChanged += OnLocalMusicChanged;
        UpdateLocalBreakdown();
    }

    private void OnLocalMusicChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LocalMusicLibraryViewModel.TotalTrackCount)
            or nameof(LocalMusicLibraryViewModel.TotalPlaylistCount)
            or nameof(LocalMusicLibraryViewModel.FolderPlaylistCount)
            or nameof(LocalMusicLibraryViewModel.JellyfinPlaylistCount)
            or nameof(LocalMusicLibraryViewModel.ManualPlaylistCount))
            UpdateLocalBreakdown();
    }

    private void UpdateLocalBreakdown()
    {
        if (_localMusic is null)
        {
            LocalBreakdown.Text = "导入本地与 Jellyfin";
            return;
        }

        var localCount = _localMusic.FolderPlaylistCount + _localMusic.ManualPlaylistCount;
        var jellyfinCount = _localMusic.JellyfinPlaylistCount;
        LocalBreakdown.Text = (localCount, jellyfinCount) switch
        {
            (> 0, > 0) => $"本地 {localCount} · Jellyfin {jellyfinCount}",
            (0, > 0) => $"Jellyfin {jellyfinCount} 个歌单",
            (> 0, 0) => $"本地 {localCount} 个歌单",
            _ => _localMusic.TotalPlaylistCount > 0 ? $"{_localMusic.TotalPlaylistCount} 个歌单" : "导入本地与 Jellyfin"
        };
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
        LikedBackCover.DataContext = liked;
        var created = model.Items.Where(item => !item.IsLikePlaylist && item.Type == PlaylistType.Online &&
                                                item.UserPlaylistType == 0).ToArray();
        var collected = model.Items.Where(item => !item.IsLikePlaylist && item.Type == PlaylistType.Online &&
                                                  item.UserPlaylistType != 0).ToArray();
        var albums = model.Items.Where(item => !item.IsLikePlaylist && item.Type == PlaylistType.Album).ToArray();

        Created.Content = created.Length > 0 ? $"自建 {created.Length}" : "自建";
        Collected.Content = collected.Length > 0 ? $"收藏 {collected.Length}" : "收藏";
        Albums.Content = albums.Length > 0 ? $"专辑 {albums.Length}" : "专辑";

        var index = LibraryTabs.SelectedIndex;
        (EmptyTitle.Text, EmptySubtitle.Text) = index switch
        {
            1 => ("还没有收藏歌单", "去发现页挑几张合拍的歌单收进曲库"),
            2 => ("还没有收藏专辑", "在歌手或搜索页收藏喜欢的专辑"),
            _ => ("还没有自建歌单", "把喜欢的曲风和心情整理成专属歌单")
        };

        var playlists = index switch
        {
            1 => collected,
            2 => albums,
            _ => created
        };
        if (Playlists.ItemsSource is not PlaylistItem[] previous || !previous.SequenceEqual(playlists))
            Playlists.ItemsSource = playlists;
    }

    private async void OpenLiked(object? sender, RoutedEventArgs e)
    {
        try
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
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "打开或播放我喜欢歌单失败");
        }
    }
}
