using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.Models;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class LocalMusicLibraryViewModel
{
    public AvaloniaList<LocalAlbumItem> RecentlyAddedAlbums { get; } = new();
    public AvaloniaList<LocalSmartViewCard> SmartViewCards { get; } = new();
    public AvaloniaList<SongItem> OverviewMostPlayed { get; } = new();
    public AvaloniaList<SongItem> OverviewRecentlyPlayed { get; } = new();
    public AvaloniaList<SongItem> OverviewNeverPlayed { get; } = new();
    public AvaloniaList<SongItem> OverviewHiResTracks { get; } = new();

    [ObservableProperty]
    public partial bool HasOverviewPlayHistory { get; set; }

    [ObservableProperty]
    public partial bool HasRecentlyAddedAlbums { get; set; }

    [ObservableProperty]
    public partial bool HasOverviewHiRes { get; set; }

    [ObservableProperty]
    public partial LocalSmartViewCard? SmartCardSlot0 { get; set; }

    [ObservableProperty]
    public partial LocalSmartViewCard? SmartCardSlot1 { get; set; }

    [ObservableProperty]
    public partial LocalSmartViewCard? SmartCardSlot2 { get; set; }

    [ObservableProperty]
    public partial LocalSmartViewCard? SmartCardSlot3 { get; set; }

    private async Task LoadOverviewAsync()
    {
        var overview = await _localMusicLibraryService.GetOverviewAsync(SelectedGlobalSource, itemLimit: 24);
        HasOverviewPlayHistory = overview.HasPlayHistory;

        RecentlyAddedAlbums.Clear();
        RecentlyAddedAlbums.AddRange(overview.RecentlyAddedAlbums.Select(ToAlbumItem));
        HasRecentlyAddedAlbums = RecentlyAddedAlbums.Count > 0;

        OverviewMostPlayed.Clear();
        OverviewMostPlayed.AddRange(overview.MostPlayed.Select(ToSongItem));

        OverviewRecentlyPlayed.Clear();
        OverviewRecentlyPlayed.AddRange(overview.RecentlyPlayed.Select(ToSongItem));

        OverviewNeverPlayed.Clear();
        OverviewNeverPlayed.AddRange(overview.NeverPlayed.Select(ToSongItem));

        OverviewHiResTracks.Clear();
        OverviewHiResTracks.AddRange(overview.HiResLossless.Select(ToSongItem));
        HasOverviewHiRes = OverviewHiResTracks.Count > 0;

        var cards = new List<LocalSmartViewCard>
        {
            BuildSmartCard(
                LocalSmartViewKind.HiResLossless,
                "Hi-Res 与无损",
                overview.HiResLossless.Count > 0 ? "无损及以上音质" : "导入无损后自动归集",
                "HI-RES",
                overview.HiResLossless),
            BuildSmartCard(
                LocalSmartViewKind.NeverPlayed,
                "从未听过",
                overview.NeverPlayed.Count > 0 ? "探索曲库里的新声音" : "曲库曲目均已播放",
                "DISCOVER",
                overview.NeverPlayed),
            BuildSmartCard(
                LocalSmartViewKind.MostPlayed,
                "最常播放",
                overview.MostPlayed.Count > 0 ? "循环最多的心头好" : "播放后按次数排序",
                "TOP PLAYS",
                overview.MostPlayed),
            BuildSmartCard(
                LocalSmartViewKind.RecentlyPlayed,
                "最近播放",
                overview.RecentlyPlayed.Count > 0 ? "刚刚听过的曲目" : "播放后按时间排列",
                "RECENT",
                overview.RecentlyPlayed)
        };

        // 稳定排序：活跃合集自然落在左列，待生成统计合集落在右列；播放记录生成后原位点亮不跳动
        var ordered = cards.OrderByDescending(c => c.HasTracks).ToList();
        SmartViewCards.Clear();
        SmartViewCards.AddRange(ordered);

        SmartCardSlot0 = ordered.Count > 0 ? ordered[0] : null;
        SmartCardSlot1 = ordered.Count > 1 ? ordered[1] : null;
        SmartCardSlot2 = ordered.Count > 2 ? ordered[2] : null;
        SmartCardSlot3 = ordered.Count > 3 ? ordered[3] : null;
    }

    private static LocalSmartViewCard BuildSmartCard(
        LocalSmartViewKind kind,
        string title,
        string subtitle,
        string tagLabel,
        IReadOnlyList<LocalTrackItem> rawTracks)
    {
        // 仅采信扫描器确认存在的真实 CoverPath（内嵌封面或目录封面 / Jellyfin 封面），
        // 避免无封面本地音轨被合成 embedded-cover:// 兜底成通用音符图标。
        var distinctCovers = new List<string>(2);
        var seenAlbums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in rawTracks)
        {
            var resolved = ResolveVerifiedRealCover(track.CoverPath);
            if (resolved is null)
                continue;

            var albumKey = string.IsNullOrWhiteSpace(track.Album) ? resolved : track.Album;
            if (distinctCovers.Contains(resolved, StringComparer.OrdinalIgnoreCase))
                continue;

            if (distinctCovers.Count == 0 || seenAlbums.Add(albumKey))
            {
                seenAlbums.Add(albumKey);
                distinctCovers.Add(resolved);
                if (distinctCovers.Count == 2)
                    break;
            }
        }

        // 若同一专辑内存在不同单曲封面而前面仅凑到 1 张，补抓第二张不同封面
        if (distinctCovers.Count == 1)
        {
            foreach (var track in rawTracks)
            {
                var resolved = ResolveVerifiedRealCover(track.CoverPath);
                if (resolved is not null && !distinctCovers.Contains(resolved, StringComparer.OrdinalIgnoreCase))
                {
                    distinctCovers.Add(resolved);
                    break;
                }
            }
        }

        var primaryCover = distinctCovers.Count > 0 ? distinctCovers[0] : null;
        var secondaryCover = distinctCovers.Count > 1 ? distinctCovers[1] : null;

        return new LocalSmartViewCard(
            kind,
            title,
            subtitle,
            rawTracks.Count,
            primaryCover ?? DefaultCover,
            tagLabel,
            HasRealCover: primaryCover is not null,
            SecondaryCover: secondaryCover);
    }

    private static string? ResolveVerifiedRealCover(string? rawCoverPath)
    {
        if (string.IsNullOrWhiteSpace(rawCoverPath))
            return null;

        var resolved = GetImageSourceOrDefault(rawCoverPath, string.Empty);
        if (string.IsNullOrWhiteSpace(resolved) ||
            string.Equals(resolved, DefaultCover, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(resolved, DefaultSongCover, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return resolved;
    }

    [RelayCommand]
    private void ViewAllAlbums()
    {
        SelectedSectionIndex = (int)LocalLibrarySection.Albums;
    }

    [RelayCommand]
    private async Task OpenSmartView(LocalSmartViewCard? card)
    {
        if (card is null)
            return;

        IReadOnlyList<SongItem> tracks = card.Kind switch
        {
            LocalSmartViewKind.MostPlayed => OverviewMostPlayed.ToList(),
            LocalSmartViewKind.RecentlyPlayed => OverviewRecentlyPlayed.ToList(),
            LocalSmartViewKind.NeverPlayed => OverviewNeverPlayed.ToList(),
            LocalSmartViewKind.HiResLossless => OverviewHiResTracks.ToList(),
            _ => []
        };

        if (tracks.Count == 0 && card.Kind == LocalSmartViewKind.HiResLossless)
        {
            var queried = await _localMusicLibraryService.GetTracksAsync(new LocalTrackQuery
            {
                SourceFilter = SelectedGlobalSource,
                IncludedQualityTiers = [LocalAudioQualityTier.Dsd, LocalAudioQualityTier.HiRes, LocalAudioQualityTier.Lossless],
                SortField = LocalTrackSortField.Quality,
                Descending = true
            });
            tracks = queried.Select(ToSongItem).ToList();
        }

        SelectedAlbum = null;
        HasMultipleDiscs = false;
        SelectedArtistDetail = null;
        IsShowingArtistDetail = false;
        SelectedAlbumDiscGroups.Clear();
        CurrentDetailKind = LocalDetailKind.SmartView;
        SelectedPlaylist = new PlaylistItem
        {
            Id = $"smart:{card.Kind}",
            Name = card.Title,
            Subtitle = $"{card.Subtitle} · {tracks.Count} 首",
            Count = tracks.Count,
            Cover = card.Cover,
            Type = PlaylistType.Local,
            LocalKind = "SmartView"
        };

        _selectedPlaylistSongsDefaultOrder.Clear();
        _selectedPlaylistSongsDefaultOrder.AddRange(tracks);
        SelectedPlaylistSongs.Clear();
        SelectedPlaylistSongs.AddRange(tracks);
        IsShowingSongs = true;
    }

    [RelayCommand]
    private async Task PlaySmartView(LocalSmartViewCard? card)
    {
        if (card is null)
            return;

        IReadOnlyList<SongItem> tracks = card.Kind switch
        {
            LocalSmartViewKind.MostPlayed => OverviewMostPlayed.ToList(),
            LocalSmartViewKind.RecentlyPlayed => OverviewRecentlyPlayed.ToList(),
            LocalSmartViewKind.NeverPlayed => OverviewNeverPlayed.ToList(),
            LocalSmartViewKind.HiResLossless => OverviewHiResTracks.ToList(),
            _ => []
        };

        if (tracks.Count == 0)
        {
            _toastManager.CreateToast()
                .OfType(NotificationType.Warning)
                .WithTitle(card.Title)
                .WithContent("当前智能视图暂无可播放曲目。")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Dismiss().ByClicking()
                .Queue();
            return;
        }

        await _playbackCommands.PlayCollectionAsync(tracks);
    }
}
