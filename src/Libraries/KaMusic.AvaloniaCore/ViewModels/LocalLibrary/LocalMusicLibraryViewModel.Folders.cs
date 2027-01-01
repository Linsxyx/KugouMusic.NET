using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.Services;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class LocalMusicLibraryViewModel
{
    public AvaloniaList<LocalFolderItem> Folders { get; } = new();
    public AvaloniaList<SongItem> CurrentFolderSongs { get; } = new();
    public AvaloniaList<LocalFolderBreadcrumbItem> FolderBreadcrumbs { get; } = new();
    public AvaloniaList<LocalExcludedFolderItem> ExcludedFolders { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFolderTreeMode))]
    [NotifyPropertyChangedFor(nameof(IsFolderFlatMode))]
    [NotifyPropertyChangedFor(nameof(FolderBrowseModeIndex))]
    public partial LocalFolderBrowseMode FolderBrowseMode { get; set; } = LocalFolderBrowseMode.Tree;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanNavigateFolderUp))]
    public partial string? CurrentFolderPath { get; set; }

    [ObservableProperty]
    public partial long? CurrentFolderSourceId { get; set; }

    [ObservableProperty]
    public partial bool HasFolders { get; set; }

    [ObservableProperty]
    public partial bool HasCurrentFolderSongs { get; set; }

    [ObservableProperty]
    public partial bool HasExcludedFolders { get; set; }

    public bool IsFolderTreeMode => FolderBrowseMode == LocalFolderBrowseMode.Tree;
    public bool IsFolderFlatMode => FolderBrowseMode == LocalFolderBrowseMode.Flat;
    public bool CanNavigateFolderUp => IsFolderTreeMode && !string.IsNullOrWhiteSpace(CurrentFolderPath);

    public int FolderBrowseModeIndex
    {
        get => (int)FolderBrowseMode;
        set
        {
            var next = value == 1 ? LocalFolderBrowseMode.Flat : LocalFolderBrowseMode.Tree;
            if (FolderBrowseMode == next)
                return;
            FolderBrowseMode = next;
        }
    }

    partial void OnFolderBrowseModeChanged(LocalFolderBrowseMode value)
    {
        if (_suppressReload)
            return;

        if (SettingsManager.Settings.LocalLibraryFolderBrowseMode != value)
        {
            SettingsManager.Settings.LocalLibraryFolderBrowseMode = value;
            SettingsManager.Save();
        }

        if (value == LocalFolderBrowseMode.Flat)
        {
            CurrentFolderPath = null;
            CurrentFolderSourceId = null;
        }

        _ = LoadFoldersAsync();
    }

    private async Task LoadFoldersAsync()
    {
        RebuildExcludedFoldersList();

        var nodes = await _localMusicLibraryService.GetFoldersAsync(
            FolderBrowseMode,
            parentPath: IsFolderTreeMode ? CurrentFolderPath : null,
            sourceId: IsFolderTreeMode ? CurrentFolderSourceId : null);

        Folders.Clear();
        Folders.AddRange(nodes.Select(n => new LocalFolderItem(n, GetImageSourceOrDefault(n.CoverPath, DefaultCover))));
        HasFolders = Folders.Count > 0;

        RebuildFolderBreadcrumbs();

        CurrentFolderSongs.Clear();
        if (IsFolderTreeMode && !string.IsNullOrWhiteSpace(CurrentFolderPath))
        {
            var directTracks = await _localMusicLibraryService.GetFolderTracksAsync(CurrentFolderPath, includeSubfolders: false);
            CurrentFolderSongs.AddRange(directTracks.Select(ToSongItem));
        }

        HasCurrentFolderSongs = CurrentFolderSongs.Count > 0;
    }

    [RelayCommand]
    private async Task OpenFolder(LocalFolderItem? folder)
    {
        if (folder is null)
            return;

        if (IsFolderTreeMode)
        {
            CurrentFolderPath = folder.FolderPath;
            CurrentFolderSourceId = folder.SourceId;
            await LoadFoldersAsync();
            return;
        }

        // 平铺模式点击叶子目录直接打开其曲目详情页
        var tracks = await _localMusicLibraryService.GetFolderTracksAsync(folder.FolderPath, includeSubfolders: false);
        var songs = tracks.Select(ToSongItem).ToList();

        SelectedAlbum = null;
        HasMultipleDiscs = false;
        SelectedArtistDetail = null;
        IsShowingArtistDetail = false;
        SelectedAlbumDiscGroups.Clear();
        CurrentDetailKind = LocalDetailKind.Folder;
        SelectedPlaylist = new PlaylistItem
        {
            Id = $"folder:{folder.FolderPath}",
            Name = folder.DisplayName,
            Subtitle = $"{folder.RelativePath} · {songs.Count} 首",
            Count = songs.Count,
            Cover = folder.Cover,
            Type = Models.PlaylistType.Local,
            LocalKind = LocalMusicLibraryService.PlaylistKindImportedFolder
        };

        _selectedPlaylistSongsDefaultOrder.Clear();
        _selectedPlaylistSongsDefaultOrder.AddRange(songs);
        SelectedPlaylistSongs.Clear();
        SelectedPlaylistSongs.AddRange(songs);
        IsShowingSongs = true;
    }

    [RelayCommand]
    private async Task NavigateFolderBreadcrumb(LocalFolderBreadcrumbItem? crumb)
    {
        if (crumb is null)
            return;

        CurrentFolderPath = crumb.Path;
        CurrentFolderSourceId = crumb.SourceId;
        await LoadFoldersAsync();
    }

    [RelayCommand]
    private async Task NavigateFolderUp()
    {
        if (FolderBreadcrumbs.Count <= 1)
        {
            CurrentFolderPath = null;
            CurrentFolderSourceId = null;
            await LoadFoldersAsync();
            return;
        }

        var parent = FolderBreadcrumbs[^2];
        await NavigateFolderBreadcrumb(parent);
    }

    [RelayCommand]
    private async Task PlayFolder(LocalFolderItem? folder)
    {
        if (folder is null)
            return;

        var tracks = await _localMusicLibraryService.GetFolderTracksAsync(folder.FolderPath, includeSubfolders: true);
        if (tracks.Count == 0)
            return;

        await _playbackCommands.PlayCollectionAsync(tracks.Select(ToSongItem).ToList());
    }

    [RelayCommand]
    private async Task PlayCurrentFolderTracks()
    {
        if (string.IsNullOrWhiteSpace(CurrentFolderPath))
            return;

        var tracks = await _localMusicLibraryService.GetFolderTracksAsync(CurrentFolderPath, includeSubfolders: true);
        if (tracks.Count == 0)
            return;

        await _playbackCommands.PlayCollectionAsync(tracks.Select(ToSongItem).ToList());
    }

    [RelayCommand]
    private async Task PlayFolderSong(SongItem? song)
    {
        if (song is null)
            return;

        await _playbackCommands.PlayAsync(song, CurrentFolderSongs.ToList());
    }

    [RelayCommand]
    private async Task RefreshFolderSource(LocalFolderItem? folder)
    {
        if (folder is null)
            return;

        var source = LibrarySources.FirstOrDefault(s => s.Id == folder.SourceId);
        if (source is not null)
            await RefreshSingleSource(source);
    }

    [RelayCommand]
    private async Task ExcludeFolder(LocalFolderItem? folder)
    {
        if (folder is null)
            return;

        var source = LibrarySources.FirstOrDefault(s => s.Id == folder.SourceId);
        if (source is null)
            return;

        // 禁止排除根目录本身（移除根目录请走源管理）
        if (string.Equals(
                folder.FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/'),
                source.RootRef.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/'),
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            _toastManager.CreateToast()
                .OfType(NotificationType.Warning)
                .WithTitle("无法排除根目录")
                .WithContent("如需移除整个导入目录，请前往「源管理」将其移除。")
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
            return;
        }

        var next = source.ExcludedSubpaths.ToList();
        next.Add(folder.FolderPath);
        await _localMusicLibraryService.UpdateSourceExclusionsAsync(source.Id, next);
        await LoadLocalLibraryAsync();

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("已加入排除黑名单")
            .WithContent($"已排除子目录「{folder.DisplayName}」，可在文件夹黑名单中随时恢复。")
            .Dismiss().After(TimeSpan.FromSeconds(4))
            .Dismiss().ByClicking()
            .Queue();
    }

    [RelayCommand]
    private async Task RestoreExcludedFolder(LocalExcludedFolderItem? item)
    {
        if (item is null)
            return;

        var source = LibrarySources.FirstOrDefault(s => s.Id == item.SourceId);
        if (source is null)
            return;

        var next = source.ExcludedSubpaths
            .Where(p => !string.Equals(p, item.ExcludedPath, StringComparison.OrdinalIgnoreCase))
            .ToList();

        await _localMusicLibraryService.UpdateSourceExclusionsAsync(source.Id, next);
        await LoadLocalLibraryAsync();

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("已恢复目录")
            .WithContent($"已恢复扫描「{item.ExcludedPath}」")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    private void RebuildExcludedFoldersList()
    {
        ExcludedFolders.Clear();
        foreach (var src in LibrarySources)
        {
            foreach (var excluded in src.ExcludedSubpaths)
                ExcludedFolders.Add(new LocalExcludedFolderItem(src.Id, src.Name, excluded));
        }

        HasExcludedFolders = ExcludedFolders.Count > 0;
    }

    private void RebuildFolderBreadcrumbs()
    {
        FolderBreadcrumbs.Clear();
        FolderBreadcrumbs.Add(new LocalFolderBreadcrumbItem("全部根目录", null, null));

        if (!IsFolderTreeMode || string.IsNullOrWhiteSpace(CurrentFolderPath) || CurrentFolderSourceId is null)
            return;

        var source = LibrarySources.FirstOrDefault(s => s.Id == CurrentFolderSourceId.Value);
        if (source is null)
            return;

        var normRoot = source.RootRef.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/');
        var normCurr = CurrentFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/');
        FolderBreadcrumbs.Add(new LocalFolderBreadcrumbItem(source.Name, normRoot, source.Id));

        if (normCurr.Equals(normRoot, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return;

        if (normCurr.Length > normRoot.Length && normCurr.StartsWith(normRoot, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            var rel = normCurr[normRoot.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/');
            var segments = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/'], StringSplitOptions.RemoveEmptyEntries);
            var acc = normRoot;
            foreach (var seg in segments)
            {
                acc = KaMusic.Core.Contracts.LocalMediaAccess.IsContentUri(acc)
                    ? $"{acc}/{seg}"
                    : Path.Combine(acc, seg);
                FolderBreadcrumbs.Add(new LocalFolderBreadcrumbItem(seg, acc, source.Id));
            }
        }
    }
}
