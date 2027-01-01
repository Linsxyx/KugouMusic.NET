using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class LocalMusicLibraryViewModel
{
    private async Task RefreshManualPlaylistsInternalAsync()
    {
        var manual = await _localMusicLibraryService.GetManualPlaylistsAsync();
        LocalLibraryPlaylists.Clear();
        LocalLibraryPlaylists.AddRange(manual.Select(ToLocalPlaylistItem));
        RefreshLibraryDerivedState();
    }

    [RelayCommand]
    private async Task PlayPlaylist(PlaylistItem? item)
    {
        if (item == null || item.Type != PlaylistType.Local || !long.TryParse(item.Id, out var playlistId))
            return;

        try
        {
            var tracks = await _localMusicLibraryService.GetPlaylistTracksAsync(playlistId);
            if (tracks.Count == 0)
            {
                _toastManager.CreateToast()
                    .OfType(NotificationType.Warning)
                    .WithTitle("歌单为空")
                    .WithContent($"「{item.Name}」中暂无可播放歌曲。")
                    .Dismiss().After(TimeSpan.FromSeconds(3))
                    .Dismiss().ByClicking()
                    .Queue();
                return;
            }

            var songs = tracks.AsValueEnumerable().Select(ToSongItem).ToArray();
            await _playbackCommands.PlayCollectionAsync(songs);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "直接播放本地歌单失败 playlistId={PlaylistId}", item.Id);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("播放失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private async Task OpenPlaylist(PlaylistItem item)
    {
        if (item.Type != PlaylistType.Local)
            return;

        PendingSongLocateRequest = null;
        SelectedAlbum = null;
        HasMultipleDiscs = false;
        SelectedArtistDetail = null;
        IsShowingArtistDetail = false;
        SelectedAlbumDiscGroups.Clear();
        SelectedPlaylist = item;
        CurrentDetailKind = item.IsManualSource ? LocalDetailKind.ManualPlaylist : LocalDetailKind.Folder;
        IsShowingSongs = true;
        _selectedPlaylistSongsDefaultOrder.Clear();
        SelectedPlaylistSongs.Clear();
        await LoadLocalPlaylistSongsAsync(item);
    }

    private async Task LoadLocalPlaylistSongsAsync(PlaylistItem item)
    {
        if (!long.TryParse(item.Id, out var playlistId))
            return;

        IsLoadingMore = true;
        try
        {
            var tracks = await _localMusicLibraryService.GetPlaylistTracksAsync(playlistId);
            if (!IsShowingSongs || SelectedPlaylist != item)
                return;

            _selectedPlaylistSongsDefaultOrder.Clear();
            _selectedPlaylistSongsDefaultOrder.AddRange(tracks.AsValueEnumerable().Select(ToSongItem).ToArray());
            ApplySongSort();
            item.Count = tracks.Count;
            item.Subtitle = $"{tracks.Count} 首歌曲";
            RefreshLibraryDerivedState();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "加载本地歌单歌曲失败 playlistId={PlaylistId}", item.Id);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("加载失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private async Task DeleteLocalPlaylist(PlaylistItem? item)
    {
        if (item == null || item.Type != PlaylistType.Local)
            return;

        if (!long.TryParse(item.Id, out var playlistId))
            return;

        var confirmed = await _dialogManager.ConfirmDestructiveAsync(
            "删除本地歌单？",
            $"确定要删除本地歌单「{item.Name}」吗？此操作仅移除歌单记录，不会删除磁盘上的音频文件。",
            "删除歌单");
        if (!confirmed)
            return;

        try
        {
            await _localMusicLibraryService.DeletePlaylistAsync(playlistId);
            LocalLibraryPlaylists.Remove(item);
            RefreshLibraryDerivedState();

            if (SelectedPlaylist != null && SelectedPlaylist.Id == item.Id)
                GoBack();

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("已删除")
                .WithContent($"已删除本地歌单「{item.Name}」")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除本地歌单失败 playlistId={PlaylistId}", item.Id);
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("删除失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private async Task EditLocalPlaylist(PlaylistItem? item)
    {
        item ??= SelectedPlaylist;
        if (item?.Type != PlaylistType.Local || !item.IsManualSource || !long.TryParse(item.Id, out var playlistId))
            return;

        var result = await _createPlaylistDialogService.PromptLocalPlaylistEditAsync(item.Name, LocalPathFromImageSource(item.Cover));
        if (result == null)
            return;

        await _localMusicLibraryService.UpdatePlaylistAsync(playlistId, result.Name, result.CoverPath);

        item.Name = result.Name;
        item.Cover = GetImageSourceOrDefault(result.CoverPath, DefaultCover);
        item.Subtitle = $"{item.Count} 首歌曲";
        item.UpdatedAt = DateTime.UtcNow;
        RefreshLibraryDerivedState();

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("已保存")
            .WithContent($"已更新本地歌单「{item.Name}」")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    [RelayCommand]
    private async Task SetLocalSongCover(SongItem? song)
    {
        if (song == null || song.LocalTrackId <= 0 || song.IsJellyfinTrack)
            return;

        if (LocalMediaAccess.IsContentUri(song.LocalFilePath))
        {
            _toastManager.CreateToast()
                .OfType(NotificationType.Warning)
                .WithTitle("此音频文档为只读，无法写入嵌入封面。")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
            return;
        }

        var coverPath = await _folderPickerService.PickSingleImageFileAsync("选择歌曲封面");
        if (string.IsNullOrWhiteSpace(coverPath))
            return;

        await _localMusicLibraryService.SetTrackCoverAsync(song.LocalTrackId, coverPath);
        if (!string.IsNullOrWhiteSpace(song.LocalFilePath))
            song.Cover = LocalImageSourceHelper.BuildEmbeddedCoverSource(song.LocalFilePath);

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("已设置封面")
            .WithContent($"已将封面写入「{song.Name}」的音频标签")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    [RelayCommand]
    private async Task RemoveSongFromPlaylist(SongItem? song)
    {
        var playlist = SelectedPlaylist;
        if (song == null || playlist?.Type != PlaylistType.Local || !playlist.IsManualSource || song.LocalTrackId <= 0)
            return;

        if (!long.TryParse(playlist.Id, out var playlistId))
            return;

        var confirmed = await _dialogManager.ConfirmDestructiveAsync(
            "从本地歌单移除歌曲？",
            $"确定要从本地歌单「{playlist.Name}」中移除「{song.Name}」吗？磁盘上的原音频文件不会被删除。",
            "移除");
        if (!confirmed)
            return;

        await _localMusicLibraryService.RemoveTrackFromPlaylistAsync(playlistId, song.LocalTrackId);

        if (ReferenceEquals(SelectedPlaylist, playlist))
        {
            _selectedPlaylistSongsDefaultOrder.Remove(song);
            SelectedPlaylistSongs.Remove(song);
        }

        if (playlist.Count > 0)
            playlist.Count--;
        playlist.Subtitle = $"{playlist.Count} 首歌曲";

        var sidebarItem = LocalLibraryPlaylists.AsValueEnumerable().FirstOrDefault(x => x.Id == playlist.Id);
        if (sidebarItem != null)
        {
            sidebarItem.Count = playlist.Count;
            sidebarItem.Subtitle = playlist.Subtitle;
        }

        RefreshLibraryDerivedState();

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("移除成功")
            .WithContent($"已从歌单移除「{song.Name}」")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    [RelayCommand]
    private async Task ShowCreateLocalPlaylistDialog()
    {
        var name = await _createPlaylistDialogService.PromptPlaylistNameAsync("新建本地歌单");
        if (string.IsNullOrWhiteSpace(name))
            return;

        try
        {
            var playlist = await _localMusicLibraryService.CreatePlaylistAsync(name);
            await RefreshManualPlaylistsInternalAsync();
            var item = LocalLibraryPlaylists.AsValueEnumerable().FirstOrDefault(x => x.Id == playlist.Id.ToString());
            if (item != null)
                await OpenPlaylist(item);

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("创建成功")
                .WithContent($"已创建本地歌单「{playlist.Name}」")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建本地歌单失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("创建失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private async Task AddLocalFiles()
    {
        var files = await _folderPickerService.PickAudioFilesAsync("选择本地歌曲");
        if (files.Count == 0)
            return;

        try
        {
            // 修复旧缺陷：只允许添加到明确的自建歌单，绝不误写入导入文件夹或 Jellyfin 源！
            PlaylistItem? target = null;
            if (SelectedPlaylist is { Type: PlaylistType.Local, IsManualSource: true } &&
                long.TryParse(SelectedPlaylist.Id, out var currentId) && currentId > 0)
            {
                target = SelectedPlaylist;
            }
            else
            {
                await RefreshManualPlaylistsInternalAsync();
                target = await _createPlaylistDialogService.PromptSelectLocalPlaylistAsync(
                    LocalLibraryPlaylists.Where(p => p.IsManualSource).ToList(),
                    CreateManualPlaylistForPickerAsync);
            }

            if (target == null || !long.TryParse(target.Id, out var playlistId) || playlistId <= 0)
                return;

            await _localMusicLibraryService.AddFilesToPlaylistAsync(playlistId, files);
            await LoadLocalLibraryAsync();

            target = LocalLibraryPlaylists.AsValueEnumerable().FirstOrDefault(x => x.Id == playlistId.ToString());
            if (target != null)
                await OpenPlaylist(target);

            _toastManager.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle("已添加")
                .WithContent($"已将 {files.Count} 首本地歌曲加入「{target?.Name ?? "本地歌单"}」。")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "添加本地歌曲失败");
            _toastManager.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle("添加失败")
                .WithContent(ex.Message)
                .Dismiss().After(TimeSpan.FromSeconds(4))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private Task AddSongToLocalPlaylist(SongItem? song)
    {
        return song is null ? Task.CompletedTask : AddSongsToLocalPlaylistAsync([song]);
    }

    public async Task AddSongsToLocalPlaylistAsync(IReadOnlyList<SongItem> songs)
    {
        var trackIds = songs
            .Where(s => s.LocalTrackId > 0)
            .Select(s => s.LocalTrackId)
            .Distinct()
            .ToList();
        if (trackIds.Count == 0)
            return;

        await RefreshManualPlaylistsInternalAsync();
        var target = await _createPlaylistDialogService.PromptSelectLocalPlaylistAsync(
            LocalLibraryPlaylists.Where(p => p.IsManualSource).ToList(),
            CreateManualPlaylistForPickerAsync);
        if (target is null || !long.TryParse(target.Id, out var playlistId) || playlistId <= 0)
            return;

        await _localMusicLibraryService.AddTracksToManualPlaylistAsync(playlistId, trackIds);
        await RefreshManualPlaylistsInternalAsync();

        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("已加入歌单")
            .WithContent($"已将 {trackIds.Count} 首歌曲加入「{target.Name}」")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Dismiss().ByClicking()
            .Queue();
    }

    private async Task<PlaylistItem?> CreateManualPlaylistForPickerAsync(string name)
    {
        var created = await _localMusicLibraryService.CreatePlaylistAsync(name);
        await RefreshManualPlaylistsInternalAsync();
        return LocalLibraryPlaylists.FirstOrDefault(p => p.Id == created.Id.ToString()) ?? ToLocalPlaylistItem(created);
    }
}
