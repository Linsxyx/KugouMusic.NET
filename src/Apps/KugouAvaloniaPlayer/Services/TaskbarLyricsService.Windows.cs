#if KUGOU_WINDOWS
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services;

public sealed class TaskbarLyricsService : ITaskbarLyricsService
{
    private static readonly TimeSpan PositionThrottleInterval = TimeSpan.FromMilliseconds(50);
    private const double ImmediateSeekThresholdMs = 250d;

    private readonly ILogger<TaskbarLyricsService> _logger;
    private readonly Lock _sync = new();
    private readonly PlayerViewModel _player;
    private Process? _process;
    private StreamWriter? _writer;
    private Timer? _sendTimer;

    // Cached lyric wire segment: "{lineStartMs}\t{lineDurationMs}\t{primaryHex}\t{secondaryHex}\t{wordsEncoded}"
    private bool _hasCachedLyricPayload;
    private LyricLineViewModel? _cachedLine;
    private string _cachedPrimary = string.Empty;
    private string _cachedSecondary = string.Empty;
    private double _cachedLineStartTime;
    private double _cachedLineDuration;
    private int _cachedWordCount;
    private string _cachedLyricPayload = "0\t0\t\t\t";

    // Cached style wire segment: "{alignment}\t{fontFamilyHex}\t{fontSize}\t{unplayedArgb}\t{playedArgb}\t{offset}"
    private bool _hasCachedStylePayload;
    private LyricAlignmentOption _cachedAlignment;
    private string? _cachedFontFamilyRaw;
    private int _cachedFontSizeRaw;
    private string? _cachedUnplayedColorRaw;
    private string? _cachedPlayedColorRaw;
    private int _cachedHorizontalOffsetRaw;
    private string _cachedStylePayload = string.Empty;

    private string _cachedSuffix = string.Empty;

    // Latest snapshot protected by _sync (assembled on background send to avoid UI-thread string allocs on throttled ticks)
    private double _latestPositionMs;
    private bool _latestIsPlaying;
    private double _latestPlaybackSpeed = 1d;
    private string? _latestSuffix;
    private double _lastCapturedPositionMs = double.NaN;
    private bool _lastCapturedIsPlaying;
    private double _lastCapturedPlaybackSpeed = 1d;
    private bool _hasCapturedSnapshot;
    private long _lastSendTimestamp;
    private int _stateVersion;
    private int _sentVersion = -1;
    private bool _timerScheduled;
    private bool _urgentPending;
    private bool _isSending;
    private bool _isEnabled;
    private bool _disposed;

    public event Action<bool>? IsEnabledChanged;

    public TaskbarLyricsService(PlayerViewModel player, ILogger<TaskbarLyricsService> logger)
    {
        _player = player;
        _logger = logger;
        _player.PropertyChanged += OnPlayerPropertyChanged;
    }

    public bool IsSupported => true;
    public bool IsEnabled
    {
        get
        {
            lock (_sync)
                return _isEnabled;
        }
    }

    public void SetEnabled(bool enabled)
    {
        DetachedSession? sessionToDispose;
        bool captureLatest;
        bool notifyChanged;
        bool currentEnabled;
        lock (_sync)
        {
            if (_disposed || enabled == _isEnabled)
                return;

            var previousEnabled = _isEnabled;
            sessionToDispose = enabled
                ? StartCoreLocked()
                : DetachSessionLocked();
            currentEnabled = _isEnabled;
            notifyChanged = currentEnabled != previousEnabled;
            captureLatest = enabled && _isEnabled;
        }

        if (captureLatest)
            CaptureLatestMessage(immediate: true, forceRebuildCache: true);
        if (notifyChanged)
            IsEnabledChanged?.Invoke(currentEnabled);
        DisposeSession(sessionToDispose);
    }

    public void Refresh()
    {
        if (IsEnabled)
            CaptureLatestMessage(immediate: true, forceRebuildCache: true);
    }

    private DetachedSession? StartCoreLocked()
    {
        var executablePath = Path.Combine(AppContext.BaseDirectory, "KugouTaskbarLyrics.exe");
        if (!File.Exists(executablePath))
        {
            _logger.LogWarning("找不到原生任务栏歌词程序: {ExecutablePath}", executablePath);
            return null;
        }

        try
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false
                },
                EnableRaisingEvents = true
            };
            process.Exited += OnProcessExited;
            if (!process.Start())
            {
                process.Dispose();
                return null;
            }

            _process = process;
            _writer = process.StandardInput;
            _writer.AutoFlush = true;
            _isEnabled = true;
            _sentVersion = -1;
            _timerScheduled = false;
            _urgentPending = false;
            _lastSendTimestamp = 0;
            _lastCapturedPositionMs = double.NaN;
            _hasCapturedSnapshot = false;
            _sendTimer = new Timer(SendLatestMessage, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "启动原生任务栏歌词失败。");
            return DetachSessionLocked();
        }
    }

    private DetachedSession? DetachSessionLocked()
    {
        _isEnabled = false;
        _timerScheduled = false;
        _urgentPending = false;

        var process = _process;
        var writer = _writer;
        var timer = _sendTimer;

        _process = null;
        _writer = null;
        _sendTimer = null;

        return process == null && writer == null && timer == null
            ? null
            : new DetachedSession(process, writer, timer);
    }

    private void DisposeSession(DetachedSession? session)
    {
        if (session == null)
            return;

        session.Timer?.Dispose();
        var process = session.Process;

        try
        {
            if (process != null)
                process.Exited -= OnProcessExited;

            session.Writer?.Dispose();
            if (process is not { HasExited: false } || process.WaitForExit(500)) return;
            process.Kill(entireProcessTree: true);
            process.WaitForExit(500);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "释放任务栏歌词进程时发生异常。");
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void CheckProcessVcRuntimeExitCode(Process? process)
    {
        if (process is null)
            return;

        try
        {
            if (process.HasExited || process.WaitForExit(100))
                WindowsVcRedistHelper.TryPromptOnProcessExitCode(process.ExitCode, "Windows 任务栏歌词");
        }
        catch
        {
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        DetachedSession? session;
        bool notifyDisabled;
        lock (_sync)
        {
            if (!ReferenceEquals(sender, _process))
                return;

            notifyDisabled = _isEnabled;
            session = DetachSessionLocked();
        }

        CheckProcessVcRuntimeExitCode(session?.Process);
        if (notifyDisabled)
            IsEnabledChanged?.Invoke(false);
        DisposeSession(session);
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsEnabled)
            return;

        if (e.PropertyName is nameof(PlayerViewModel.CurrentLyricLine)
            or nameof(PlayerViewModel.IsPlayingAudio)
            or nameof(PlayerViewModel.IsBuffering)
            or nameof(PlayerViewModel.PlaybackSpeed))
        {
            CaptureLatestMessage(immediate: true, forceRebuildCache: false);
            return;
        }

        if (e.PropertyName is nameof(PlayerViewModel.CurrentPositionSeconds)
            or nameof(PlayerViewModel.FloatingLyricPosition))
        {
            CaptureLatestMessage(immediate: false, forceRebuildCache: false);
        }
    }

    private void CaptureLatestMessage(bool immediate, bool forceRebuildCache)
    {
        var line = _player.CurrentLyricLine;
        var settings = SettingsManager.Settings;
        var positionMs = _player.CurrentPlaybackPositionSeconds * 1000d;
        var isPlaying = _player.IsPlayingAudio && !_player.IsBuffering;
        var playbackSpeed = _player.PlaybackSpeed;

        var primary = line?.Content ?? string.Empty;
        var secondary = settings.TaskbarLyricsShowTranslation
            ? line?.Translation ?? string.Empty
            : string.Empty;
        var lineStart = line?.StartTime ?? 0d;
        var lineDuration = line?.Duration ?? 0d;
        var wordCount = line?.Words.Count ?? 0;

        var lyricChanged = forceRebuildCache ||
            !_hasCachedLyricPayload ||
            !ReferenceEquals(line, _cachedLine) ||
            !string.Equals(primary, _cachedPrimary, StringComparison.Ordinal) ||
            !string.Equals(secondary, _cachedSecondary, StringComparison.Ordinal) ||
            !lineStart.Equals(_cachedLineStartTime) ||
            !lineDuration.Equals(_cachedLineDuration) ||
            wordCount != _cachedWordCount;

        if (lyricChanged)
        {
            _cachedLyricPayload = BuildLyricPayload(lineStart, lineDuration, primary, secondary, line);
            _cachedLine = line;
            _cachedPrimary = primary;
            _cachedSecondary = secondary;
            _cachedLineStartTime = lineStart;
            _cachedLineDuration = lineDuration;
            _cachedWordCount = wordCount;
            _hasCachedLyricPayload = true;
        }

        var alignmentSetting = settings.TaskbarLyricsAlignment;
        var fontFamilyRaw = settings.TaskbarLyricsFontFamily;
        var fontSizeRaw = settings.TaskbarLyricsFontSize;
        var unplayedColorRaw = settings.TaskbarLyricsUnplayedColor;
        var playedColorRaw = settings.TaskbarLyricsPlayedColor;
        var horizontalOffsetRaw = settings.TaskbarLyricsHorizontalOffset;

        var styleChanged = forceRebuildCache ||
            !_hasCachedStylePayload ||
            alignmentSetting != _cachedAlignment ||
            !string.Equals(fontFamilyRaw, _cachedFontFamilyRaw, StringComparison.Ordinal) ||
            fontSizeRaw != _cachedFontSizeRaw ||
            !string.Equals(unplayedColorRaw, _cachedUnplayedColorRaw, StringComparison.Ordinal) ||
            !string.Equals(playedColorRaw, _cachedPlayedColorRaw, StringComparison.Ordinal) ||
            horizontalOffsetRaw != _cachedHorizontalOffsetRaw;

        if (styleChanged)
        {
            _cachedStylePayload = BuildStylePayload(
                alignmentSetting,
                fontFamilyRaw,
                fontSizeRaw,
                unplayedColorRaw,
                playedColorRaw,
                horizontalOffsetRaw);
            _cachedAlignment = alignmentSetting;
            _cachedFontFamilyRaw = fontFamilyRaw;
            _cachedFontSizeRaw = fontSizeRaw;
            _cachedUnplayedColorRaw = unplayedColorRaw;
            _cachedPlayedColorRaw = playedColorRaw;
            _cachedHorizontalOffsetRaw = horizontalOffsetRaw;
            _hasCachedStylePayload = true;
        }

        if (lyricChanged || styleChanged || _cachedSuffix.Length == 0)
            _cachedSuffix = string.Concat(_cachedLyricPayload, "\t", _cachedStylePayload);

        if (!immediate &&
            !forceRebuildCache &&
            _hasCapturedSnapshot &&
            !lyricChanged &&
            !styleChanged &&
            positionMs.Equals(_lastCapturedPositionMs) &&
            isPlaying == _lastCapturedIsPlaying &&
            playbackSpeed.Equals(_lastCapturedPlaybackSpeed))
        {
            return;
        }

        var isSeekJump = !double.IsNaN(_lastCapturedPositionMs) &&
            (positionMs < _lastCapturedPositionMs ||
             Math.Abs(positionMs - _lastCapturedPositionMs) >= ImmediateSeekThresholdMs);
        _lastCapturedPositionMs = positionMs;
        _lastCapturedIsPlaying = isPlaying;
        _lastCapturedPlaybackSpeed = playbackSpeed;
        _hasCapturedSnapshot = true;

        var pushImmediately = immediate || lyricChanged || styleChanged || isSeekJump || !isPlaying;

        lock (_sync)
        {
            if (!_isEnabled || _sendTimer == null)
                return;

            _latestPositionMs = positionMs;
            _latestIsPlaying = isPlaying;
            _latestPlaybackSpeed = playbackSpeed;
            _latestSuffix = _cachedSuffix;
            _stateVersion++;

            if (pushImmediately)
                _urgentPending = true;

            // Active sender always re-checks _stateVersion/_urgentPending under _sync before exiting.
            if (_isSending)
                return;

            if (pushImmediately)
            {
                _timerScheduled = true;
                ScheduleTimerLocked(TimeSpan.Zero);
                return;
            }

            var elapsed = _lastSendTimestamp == 0
                ? PositionThrottleInterval
                : Stopwatch.GetElapsedTime(_lastSendTimestamp);
            if (elapsed >= PositionThrottleInterval)
            {
                _timerScheduled = true;
                ScheduleTimerLocked(TimeSpan.Zero);
            }
            else if (!_timerScheduled)
            {
                _timerScheduled = true;
                var remaining = PositionThrottleInterval - elapsed;
                ScheduleTimerLocked(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1));
            }
        }
    }

    private void ScheduleTimerLocked(TimeSpan dueTime)
    {
        try
        {
            _sendTimer?.Change(dueTime, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void SendLatestMessage(object? state)
    {
        lock (_sync)
        {
            if (_isSending)
                return;
            _isSending = true;
        }

        try
        {
            while (true)
            {
                StreamWriter? writer;
                int version;
                double positionMs;
                bool isPlaying;
                double playbackSpeed;
                string? suffix;

                lock (_sync)
                {
                    _timerScheduled = false;
                    if (!_isEnabled || _writer == null || _sentVersion == _stateVersion || _latestSuffix == null)
                    {
                        _urgentPending = false;
                        _isSending = false;
                        return;
                    }

                    writer = _writer;
                    version = _stateVersion;
                    positionMs = _latestPositionMs;
                    isPlaying = _latestIsPlaying;
                    playbackSpeed = _latestPlaybackSpeed;
                    suffix = _latestSuffix;
                    _urgentPending = false;
                }

                var message = string.Concat(
                    "U\t",
                    FormatNumber(positionMs),
                    "\t",
                    isPlaying ? "1" : "0",
                    "\t",
                    FormatNumber(playbackSpeed),
                    "\t",
                    suffix);

                try
                {
                    writer.WriteLine(message);
                    var sentTimestamp = Stopwatch.GetTimestamp();

                    lock (_sync)
                    {
                        if (!ReferenceEquals(writer, _writer))
                        {
                            _isSending = false;
                            return;
                        }

                        _sentVersion = version;
                        _lastSendTimestamp = sentTimestamp;

                        if (_sentVersion == _stateVersion)
                        {
                            _isSending = false;
                            return;
                        }

                        if (_urgentPending)
                            continue;

                        if (_sendTimer != null)
                        {
                            _timerScheduled = true;
                            ScheduleTimerLocked(PositionThrottleInterval);
                        }
                        _isSending = false;
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "向原生任务栏歌词发送数据失败。");
                    DetachedSession? failedSession = null;
                    var notifyDisabled = false;
                    lock (_sync)
                    {
                        if (ReferenceEquals(writer, _writer))
                        {
                            notifyDisabled = _isEnabled;
                            failedSession = DetachSessionLocked();
                        }
                        _isSending = false;
                    }

                    CheckProcessVcRuntimeExitCode(failedSession?.Process);
                    if (notifyDisabled)
                        IsEnabledChanged?.Invoke(false);
                    DisposeSession(failedSession);
                    return;
                }
            }
        }
        finally
        {
            lock (_sync)
                _isSending = false;
        }
    }

    private static string BuildLyricPayload(
        double lineStart,
        double lineDuration,
        string primary,
        string secondary,
        LyricLineViewModel? line)
    {
        var sb = new StringBuilder(128);
        sb.Append(FormatNumber(lineStart));
        sb.Append('\t');
        sb.Append(FormatNumber(lineDuration));
        sb.Append('\t');
        sb.Append(EncodeText(primary));
        sb.Append('\t');
        sb.Append(EncodeText(secondary));
        sb.Append('\t');

        if (line != null && line.Words.Count > 0)
        {
            var words = line.Words;
            for (var i = 0; i < words.Count; i++)
            {
                if (i > 0)
                    sb.Append(';');
                var word = words[i];
                sb.Append(FormatNumber(word.StartTime));
                sb.Append(',');
                sb.Append(FormatNumber(word.Duration));
                sb.Append(',');
                sb.Append(EncodeText(word.Text));
            }
        }

        return sb.ToString();
    }

    private static string BuildStylePayload(
        LyricAlignmentOption alignmentOption,
        string? rawFontFamily,
        int rawFontSize,
        string? rawUnplayedColor,
        string? rawPlayedColor,
        int rawHorizontalOffset)
    {
        var alignment = alignmentOption == LyricAlignmentOption.Right ? "1" : "0";
        var fontFamily = string.IsNullOrWhiteSpace(rawFontFamily)
            ? "Microsoft YaHei UI"
            : rawFontFamily.Trim();
        var fontSize = Math.Clamp(rawFontSize, 12, 24);
        var offset = Math.Clamp(rawHorizontalOffset, -200, 200);

        return string.Concat(
            alignment,
            "\t",
            EncodeText(fontFamily),
            "\t",
            fontSize.ToString(CultureInfo.InvariantCulture),
            "\t",
            FormatArgb(rawUnplayedColor, 0xFF2E2E2E),
            "\t",
            FormatArgb(rawPlayedColor, 0xFF268EEB),
            "\t",
            offset.ToString(CultureInfo.InvariantCulture));
    }

    private static string EncodeText(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var maxByteCount = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxByteCount <= 256)
        {
            Span<byte> buffer = stackalloc byte[256];
            var written = Encoding.UTF8.GetBytes(value, buffer);
            return Convert.ToHexString(buffer[..written]);
        }

        return Convert.ToHexString(Encoding.UTF8.GetBytes(value));
    }

    private static string FormatNumber(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string FormatArgb(string? value, uint fallback)
    {
        var hex = value?.Trim().TrimStart('#');
        if (hex?.Length == 6)
            hex = $"FF{hex}";

        return hex?.Length == 8 && uint.TryParse(
            hex,
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out var argb)
                ? $"0x{argb:X8}"
                : $"0x{fallback:X8}";
    }

    public void Dispose()
    {
        DetachedSession? session;
        bool notifyDisabled;
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            notifyDisabled = _isEnabled;
            session = DetachSessionLocked();
        }

        _player.PropertyChanged -= OnPlayerPropertyChanged;
        if (notifyDisabled)
            IsEnabledChanged?.Invoke(false);
        DisposeSession(session);
    }

    private sealed record DetachedSession(Process? Process, StreamWriter? Writer, Timer? Timer);
}
#endif
