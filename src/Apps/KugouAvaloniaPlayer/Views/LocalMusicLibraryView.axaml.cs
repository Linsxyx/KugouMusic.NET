using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Views;

public partial class LocalMusicLibraryView : UserControl
{
    private VelaContextMenu? _contextMenu;
    private LocalMusicLibraryViewModel? _attachedViewModel;

    public LocalMusicLibraryView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachViewModel(DataContext as LocalMusicLibraryViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachViewModel(DataContext as LocalMusicLibraryViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AttachViewModel(null);
        _contextMenu?.Close();
        _contextMenu?.Items.Clear();
        _contextMenu = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachViewModel(LocalMusicLibraryViewModel? viewModel)
    {
        if (ReferenceEquals(_attachedViewModel, viewModel))
            return;

        if (_attachedViewModel is not null)
        {
            _attachedViewModel.AudioInfoRequested -= OnAudioInfoRequested;
            _attachedViewModel.SourceManagerRequested -= OnSourceManagerRequested;
        }

        _attachedViewModel = viewModel;
        if (_attachedViewModel is not null)
        {
            _attachedViewModel.AudioInfoRequested += OnAudioInfoRequested;
            _attachedViewModel.SourceManagerRequested += OnSourceManagerRequested;
        }
    }

    private IKugouDialogManager? ResolveDialogManager()
    {
        var window = this.FindAncestorOfType<KugouWindow>();
        return (window?.DataContext as MainWindowViewModel)?.DialogManager;
    }

    private void OnAudioInfoRequested(SongItem song)
    {
        if (ResolveDialogManager() is { } dialogManager)
            LocalLibraryDesktopDialogs.ShowAudioSpecDialog(dialogManager, song);
    }

    private void OnSourceManagerRequested()
    {
        if (_attachedViewModel is not null && ResolveDialogManager() is { } dialogManager)
            LocalLibraryDesktopDialogs.ShowSourceManagerDialog(dialogManager, _attachedViewModel);
    }

    private void HybridAlbumRow_OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: LocalAlbumItem album } &&
            _attachedViewModel is not null &&
            !album.TracksLoaded)
        {
            _ = _attachedViewModel.EnsureAlbumInlineTracksAsync(album);
        }
    }

    private void AlbumAzJump_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string bucket } || _attachedViewModel is null)
            return;

        var target = _attachedViewModel.Albums.FirstOrDefault(a =>
            string.Equals(a.SortBucket, bucket, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return;

        if (_attachedViewModel.IsAlbumListView)
            AlbumListBox?.ScrollIntoView(target);
        else if (_attachedViewModel.IsAlbumHybridView)
            AlbumHybridListBox?.ScrollIntoView(target);
        else if (AlbumGridScroll is not null)
        {
            var idx = _attachedViewModel.Albums.IndexOf(target);
            if (idx >= 0)
            {
                var columns = Math.Max(1, (int)(AlbumGridScroll.Bounds.Width / 198));
                var row = idx / columns;
                AlbumGridScroll.Offset = new Vector(0, row * 258);
            }
        }
    }

    private void ArtistAzJump_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string bucket } || _attachedViewModel is null)
            return;

        var target = _attachedViewModel.Artists.FirstOrDefault(a =>
            string.Equals(a.SortBucket, bucket, StringComparison.OrdinalIgnoreCase));
        if (target is not null)
            ArtistListBox?.ScrollIntoView(target);
    }

    private void AlbumItem_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control target ||
            target.DataContext is not LocalAlbumItem album ||
            DataContext is not LocalMusicLibraryViewModel viewModel)
        {
            return;
        }

        var menu = EnsureContextMenu();
        menu.Items.Add(new VelaMenuItem
        {
            Header = "播放专辑",
            Icon = KugouIcons.Play,
            Command = viewModel.PlayAlbumCommand,
            CommandParameter = album
        });
        menu.Items.Add(new VelaMenuItem
        {
            Header = "加入本地自建歌单...",
            Icon = KugouIcons.PlaylistAdd,
            Command = viewModel.AddAlbumToLocalPlaylistCommand,
            CommandParameter = album
        });
        menu.ShowAt(target, showAtPointer: e.TryGetPosition(target, out _));
        e.Handled = true;
    }

    private void FolderItem_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control target ||
            target.DataContext is not LocalFolderItem folder ||
            DataContext is not LocalMusicLibraryViewModel viewModel)
        {
            return;
        }

        var menu = EnsureContextMenu();
        menu.Items.Add(new VelaMenuItem
        {
            Header = "播放该目录",
            Icon = KugouIcons.Play,
            Command = viewModel.PlayFolderCommand,
            CommandParameter = folder
        });
        menu.Items.Add(new VelaMenuItem
        {
            Header = "刷新所属源",
            Icon = KugouIcons.Refresh,
            Command = viewModel.RefreshFolderSourceCommand,
            CommandParameter = folder
        });
        menu.Items.Add(new VelaMenuItem { IsSeparator = true });
        menu.Items.Add(new VelaMenuItem
        {
            Header = "排除此子目录（加入黑名单）",
            Icon = KugouIcons.Trash,
            IsDestructive = true,
            Command = viewModel.ExcludeFolderCommand,
            CommandParameter = folder
        });
        menu.ShowAt(target, showAtPointer: e.TryGetPosition(target, out _));
        e.Handled = true;
    }

    private void PlaylistItem_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control target ||
            target.DataContext is not PlaylistItem item ||
            DataContext is not LocalMusicLibraryViewModel viewModel)
        {
            return;
        }

        var menu = EnsureContextMenu();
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
        menu.ShowAt(target, showAtPointer: e.TryGetPosition(target, out _));
        e.Handled = true;
    }

    private VelaContextMenu EnsureContextMenu()
    {
        _contextMenu?.Close();
        _contextMenu = new VelaContextMenu { MenuMinWidth = 188 };
        return _contextMenu;
    }
}
