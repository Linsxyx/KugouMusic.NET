using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Player;

public sealed record RoamChannelOption(string Label, DiscoverTopCard? Channel)
{
    public bool IsPersonal => Channel is null;
}

public partial class MobilePersonalFmView : UserControl
{
    public static readonly IValueConverter ChannelCaption = new FuncValueConverter<DiscoverTopCard, string?>(
        card => card is null ? null : MobilePlaylistDetail.ChannelCaption(card));

    private readonly ObservableCollection<RoamChannelOption> _channelOptions = [];
    private readonly TranslateTransform _crateDragTransform = new();

    private DailyRecommendViewModel? _daily;
    private DiscoverViewModel? _discover;
    private SongItem? _previousFmSong;
    private SongItem? _lastObservedFmSong;
    private bool _isPersonalCrate = true;
    private bool _syncingRail;
    private int _channelCrateIndex;
    private Point? _dragStart;
    private bool _dragEngaged;

    public MobilePersonalFmView()
    {
        InitializeComponent();
        RoamingChannelRail.ItemsSource = _channelOptions;
        CenterCrateAssembly.RenderTransform = _crateDragTransform;
        CrateCarousel.AddHandler(PointerPressedEvent, OnCratePointerPressed, RoutingStrategies.Tunnel);
        CrateCarousel.AddHandler(PointerMovedEvent, OnCratePointerMoved, RoutingStrategies.Tunnel);
        CrateCarousel.AddHandler(PointerReleasedEvent, OnCratePointerReleased, RoutingStrategies.Tunnel);
        CrateCarousel.PointerCaptureLost += (_, _) => ResetDrag();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ConnectModels();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DisconnectModels();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            ConnectModels();
    }

    private void ConnectModels()
    {
        DisconnectModels();
        _daily = DataContext as DailyRecommendViewModel;
        _discover = this.FindAncestorOfType<MobileMainView>()?.Shell.Discover;

        if (_daily is not null)
        {
            _daily.PropertyChanged += OnDailyChanged;
            _daily.PersonalFmSongs.CollectionChanged += OnFmSongsChanged;
            _lastObservedFmSong = _daily.CurrentFmPreviewSong;
        }
        if (_discover is not null)
        {
            _discover.PropertyChanged += OnDiscoverChanged;
            _discover.TopCards.CollectionChanged += OnTopCardsChanged;
        }

        RebuildChannelOptions();
        RefreshCrateVisuals();
    }

    private void DisconnectModels()
    {
        if (_daily is not null)
        {
            _daily.PropertyChanged -= OnDailyChanged;
            _daily.PersonalFmSongs.CollectionChanged -= OnFmSongsChanged;
            _daily = null;
        }
        if (_discover is not null)
        {
            _discover.PropertyChanged -= OnDiscoverChanged;
            _discover.TopCards.CollectionChanged -= OnTopCardsChanged;
            _discover = null;
        }
    }

    private void OnDailyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_daily is null)
            return;

        if (e.PropertyName == nameof(DailyRecommendViewModel.CurrentFmPreviewSong))
        {
            if (_lastObservedFmSong is not null && !ReferenceEquals(_lastObservedFmSong, _daily.CurrentFmPreviewSong))
                _previousFmSong = _lastObservedFmSong;
            _lastObservedFmSong = _daily.CurrentFmPreviewSong;
            RefreshCrateVisuals();
        }
        else if (e.PropertyName is nameof(DailyRecommendViewModel.IsFmActive)
                 or nameof(DailyRecommendViewModel.IsFmPlaying)
                 or nameof(DailyRecommendViewModel.IsFmLoading)
                 or nameof(DailyRecommendViewModel.CanUsePersonalFm)
                 or nameof(DailyRecommendViewModel.ShowCompactFmPreview)
                 or nameof(DailyRecommendViewModel.ShowFmLoginState))
        {
            RefreshCrateVisuals();
        }
    }

    private void OnFmSongsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshCrateVisuals();

    private void OnTopCardsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildChannelOptions();
        RefreshCrateVisuals();
    }

    private void OnDiscoverChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DiscoverViewModel.ActiveTopCard))
        {
            if (!_isPersonalCrate)
            {
                _channelCrateIndex = 0;
                SyncRailSelection();
                RefreshCrateVisuals();
            }
            else
            {
                UpdateUnifiedStreamVisibility();
            }
        }
        else if (e.PropertyName is nameof(DiscoverViewModel.IsTopCardsLoading)
                 or nameof(DiscoverViewModel.ShowTopCardsEmpty))
        {
            UpdateUnifiedStreamVisibility();
        }
    }

    private void RebuildChannelOptions()
    {
        _syncingRail = true;
        try
        {
            _channelOptions.Clear();
            _channelOptions.Add(new RoamChannelOption("私人漫游", null));
            if (_discover is not null)
            {
                foreach (var card in _discover.TopCards)
                    _channelOptions.Add(new RoamChannelOption(card.TagLabel, card));
            }
            SyncRailSelectionCore();
        }
        finally
        {
            _syncingRail = false;
        }
    }

    private void SyncRailSelection()
    {
        _syncingRail = true;
        try
        {
            SyncRailSelectionCore();
        }
        finally
        {
            _syncingRail = false;
        }
    }

    private void SyncRailSelectionCore()
    {
        if (_channelOptions.Count == 0)
            return;

        if (_isPersonalCrate)
        {
            RoamingChannelRail.SelectedIndex = 0;
            return;
        }

        var active = _discover?.ActiveTopCard;
        var index = 0;
        if (active is not null)
        {
            for (var i = 1; i < _channelOptions.Count; i++)
            {
                if (ReferenceEquals(_channelOptions[i].Channel, active))
                {
                    index = i;
                    break;
                }
            }
        }

        if (index == 0)
            _isPersonalCrate = true;
        RoamingChannelRail.SelectedIndex = index;
    }

    private void OnChannelRailSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingRail)
            return;

        if (RoamingChannelRail.SelectedItem is not RoamChannelOption option)
            return;

        if (option.IsPersonal)
        {
            _isPersonalCrate = true;
            RefreshCrateVisuals();
            return;
        }

        _isPersonalCrate = false;
        _channelCrateIndex = 0;
        if (option.Channel is { } card && _discover is not null)
        {
            if (!ReferenceEquals(_discover.ActiveTopCard, card) && _discover.SelectTopCardCommand.CanExecute(card))
                _discover.SelectTopCardCommand.Execute(card);
        }
        RefreshCrateVisuals();
    }

    private void OnJumpToFirstChannel(object? sender, RoutedEventArgs e)
    {
        if (_channelOptions.Count > 1)
            RoamingChannelRail.SelectedIndex = 1;
    }

    private void OnCenterSleeveClick(object? sender, RoutedEventArgs e)
    {
        if (_isPersonalCrate)
        {
            if (_daily?.CanUsePersonalFm == true && _daily.PlayPersonalFmCommand.CanExecute(null))
                _daily.PlayPersonalFmCommand.Execute(null);
            else if (_daily?.ShowFmLoginState == true && this.FindAncestorOfType<MobileMainView>() is { } view)
                view.Shell.Profile.OpenLoginCommand.Execute(null);
            return;
        }

        if (_discover?.ActiveTopCard is { Songs.Count: > 0 } card)
        {
            var song = card.Songs[Math.Clamp(_channelCrateIndex, 0, card.Songs.Count - 1)];
            if (_discover.PlayTopCardSongCommand.CanExecute(song))
                _discover.PlayTopCardSongCommand.Execute(song);
        }
    }

    private void OnNextCrateTrack(object? sender, RoutedEventArgs e)
    {
        if (_isPersonalCrate)
        {
            if (_daily is null || _daily.IsFmLoading)
                return;
            if (_daily.IsFmActive)
                _daily.Player.PlayNextCommand.Execute(null);
            else if (_daily.UpcomingFmSongs.FirstOrDefault() is { } next && _daily.SelectPersonalFmSongCommand.CanExecute(next))
                _daily.SelectPersonalFmSongCommand.Execute(next);
            return;
        }

        if (_discover?.ActiveTopCard is { Songs.Count: > 1 } card)
        {
            _channelCrateIndex = (_channelCrateIndex + 1) % card.Songs.Count;
            RefreshCrateVisuals();
        }
    }

    private void OnPrevCrateTrack(object? sender, RoutedEventArgs e)
    {
        if (_isPersonalCrate)
        {
            if (_daily?.IsFmActive == true && _daily.Player.PlayPreviousCommand.CanExecute(null))
                _daily.Player.PlayPreviousCommand.Execute(null);
            return;
        }

        if (_discover?.ActiveTopCard is { Songs.Count: > 1 } card)
        {
            _channelCrateIndex = (_channelCrateIndex - 1 + card.Songs.Count) % card.Songs.Count;
            RefreshCrateVisuals();
        }
    }

    private void OnCratePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(CrateCarousel).Properties.IsLeftButtonPressed)
            return;
        _dragStart = e.GetPosition(CrateCarousel);
        _dragEngaged = false;
    }

    private void OnCratePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStart is not { } start)
            return;
        var current = e.GetPosition(CrateCarousel);
        var dx = current.X - start.X;
        var dy = current.Y - start.Y;
        if (!_dragEngaged)
        {
            if (Math.Abs(dx) < 14 || Math.Abs(dx) <= Math.Abs(dy))
                return;
            _dragEngaged = true;
            e.Pointer.Capture(CrateCarousel);
        }

        _crateDragTransform.X = Math.Clamp(dx * 0.45, -72, 72);
        e.Handled = true;
    }

    private void OnCratePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragEngaged || _dragStart is not { } start)
        {
            ResetDrag();
            return;
        }

        var dx = e.GetPosition(CrateCarousel).X - start.X;
        ResetDrag();
        if (dx <= -44)
            OnNextCrateTrack(sender, e);
        else if (dx >= 44)
            OnPrevCrateTrack(sender, e);
        e.Handled = true;
    }

    private void ResetDrag()
    {
        _dragStart = null;
        _dragEngaged = false;
        _crateDragTransform.X = 0;
    }

    private void RefreshCrateVisuals()
    {
        var activeChannel = _discover?.ActiveTopCard;
        var inPersonal = _isPersonalCrate || activeChannel is not { Songs.Count: > 0 };
        _isPersonalCrate = inPersonal;
        SyncRailSelection();

        if (inPersonal)
        {
            CrateBadgeText.Text = "私人漫游";
            FmModeControlsHost.IsVisible = true;
            FmStatusText.IsVisible = true;
            ChannelStatusText.IsVisible = false;
            FmArtwork.IsVisible = true;
            ChannelCrateArtwork.IsVisible = false;
            FmTextBlock.IsVisible = true;
            ChannelTextBlock.IsVisible = false;
            FmStateBar.IsVisible = true;
            ChannelCrateBar.IsVisible = false;

            var upcoming = _daily?.UpcomingFmSongs ?? [];
            ApplySideSleeves(_previousFmSong, upcoming);
            UpcomingCrateList.ItemsSource = upcoming;
            UpdateUnifiedStreamVisibility();
            return;
        }

        // Channel Mode: synchronize top cover stage & bottom stream card to the selected channel!
        _channelCrateIndex = Math.Clamp(_channelCrateIndex, 0, activeChannel!.Songs.Count - 1);
        var focused = activeChannel.Songs[_channelCrateIndex];
        var prev = activeChannel.Songs.Count > 1
            ? activeChannel.Songs[(_channelCrateIndex - 1 + activeChannel.Songs.Count) % activeChannel.Songs.Count]
            : null;
        var nextList = new List<SongItem>(3);
        for (var offset = 1; offset <= Math.Min(3, activeChannel.Songs.Count - 1); offset++)
            nextList.Add(activeChannel.Songs[(_channelCrateIndex + offset) % activeChannel.Songs.Count]);

        CrateBadgeText.Text = activeChannel.TagLabel;
        FmModeControlsHost.IsVisible = false;
        FmStatusText.IsVisible = false;
        ChannelStatusText.IsVisible = true;
        ChannelStatusText.Text = $"{activeChannel.Title} · {_channelCrateIndex + 1}/{activeChannel.Songs.Count}";

        FmArtwork.IsVisible = false;
        ChannelCrateArtwork.IsVisible = true;
        ImageLoader.SetSource(ChannelCrateArtwork, BoundedDiskCachedWebImageLoader.ForPlaybackCover(focused.Cover));

        ChannelPrevOrb.IsEnabled = activeChannel.Songs.Count > 1;
        FmTextBlock.IsVisible = false;
        ChannelTextBlock.IsVisible = true;
        ChannelTrackTitle.Text = focused.DisplayTitle;
        ChannelTrackArtist.Text = focused.Singer;
        ChannelTrackHint.Text = MobilePlaylistDetail.ChannelCaption(activeChannel);

        FmStateBar.IsVisible = false;
        ChannelCrateBar.IsVisible = true;

        ApplySideSleeves(prev, nextList);
        UpdateUnifiedStreamVisibility();
    }

    private void UpdateUnifiedStreamVisibility()
    {
        var channelsLoadingOrEmpty = _discover is not null &&
                                     (_discover.IsTopCardsLoading && _discover.TopCards.Count == 0 || _discover.ShowTopCardsEmpty);
        var upcomingCount = _daily?.UpcomingFmSongs.Count() ?? 0;

        if (_isPersonalCrate)
        {
            // When personal queue is empty AND channels are loading/empty, let the skeleton/retry control own the space.
            var showPersonalCard = upcomingCount > 0 || !channelsLoadingOrEmpty;
            UnifiedStreamCard.IsVisible = showPersonalCard;
            PersonalStreamSection.IsVisible = true;
            ChannelStreamSection.IsVisible = false;

            var hasUpcoming = upcomingCount > 0;
            PersonalEmptyPrompt.IsVisible = !hasUpcoming;
            if (!hasUpcoming)
            {
                var hasChannels = (_discover?.TopCards.Count ?? 0) > 0;
                PersonalEmptyHint.Text = _daily?.ShowFmLoginState == true
                    ? (hasChannels ? "登录后解锁私人漫游待播流，也可先听精选频道" : "登录后开启私人漫游待播流")
                    : "当前暂无待播曲目，点右上角换一批试试";
                JumpFirstChannelButton.IsVisible = hasChannels;
            }
            return;
        }

        UnifiedStreamCard.IsVisible = _discover?.HasActiveTopCard == true;
        PersonalStreamSection.IsVisible = false;
        ChannelStreamSection.IsVisible = true;
    }

    private void ApplySideSleeves(SongItem? previous, IReadOnlyList<SongItem> upcoming)
    {
        PrevSleeveButton.IsVisible = previous is not null;
        ImageLoader.SetSource(PrevSleeveImage, previous is not null
            ? BoundedDiskCachedWebImageLoader.ForThumbnailCover(previous.Cover, 256)
            : null);

        var next0 = upcoming.ElementAtOrDefault(0);
        var next1 = upcoming.ElementAtOrDefault(1);
        var next2 = upcoming.ElementAtOrDefault(2);

        UpcomingSleeve0Button.IsVisible = next0 is not null;
        ImageLoader.SetSource(UpcomingSleeve0Image, next0 is not null
            ? BoundedDiskCachedWebImageLoader.ForThumbnailCover(next0.Cover, 256)
            : null);

        UpcomingSleeve1Frame.IsVisible = next1 is not null;
        ImageLoader.SetSource(UpcomingSleeve1Image, next1 is not null
            ? BoundedDiskCachedWebImageLoader.ForThumbnailCover(next1.Cover, 256)
            : null);

        UpcomingSleeve2Frame.IsVisible = next2 is not null;
        ImageLoader.SetSource(UpcomingSleeve2Image, next2 is not null
            ? BoundedDiskCachedWebImageLoader.ForThumbnailCover(next2.Cover, 256)
            : null);

        NextApproachingCue.IsVisible = next0 is not null;
    }
}
