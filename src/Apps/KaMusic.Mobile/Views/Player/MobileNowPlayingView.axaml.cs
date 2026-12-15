using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaLyrics;
using KaMusic.Mobile.Controls.Extended;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.Services;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Player;

public partial class MobileNowPlayingView : UserControl
{
    private NowPlayingViewModel? _model;
    private PlayerViewModel? _dragPlayer;
    private IMobileActionSheetService? Sheets => this.FindAncestorOfType<MobileMainView>()?.Shell.ActionSheets;

    public MobileNowPlayingView()
    {
        InitializeComponent();
        BindSeek(ProgressSlider);
        SizeChanged += (_, _) => UpdateStage();
        AttachedToVisualTree += (_, _) => SetModel(DataContext as NowPlayingViewModel);
        DetachedFromVisualTree += (_, _) => SetModel(null);
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree()) SetModel(DataContext as NowPlayingViewModel);
            SleepLabel.DataContext = DataContext is NowPlayingViewModel model ? PlayerSleepTimer.For(model.Player) : null;
        };
    }

    internal static bool IsLandscape(Size size) => size.Width >= 560 && size.Width > size.Height && size.Height > 0;

    private void SetModel(NowPlayingViewModel? model)
    {
        if (ReferenceEquals(model, _model)) return;
        if (_model is not null) _model.PropertyChanged -= OnModelChanged;
        CancelSeek();
        LandscapeHost.Child = null;
        _model = model;
        if (_model is not null) _model.PropertyChanged += OnModelChanged;
        UpdateStage();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NowPlayingViewModel.IsOpen) or nameof(NowPlayingViewModel.SelectedThemePreset))
            UpdateStage();
    }

    private void UpdateStage()
    {
        if (_model is not { IsOpen: true } || !IsLandscape(Bounds.Size))
        {
            if (LandscapeHost.Child is not null) CancelSeek();
            LandscapeHost.Child = null;
            PortraitStage.IsVisible = true;
            return;
        }

        if (LandscapeHost.Child is not MobileLandscapeView landscape)
        {
            CancelSeek();
            PortraitStage.IsVisible = false;
            landscape = new MobileLandscapeView();
            landscape.AudioEffects.Click += OnAudioEffectsClick;
            landscape.Speed.Click += OnSpeedClick;
            landscape.Quality.Click += OnQualityClick;
            landscape.Karaoke.Tapped += OnLyricTapped;
            BindSeek(landscape.ProgressSlider);
            LandscapeHost.Child = landscape;
        }
        landscape.ShowTheme(_model);
    }

    private void BindSeek(VelaElasticSlider slider)
    {
        slider.AddHandler(PointerPressedEvent, BeginSeek, RoutingStrategies.Tunnel, handledEventsToo: true);
        slider.AddHandler(PointerReleasedEvent, CommitSeek, RoutingStrategies.Bubble, handledEventsToo: true);
        slider.AddHandler(PointerCaptureLostEvent, CommitSeek, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void BeginSeek(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not NowPlayingViewModel model || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _dragPlayer = model.Player;
        _dragPlayer.BeginProgressDrag();
    }

    private void CommitSeek(object? sender, RoutedEventArgs e)
    {
        var player = _dragPlayer;
        _dragPlayer = null;
        if (sender is VelaElasticSlider slider) player?.CommitProgressDrag(slider.Value);
    }

    private void CancelSeek()
    {
        _dragPlayer?.CancelProgressDrag();
        _dragPlayer = null;
    }

    private void OnLyricTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not LyricView lyrics || e.Source is not Visual source ||
            source.FindAncestorOfType<LyricLineControl>(includeSelf: true)?.Line is not { } line ||
            lyrics.SeekCommand?.CanExecute(line.Start) != true)
            return;

        lyrics.SeekCommand.Execute(line.Start);
        e.Handled = true;
    }

    private void OnSingerClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not NowPlayingViewModel model || model.Player.CurrentPlayingSong is not { } song)
            return;

        if (song.Singers.Count > 1)
        {
            Sheets?.ShowActionSheet(song.Singers.Select(singer => new VelaActionSheetItem
            {
                Title = singer.Name, OnClick = () => model.ViewSingerCommand.Execute(singer)
            }), Header("查看歌手"));
        }
        else if (song.Singers.Count > 0 || !string.IsNullOrWhiteSpace(song.Singer))
        {
            model.ViewSingerCommand.Execute(song.Singers.FirstOrDefault() ?? new SingerLite { Id = -1, Name = song.Singer });
        }
    }

    private void OnAudioEffectsClick(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<MobileMainView>()?.Shell is not { } shell)
            return;

        var settings = shell.Profile.Settings;
        shell.ActionSheets.ShowActionSheet(
        [
            new VelaActionSheetItem
            {
                Title = settings.Surround ? "关闭空间音效" : "开启空间音效",
                Subtitle = "LiveHouse 声场",
                OnClick = () => settings.Surround = !settings.Surround
            },
            .. AudioOutputSettings.ChannelActions(settings),
            new VelaActionSheetItem
            {
                Title = "10 段均衡器", Icon = PlayerIcons.Equalizer, Command = shell.Profile.OpenEqualizerCommand
            }
        ], Header("空间音效与多声道适配"));
    }

    private void OnSpeedClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not NowPlayingViewModel { Player: var player })
            return;

        Sheets?.ShowActionSheet(player.PlaybackSpeedOptions.Select(speed => new VelaActionSheetItem
        {
            Title = speed,
            Icon = speed == player.PlaybackSpeedSelection ? PlayerIcons.Check : null,
            OnClick = () => player.SetPlaybackSpeedOptionCommand.Execute(speed)
        }), Header("播放速度"));
    }

    private void OnQualityClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not NowPlayingViewModel { Player: var player } ||
            this.FindResource("PlaybackQualityDisplayConverter") is not PlaybackQualityDisplayConverter converter)
            return;

        Sheets?.ShowActionSheet(player.QualityOptions.Select(quality => new VelaActionSheetItem
        {
            Title = (string)converter.Convert(quality, typeof(string), null, CultureInfo.CurrentCulture),
            Icon = quality == player.MusicQuality ? PlayerIcons.Check : null,
            OnClick = () => player.QualitySelection = quality
        }), Header("播放音质"));
    }

    private void OnSleepClick(object? sender, RoutedEventArgs e)
    {
        if (SleepLabel.DataContext is not PlayerSleepTimer timer)
            return;

        int[] minutes = [15, 30, 45, 60, 90];
        var options = minutes.Select(duration => new VelaActionSheetItem
        {
            Title = $"{duration} 分钟后", OnClick = () => timer.Schedule(TimeSpan.FromMinutes(duration))
        }).ToList();
        if (timer.IsScheduled)
            options.Add(new VelaActionSheetItem { Title = "关闭定时", OnClick = timer.Cancel });
        Sheets?.ShowActionSheet(options, Header(timer.IsScheduled ? $"将在 {timer.Label} 暂停" : "定时暂停"));
    }

    private static TextBlock Header(string title) => new() { Text = title, FontSize = 18 };
}
