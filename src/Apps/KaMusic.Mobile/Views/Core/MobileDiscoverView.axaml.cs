using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileDiscoverView : UserControl
{
    private static readonly string[] ChineseWeekdays = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    // AvaloniaCore uses bundled placeholder covers for missing artwork. Let the feature gradients show instead.
    public static readonly IValueConverter HeroArtwork = new FuncValueConverter<string?, string?>(cover =>
        string.IsNullOrWhiteSpace(cover) || cover.StartsWith("avares://KaMusic.AvaloniaCore/Assets/", StringComparison.OrdinalIgnoreCase)
            ? null : BoundedDiskCachedWebImageLoader.ForThumbnailCover(cover, 384));

    // Avoid stacking a real vinyl disc behind the bundled default_listcard.webp placeholder (which already depicts a silver CD).
    public static readonly IValueConverter SleeveArtwork = new FuncValueConverter<string?, string?>(cover =>
        string.IsNullOrWhiteSpace(cover) || cover.EndsWith("default_listcard.webp", StringComparison.OrdinalIgnoreCase)
            ? null : BoundedDiskCachedWebImageLoader.ForThumbnailCover(cover, 360));

    public static readonly IValueConverter IsHiResChannel = new FuncValueConverter<int, bool>(index => index == 1);

    public static readonly IValueConverter FirstRankSongName = new FuncValueConverter<IReadOnlyList<DiscoverRankSongPreview>?, string>(
        songs => songs is { Count: > 0 } ? songs[0].Name : string.Empty);

    private DiscoverTopCard[] _albumSources = [];
    private DiscoverPlaylist[] _playlistSnapshot = [];
    private DiscoverRankCard[] _rankSnapshot = [];
    private DailyRecommendViewModel? _observedDaily;
    private MobileToastManager? _toastManager;

    public MobileDiscoverView()
    {
        InitializeComponent();
        UpdateEditorialDate();
        ForYou.Observe<DailyRecommendViewModel>(model => model.Songs, ShowDailyPreview);
        this.Observe<DiscoverViewModel>(model => model.Playlists, ShowPlaylists);
        this.Observe<DiscoverViewModel>(model => model.RankCards, ShowRanks);
        this.Observe<DiscoverViewModel>(model => model.TopCards, ShowAlbums);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateEditorialDate();
        ConnectDailySource();
        ConnectToastManager();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DisconnectToastManager();
        DisconnectDailySource();
        base.OnDetachedFromVisualTree(e);
    }

    private void ConnectToastManager()
    {
        DisconnectToastManager();
        _toastManager = this.FindAncestorOfType<MobileMainView>()?.Shell.ToastManager;
        if (_toastManager is not null)
            _toastManager.ToastQueued += OnToastQueued;
    }

    private void DisconnectToastManager()
    {
        if (_toastManager is not null)
        {
            _toastManager.ToastQueued -= OnToastQueued;
            _toastManager = null;
        }
    }

    private void OnToastQueued(NotificationType type, string? title, string? message)
    {
        if (type != NotificationType.Error || !IsEffectivelyVisible)
            return;

        DiscoverErrorBanner.Title = string.IsNullOrWhiteSpace(title) ? "发现页内容加载失败" : title;
        DiscoverErrorBanner.Message = string.IsNullOrWhiteSpace(message) ? "请检查网络连接后重试" : message;
        DiscoverErrorBanner.IsVisible = true;
    }

    private void OnErrorBannerRetry(object? sender, RoutedEventArgs e) =>
        DiscoverErrorBanner.IsVisible = false;

    private void ConnectDailySource()
    {
        DisconnectDailySource();
        if (ForYou.DataContext is DailyRecommendViewModel daily)
        {
            _observedDaily = daily;
            daily.PropertyChanged += OnDailyPropertyChanged;
            UpdateDailySourceLabel(daily);
        }
    }

    private void DisconnectDailySource()
    {
        if (_observedDaily is not null)
        {
            _observedDaily.PropertyChanged -= OnDailyPropertyChanged;
            _observedDaily = null;
        }
    }

    private void OnDailyPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_observedDaily is { } daily &&
            e.PropertyName is nameof(DailyRecommendViewModel.SelectedDailySource) or nameof(DailyRecommendViewModel.IsCustomDailySourceEnabled))
            UpdateDailySourceLabel(daily);
    }

    private void UpdateEditorialDate()
    {
        var now = DateTime.Now;
        var month = now.ToString("MMM", CultureInfo.InvariantCulture).ToUpperInvariant();
        DailyDateLabel.Text = $"{month} {now.Day:00} · {ChineseWeekdays[(int)now.DayOfWeek]}";
    }

    private void UpdateDailySourceLabel(DailyRecommendViewModel daily)
    {
        DailySourceLabel.Text = daily.IsCustomDailySourceEnabled
            ? DailyRecommendSourceOption.Find(daily.SelectedDailySource).DisplayName
            : "今日精选";
    }

    private void ShowDailyPreview(DailyRecommendViewModel model)
    {
        UpdateDailySourceLabel(model);
        var preview = model.Songs.Take(5).ToArray();
        var spotlight = preview.FirstOrDefault();
        var rest = preview.Length > 1 ? preview[1..] : [];

        DailyArtwork.DataContext = spotlight;
        DailyLeftCover.DataContext = preview.ElementAtOrDefault(1);
        DailyLeftCoverFrame.IsVisible = preview.Length >= 2;
        DailyRightCover.DataContext = preview.ElementAtOrDefault(2);
        DailyRightCoverFrame.IsVisible = preview.Length >= 3;

        DailySpotlight.DataContext = spotlight;
        DailySpotlight.IsVisible = spotlight is not null;

        if (DailySongs.ItemsSource is SongItem[] previous && previous.SequenceEqual(rest, ReferenceEqualityComparer.Instance))
            return;

        DailySongs.ItemsSource = rest;
    }

    private void ShowPlaylists(DiscoverViewModel model)
    {
        if (model.Playlists.Count > 0)
            DiscoverErrorBanner.IsVisible = false;
        if (_playlistSnapshot.SequenceEqual(model.Playlists, ReferenceEqualityComparer.Instance))
            return;
        _playlistSnapshot = model.Playlists.ToArray();

        var featured = _playlistSnapshot.FirstOrDefault();
        FeaturedPlaylistHost.DataContext = featured;
        var secondary = _playlistSnapshot.Skip(1).Take(2).ToArray();
        SecondaryPlaylists.ItemsSource = secondary;
        SecondaryPlaylistsDivider.IsVisible = secondary.Length >= 2;

        var overflow = _playlistSnapshot.Length > 3 ? _playlistSnapshot[3..] : [];
        MorePlaylists.ItemsSource = overflow;
        MorePlaylistsShelf.IsVisible = overflow.Length > 0;
    }

    private void ShowRanks(DiscoverViewModel model)
    {
        if (_rankSnapshot.SequenceEqual(model.RankCards, ReferenceEqualityComparer.Instance))
            return;
        _rankSnapshot = model.RankCards.ToArray();

        PrimaryRankCard.DataContext = _rankSnapshot.FirstOrDefault();
        SecondaryRanks.ItemsSource = _rankSnapshot.Skip(1).Take(2).ToArray();

        var overflow = _rankSnapshot.Length > 3 ? _rankSnapshot[3..] : [];
        MoreRanks.ItemsSource = overflow;
        MoreRanksShelf.IsVisible = overflow.Length > 0;
    }

    private void ShowAlbums(DiscoverViewModel model)
    {
        // The navigation stack reattaches the deck on pop. Keep realized covers and horizontal offsets.
        if (_albumSources.SequenceEqual(model.TopCards))
            return;
        _albumSources = model.TopCards.ToArray();

        // The discovery feed carries album metadata on the recommended tracks.
        var albums = new List<SearchAlbumItem>();
        var ids = new HashSet<long>();
        foreach (var song in model.TopCards.SelectMany(card => card.Songs))
        {
            if (string.IsNullOrWhiteSpace(song.AlbumName) || !long.TryParse(song.AlbumId, out var id) ||
                id <= 0 || !ids.Add(id))
                continue;
            albums.Add(new SearchAlbumItem
            {
                AlbumId = id, Name = song.AlbumName, SingerName = song.Singer, Cover = song.Cover ?? ""
            });
            if (albums.Count == 12)
                break;
        }
        Albums.ItemsSource = albums;
    }

    private async void OpenFm(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<MobileMainView>() is not { } view)
            return;

        if (ForYou.DataContext is DailyRecommendViewModel { IsHomeHeartbeatMode: true } daily)
        {
            if (await daily.StartOrResumeHomeHeartbeatAsync() && view.Shell.HasActiveTrack)
                view.Shell.OpenNowPlayingCommand.Execute(null);
            return;
        }

        view.Shell.SelectedTabIndex = 1;
    }

    private void OpenProfile(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<MobileMainView>() is { } view)
            view.Shell.SelectedTabIndex = 3;
    }
}
