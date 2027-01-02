using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using KaMusic.Core.Ipc;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     桌面端本机 IPC 宿主控制器：响应 kamusic 非交互子命令与实时状态/歌词订阅，并在桌面端开播时通知同机 CLI 自动暂停。
/// </summary>
public sealed class DesktopPlaybackIpcController : ILocalPlaybackIpcHost, IDisposable
{
    private readonly PlayerViewModel _player;
    private readonly ILogger<DesktopPlaybackIpcController> _logger;
    private readonly DispatcherTimer _publishTimer;
    private LocalPlaybackIpcServer? _server;
    private bool _wasPlaying;
    private int _disposed;

    public DesktopPlaybackIpcController(
        PlayerViewModel player,
        ILogger<DesktopPlaybackIpcController> logger)
    {
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _player.PropertyChanged += OnPlayerPropertyChanged;
        _publishTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _publishTimer.Tick += (_, _) => PublishCurrentState();
    }

    public bool IsEnabled => _server?.IsRunning == true;

    public void SetEnabled(bool enabled)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (enabled)
        {
            if (_server != null)
                return;

            var version = typeof(DesktopPlaybackIpcController).Assembly.GetName().Version?.ToString() ?? "dev";
            _server = new LocalPlaybackIpcServer(
                IpcRoles.Desktop,
                this,
                version: version,
                logger: null);
            _server.Start();
            if (!_publishTimer.IsEnabled)
                _publishTimer.Start();
            PublishCurrentState();
        }
        else
        {
            _publishTimer.Stop();
            _server?.Dispose();
            _server = null;
        }
    }

    public IpcStatusSnapshot CaptureStatusSnapshot()
    {
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            try
            {
                return Dispatcher.UIThread.InvokeAsync(CaptureStatusSnapshotOnUiThread).GetAwaiter().GetResult();
            }
            catch
            {
                return IpcStatusSnapshot.NotRunning;
            }
        }

        return CaptureStatusSnapshotOnUiThread();
    }

    public string? CaptureLyricsLrc()
    {
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            try
            {
                return Dispatcher.UIThread.InvokeAsync(_player.FormatCurrentLyricsAsLrc).GetAwaiter().GetResult();
            }
            catch
            {
                return null;
            }
        }

        return _player.FormatCurrentLyricsAsLrc();
    }

    public async Task<IpcResponse> ExecuteCommandAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return IpcResponse.Fail("桌面客户端正在退出");

        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => ExecuteOnUiThreadAsync(request));
        }

        return await ExecuteOnUiThreadAsync(request);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _player.PropertyChanged -= OnPlayerPropertyChanged;
        _publishTimer.Stop();
        _server?.Dispose();
        _server = null;
    }

    private void OnPlayerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.IsPlayingAudio))
        {
            var isPlaying = _player.IsPlayingAudio;
            if (isPlaying && !_wasPlaying && _server != null)
            {
                var endpoint = _server.Endpoint;
                _ = Task.Run(() => LocalPlaybackIpcClient.NotifyPeersToPauseAsync(Environment.ProcessId, selfEndpoint: endpoint));
            }

            _wasPlaying = isPlaying;
        }

        if (e.PropertyName is nameof(PlayerViewModel.IsPlayingAudio)
            or nameof(PlayerViewModel.DisplayedPlayingSong)
            or nameof(PlayerViewModel.CurrentLyricLine)
            or nameof(PlayerViewModel.IsLiked)
            or nameof(PlayerViewModel.MusicVolume)
            or nameof(PlayerViewModel.PlaybackSpeed)
            or nameof(PlayerViewModel.SleepTimerBadgeText)
            or nameof(PlayerViewModel.EffectiveLyricOffsetMs))
        {
            PublishCurrentState();
        }
    }

    private void PublishCurrentState()
    {
        var server = _server;
        if (server == null || !server.IsRunning)
            return;

        try
        {
            server.PublishStatus(CaptureStatusSnapshotOnUiThread());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "推送桌面端 IPC 状态失败");
        }
    }

    private IpcStatusSnapshot CaptureStatusSnapshotOnUiThread()
    {
        var song = _player.DisplayedPlayingSong ?? _player.CurrentPlayingSong;
        var state = song == null ? "stopped" : _player.IsPlayingAudio ? "playing" : "paused";
        var trackKey = song == null ? null : LyricOffsetStore.BuildTrackKey(song.ToTrack());
        return new IpcStatusSnapshot
        {
            Running = true,
            Role = IpcRoles.Desktop,
            Pid = Environment.ProcessId,
            State = state,
            TrackId = trackKey,
            Title = song?.DisplayTitle,
            Artist = song?.Singer,
            Album = song?.AlbumName,
            Cover = song?.Cover,
            PositionSeconds = _player.CurrentPlaybackPositionSeconds,
            DurationSeconds = _player.TotalDurationSeconds,
            Volume = _player.MusicVolume,
            PlaybackSpeed = _player.PlaybackSpeed,
            IsShuffle = _player.IsShuffleMode,
            IsRepeatOne = _player.IsRepeatOneMode,
            IsFavorite = _player.IsLiked,
            Quality = _player.MusicQuality,
            QueueCount = _player.DisplayPlaybackQueueCount,
            CurrentLyricLine = _player.CurrentLyricLine?.Content,
            CurrentLyricTranslation = _player.CurrentLyricLine?.Translation,
            LyricOffsetMs = _player.EffectiveLyricOffsetMs,
            SleepTimerMode = _player.IsSleepTimerActive ? _player.CurrentSleepTimerMode.ToString() : null,
            SleepTimerRemaining = _player.IsSleepTimerActive ? _player.SleepTimerBadgeText : null
        };
    }

    private async Task<IpcResponse> ExecuteOnUiThreadAsync(IpcRequest request)
    {
        var cmd = request.Cmd.Trim().ToLowerInvariant();
        var arg = request.Arg?.Trim() ?? "";
        switch (cmd)
        {
            case IpcCommands.Play:
                if (!_player.IsPlayingAudio)
                    ((IPlaybackCommands)_player).TogglePlayPause();
                return IpcResponse.Success("playing", CaptureStatusSnapshotOnUiThread());

            case IpcCommands.Pause:
                if (string.Equals(request.Reason, "peer_handoff", StringComparison.OrdinalIgnoreCase))
                    _player.PauseForPeerHandoff();
                else if (_player.IsPlayingAudio)
                    ((IPlaybackCommands)_player).TogglePlayPause();
                return IpcResponse.Success("paused", CaptureStatusSnapshotOnUiThread());

            case IpcCommands.Toggle:
                ((IPlaybackCommands)_player).TogglePlayPause();
                return IpcResponse.Success("toggled", CaptureStatusSnapshotOnUiThread());

            case IpcCommands.Next:
                await ((IPlaybackCommands)_player).PlayNextAsync();
                return IpcResponse.Success("next", CaptureStatusSnapshotOnUiThread());

            case IpcCommands.Prev:
                await ((IPlaybackCommands)_player).PlayPreviousAsync();
                return IpcResponse.Success("prev", CaptureStatusSnapshotOnUiThread());

            case IpcCommands.Seek:
                if (!TryParseSeekTarget(arg, _player.CurrentPlaybackPositionSeconds, out var targetSec))
                    return IpcResponse.Fail($"无法解析跳转时间：{arg}");
                _player.SeekToPlaybackPosition(targetSec);
                return IpcResponse.Success($"seek:{targetSec:0.#}s", CaptureStatusSnapshotOnUiThread());

            case IpcCommands.Volume:
                if (!TryParseVolumeTarget(arg, _player.MusicVolume, out var targetVol))
                    return IpcResponse.Fail($"无法解析音量参数：{arg}");
                _player.MusicVolume = targetVol;
                return IpcResponse.Success($"volume:{(int)Math.Round(targetVol * 100)}%", CaptureStatusSnapshotOnUiThread());

            case IpcCommands.Like:
                var wantUnlike = string.Equals(arg, "unlike", StringComparison.OrdinalIgnoreCase);
                var wantLike = string.Equals(arg, "like", StringComparison.OrdinalIgnoreCase);
                if ((!wantLike && !wantUnlike) || (wantLike && !_player.IsLiked) || (wantUnlike && _player.IsLiked))
                    await _player.ToggleLikeCommand.ExecuteAsync(null);
                return IpcResponse.Success(_player.IsLiked ? "liked" : "unliked", CaptureStatusSnapshotOnUiThread());

            case IpcCommands.Sleep:
                return ApplySleepCommand(arg);

            case IpcCommands.LyricOffset:
                return ApplyLyricOffsetCommand(arg);

            default:
                return IpcResponse.Fail($"未知命令：{request.Cmd}");
        }
    }

    private IpcResponse ApplySleepCommand(string arg)
    {
        if (string.IsNullOrWhiteSpace(arg) || string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "cancel", StringComparison.OrdinalIgnoreCase))
        {
            _player.CancelSleepTimerCommand.Execute(null);
            return IpcResponse.Success("已取消睡眠定时", CaptureStatusSnapshotOnUiThread());
        }

        if (string.Equals(arg, "track", StringComparison.OrdinalIgnoreCase))
        {
            _player.SetSleepTimerAfterCurrentTrackCommand.Execute(null);
            return IpcResponse.Success("已设为播完当前曲停止", CaptureStatusSnapshotOnUiThread());
        }

        var normalized = arg.EndsWith('m') || arg.EndsWith('M') ? arg[..^1] : arg;
        if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) && minutes > 0)
        {
            _player.SetSleepTimerCountdown(TimeSpan.FromMinutes(minutes));
            return IpcResponse.Success($"已设置 {minutes:0.#} 分钟后暂停", CaptureStatusSnapshotOnUiThread());
        }

        return IpcResponse.Fail($"无效睡眠定时参数：{arg}（支持 off / track / 分钟数如 15m）");
    }

    private IpcResponse ApplyLyricOffsetCommand(string arg)
    {
        if (string.Equals(arg, "reset", StringComparison.OrdinalIgnoreCase) || arg == "0")
        {
            _player.ResetCurrentTrackLyricOffsetCommand.Execute(null);
            return IpcResponse.Success("已重置当前歌曲歌词偏移", CaptureStatusSnapshotOnUiThread());
        }

        if ((arg.StartsWith('+') || arg.StartsWith('-')) &&
            int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var deltaMs))
        {
            _player.AdjustCurrentTrackLyricOffsetCommand.Execute(deltaMs);
            return IpcResponse.Success($"歌词偏移：{_player.CurrentTrackLyricOffsetDisplay}", CaptureStatusSnapshotOnUiThread());
        }

        return IpcResponse.Fail($"无效歌词偏移参数：{arg}（支持 +200 / -200 / reset）");
    }

    internal static bool TryParseSeekTarget(string arg, double currentSeconds, out double targetSeconds)
    {
        targetSeconds = 0;
        if (string.IsNullOrWhiteSpace(arg))
            return false;

        if (arg.StartsWith('+') || arg.StartsWith('-'))
        {
            var trimmed = arg.EndsWith('s') || arg.EndsWith('S') ? arg[..^1] : arg;
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var delta))
            {
                targetSeconds = Math.Max(0, currentSeconds + delta);
                return true;
            }

            return false;
        }

        if (arg.Contains(':'))
        {
            var parts = arg.Split(':');
            if (parts.Length == 2 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var min) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec))
            {
                targetSeconds = Math.Max(0, min * 60 + sec);
                return true;
            }

            return false;
        }

        var secText = arg.EndsWith('s') || arg.EndsWith('S') ? arg[..^1] : arg;
        if (double.TryParse(secText, NumberStyles.Float, CultureInfo.InvariantCulture, out var absolute))
        {
            targetSeconds = Math.Max(0, absolute);
            return true;
        }

        return false;
    }

    internal static bool TryParseVolumeTarget(string arg, float currentVolume, out float targetVolume)
    {
        targetVolume = currentVolume;
        if (string.IsNullOrWhiteSpace(arg))
            return false;

        var clean = arg.TrimEnd('%');
        var isRelative = clean.StartsWith('+') || clean.StartsWith('-');
        if (!float.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return false;

        var normalized = MathF.Abs(value) > 1f || isRelative || arg.EndsWith('%') ? value / 100f : value;
        targetVolume = Math.Clamp(isRelative ? currentVolume + normalized : normalized, 0f, 1f);
        return true;
    }
}
