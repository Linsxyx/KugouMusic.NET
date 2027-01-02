using System.Windows.Input;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KugouAvaloniaPlayer.Controls;

public partial class SongListItemControl : UserControl
{
    public static readonly StyledProperty<ICommand?> PlayCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(PlayCommand));

    public static readonly StyledProperty<ICommand?> AddToNextCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(AddToNextCommand));

    public static readonly StyledProperty<ICommand?> ShowPlaylistDialogCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(ShowPlaylistDialogCommand));

    public static readonly StyledProperty<ICommand?> ViewSingerCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(ViewSingerCommand));

    public static readonly StyledProperty<ICommand?> ViewAlbumCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(ViewAlbumCommand));

    public static readonly StyledProperty<ICommand?> RemoveFromPlaylistCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(RemoveFromPlaylistCommand));

    public static readonly StyledProperty<ICommand?> SetLocalCoverCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(SetLocalCoverCommand));

    public static readonly StyledProperty<ICommand?> SearchLocalPlaylistsCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(SearchLocalPlaylistsCommand));

    public static readonly StyledProperty<ICommand?> MatchLocalLyricsCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(MatchLocalLyricsCommand));

    /// <summary>设置后菜单末尾显示「从播放历史删除」（仅播放历史页使用）。</summary>
    public static readonly StyledProperty<ICommand?> RemoveFromHistoryCommandProperty =
        AvaloniaProperty.Register<SongListItemControl, ICommand?>(nameof(RemoveFromHistoryCommand));

    private const double AlbumColumnMinWidth = 560;

    private VelaContextMenu? _contextMenu;
    private VelaContextMenu? _moreMenu;
    private bool _albumVisible = true;

    public SongListItemControl()
    {
        InitializeComponent();
        SizeChanged += OnControlSizeChanged;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        // Recycled ListBoxItem containers swap DataContext without detaching; close any stale row menus.
        CloseRowMenus();
    }

    private void OnControlSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var showAlbum = e.NewSize.Width >= AlbumColumnMinWidth;
        if (showAlbum == _albumVisible)
            return;

        _albumVisible = showAlbum;
        RowGrid.ColumnDefinitions[2].Width = showAlbum ? new GridLength(160) : new GridLength(0);
        AlbumText.IsVisible = showAlbum;
    }

    public ICommand? PlayCommand
    {
        get => GetValue(PlayCommandProperty);
        set => SetValue(PlayCommandProperty, value);
    }

    public ICommand? AddToNextCommand
    {
        get => GetValue(AddToNextCommandProperty);
        set => SetValue(AddToNextCommandProperty, value);
    }

    public ICommand? ShowPlaylistDialogCommand
    {
        get => GetValue(ShowPlaylistDialogCommandProperty);
        set => SetValue(ShowPlaylistDialogCommandProperty, value);
    }

    public ICommand? ViewSingerCommand
    {
        get => GetValue(ViewSingerCommandProperty);
        set => SetValue(ViewSingerCommandProperty, value);
    }

    public ICommand? ViewAlbumCommand
    {
        get => GetValue(ViewAlbumCommandProperty);
        set => SetValue(ViewAlbumCommandProperty, value);
    }

    public ICommand? RemoveFromPlaylistCommand
    {
        get => GetValue(RemoveFromPlaylistCommandProperty);
        set => SetValue(RemoveFromPlaylistCommandProperty, value);
    }

    public ICommand? SetLocalCoverCommand
    {
        get => GetValue(SetLocalCoverCommandProperty);
        set => SetValue(SetLocalCoverCommandProperty, value);
    }

    public ICommand? SearchLocalPlaylistsCommand
    {
        get => GetValue(SearchLocalPlaylistsCommandProperty);
        set => SetValue(SearchLocalPlaylistsCommandProperty, value);
    }

    public ICommand? MatchLocalLyricsCommand
    {
        get => GetValue(MatchLocalLyricsCommandProperty);
        set => SetValue(MatchLocalLyricsCommandProperty, value);
    }

    public ICommand? RemoveFromHistoryCommand
    {
        get => GetValue(RemoveFromHistoryCommandProperty);
        set => SetValue(RemoveFromHistoryCommandProperty, value);
    }

    private void MoreButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control)
            return;

        var menu = EnsureMoreMenu();
        PopulateMenu(menu, includePlaylistSpecificItems: true);
        menu.ShowAt(control, showAtPointer: false);
    }

    private void ItemShell_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var menu = EnsureContextMenu();
        PopulateMenu(menu, includePlaylistSpecificItems: true);
        menu.ShowAt(ItemShell, showAtPointer: e.TryGetPosition(ItemShell, out _));
        e.Handled = true;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CloseRowMenus();
        base.OnDetachedFromVisualTree(e);
    }

    private void CloseRowMenus()
    {
        _moreMenu?.Close();
        _moreMenu?.Items.Clear();
        _moreMenu = null;
        _contextMenu?.Close();
        _contextMenu?.Items.Clear();
        _contextMenu = null;
    }

    private VelaContextMenu EnsureMoreMenu()
    {
        _moreMenu?.Close();
        _moreMenu = new VelaContextMenu
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            MenuMinWidth = 196
        };
        return _moreMenu;
    }

    private VelaContextMenu EnsureContextMenu()
    {
        _contextMenu?.Close();
        _contextMenu = new VelaContextMenu
        {
            MenuMinWidth = 196
        };
        return _contextMenu;
    }

    private void PopulateMenu(VelaContextMenu menu, bool includePlaylistSpecificItems)
    {
        menu.Items.Clear();

        if (DataContext is not SongItem song)
            return;

        if (CreateSingerMenuItem(song) is { } singerItem)
            menu.Items.Add(singerItem);

        if (CreateAlbumMenuItem(song) is { } albumItem)
            menu.Items.Add(albumItem);

        menu.Items.Add(new VelaMenuItem
        {
            Header = "下一首播放",
            Icon = KugouIcons.QueueNext,
            Command = AddToNextCommand,
            CommandParameter = song
        });

        if (song.LocalFilePath is null)
        {
            menu.Items.Add(new VelaMenuItem
            {
                Header = "添加到歌单",
                Icon = KugouIcons.PlaylistAdd,
                Command = ShowPlaylistDialogCommand,
                CommandParameter = song
            });
        }
        else
        {
            if (File.Exists(song.LocalFilePath))
            {
                menu.Items.Add(new VelaMenuItem
                {
                    Header = "匹配歌词...",
                    Icon = KugouIcons.Lyrics,
                    Command = MatchLocalLyricsCommand,
                    CommandParameter = song
                });
            }

            menu.Items.Add(new VelaMenuItem
            {
                Header = "查找所在歌单",
                Icon = KugouIcons.Search,
                Command = SearchLocalPlaylistsCommand,
                CommandParameter = song
            });
        }

        if (!includePlaylistSpecificItems)
            return;

        if (RemoveFromHistoryCommand != null)
        {
            menu.Items.Add(new VelaMenuItem { IsSeparator = true });
            menu.Items.Add(new VelaMenuItem
            {
                Header = "从播放历史删除",
                Icon = KugouIcons.Trash,
                IsDestructive = true,
                Command = RemoveFromHistoryCommand,
                CommandParameter = song
            });
            return;
        }

        var playlistsViewModel = FindPlaylistsViewModel();
        var localMusicLibraryViewModel = FindLocalMusicLibraryViewModel();
        if (localMusicLibraryViewModel != null && song.LocalTrackId > 0)
        {
            menu.Items.Add(new VelaMenuItem
            {
                Header = "加入本地自建歌单...",
                Icon = KugouIcons.PlaylistAdd,
                Command = localMusicLibraryViewModel.AddSongToLocalPlaylistCommand,
                CommandParameter = song
            });

            menu.Items.Add(new VelaMenuItem
            {
                Header = "查看音频规格信息",
                Icon = KugouIcons.NavMusic,
                Command = localMusicLibraryViewModel.ShowTrackAudioInfoCommand,
                CommandParameter = song
            });

            if (!song.IsJellyfinTrack)
            {
                menu.Items.Add(new VelaMenuItem
                {
                    Header = "设置歌曲封面",
                    Icon = KugouIcons.Image,
                    Command = SetLocalCoverCommand ?? localMusicLibraryViewModel.SetLocalSongCoverCommand,
                    CommandParameter = song
                });
            }

            if (localMusicLibraryViewModel.CanRemoveSongFromSelectedPlaylist && RemoveFromPlaylistCommand != null)
            {
                menu.Items.Add(new VelaMenuItem { IsSeparator = true });
                menu.Items.Add(new VelaMenuItem
                {
                    Header = "从歌单移除",
                    Icon = KugouIcons.Trash,
                    IsDestructive = true,
                    Command = RemoveFromPlaylistCommand,
                    CommandParameter = song
                });
            }
        }
        else if (playlistsViewModel?.IsOnlinePlaylist == true)
        {
            menu.Items.Add(new VelaMenuItem { IsSeparator = true });
            menu.Items.Add(new VelaMenuItem
            {
                Header = "从歌单移除",
                Icon = KugouIcons.Trash,
                IsDestructive = true,
                Command = RemoveFromPlaylistCommand,
                CommandParameter = song
            });
        }
    }

    private VelaMenuItem? CreateSingerMenuItem(SongItem song)
    {
        if (song.Singers.Count == 0)
            return null;

        if (song.Singers.Count == 1)
        {
            var only = song.Singers[0];
            var name = string.IsNullOrWhiteSpace(only.Name) ? "未知歌手" : only.Name;
            return new VelaMenuItem
            {
                Header = $"查看歌手：{name}",
                Icon = KugouIcons.Singer,
                Command = ViewSingerCommand,
                CommandParameter = only
            };
        }

        var singerMenuItem = new VelaMenuItem
        {
            Header = "查看歌手",
            Icon = KugouIcons.Singer
        };

        foreach (var singer in song.Singers)
        {
            singerMenuItem.Items.Add(new VelaMenuItem
            {
                Header = string.IsNullOrWhiteSpace(singer.Name) ? "未知歌手" : singer.Name,
                Icon = KugouIcons.Singer,
                Command = ViewSingerCommand,
                CommandParameter = singer
            });
        }

        return singerMenuItem;
    }

    private VelaMenuItem? CreateAlbumMenuItem(SongItem song)
    {
        if (ViewAlbumCommand is null || !SongInteractionService.TryResolveOnlineAlbumId(song, out var albumId))
            return null;

        if (FindActiveAlbumId() == albumId)
            return null;

        var albumName = song.AlbumName?.Trim();
        return new VelaMenuItem
        {
            Header = string.IsNullOrWhiteSpace(albumName) ? "查看专辑" : $"查看专辑：{albumName}",
            Icon = KugouIcons.Album,
            Command = ViewAlbumCommand,
            CommandParameter = song
        };
    }

    private long FindActiveAlbumId()
    {
        foreach (var ancestor in this.GetVisualAncestors())
        {
            if (ancestor is Control { DataContext: IActiveAlbumPage { ActiveAlbumId: > 0 } albumPage })
                return albumPage.ActiveAlbumId;
        }

        return 0;
    }

    private MyPlaylistsViewModel? FindPlaylistsViewModel()
    {
        foreach (var ancestor in this.GetVisualAncestors())
        {
            if (ancestor is Control { DataContext: MyPlaylistsViewModel viewModel })
                return viewModel;
        }

        return null;
    }

    private LocalMusicLibraryViewModel? FindLocalMusicLibraryViewModel()
    {
        foreach (var ancestor in this.GetVisualAncestors())
        {
            if (ancestor is Control { DataContext: LocalMusicLibraryViewModel viewModel })
                return viewModel;
        }

        return null;
    }
}
