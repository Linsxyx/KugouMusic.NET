using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Views;

public partial class LocalMusicLibraryView : UserControl
{
    private VelaContextMenu? _playlistContextMenu;

    public LocalMusicLibraryView()
    {
        InitializeComponent();
    }

    private void PlaylistItem_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control target ||
            target.DataContext is not PlaylistItem item ||
            DataContext is not LocalMusicLibraryViewModel viewModel)
        {
            return;
        }

        var menu = EnsurePlaylistContextMenu();
        PopulatePlaylistContextMenu(menu, viewModel, item);
        menu.ShowAt(target, showAtPointer: e.TryGetPosition(target, out _));
        e.Handled = true;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _playlistContextMenu?.Close();
        _playlistContextMenu?.Items.Clear();
        _playlistContextMenu = null;
        base.OnDetachedFromVisualTree(e);
    }

    private VelaContextMenu EnsurePlaylistContextMenu()
    {
        _playlistContextMenu?.Close();
        _playlistContextMenu = new VelaContextMenu
        {
            MenuMinWidth = 172
        };
        return _playlistContextMenu;
    }

    private static void PopulatePlaylistContextMenu(
        VelaContextMenu menu,
        LocalMusicLibraryViewModel viewModel,
        PlaylistItem item)
    {
        menu.Items.Clear();
        menu.Items.Add(new VelaMenuItem
        {
            Header = "播放歌单",
            Icon = KugouIcons.Play,
            Command = viewModel.PlayPlaylistCommand,
            CommandParameter = item
        });
        menu.Items.Add(new VelaMenuItem
        {
            Header = "编辑...",
            Icon = KugouIcons.Edit,
            Command = viewModel.EditLocalPlaylistCommand,
            CommandParameter = item
        });
        menu.Items.Add(new VelaMenuItem { IsSeparator = true });
        menu.Items.Add(new VelaMenuItem
        {
            Header = "删除",
            Icon = KugouIcons.Trash,
            IsDestructive = true,
            Command = viewModel.DeleteLocalPlaylistCommand,
            CommandParameter = item
        });
    }
}
