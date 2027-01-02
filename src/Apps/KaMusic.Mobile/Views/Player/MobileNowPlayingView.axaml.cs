using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaLyrics;
using KaMusic.Mobile.Controls.Extended;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Motion;
using KaMusic.Core.Playback;

namespace KaMusic.Mobile.Views.Player;

public partial class MobileNowPlayingView : UserControl
{
    public static readonly StyledProperty<bool> IsLyricsPageActiveProperty =
        AvaloniaProperty.Register<MobileNowPlayingView, bool>(nameof(IsLyricsPageActive));

    private enum StageDrag { Pending, Paging, ScrollingLyrics }

    private readonly TranslateTransform _coverOffset = new();
    private readonly TranslateTransform _lyricsOffset = new();
    private readonly SpringChannel _page = new(0, VelaMotionTokens.Springs.Smooth);
    private readonly SpringRunner _pageRunner;
    private InputElement? _gestureHost;
    private IPointer? _pagePointer;
    private StageDrag _drag;
    private bool _overLyrics;
    private Point _press;
    private double _startPage;
    private double _sampleX;
    private ulong _sampleTime;
    private double _velocity;

    public bool IsLyricsPageActive
    {
        get => GetValue(IsLyricsPageActiveProperty);
        private set => SetValue(IsLyricsPageActiveProperty, value);
    }

    private const double MinProgressStepDip = 0.5;

    private NowPlayingViewModel? _model;
    private PlayerViewModel? _player;
    private PlayerViewModel? _dragPlayer;
    private int _lastDisplayedSecond = -1;
    private IMobileActionSheetService? Sheets => this.FindAncestorOfType<MobileMainView>()?.Shell.ActionSheets;

    public MobileNowPlayingView()
    {
        InitializeComponent();
        _pageRunner = new SpringRunner(this, TickPage);
        ArtworkStage.RenderTransform = _coverOffset;
        LyricsStage.RenderTransform = _lyricsOffset;
        StagePager.SizeChanged += (_, _) => PositionPages();
        StagePager.AddHandler(PointerPressedEvent, OnPagePress, RoutingStrategies.Tunnel);
        StagePager.AddHandler(PointerReleasedEvent, OnPageRelease, RoutingStrategies.Tunnel);
        StagePager.PointerCaptureLost += OnPageCaptureLost;
        BindSeek(ProgressSlider);
        ProgressSlider.SizeChanged += (_, _) => SyncProgress(force: true);
        ProgressSlider.ValueChanged += (_, value) =>
        {
            if (_dragPlayer is not null)
                UpdateCurrentTimeText(value);
        };
        SizeChanged += (_, _) => UpdateStage();
        AttachedToVisualTree += (_, _) =>
        {
            // The sheet also captures in the tunnel. Decide ownership before it sees
            // moves, but only for contacts that began inside the portrait pager.
            _gestureHost = this.FindAncestorOfType<MobileMainView>() ?? (InputElement)StagePager;
            _gestureHost.AddHandler(PointerMovedEvent, OnPageMove, RoutingStrategies.Tunnel);
            MobileBackgroundLifecycle.SuspendedChanged += OnBackgroundSuspendedChanged;
            MobileBackgroundLifecycle.MemoryTrimRequested += OnMemoryTrimRequested;
            SetModel(DataContext as NowPlayingViewModel);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            MobileBackgroundLifecycle.SuspendedChanged -= OnBackgroundSuspendedChanged;
            MobileBackgroundLifecycle.MemoryTrimRequested -= OnMemoryTrimRequested;
            _gestureHost?.RemoveHandler(PointerMovedEvent, OnPageMove);
            _gestureHost = null;
            SetModel(null);
        };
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
        if (_player is not null) _player.PropertyChanged -= OnPlayerChanged;
        CancelSeek();
        LandscapeHost.Child = null;
        _model = model;
        _player = model?.Player;
        if (_model is not null) _model.PropertyChanged += OnModelChanged;
        if (_player is not null) _player.PropertyChanged += OnPlayerChanged;
        UpdateStage();
        SyncProgress(force: true);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(NowPlayingViewModel.IsOpen) or nameof(NowPlayingViewModel.SelectedThemePreset)))
            return;

        if (e.PropertyName == nameof(NowPlayingViewModel.IsOpen) && _model?.IsOpen == true)
            SyncProgress(force: true);

        // Portrait is already mounted and sized at the collapsed stop.
        if (IsLandscape(Bounds.Size) || LandscapeHost.Child is not null)
            UpdateStage();
        else if (_model?.IsOpen != true)
            ResetPager();
    }

    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.TotalDurationSeconds)
            or nameof(PlayerViewModel.CurrentPlayingSong)
            or nameof(PlayerViewModel.IsPlayingAudio))
        {
            if (_model?.IsOpen == true)
                SyncProgress(force: true);
            return;
        }

        if (e.PropertyName == nameof(PlayerViewModel.CurrentPositionSeconds) &&
            _model?.IsOpen == true && _dragPlayer is null)
        {
            SyncProgress(force: false);
        }
    }

    // Skip 16ms playback churn while the expanded player is collapsed, and coalesce visible updates when open.
    private void SyncProgress(bool force)
    {
        if (_player is null)
        {
            if (ProgressSlider.Maximum != 0) ProgressSlider.Maximum = 0;
            if (ProgressSlider.Value != 0) ProgressSlider.Value = 0;
            UpdateCurrentTimeText(0);
            return;
        }

        var duration = _player.TotalDurationSeconds;
        var safeDuration = double.IsFinite(duration) && duration > 0 ? duration : 0;
        if (ProgressSlider.Maximum != safeDuration)
            ProgressSlider.Maximum = safeDuration;

        var position = safeDuration > 0 ? Math.Clamp(_player.CurrentPositionSeconds, 0, safeDuration) : 0;
        UpdateCurrentTimeText(position);

        var trackWidth = ProgressSlider.Bounds.Width;
        if (force || !_player.IsPlayingAudio || safeDuration <= 0 || trackWidth <= 0 || position <= 0 || position >= safeDuration)
        {
            if (Math.Abs(ProgressSlider.Value - position) > 1e-6)
                ProgressSlider.Value = position;
            return;
        }

        var minStepSeconds = safeDuration * (MinProgressStepDip / trackWidth);
        if (Math.Abs(position - ProgressSlider.Value) >= minStepSeconds)
            ProgressSlider.Value = position;
    }

    private void UpdateCurrentTimeText(double seconds)
    {
        var wholeSeconds = double.IsFinite(seconds) && seconds > 0 ? (int)Math.Floor(seconds) : 0;
        if (wholeSeconds == _lastDisplayedSecond)
            return;
        _lastDisplayedSecond = wholeSeconds;
        var minutes = wholeSeconds / 60;
        var rem = wholeSeconds % 60;
        CurrentTimeText.Text = string.Create(CultureInfo.InvariantCulture, $"{minutes:D2}:{rem:D2}");
    }

    private void OnBackgroundSuspendedChanged(bool suspended)
    {
        if (suspended || !this.IsAttachedToVisualTree())
            return;

        UpdateStage();
        if (_model?.IsOpen == true)
            SyncProgress(force: true);
    }

    private void OnMemoryTrimRequested(MemoryTrimSeverity severity)
    {
        if (!MobileBackgroundLifecycle.IsBackgroundSuspended || severity < MemoryTrimSeverity.Moderate)
            return;

        if (LandscapeHost.Child is not null)
        {
            CancelSeek();
            LandscapeHost.Child = null;
            PortraitStage.IsVisible = true;
        }
    }

    private void UpdateStage()
    {
        if (_model is not { IsOpen: true } || !IsLandscape(Bounds.Size) ||
            MobileBackgroundLifecycle.IsBackgroundSuspended)
        {
            if (_model is not { IsOpen: true }) ResetPager();
            if (LandscapeHost.Child is not null) CancelSeek();
            LandscapeHost.Child = null;
            PortraitStage.IsVisible = true;
            return;
        }

        if (LandscapeHost.Child is not MobileLandscapeView landscape)
        {
            ResetPager();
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

    private void OnPageClick(object? sender, RoutedEventArgs e) => SnapPage(sender == LyricsDot || sender == LyricPreview);

    private void OnPagePress(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Pointer.IsPrimary || !e.GetCurrentPoint(StagePager).Properties.IsLeftButtonPressed)
            return;

        // Keep the slider and the entire quick-seek target in charge of their own
        // pointer. The indicator canvas itself also covers the scrollable lyrics.
        for (var source = e.Source as Visual; source != null && source != StagePager; source = source.GetVisualParent())
        {
            if (source == ProgressSlider || source is Control { Name: "PART_SeekIndicatorButton" or "PART_SeekIndicatorPanel" })
                return;
        }

        _pagePointer = e.Pointer;
        _drag = StageDrag.Pending;
        _overLyrics = Karaoke.IsActive && Karaoke.ItemCount > 0 &&
            new Rect(Karaoke.Bounds.Size).Contains(e.GetPosition(Karaoke));
        _press = e.GetPosition(StagePager);
        _sampleX = _press.X;
        _sampleTime = e.Timestamp;
        _velocity = 0;
    }

    private void OnPageMove(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pagePointer || StagePager.Bounds.Width <= 0)
            return;

        if (!e.GetCurrentPoint(StagePager).Properties.IsLeftButtonPressed)
        {
            ResetPager();
            return;
        }

        var position = e.GetPosition(StagePager);
        var delta = position - _press;
        if (_drag == StageDrag.Pending)
        {
            // Wait out the touch slop without giving the sheet a premature lock.
            if (Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y)) < 10)
            {
                e.Handled = true;
                return;
            }
            var horizontal = Math.Abs(delta.X) > Math.Abs(delta.Y);
            if (!horizontal && !_overLyrics)
            {
                _pagePointer = null;
                return;
            }

            _drag = horizontal ? StageDrag.Paging : StageDrag.ScrollingLyrics;
            if (horizontal)
            {
                _pageRunner.Stop();
                _startPage = _page.Value;
            }
            e.PreventGestureRecognition();
            e.Pointer.Capture(StagePager);
        }

        e.Handled = true;
        if (_drag == StageDrag.ScrollingLyrics)
        {
            Karaoke.ScrollBy(delta.Y);
            _press = position;
            return;
        }

        var elapsed = e.Timestamp - _sampleTime;
        if (elapsed >= 16)
        {
            _velocity = (position.X - _sampleX) * 1000 / elapsed;
            _sampleX = position.X;
            _sampleTime = e.Timestamp;
        }

        var page = _startPage - delta.X / StagePager.Bounds.Width;
        var edge = Math.Clamp(page, 0, 1);
        _page.Jump(edge + 0.12 * Math.Tanh((page - edge) * 2));
        PositionPages();
    }

    private void OnPageRelease(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pagePointer) return;
        _pagePointer = null;
        if (_drag == StageDrag.Pending) return;

        e.Handled = true;
        e.Pointer.Capture(null);
        if (_drag == StageDrag.ScrollingLyrics) return;

        var dx = e.GetPosition(StagePager).X - _press.X;
        var velocity = e.Timestamp - _sampleTime <= 80 ? _velocity : 0;
        if (Math.Abs(velocity) > 650)
            SnapPage(velocity < 0);
        else
            SnapPage(Math.Abs(dx) > StagePager.Bounds.Width * 0.25 ? dx < 0 : IsLyricsPageActive);
    }

    private void OnPageCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer != _pagePointer || e.Pointer.Captured == StagePager) return;
        _pagePointer = null;
        if (_drag == StageDrag.Paging) SnapPage(IsLyricsPageActive);
    }

    private void ResetPager()
    {
        var pointer = _pagePointer;
        _pagePointer = null;
        if (pointer?.Captured == StagePager) pointer.Capture(null);
        _pageRunner.Stop();
        _page.Jump(IsLyricsPageActive ? 1 : 0);
        PositionPages();
    }

    private void SnapPage(bool lyrics)
    {
        IsLyricsPageActive = lyrics;
        CoverMark.Width = lyrics ? 6 : 16;
        LyricsMark.Width = lyrics ? 16 : 6;
        _page.SetTarget(lyrics ? 1 : 0);
        PositionPages();
        if (_page.IsAnimating) _pageRunner.Wake();
    }

    private bool TickPage(double elapsed)
    {
        var running = _page.Step(elapsed);
        PositionPages();
        return running;
    }

    private void PositionPages()
    {
        var progress = Math.Clamp(_page.Value, 0, 1);
        var width = StagePager.Bounds.Width;
        _coverOffset.X = -_page.Value * width;
        _lyricsOffset.X = (1 - _page.Value) * width;
        ArtworkStage.IsVisible = progress < 1 || !IsLyricsPageActive;
        LyricsStage.IsVisible = progress > 0 || IsLyricsPageActive;
        LyricsShade.Opacity = progress;
        CoverMark.Opacity = 1 - 0.62 * progress;
        LyricsMark.Opacity = 0.38 + 0.62 * progress;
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
        if (sender is VelaElasticSlider slider)
        {
            player?.CommitProgressDrag(slider.Value);
            UpdateCurrentTimeText(slider.Value);
        }
    }

    private void CancelSeek()
    {
        _dragPlayer?.CancelProgressDrag();
        _dragPlayer = null;
        if (_model?.IsOpen == true)
            SyncProgress(force: true);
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

        if (this.FindAncestorOfType<MobileMainView>()?.Shell.SongInteractions is { } interactions)
            interactions.OpenSinger(song, singer => model.ViewSingerCommand.Execute(singer));
        else if (MobileSongInteractionService.ResolveSingers(song) is [var only, ..])
            model.ViewSingerCommand.Execute(only);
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
        options.Add(new VelaActionSheetItem
        {
            Title = "播完当前曲停止",
            Icon = timer.Mode == SleepTimerMode.AfterCurrentTrack ? PlayerIcons.Check : null,
            OnClick = timer.ScheduleAfterCurrentTrack
        });
        options.Add(new VelaActionSheetItem
        {
            Title = timer.FadeOutEnabled ? "尾声音量渐弱淡出（已开启）" : "尾声音量渐弱淡出（已关闭）",
            Subtitle = "最后 15 秒平滑淡出，暂停后自动恢复原音量",
            Icon = timer.FadeOutEnabled ? PlayerIcons.Check : null,
            OnClick = timer.ToggleFadeOut
        });
        if (timer.IsScheduled)
            options.Add(new VelaActionSheetItem { Title = "关闭定时", OnClick = timer.Cancel });
        Sheets?.ShowActionSheet(options, Header(timer.HeaderText));
    }

    private void OnLyricOffsetClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not NowPlayingViewModel { Player: var player })
            return;

        var options = new List<VelaActionSheetItem>
        {
            new()
            {
                Title = "歌词提前 0.2 秒 (+0.2s)",
                OnClick = () => player.AdjustCurrentTrackLyricOffsetCommand.Execute(200)
            },
            new()
            {
                Title = "歌词延后 0.2 秒 (-0.2s)",
                OnClick = () => player.AdjustCurrentTrackLyricOffsetCommand.Execute(-200)
            },
            new()
            {
                Title = "歌词提前 1.0 秒 (+1.0s)",
                OnClick = () => player.AdjustCurrentTrackLyricOffsetCommand.Execute(1000)
            },
            new()
            {
                Title = "歌词延后 1.0 秒 (-1.0s)",
                OnClick = () => player.AdjustCurrentTrackLyricOffsetCommand.Execute(-1000)
            }
        };

        if (player.CurrentTrackLyricOffsetMs != 0)
        {
            options.Add(new VelaActionSheetItem
            {
                Title = "重置本曲偏移 (0.0s)",
                OnClick = () => player.ResetCurrentTrackLyricOffsetCommand.Execute(null)
            });
        }

        Sheets?.ShowActionSheet(
            options,
            Header($"歌词偏移 · 单曲 {player.CurrentTrackLyricOffsetDisplay}（全局 {player.GlobalLyricOffsetDisplay}）"));
    }

    private static TextBlock Header(string title) => new() { Text = title, FontSize = 18 };
}
