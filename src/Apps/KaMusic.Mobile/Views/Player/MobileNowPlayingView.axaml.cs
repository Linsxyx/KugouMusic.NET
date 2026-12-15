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
    private PlayerViewModel? _dragPlayer;
    private IMobileActionSheetService? Sheets => this.FindAncestorOfType<MobileMainView>()?.Shell.ActionSheets;

    public MobileNowPlayingView()
    {
        InitializeComponent();
        ProgressSlider.AddHandler(PointerPressedEvent, BeginSeek, RoutingStrategies.Tunnel, handledEventsToo: true);
        ProgressSlider.AddHandler(PointerReleasedEvent, CommitSeek, RoutingStrategies.Bubble, handledEventsToo: true);
        ProgressSlider.AddHandler(PointerCaptureLostEvent, CommitSeek, RoutingStrategies.Bubble, handledEventsToo: true);
        DetachedFromVisualTree += (_, _) => CancelSeek();
        DataContextChanged += (_, _) =>
        {
            CancelSeek();
            SleepLabel.DataContext = DataContext is NowPlayingViewModel model ? PlayerSleepTimer.For(model.Player) : null;
        };
    }

    private void BeginSeek(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not NowPlayingViewModel model || !e.GetCurrentPoint(ProgressSlider).Properties.IsLeftButtonPressed)
            return;

        _dragPlayer = model.Player;
        _dragPlayer.BeginProgressDrag();
    }

    private void CommitSeek(object? sender, RoutedEventArgs e)
    {
        var player = _dragPlayer;
        _dragPlayer = null;
        player?.CommitProgressDrag(ProgressSlider.Value);
    }

    private void CancelSeek()
    {
        _dragPlayer?.CancelProgressDrag();
        _dragPlayer = null;
    }

    private void OnLyricTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source ||
            source.FindAncestorOfType<LyricLineControl>(includeSelf: true)?.Line is not { } line ||
            Karaoke.SeekCommand?.CanExecute(line.Start) != true)
            return;

        Karaoke.SeekCommand.Execute(line.Start);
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
