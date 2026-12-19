using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views.Core;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Extended;

public partial class MobileProfileView : UserControl
{
    private MobileProfileViewModel? _connected;

    public MobileProfileView()
    {
        InitializeComponent();
        this.Observe<MobileProfileViewModel>(profile => profile.History.TimelineItems, ShowRecentSongs);
        AccentSwatches.ContainerPrepared += (_, _) =>
            Dispatcher.UIThread.Post(UpdateSelectedAccentSwatch, DispatcherPriority.Loaded);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Connect(DataContext as MobileProfileViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Connect(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            Connect(DataContext as MobileProfileViewModel);
    }

    private void Connect(MobileProfileViewModel? profile)
    {
        if (ReferenceEquals(_connected, profile))
        {
            RefreshDynamicViews();
            return;
        }

        if (_connected is not null)
        {
            _connected.PropertyChanged -= OnProfileChanged;
            _connected.History.PropertyChanged -= OnHistoryChanged;
            _connected.Settings.PropertyChanged -= OnSettingsChanged;
            _connected.Equalizer.CurveChanged -= OnEqCurveChanged;
        }

        _connected = profile;

        if (_connected is not null)
        {
            _connected.PropertyChanged += OnProfileChanged;
            _connected.History.PropertyChanged += OnHistoryChanged;
            _connected.Settings.PropertyChanged += OnSettingsChanged;
            _connected.Equalizer.CurveChanged += OnEqCurveChanged;
        }

        RefreshDynamicViews();
    }

    private void RefreshDynamicViews()
    {
        if (_connected is null)
            return;
        ShowRecentSongs(_connected);
        ShowTopArtists(_connected);
        UpdateFootprintSubtitle(_connected);
        UpdateSelectedAccentSwatch();
        OnEqCurveChanged();
    }

    private void OnProfileChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_connected is not null && e.PropertyName == nameof(MobileProfileViewModel.IsLoggedIn))
            UpdateFootprintSubtitle(_connected);
    }

    private void OnHistoryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_connected is null)
            return;
        if (e.PropertyName == nameof(HistoryViewModel.VisibleTopArtists))
            ShowTopArtists(_connected);
        if (e.PropertyName is nameof(HistoryViewModel.HasData) or nameof(HistoryViewModel.PeakHourText))
            UpdateFootprintSubtitle(_connected);
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileSettingsViewModel.SelectedAccent))
            UpdateSelectedAccentSwatch();
    }

    private void OnEqCurveChanged()
    {
        if (_connected is null)
            return;
        EqVisualizer.Gains = _connected.Equalizer.Gains;
        EqVisualizer.Revision++;
    }

    private void UpdateFootprintSubtitle(MobileProfileViewModel profile)
    {
        var scope = profile.IsLoggedIn ? "近30天" : "本机近30天";
        if (profile.History.HasData)
        {
            var peak = profile.History.PeakHourText;
            FootprintSubtitle.Text = string.IsNullOrWhiteSpace(peak)
                ? (profile.IsLoggedIn ? "近30天听歌节律与常听歌手" : "本机听歌足迹 · 登录可同步云端")
                : $"{scope} · {peak}";
        }
        else
        {
            FootprintSubtitle.Text = profile.IsLoggedIn
                ? "播放歌曲后自动生成听歌足迹"
                : "本机听歌足迹 · 登录后可同步云端";
        }
    }

    private void ShowRecentSongs(MobileProfileViewModel profile)
    {
        // Returning from a detail page or paging older history can leave the same three covers in view.
        var songs = profile.GetRecentSongs();
        if (RecentSongs.ItemsSource is SongItem[] previous && previous.SequenceEqual(songs, ReferenceEqualityComparer.Instance))
            return;

        RecentSongs.ItemsSource = songs;
    }

    private void ShowTopArtists(MobileProfileViewModel profile)
    {
        var artists = profile.GetTopArtistsPreview();
        if (TopArtists.ItemsSource is HistoryArtistRow[] previous && previous.SequenceEqual(artists))
            return;

        TopArtists.ItemsSource = artists;
    }

    private void UpdateSelectedAccentSwatch()
    {
        var selected = _connected?.Settings.SelectedAccent;
        foreach (var button in AccentSwatches.GetVisualDescendants().OfType<Button>())
            button.Classes.Set("selected", ReferenceEquals(button.CommandParameter, selected));
    }

    private void GoDiscover(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<MobileMainView>()?.Shell is { } shell)
            shell.SelectedTabIndex = 0;
    }
}
