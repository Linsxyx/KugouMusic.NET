using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Extended;

public partial class MobileLocalMusicView : UserControl
{
    private bool _isBatchSelecting;
    private readonly HashSet<SongItem> _selectedBatchSongs = [];

    private MobileShellViewModel? Shell => this.FindAncestorOfType<MobileMainView>()?.Shell;
    private LocalMusicLibraryViewModel? ViewModel => DataContext as LocalMusicLibraryViewModel;

    public MobileLocalMusicView() => InitializeComponent();

    private void ToggleMobileViewMode_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
            vm.SelectedViewModeIndex = vm.IsGridViewMode ? 1 : 0;
    }

    private void OpenSourceManagerSheet_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || Shell is not { } shell)
            return;

        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(16, 8, 16, 24) };
        panel.Children.Add(new TextBlock
        {
            Text = "曲库源管理",
            FontSize = 18,
            FontWeight = FontWeight.Bold
        });

        var quickRow = new UniformGrid { Columns = 2, ColumnSpacing = 8 };
        var addFolderBtn = new Button { Classes = { "primary" }, Content = "添加文件夹", HorizontalAlignment = HorizontalAlignment.Stretch };
        addFolderBtn.Click += (_, _) =>
        {
            shell.ActionSheets.Close();
            vm.ImportLocalFolderCommand.Execute(null);
        };
        var addJfBtn = new Button { Classes = { "secondary" }, Content = "连接 Jellyfin", HorizontalAlignment = HorizontalAlignment.Stretch };
        addJfBtn.Click += (_, _) =>
        {
            shell.ActionSheets.Close();
            vm.ImportJellyfinLibraryCommand.Execute(null);
        };
        quickRow.Children.Add(addFolderBtn);
        quickRow.Children.Add(addJfBtn);
        panel.Children.Add(quickRow);

        var syncRow = new UniformGrid { Columns = 2, ColumnSpacing = 8 };
        var incBtn = new Button { Classes = { "secondary" }, Content = "增量同步全部", HorizontalAlignment = HorizontalAlignment.Stretch };
        incBtn.Click += (_, _) =>
        {
            shell.ActionSheets.Close();
            vm.RefreshLocalLibraryCommand.Execute(null);
        };
        var fullBtn = new Button { Classes = { "ghost" }, Content = "全量强制重扫", HorizontalAlignment = HorizontalAlignment.Stretch };
        fullBtn.Click += (_, _) =>
        {
            shell.ActionSheets.Close();
            vm.ForceFullRescanLocalLibraryCommand.Execute(null);
        };
        syncRow.Children.Add(incBtn);
        syncRow.Children.Add(fullBtn);
        panel.Children.Add(syncRow);

        if (vm.MissingTrackCount > 0)
        {
            var cleanBtn = new Button
            {
                Classes = { "secondary" },
                Content = $"清理失效记录（{vm.MissingTrackCount} 首）",
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            cleanBtn.Click += (_, _) =>
            {
                shell.ActionSheets.Close();
                vm.CleanMissingTracksCommand.Execute(null);
            };
            panel.Children.Add(cleanBtn);
        }

        if (vm.LibrarySources.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "尚未添加本地目录或 Jellyfin 媒体库。",
                Opacity = 0.65,
                Margin = new Thickness(0, 8)
            });
        }
        else
        {
            foreach (var src in vm.LibrarySources)
            {
                var card = new Border
                {
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(12, 10),
                    BorderThickness = new Thickness(1)
                };
                var row = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,Auto"), RowSpacing = 6 };
                var info = new StackPanel { Spacing = 2 };
                info.Children.Add(new TextBlock { Text = $"{src.Name} · {src.KindLabel}", FontWeight = FontWeight.SemiBold, FontSize = 14 });
                info.Children.Add(new TextBlock { Text = $"{src.StatusText} · {src.LastScanText}", FontSize = 12, Opacity = 0.7 });
                row.Children.Add(info);

                var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var syncOne = new Button { Classes = { "secondary" }, MinHeight = 34, Padding = new Thickness(10, 0), Content = "增量同步" };
                syncOne.Click += (_, _) =>
                {
                    shell.ActionSheets.Close();
                    vm.RefreshSingleSourceCommand.Execute(src);
                };
                var rescanOne = new Button { Classes = { "ghost" }, MinHeight = 34, Padding = new Thickness(10, 0), Content = "全量重扫" };
                rescanOne.Click += (_, _) =>
                {
                    shell.ActionSheets.Close();
                    vm.ForceRescanSingleSourceCommand.Execute(src);
                };
                var removeOne = new Button { Classes = { "ghost" }, MinHeight = 34, Padding = new Thickness(10, 0), Content = "移除" };
                removeOne.Click += (_, _) =>
                {
                    shell.ActionSheets.Close();
                    vm.RemoveSourceCommand.Execute(src);
                };
                btns.Children.Add(syncOne);
                btns.Children.Add(rescanOne);
                btns.Children.Add(removeOne);
                Grid.SetRow(btns, 1);
                row.Children.Add(btns);
                card.Child = row;
                panel.Children.Add(card);
            }
        }

        if (vm.ExcludedFolders.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"已排除子目录（{vm.ExcludedFolders.Count}）",
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 6, 0, 0)
            });
            foreach (var excluded in vm.ExcludedFolders)
            {
                var exRow = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 8 };
                exRow.Children.Add(new TextBlock
                {
                    Text = excluded.ExcludedPath,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var restoreBtn = new Button { Classes = { "secondary" }, MinHeight = 32, Padding = new Thickness(8, 0), Content = "恢复" };
                restoreBtn.Click += (_, _) =>
                {
                    shell.ActionSheets.Close();
                    vm.RestoreExcludedFolderCommand.Execute(excluded);
                };
                Grid.SetColumn(restoreBtn, 1);
                exRow.Children.Add(restoreBtn);
                panel.Children.Add(exRow);
            }
        }

        shell.ActionSheets.ShowSheet(
            new ScrollViewer { Content = panel },
            new VelaBottomSheetOptions { Detents = [VelaSheetDetent.Fraction(0.65), VelaSheetDetent.Fraction(0.9)] });
    }

    private void OpenSongSortSheet_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || Shell is not { } shell)
            return;

        var items = new List<VelaActionSheetItem>
        {
            new()
            {
                Title = vm.SongSortDescending ? "切换为升序 (A → Z)" : "切换为降序 (Z → A)",
                Subtitle = $"当前：{vm.SelectedSongSortOption.Label} · {vm.SongSortDirectionText}",
                OnClick = () => vm.ToggleSongSortDirectionCommand.Execute(null)
            }
        };

        foreach (var opt in vm.SongSortOptions)
        {
            var captured = opt;
            var selected = vm.SelectedSongSortOption.Field == captured.Field;
            items.Add(new VelaActionSheetItem
            {
                Title = selected ? $"✓ {captured.Label}" : captured.Label,
                OnClick = () => vm.SelectedSongSortOption = captured
            });
        }

        shell.ActionSheets.ShowActionSheet(items, new TextBlock { Text = "歌曲排序", FontSize = 17, FontWeight = FontWeight.Bold });
    }

    private void PlaylistMore_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: PlaylistItem playlist } ||
            ViewModel is not { } vm || Shell is not { } shell)
            return;

        var actions = new List<VelaActionSheetItem>
        {
            new() { Title = "播放歌单", OnClick = () => vm.PlayPlaylistCommand.Execute(playlist) },
            new() { Title = "编辑名称", OnClick = () => vm.EditLocalPlaylistCommand.Execute(playlist) },
            new()
            {
                Title = "添加音频文件",
                OnClick = async () =>
                {
                    await vm.OpenPlaylistCommand.ExecuteAsync(playlist);
                    await vm.AddLocalFilesCommand.ExecuteAsync(null);
                }
            },
            new()
            {
                Title = "删除歌单",
                Subtitle = "仅删除歌单记录，不删除磁盘原文件",
                IsDestructive = true,
                OnClick = () => vm.DeleteLocalPlaylistCommand.Execute(playlist)
            }
        };

        shell.ActionSheets.ShowActionSheet(actions, new TextBlock { Text = playlist.Name, FontSize = 17, FontWeight = FontWeight.Bold });
    }

    private void FolderMore_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: LocalFolderItem folder } ||
            ViewModel is not { } vm || Shell is not { } shell)
            return;

        var actions = new List<VelaActionSheetItem>
        {
            new() { Title = "播放该目录全部曲目", OnClick = () => vm.PlayFolderCommand.Execute(folder) },
            new() { Title = "增量刷新所属源", OnClick = () => vm.RefreshFolderSourceCommand.Execute(folder) },
            new()
            {
                Title = "排除此子目录（加入黑名单）",
                Subtitle = "可在「源管理」中随时恢复",
                IsDestructive = true,
                OnClick = () => vm.ExcludeFolderCommand.Execute(folder)
            }
        };

        shell.ActionSheets.ShowActionSheet(actions, new TextBlock { Text = folder.DisplayName, FontSize = 17, FontWeight = FontWeight.Bold });
    }

    private void SongMore_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SongItem song } && Shell is { } shell)
            shell.ShowSongActionsCommand.Execute(song);
    }

    private void SongRow_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: SongItem song } || ViewModel is not { } vm)
            return;

        if (_isBatchSelecting)
        {
            if (!_selectedBatchSongs.Remove(song))
                _selectedBatchSongs.Add(song);
            BatchCountText.Text = $"已选 {_selectedBatchSongs.Count} 首";
            return;
        }

        vm.PlayLibrarySongCommand.Execute(song);
    }

    private void ToggleBatchSelection_OnClick(object? sender, RoutedEventArgs e)
    {
        _isBatchSelecting = !_isBatchSelecting;
        _selectedBatchSongs.Clear();
        BatchActionBar.IsVisible = _isBatchSelecting;
        BatchCountText.Text = "已选 0 首";
        BatchToggleBtn.Content = _isBatchSelecting ? "退出" : "多选";
    }

    private void BatchAddToNext_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || _selectedBatchSongs.Count == 0)
            return;

        foreach (var song in _selectedBatchSongs)
            vm.AddSongToNextCommand.Execute(song);

        ToggleBatchSelection_OnClick(sender, e);
    }

    private async void BatchAddToPlaylist_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || _selectedBatchSongs.Count == 0)
            return;

        var chosen = _selectedBatchSongs.ToList();
        ToggleBatchSelection_OnClick(sender, e);
        await vm.AddSongsToLocalPlaylistAsync(chosen);
    }

    private void OnAlbumsAzSelected(string bucket)
    {
        if (ViewModel is not { } vm)
            return;

        var target = vm.Albums.FirstOrDefault(a => string.Equals(a.SortBucket, bucket, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return;

        if (vm.IsListViewMode)
        {
            MobileAlbumsListBox.ScrollIntoView(target);
        }
        else
        {
            var idx = vm.Albums.IndexOf(target);
            if (idx >= 0)
                MobileAlbumsGridScroll.Offset = new Vector(0, (idx / 2) * 195);
        }
    }

    private void OnArtistsAzSelected(string bucket)
    {
        if (ViewModel is not { } vm)
            return;

        var target = vm.Artists.FirstOrDefault(a => string.Equals(a.SortBucket, bucket, StringComparison.OrdinalIgnoreCase));
        if (target is not null)
            MobileArtistsListBox.ScrollIntoView(target);
    }

    private void OnSongsAzSelected(string bucket)
    {
        if (ViewModel is not { } vm)
            return;

        var target = vm.LibrarySongs.FirstOrDefault(s => string.Equals(s.SortBucket, bucket, StringComparison.OrdinalIgnoreCase));
        if (target is not null)
            MobileSongsListBox.ScrollIntoView(target);
    }
}
