using System.Globalization;
using KaMusic.Cli.Models;
using KaMusic.Cli.Tui;
using KaMusic.Core.Ipc;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Playback;

namespace KaMusic.Cli.Services;

/// <summary>
///     CLI TUI 侧本机 IPC 宿主：将外部子命令与桌面端互斥接棒请求安全转发到 <see cref="TerminalPlaybackService" />，
///     并实时广播播放状态与逐行歌词事件给订阅者（如 `kamusic lyrics --follow`）。
/// </summary>
internal sealed class TerminalPlaybackIpcHost : ILocalPlaybackIpcHost, IDisposable
{
    private readonly TerminalPlaybackService _playback;
    private readonly TerminalLyricsService _lyrics;
    private readonly TerminalDataService? _data;
    private readonly UiDispatcher? _dispatcher;
    private readonly string _version;
    private readonly string? _baseDir;
    private readonly string? _instanceTag;
    private readonly Lock _gate = new();
    private LocalPlaybackIpcServer? _server;
    private PlaybackStateSnapshot? _lastSnapshot;
    private int _disposed;

    public TerminalPlaybackIpcHost(
        TerminalPlaybackService playback,
        TerminalLyricsService lyrics,
        TerminalDataService? data = null,
        UiDispatcher? dispatcher = null,
        string version = "",
        string? baseDir = null,
        string? instanceTag = null)
    {
        _playback = playback ?? throw new ArgumentNullException(nameof(playback));
        _lyrics = lyrics ?? throw new ArgumentNullException(nameof(lyrics));
        _data = data;
        _dispatcher = dispatcher;
        _version = version;
        _baseDir = baseDir;
        _instanceTag = instanceTag;
    }

    public string? Endpoint
    {
        get
        {
            lock (_gate)
                return _server?.Endpoint;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
                return _server?.IsRunning == true;
        }
    }

    public void SetEnabled(bool enabled)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_gate)
        {
            if (enabled)
            {
                if (_server != null)
                    return;

                var server = new LocalPlaybackIpcServer(
                    IpcRoles.Cli,
                    this,
                    _version,
                    _baseDir,
                    _instanceTag,
                    CliLog.CreateLogger<LocalPlaybackIpcServer>());
                server.Start();
                _server = server;
                _playback.SetSelfIpcEndpointProvider(() => Endpoint);
            }
            else if (_server != null)
            {
                _server.Dispose();
                _server = null;
                _playback.SetSelfIpcEndpointProvider(null);
            }
        }
    }

    public void SyncSnapshot(PlaybackStateSnapshot snapshot)
    {
        _lastSnapshot = snapshot;
        LocalPlaybackIpcServer? server;
        lock (_gate)
            server = _server;

        if (server is { IsRunning: true })
            server.PublishStatus(BuildStatusSnapshot(snapshot));
    }

    public IpcStatusSnapshot CaptureStatusSnapshot()
    {
        var snapshot = _lastSnapshot ?? _playback.GetSnapshot();
        return BuildStatusSnapshot(snapshot);
    }

    public string? CaptureLyricsLrc() => _playback.GetFormattedLrcLyrics();

    public Task<IpcResponse> ExecuteCommandAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        if (_dispatcher == null)
            return ExecuteCoreAsync(request);

        var tcs = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(async () =>
        {
            try
            {
                var response = await ExecuteCoreAsync(request).ConfigureAwait(false);
                tcs.TrySetResult(response);
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(IpcResponse.Fail(ex.Message));
            }
        });
        return tcs.Task;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_gate)
        {
            _server?.Dispose();
            _server = null;
        }

        _playback.SetSelfIpcEndpointProvider(null);
    }

    private async Task<IpcResponse> ExecuteCoreAsync(IpcRequest request)
    {
        var cmd = request.Cmd.Trim().ToLowerInvariant();
        var arg = request.Arg?.Trim();

        switch (cmd)
        {
            case IpcCommands.Play:
                _playback.Play();
                return IpcResponse.Success("已恢复播放", BuildStatusSnapshot(_playback.GetSnapshot()));

            case IpcCommands.Pause:
                if (string.Equals(request.Reason, "peer_handoff", StringComparison.OrdinalIgnoreCase))
                    _playback.PauseForPeerHandoff();
                else
                    _playback.Pause();
                return IpcResponse.Success("已暂停", BuildStatusSnapshot(_playback.GetSnapshot()));

            case IpcCommands.Toggle:
                _playback.TogglePlayPause();
                return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));

            case IpcCommands.Next:
                await _playback.PlayNextAsync().ConfigureAwait(false);
                return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));

            case IpcCommands.Prev:
                await _playback.PlayPreviousAsync().ConfigureAwait(false);
                return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));

            case IpcCommands.Seek:
                return HandleSeek(arg);

            case IpcCommands.Volume:
                return HandleVolume(arg);

            case IpcCommands.Like:
                return await HandleLikeAsync(arg).ConfigureAwait(false);

            case IpcCommands.Sleep:
                return HandleSleep(arg);

            case IpcCommands.LyricOffset:
                return HandleLyricOffset(arg);

            default:
                return IpcResponse.Fail($"不支持的命令：{request.Cmd}");
        }
    }

    private IpcResponse HandleSeek(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
            return IpcResponse.Fail("缺少 seek 参数，例如 +10 / -10 / 01:20 / 75");

        var trimmed = arg.Trim();
        if (trimmed.StartsWith('+') || trimmed.StartsWith('-'))
        {
            if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var deltaSec))
                return IpcResponse.Fail($"无法解析相对跳转秒数：{arg}");

            _playback.SeekRelative(TimeSpan.FromSeconds(deltaSec));
            return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));
        }

        if (TryParseAbsoluteSeconds(trimmed, out var targetSec))
        {
            _playback.SeekTo(TimeSpan.FromSeconds(Math.Max(0, targetSec)));
            return IpcResponse.Success($"已跳转到 {TimeSpan.FromSeconds(Math.Max(0, targetSec)):mm\\:ss}", BuildStatusSnapshot(_playback.GetSnapshot()));
        }

        return IpcResponse.Fail($"无法解析跳转位置：{arg}");
    }

    private IpcResponse HandleVolume(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
            return IpcResponse.Fail("缺少音量参数，例如 80 / +5 / -5");

        var trimmed = arg.Trim().TrimEnd('%');
        if (trimmed.StartsWith('+') || trimmed.StartsWith('-'))
        {
            if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var deltaPct))
                return IpcResponse.Fail($"无法解析音量增量：{arg}");

            _playback.ChangeVolume(deltaPct / 100f);
            var snap = _playback.GetSnapshot();
            return IpcResponse.Success($"音量 {(int)Math.Round(snap.Volume * 100)}%", BuildStatusSnapshot(snap));
        }

        if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var targetVal))
            return IpcResponse.Fail($"无法解析目标音量：{arg}");

        var normalized = targetVal > 1.0f ? targetVal / 100f : targetVal;
        _playback.SetVolume(Math.Clamp(normalized, 0f, 1f));
        var updated = _playback.GetSnapshot();
        return IpcResponse.Success($"音量 {(int)Math.Round(updated.Volume * 100)}%", BuildStatusSnapshot(updated));
    }

    private async Task<IpcResponse> HandleLikeAsync(string? arg)
    {
        var current = _playback.CurrentSong;
        if (current == null)
            return IpcResponse.Fail("当前没有正在播放的歌曲");

        if (_data == null)
            return IpcResponse.Fail("当前实例未挂载收藏服务");

        var currentlyLiked = _data.IsLiked(current.Hash);
        if (string.Equals(arg, "like", StringComparison.OrdinalIgnoreCase) && currentlyLiked)
            return IpcResponse.Success("已在喜欢列表中", BuildStatusSnapshot(_playback.GetSnapshot()));

        if (string.Equals(arg, "unlike", StringComparison.OrdinalIgnoreCase) && !currentlyLiked)
            return IpcResponse.Success("当前歌曲未在喜欢列表中", BuildStatusSnapshot(_playback.GetSnapshot()));

        var (success, _, message) = await _data.ToggleFavoriteAsync(current).ConfigureAwait(false);
        return success
            ? IpcResponse.Success(message, BuildStatusSnapshot(_playback.GetSnapshot()))
            : IpcResponse.Fail(message);
    }

    private IpcResponse HandleSleep(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
            return IpcResponse.Fail("缺少睡眠定时参数，例如 15m / 30 / track / off");

        var trimmed = arg.Trim().ToLowerInvariant();
        if (trimmed is "off" or "cancel" or "0")
        {
            _playback.CancelSleepTimer();
            return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));
        }

        if (trimmed is "track" or "current" or "song" or "after")
        {
            _playback.SetSleepTimerAfterCurrentTrack();
            return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));
        }

        var rawMinutes = trimmed.EndsWith('m') ? trimmed[..^1] : trimmed;
        if (int.TryParse(rawMinutes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes > 0)
        {
            _playback.SetSleepTimerMinutes(minutes);
            return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));
        }

        return IpcResponse.Fail($"无效的睡眠定时参数：{arg}（支持 off / track / 分钟数如 15m）");
    }

    private IpcResponse HandleLyricOffset(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
            return IpcResponse.Fail("缺少歌词偏移参数，例如 +200 / -200 / reset");

        var trimmed = arg.Trim().ToLowerInvariant();
        if (trimmed is "reset" or "0")
        {
            _playback.ResetCurrentTrackLyricOffset();
            return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));
        }

        var unitAdjusted = trimmed.EndsWith("ms", StringComparison.Ordinal) ? trimmed[..^2] : trimmed;
        if (unitAdjusted.StartsWith('+') || unitAdjusted.StartsWith('-'))
        {
            if (int.TryParse(unitAdjusted, NumberStyles.Integer, CultureInfo.InvariantCulture, out var deltaMs))
            {
                _playback.AdjustCurrentTrackLyricOffsetMs(deltaMs);
                return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));
            }
        }
        else if (int.TryParse(unitAdjusted, NumberStyles.Integer, CultureInfo.InvariantCulture, out var absoluteMs))
        {
            _playback.SetCurrentTrackLyricOffsetMs(absoluteMs);
            return IpcResponse.Success(_playback.StatusMessage, BuildStatusSnapshot(_playback.GetSnapshot()));
        }

        return IpcResponse.Fail($"无效的歌词偏移参数：{arg}（支持 +200 / -200 / reset）");
    }

    private IpcStatusSnapshot BuildStatusSnapshot(PlaybackStateSnapshot snapshot)
    {
        var current = snapshot.CurrentSong;
        var state = snapshot.IsPlaying ? "playing" : snapshot.IsPaused ? "paused" : "stopped";
        var (_, primaryLyric, secondaryLyric, _) = _lyrics.GetCurrentLineInfo(
            snapshot.Position,
            snapshot.LyricMode,
            snapshot.EffectiveLyricOffsetMs);

        return new IpcStatusSnapshot
        {
            Running = true,
            Role = IpcRoles.Cli,
            Pid = Environment.ProcessId,
            State = state,
            TrackId = current?.PlaybackIdentity,
            Title = current?.Name,
            Artist = current?.Singer,
            Album = current?.AlbumName,
            Cover = current?.Cover,
            PositionSeconds = snapshot.Position.TotalSeconds,
            DurationSeconds = snapshot.Duration.TotalSeconds,
            Volume = snapshot.Volume,
            PlaybackSpeed = snapshot.PlaybackSpeed,
            IsShuffle = snapshot.IsShuffle,
            IsRepeatOne = snapshot.IsRepeatOne,
            IsFavorite = current != null && (_data?.IsLiked(current.Hash) ?? current.IsFavorite),
            Quality = _playback.MusicQuality,
            QueueCount = snapshot.Queue.Count,
            CurrentLyricLine = string.IsNullOrWhiteSpace(primaryLyric) ? null : primaryLyric,
            CurrentLyricTranslation = secondaryLyric,
            LyricOffsetMs = snapshot.EffectiveLyricOffsetMs,
            SleepTimerMode = snapshot.SleepTimerMode == SleepTimerMode.Off ? null : snapshot.SleepTimerMode.ToString(),
            SleepTimerRemaining = string.IsNullOrWhiteSpace(snapshot.SleepTimerBadge) ? null : snapshot.SleepTimerBadge
        };
    }

    private static bool TryParseAbsoluteSeconds(string value, out double seconds)
    {
        seconds = 0;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
            return double.IsFinite(seconds) && seconds >= 0;

        var parts = value.Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mins) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) &&
            mins >= 0 && secs >= 0)
        {
            seconds = mins * 60 + secs;
            return true;
        }

        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hrs) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) &&
            hrs >= 0 && m >= 0 && s >= 0)
        {
            seconds = hrs * 3600 + m * 60 + s;
            return true;
        }

        return false;
    }
}
