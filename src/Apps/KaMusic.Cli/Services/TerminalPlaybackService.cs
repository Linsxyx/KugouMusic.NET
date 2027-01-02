using System.Runtime.CompilerServices;
using ATL;
using KaMusic.Cli.Models;
using KaMusic.Core.Contracts;
using KaMusic.Core.History;
using KaMusic.Core.Ipc;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Playback;
using KuGou.Net.Abstractions;
using KuGou.Net.Clients;
using KugouPlayer.ListeningHistory;
using SimpleAudio;
using CoreTrack = KaMusic.Core.Contracts.Track;

namespace KaMusic.Cli.Services;

/// <summary>
///     终端播放适配壳：队列、加载、音源恢复、串行 Seek 与无缝过渡全部委托至 <see cref="PlaybackEngine" />，
///     本类仅负责终端配置持久化、状态文案、歌词联动与 TUI 快照投影。
/// </summary>
internal sealed class TerminalPlaybackService : IDisposable
{
    private const double PreviousTrackRestartThresholdSeconds = 3.0;

    private static readonly float[] PlaybackSpeedSteps = [0.5f, 0.75f, 0.85f, 1.0f, 1.15f, 1.25f, 1.5f, 1.75f, 2.0f];

    private static readonly AudioChannelMode[] ChannelModes =
    [
        AudioChannelMode.Auto,
        AudioChannelMode.HeadphoneSpatial,
        AudioChannelMode.ForceStereo,
        AudioChannelMode.Passthrough
    ];

    private readonly TerminalLyricsService _lyricsService;
    private readonly TerminalSettingsStore _settingsStore;
    private readonly TerminalAppSettings _settings;
    private readonly TerminalPersonalFmService? _personalFm;
    private readonly ListeningRecorder? _listeningRecorder;
    private readonly PlaybackQueueCacheStore? _queueCacheStore;
    private readonly LyricOffsetStore? _lyricOffsets;
    private readonly bool _enablePeerHandoff;
    private readonly string? _ipcBaseDir;
    private readonly SleepTimerService _sleepTimer;
    private readonly IPlaybackCoordinator _coordinator;
    private readonly bool _ownsCoordinator;
    private readonly PlaybackEngine _engine;
    private Func<string?>? _selfIpcEndpointProvider;

    // 维护 TerminalSongItem.QueueIdentity 与 PlaybackQueueEntry.Id 的稳定双向映射，确保重复曲目和对象引用语义不变。
    private readonly ConditionalWeakTable<object, StrongBox<Guid>> _identityToEntryId = new();
    private readonly Dictionary<Guid, TerminalSongItem> _entriesById = [];
    private readonly Lock _projectionLock = new();
    private List<TerminalSongItem> _queueProjection = [];
    private TerminalSongItem? _currentSongProjection;
    private PlaybackEngineQueueSnapshot? _lastClearedQueueSnapshot;
    private CancellationTokenSource? _queueCacheSaveCts;
    private string? _cachedLocalMetaPath;
    private string _cachedLocalMetaSummary = "";
    private bool _isRestoringCachedQueue;
    private bool _hasQueueMutation;
    private int _disposeState;

    public TerminalPlaybackService(
        SongClient songClient,
        TerminalLyricsService lyricsService,
        TerminalSettingsStore settingsStore,
        TerminalAppSettings settings,
        TerminalVipEntitlementService? vipEntitlement = null,
        Func<bool>? isAuthenticated = null,
        TerminalPersonalFmService? personalFm = null,
        ListeningRecorder? listeningRecorder = null,
        IPlaybackCoordinator? coordinator = null,
        ITrackSourceRecoveryService? sourceRecovery = null,
        PlaybackHistoryService? historyService = null,
        PlaybackQueueCacheStore? queueCacheStore = null,
        LyricOffsetStore? lyricOffsets = null,
        bool enablePeerHandoff = true,
        string? ipcBaseDir = null)
    {
        _lyricsService = lyricsService;
        _settingsStore = settingsStore;
        _settings = settings;
        _personalFm = personalFm;
        _queueCacheStore = queueCacheStore;
        _lyricOffsets = lyricOffsets;
        _enablePeerHandoff = enablePeerHandoff;
        _ipcBaseDir = ipcBaseDir;
        // 接入统一 PlaybackHistoryService 后由 PlaybackEngine 驱动本地落库与云端同步，不再重复维护独立记录器。
        _listeningRecorder = historyService is null ? listeningRecorder : null;

        if (coordinator != null)
        {
            _coordinator = coordinator;
            _ownsCoordinator = false;
        }
        else
        {
            _coordinator = new PlaybackCoordinator(CliLog.CreateLogger<PlaybackCoordinator>());
            _ownsCoordinator = true;
        }

        var recovery = sourceRecovery ?? new LegacySongClientSourceRecovery(
            songClient,
            vipEntitlement,
            isAuthenticated ?? (() => true),
            message => StatusMessage = message);

        _engine = new PlaybackEngine(
            _coordinator,
            recovery,
            queueCacheStore: _queueCacheStore,
            historyService: historyService,
            personalFm: personalFm?.CoreEngine,
            queue: new PlaybackQueue(maxQueueSize: int.MaxValue),
            options: new PlaybackEngineOptions
            {
                AutoAdvanceOnFailure = false,
                RemoveOnFailure = false,
                SetupQueueBeforeResolve = true,
                ReplaceQueueIfMissingWithoutContext = true,
                NonBlockingStopAndReset = true,
                SyncPersonalFmIntoQueue = true,
                LocalLoadTimeout = TimeSpan.FromSeconds(12),
                RemoteLoadTimeout = TimeSpan.FromSeconds(30),
                RequiresAuth = static track =>
                    (string.IsNullOrWhiteSpace(track.LocalFilePath) || !File.Exists(track.LocalFilePath)) &&
                    string.IsNullOrWhiteSpace(track.RemoteUrl),
                IsAuthenticated = isAuthenticated ?? (() => true)
            },
            logger: CliLog.CreateLogger<PlaybackEngine>());

        _engine.SetQualityPreference(_settings.MusicQuality);
        _engine.SetSeamlessTransitionEnabled(_settings.EnableSeamlessTransition);
        _engine.SetPauseOnOutputDeviceDisconnect(_settings.PauseOnOutputDeviceDisconnect);
        if (_settings.RepeatOne)
            _engine.SetRepeatOneMode(true);
        else if (_settings.Shuffle)
            _engine.SetShuffleMode(true);

        _sleepTimer = new SleepTimerService(_engine);
        _sleepTimer.Triggered += OnSleepTimerTriggered;

        _engine.QueueChanged += SyncProjectionFromEngine;
        _engine.EntryChanged += OnEngineEntryChanged;
        _engine.TrackStarted += OnEngineTrackStarted;
        _engine.TrackCompleted += OnEngineTrackCompleted;
        _engine.LoginRequired += OnEngineLoginRequired;
        _engine.SourceFailure += OnEngineSourceFailure;
        _engine.PlaybackError += OnEnginePlaybackError;
        _engine.PreparedNextChanged += OnEnginePreparedNextChanged;
        _engine.AutoCrossfadeCompleted += OnEngineAutoCrossfadeCompleted;
        _engine.OutputDeviceDisconnectedPaused += OnEngineOutputDeviceDisconnectedPaused;

        ApplySettings();
    }

    public event Action<TerminalSongItem>? LoginRequired;
    public event Action<string>? StateNotice;

    internal void SetSelfIpcEndpointProvider(Func<string?>? provider) => _selfIpcEndpointProvider = provider;

    public SleepTimerService SleepTimer => _sleepTimer;
    public SleepTimerSnapshot SleepTimerSnapshot => _sleepTimer.GetSnapshot();
    public bool PauseOnOutputDeviceDisconnect => _settings.PauseOnOutputDeviceDisconnect;
    public int GlobalLyricOffsetMs => _lyricOffsets?.GetGlobalOffsetMs() ?? 0;
    public int CurrentTrackLyricOffsetMs
    {
        get
        {
            var key = ResolveCurrentLyricOffsetTrackKey();
            return _lyricOffsets != null && !string.IsNullOrWhiteSpace(key)
                ? _lyricOffsets.GetTrackOffsetMs(key)
                : 0;
        }
    }
    public int EffectiveLyricOffsetMs => GlobalLyricOffsetMs + CurrentTrackLyricOffsetMs;

    internal Func<TimeSpan>? PlaybackPositionProviderForTest { get; set; }
    internal Action<TimeSpan>? SeekOverrideForTest { get; set; }
    internal Func<IReadOnlyList<AudioOutputDevice>>? OutputDeviceEnumeratorForTest { get; set; }
    internal Func<int, bool>? SetOutputDeviceOverrideForTest { get; set; }

    public string StatusMessage { get; private set; } = "就绪";

    public bool IsRepeatOne => _settings.RepeatOne;
    public string MusicQuality => _settings.MusicQuality;
    public AudioChannelMode AudioChannelMode => _settings.AudioChannelMode;
    public float PlaybackSpeed => _settings.PlaybackSpeed;
    public bool EnableVolumeNormalization => _settings.EnableVolumeNormalization;
    public string EqPreset => _settings.EqPreset;
    public int OutputDeviceId => _settings.OutputDeviceId;
    public float[] EqGains => _settings.CustomEqGains;
    public bool CanUndoClearQueue => _lastClearedQueueSnapshot is { IsEmpty: false };
    public int CurrentQueueIndex
    {
        get
        {
            lock (_projectionLock)
            {
                if (_currentSongProjection == null)
                    return -1;
                return _queueProjection.IndexOf(_currentSongProjection);
            }
        }
    }
    public TerminalSongItem? CurrentSong
    {
        get
        {
            lock (_projectionLock)
                return _currentSongProjection;
        }
    }

    public IReadOnlyList<TerminalSongItem> Queue
    {
        get
        {
            lock (_projectionLock)
                return _queueProjection;
        }
    }

    public Task PlayAsync(TerminalSongItem song, IReadOnlyList<TerminalSongItem>? context = null) =>
        PlayCoreAsync(song, context, isPersonalFm: false);

    public async Task<bool> StartPersonalFmAsync(
        IReadOnlyList<TerminalSongItem> songs,
        TerminalPersonalFmMode mode,
        TerminalPersonalFmSongPoolId songPoolId,
        TerminalSongItem? startSong = null)
    {
        if (_personalFm == null || songs.Count == 0)
            return false;

        var request = await _personalFm.StartAsync(songs, mode, songPoolId, startSong);
        if (request == null)
            return false;

        await PlayCoreAsync(request.Song, request.ContextList, isPersonalFm: true);
        return true;
    }

    public async Task<bool> DislikeCurrentPersonalFmAsync()
    {
        if (Volatile.Read(ref _disposeState) != 0 || _personalFm is not { IsActive: true })
            return false;

        var result = await _personalFm.DislikeCurrentAsync();
        if (!string.IsNullOrWhiteSpace(result.UnavailableMessage))
            StatusMessage = result.UnavailableMessage;

        if (!result.Success || result.PlaybackRequest == null)
            return false;

        await PlayCoreAsync(result.PlaybackRequest.Song, result.PlaybackRequest.ContextList, isPersonalFm: true);
        return true;
    }

    public Task PlayNextAsync() => PlayNextInternalAsync(trackFinished: false);

    internal async Task PlayNextInternalAsync(bool trackFinished)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        if (_personalFm is { IsActive: true })
        {
            var playtimeSeconds = Math.Max(0, (int)Math.Floor(_engine.Player.GetPosition().TotalSeconds));
            var duration = _engine.Player.GetDuration();
            if (duration <= TimeSpan.Zero && CurrentSong?.DurationSeconds > 0)
                duration = TimeSpan.FromSeconds(CurrentSong.DurationSeconds);
            var isOverplay = trackFinished ||
                             (duration > TimeSpan.Zero && _engine.Player.GetPosition().TotalSeconds >= Math.Max(0, duration.TotalSeconds - 2));
            var result = await _personalFm.PlayNextAsync(playtimeSeconds, isOverplay, trackFinished);
            if (!string.IsNullOrWhiteSpace(result.UnavailableMessage))
                StatusMessage = result.UnavailableMessage;

            if (result.Success && result.PlaybackRequest != null)
                await PlayCoreAsync(result.PlaybackRequest.Song, result.PlaybackRequest.ContextList, isPersonalFm: true);

            return;
        }

        await _engine.PlayNextAsync(trackFinished ? PlaybackTriggerSource.AutoAdvance : PlaybackTriggerSource.User);
    }

    public Task PlayPreviousAsync() => PlayPreviousAsync(forcePrevious: false);

    public async Task PlayPreviousAsync(bool forcePrevious)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        if (!forcePrevious &&
            CurrentSong != null &&
            GetCurrentPlaybackPosition().TotalSeconds >= PreviousTrackRestartThresholdSeconds)
        {
            SeekTo(TimeSpan.Zero);
            StatusMessage = "重新播放当前歌曲";
            return;
        }

        if (_personalFm is { IsActive: true })
        {
            var request = await _personalFm.PlayPreviousAsync();
            if (request == null)
            {
                StatusMessage = "已是私人 FM 第一首";
                return;
            }

            await PlayCoreAsync(request.Song, request.ContextList, isPersonalFm: true);
            return;
        }

        await _engine.PlayPreviousAsync();
    }

    public bool RestoreCachedQueue()
    {
        if (Volatile.Read(ref _disposeState) != 0 || _queueCacheStore == null)
            return false;

        _isRestoringCachedQueue = true;
        try
        {
            var restored = _engine.RestoreCachedQueue();
            if (!restored)
                return false;

            SyncProjectionFromEngine();
            var current = CurrentSong;
            if (current != null)
                _ = _lyricsService.LoadSongLyricsAsync(current);

            StatusMessage = $"已恢复上次队列（共 {Queue.Count} 首）";
            return true;
        }
        finally
        {
            _isRestoringCachedQueue = false;
        }
    }

    public async Task<bool> RestoreCachedQueueAsync()
    {
        if (Volatile.Read(ref _disposeState) != 0 || _queueCacheStore == null)
            return false;

        var snapshot = await _engine.LoadCachedQueueSnapshotAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _disposeState) != 0 || snapshot is not { Tracks.Count: > 0 })
            return false;

        _isRestoringCachedQueue = true;
        try
        {
            if (!_engine.TryApplyCachedQueueSnapshot(snapshot))
                return false;

            SyncProjectionFromEngine();
            var current = CurrentSong;
            if (current != null)
                _ = _lyricsService.LoadSongLyricsAsync(current);

            StatusMessage = $"已恢复上次队列（共 {Queue.Count} 首）";
            return true;
        }
        finally
        {
            _isRestoringCachedQueue = false;
        }
    }

    public bool MoveQueueItem(int oldIndex, int newIndex)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return false;

        if (_personalFm is { IsActive: true })
        {
            StatusMessage = "私人 FM 模式下不支持调整队列顺序";
            return false;
        }

        if (!_engine.MoveQueueItem(oldIndex, newIndex))
            return false;

        StatusMessage = $"已调整队列顺序（#{oldIndex + 1} → #{newIndex + 1}）";
        return true;
    }

    public bool ClearQueue()
    {
        if (Volatile.Read(ref _disposeState) != 0 || Queue.Count == 0)
            return false;

        var snapshot = _engine.CaptureQueueSnapshot();
        if (!snapshot.IsEmpty)
            _lastClearedQueueSnapshot = snapshot;

        _engine.ClearQueue();
        _lyricsService.Clear();
        StatusMessage = "已清空播放队列（按 z 撤回）";
        return true;
    }

    public async Task<bool> UndoClearQueueAsync()
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return false;

        var snapshot = _lastClearedQueueSnapshot;
        if (snapshot is null || snapshot.IsEmpty)
        {
            StatusMessage = "没有可撤回的队列快照";
            return false;
        }

        var restored = await _engine.RestoreQueueSnapshotAsync(snapshot, resumePlaybackIfWasPlaying: snapshot.WasPlaying);
        if (!restored)
        {
            StatusMessage = "撤回清空队列失败";
            return false;
        }

        _lastClearedQueueSnapshot = null;
        SyncProjectionFromEngine();
        if (!snapshot.WasPlaying && CurrentSong != null)
            _ = _lyricsService.LoadSongLyricsAsync(CurrentSong);

        StatusMessage = $"已撤回清空队列（共 {Queue.Count} 首）";
        return true;
    }

    public void SeekTo(TimeSpan target)
    {
        if (SeekOverrideForTest != null)
        {
            SeekOverrideForTest(target);
            return;
        }

        _engine.SeekTo(target);
    }

    private TimeSpan GetCurrentPlaybackPosition() =>
        PlaybackPositionProviderForTest?.Invoke() ?? _engine.Player.GetPosition();

    public void TogglePlayPause()
    {
        if (_engine.Player.IsPlaying)
        {
            _engine.Pause(PlaybackPauseReason.User);
            StatusMessage = "已暂停";
            return;
        }

        if (!_engine.Player.IsStopped)
        {
            _engine.Resume(PlaybackTriggerSource.User);
            if (_engine.IsPlaying || _engine.Player.IsPlaying)
            {
                StatusMessage = "播放中";
                NotifyPeersToPauseInBackground();
                return;
            }
        }
        else if (_engine.Player.TryRecoverPlayback())
        {
            _engine.Resume(PlaybackTriggerSource.User);
            StatusMessage = "播放中";
            NotifyPeersToPauseInBackground();
            return;
        }

        if (CurrentSong != null)
        {
            StatusMessage = $"正在恢复播放：{CurrentSong.Name}";
            _ = PlayAsync(CurrentSong, Queue);
        }
    }

    public void Stop()
    {
        StopListeningSession();
        _engine.Stop();
        StatusMessage = "已停止";
    }

    public void SeekToRatio(double ratio)
    {
        var target = _engine.SeekToRatio(ratio);
        if (target.HasValue)
            StatusMessage = $"跳转到 {target.Value:mm\\:ss}";
    }

    public void SeekRelative(TimeSpan delta)
    {
        var target = _engine.SeekRelative(delta);
        if (target.HasValue)
            StatusMessage = delta.TotalSeconds >= 0 ? $"快进到 {target.Value:mm\\:ss}" : $"快退到 {target.Value:mm\\:ss}";
    }

    public void Play()
    {
        if (!_engine.Player.IsPlaying)
            TogglePlayPause();
    }

    public void Pause()
    {
        if (_engine.Player.IsPlaying)
        {
            _engine.Pause(PlaybackPauseReason.User);
            StatusMessage = "已暂停";
        }
    }

    public void PauseForPeerHandoff()
    {
        if (_engine.Player.IsPlaying || _engine.IsPlaying)
        {
            _engine.Pause(PlaybackPauseReason.User);
            StatusMessage = "检测到另一端开始播放，CLI 已自动暂停";
            StateNotice?.Invoke(StatusMessage);
        }
    }

    public void SetPauseOnOutputDeviceDisconnect(bool enabled)
    {
        _settings.PauseOnOutputDeviceDisconnect = enabled;
        _engine.SetPauseOnOutputDeviceDisconnect(enabled);
        StatusMessage = enabled ? "设备断开自动暂停已开启" : "设备断开自动暂停已关闭";
        _settingsStore.Save(_settings);
    }

    public void TogglePauseOnOutputDeviceDisconnect() =>
        SetPauseOnOutputDeviceDisconnect(!_settings.PauseOnOutputDeviceDisconnect);

    public void SetSleepTimerMinutes(int minutes, bool finishCurrentTrack = false)
    {
        if (minutes <= 0)
        {
            CancelSleepTimer();
            return;
        }

        _sleepTimer.StartCountdown(
            TimeSpan.FromMinutes(minutes),
            finishCurrentTrack,
            fadeOut: _sleepTimer.GetSnapshot().FadeOutEnabled);
        StatusMessage = finishCurrentTrack
            ? $"睡眠定时：{minutes} 分钟后播完当前曲停止"
            : $"睡眠定时：{minutes} 分钟后暂停";
    }

    public void SetSleepTimerAfterCurrentTrack()
    {
        _sleepTimer.StartAfterCurrentTrack(fadeOut: _sleepTimer.GetSnapshot().FadeOutEnabled);
        StatusMessage = "睡眠定时：播完当前曲后停止";
    }

    public void ToggleSleepTimerFadeOut()
    {
        var next = !_sleepTimer.GetSnapshot().FadeOutEnabled;
        _sleepTimer.SetFadeOutEnabled(next);
        StatusMessage = next ? "睡眠定时尾声淡出已开启" : "睡眠定时尾声淡出已关闭";
    }

    public void CancelSleepTimer()
    {
        _sleepTimer.Cancel();
        StatusMessage = "已取消睡眠定时";
    }

    public int SetGlobalLyricOffsetMs(int offsetMs)
    {
        if (_lyricOffsets == null)
            return 0;

        var saved = _lyricOffsets.SetGlobalOffsetMs(offsetMs);
        StatusMessage = $"全局歌词偏移：{LyricOffsetStore.FormatOffsetSeconds(saved)}";
        return saved;
    }

    public int AdjustGlobalLyricOffsetMs(int deltaMs) =>
        SetGlobalLyricOffsetMs(GlobalLyricOffsetMs + deltaMs);

    public int AdjustCurrentTrackLyricOffsetMs(int deltaMs)
    {
        if (_lyricOffsets == null)
            return 0;

        var key = ResolveCurrentLyricOffsetTrackKey();
        if (string.IsNullOrWhiteSpace(key))
        {
            StatusMessage = "当前无播放曲目，无法设置单曲歌词偏移";
            return 0;
        }

        var saved = _lyricOffsets.AdjustTrackOffsetMs(key, deltaMs);
        StatusMessage = $"本曲歌词偏移：{LyricOffsetStore.FormatOffsetSeconds(saved)}（全局 {LyricOffsetStore.FormatOffsetSeconds(GlobalLyricOffsetMs)}）";
        return saved;
    }

    public int SetCurrentTrackLyricOffsetMs(int offsetMs)
    {
        if (_lyricOffsets == null)
            return 0;

        var key = ResolveCurrentLyricOffsetTrackKey();
        if (string.IsNullOrWhiteSpace(key))
            return 0;

        var saved = _lyricOffsets.SetTrackOffsetMs(key, offsetMs);
        StatusMessage = $"本曲歌词偏移：{LyricOffsetStore.FormatOffsetSeconds(saved)}";
        return saved;
    }

    public int ResetCurrentTrackLyricOffset()
    {
        if (_lyricOffsets == null)
            return 0;

        var key = ResolveCurrentLyricOffsetTrackKey();
        if (string.IsNullOrWhiteSpace(key))
            return 0;

        _lyricOffsets.ResetTrackOffset(key);
        StatusMessage = "已重置本曲歌词偏移（0.0s）";
        return 0;
    }

    public void SeekToLyricLine(double lyricStartMs)
    {
        var targetMs = LyricClock.ToPlaybackPositionMs(lyricStartMs, EffectiveLyricOffsetMs);
        var target = TimeSpan.FromMilliseconds(targetMs);
        SeekTo(target);
        StatusMessage = $"已跳转到歌词位置 {target:mm\\:ss}";
    }

    public string ResolveCurrentLyricOffsetTrackKey()
    {
        var song = CurrentSong;
        if (song == null)
            return string.Empty;

        return LyricOffsetStore.BuildTrackKey(TerminalSongTrackMapper.ToTrack(song));
    }

    public void SetVolume(float volume)
    {
        _settings.Volume = Math.Clamp(volume, 0f, 1f);
        _engine.SetVolume(_settings.Volume);
        _settingsStore.Save(_settings);
    }

    public void SetPlaybackSpeed(float speed)
    {
        var clamped = Math.Clamp(
            float.IsFinite(speed) ? speed : 1.0f,
            AudioProcessingProfile.MinPlaybackSpeed,
            AudioProcessingProfile.MaxPlaybackSpeed);
        _settings.PlaybackSpeed = clamped;
        _engine.SetPlaybackSpeed(clamped);
        StatusMessage = $"播放倍速：{clamped:0.##}x";
        _settingsStore.Save(_settings);
    }

    public void SetShuffle(bool enabled)
    {
        if (_settings.Shuffle == enabled)
            return;

        ToggleShuffle();
    }

    public void SetRepeatOne(bool enabled)
    {
        if (_settings.RepeatOne == enabled)
            return;

        ToggleRepeatOne();
    }

    public string? GetFormattedLrcLyrics() => _lyricsService.FormatAsLrc();

    public void ChangeVolume(float delta)
    {
        SetVolume(_settings.Volume + delta);
    }

    public void RemoveFromQueueAt(int index)
    {
        TerminalSongItem? removed = null;
        lock (_projectionLock)
        {
            if (index >= 0 && index < _queueProjection.Count)
                removed = _queueProjection[index];
        }

        if (_engine.RemoveFromQueueAt(index) && removed != null)
            StatusMessage = $"已从队列移除：{removed.Name}";
    }

    public void EnqueueNext(TerminalSongItem song)
    {
        var entry = RegisterEntry(song, reuseExistingInstance: false);
        _engine.AddEntryToNext(entry);
        StatusMessage = _personalFm is { IsActive: true }
            ? $"已加入私人 FM 下一首：{song.Name}"
            : $"已加入下一首：{song.Name}";
    }

    public void ToggleShuffle()
    {
        var enabled = _engine.ToggleShuffle();
        _settings.Shuffle = enabled;
        _settings.RepeatOne = _engine.IsRepeatOneMode;
        StatusMessage = _settings.Shuffle ? "随机播放已开启" : "随机播放已关闭";
        _settingsStore.Save(_settings);
    }

    public void ToggleRepeatOne()
    {
        var enabled = _engine.ToggleRepeatOne();
        _settings.RepeatOne = enabled;
        _settings.Shuffle = _engine.IsShuffleMode;
        StatusMessage = _settings.RepeatOne ? "单曲循环已开启" : "单曲循环已关闭";
        _settingsStore.Save(_settings);
    }

    public void ToggleSurround()
    {
        _settings.EnableSurround = !_settings.EnableSurround;
        _engine.SetSurround(_settings.EnableSurround);
        _settingsStore.Save(_settings);
    }

    public void ToggleSeamlessTransition()
    {
        _settings.EnableSeamlessTransition = !_settings.EnableSeamlessTransition;
        _engine.SetSeamlessTransitionEnabled(_settings.EnableSeamlessTransition);
        StatusMessage = _settings.EnableSeamlessTransition ? "智能过渡已开启" : "智能过渡已关闭";
        _settingsStore.Save(_settings);
    }

    public static string FormatChannelMode(AudioChannelMode mode) => mode switch
    {
        AudioChannelMode.HeadphoneSpatial => "耳机空间环绕 (3D)",
        AudioChannelMode.ForceStereo => "强制立体声 (2.0)",
        AudioChannelMode.Passthrough => "多声道直出",
        _ => "自动适配设备"
    };

    public void CycleChannelMode(int direction = 1)
    {
        var idx = Array.IndexOf(ChannelModes, _settings.AudioChannelMode);
        if (idx < 0) idx = 0;
        var step = direction >= 0 ? 1 : -1;
        idx = (idx + step + ChannelModes.Length) % ChannelModes.Length;
        _settings.AudioChannelMode = ChannelModes[idx];
        _engine.SetChannelMode(_settings.AudioChannelMode);
        StatusMessage = $"多声道适配：{FormatChannelMode(_settings.AudioChannelMode)}";
        _settingsStore.Save(_settings);
    }

    public void CycleQuality()
    {
        _settings.MusicQuality = AudioQuality.GetNext(_settings.MusicQuality);
        _engine.SetQualityPreference(_settings.MusicQuality);
        StatusMessage = $"音质已切换到 {_settings.MusicQuality}";
        _settingsStore.Save(_settings);
    }

    public void CyclePlaybackSpeed(int direction = 1)
    {
        var current = _settings.PlaybackSpeed;
        var nearestIdx = 0;
        var minDiff = float.MaxValue;
        for (var i = 0; i < PlaybackSpeedSteps.Length; i++)
        {
            var diff = MathF.Abs(PlaybackSpeedSteps[i] - current);
            if (diff < minDiff)
            {
                minDiff = diff;
                nearestIdx = i;
            }
        }

        var step = direction >= 0 ? 1 : -1;
        var nextIdx = Math.Clamp(nearestIdx + step, 0, PlaybackSpeedSteps.Length - 1);
        if (nextIdx == nearestIdx)
            nextIdx = (nearestIdx + step + PlaybackSpeedSteps.Length) % PlaybackSpeedSteps.Length;

        var nextSpeed = PlaybackSpeedSteps[nextIdx];
        _settings.PlaybackSpeed = nextSpeed;
        _engine.SetPlaybackSpeed(nextSpeed);
        StatusMessage = $"播放倍速：{nextSpeed:0.##}x";
        _settingsStore.Save(_settings);
    }

    public void ToggleVolumeNormalization()
    {
        _settings.EnableVolumeNormalization = !_settings.EnableVolumeNormalization;
        var enabled = _settings.EnableVolumeNormalization;
        _ = ApplyVolumeNormalizationAsync(enabled);
        StatusMessage = enabled ? "音量平衡（响度归一化）已开启" : "音量平衡（响度归一化）已关闭";
        _settingsStore.Save(_settings);
    }

    public void CycleEqPreset(int direction = 1)
    {
        var presets = TerminalEqualizerPresets.CycleOrder;
        var currentIdx = Array.IndexOf(presets, _settings.EqPreset);
        var step = direction >= 0 ? 1 : -1;
        var nextIdx = currentIdx < 0
            ? (direction >= 0 ? 0 : presets.Length - 1)
            : (currentIdx + step + presets.Length) % presets.Length;

        var nextPreset = presets[nextIdx];
        var gains = TerminalEqualizerPresets.GetGains(nextPreset);
        _settings.EqPreset = nextPreset;
        Array.Copy(gains, _settings.CustomEqGains, Math.Min(gains.Length, _settings.CustomEqGains.Length));
        _engine.SetEq(_settings.CustomEqGains);
        StatusMessage = $"均衡器预设：{nextPreset}";
        _settingsStore.Save(_settings);
    }

    public IReadOnlyList<AudioOutputDevice> GetOutputDevices()
    {
        if (OutputDeviceEnumeratorForTest != null)
            return OutputDeviceEnumeratorForTest();

        try
        {
            var devices = SimpleAudioPlayer.GetOutputDevices();
            return devices.Count > 0 ? devices : [AudioOutputDevice.SystemDefault];
        }
        catch (Exception ex)
        {
            CliLog.Warn("Audio", "枚举音频输出设备失败，已回退系统默认设备", ex);
            return [AudioOutputDevice.SystemDefault];
        }
    }

    public string GetCurrentOutputDeviceName()
    {
        var devices = GetOutputDevices();
        foreach (var device in devices)
        {
            if (device.DeviceId == _settings.OutputDeviceId)
                return device.Name;
        }

        return AudioOutputDevice.SystemDefault.Name;
    }

    public bool CycleOutputDevice(int direction = 1)
    {
        var devices = GetOutputDevices();
        if (devices.Count == 0)
            return false;

        var currentIdx = -1;
        for (var i = 0; i < devices.Count; i++)
        {
            if (devices[i].DeviceId == _settings.OutputDeviceId)
            {
                currentIdx = i;
                break;
            }
        }

        if (currentIdx < 0)
            currentIdx = 0;

        var step = direction >= 0 ? 1 : -1;
        var target = devices[(currentIdx + step + devices.Count) % devices.Count];
        return SetOutputDevice(target.DeviceId, target.Name);
    }

    public bool SetOutputDevice(int deviceId, string? displayName = null)
    {
        var switched = SetOutputDeviceOverrideForTest != null
            ? SetOutputDeviceOverrideForTest(deviceId)
            : _engine.SetOutputDevice(deviceId);

        if (switched)
        {
            _settings.OutputDeviceId = deviceId;
            _settingsStore.Save(_settings);
            var resolvedName = string.IsNullOrWhiteSpace(displayName) ? GetCurrentOutputDeviceName() : displayName;
            StatusMessage = $"音频输出设备：{resolvedName}";
            return true;
        }

        if (deviceId != AudioOutputDevice.SystemDefault.DeviceId)
        {
            var fallback = SetOutputDeviceOverrideForTest != null
                ? SetOutputDeviceOverrideForTest(AudioOutputDevice.SystemDefault.DeviceId)
                : _engine.SetOutputDevice(AudioOutputDevice.SystemDefault.DeviceId);
            if (fallback)
            {
                _settings.OutputDeviceId = AudioOutputDevice.SystemDefault.DeviceId;
                _settingsStore.Save(_settings);
                StatusMessage = "目标输出设备不可用，已回退系统默认设备";
                return false;
            }
        }

        StatusMessage = "切换音频输出设备失败";
        return false;
    }

    public void CycleLyricMode()
    {
        _settings.LyricMode = _settings.LyricMode switch
        {
            TerminalLyricMode.Original => TerminalLyricMode.Translation,
            TerminalLyricMode.Translation => TerminalLyricMode.Romanization,
            TerminalLyricMode.Romanization => TerminalLyricMode.Combined,
            _ => TerminalLyricMode.Original
        };
        _settingsStore.Save(_settings);
    }

    public void SetEqBand(int index, float delta)
    {
        if (index < 0 || index >= _settings.CustomEqGains.Length)
            return;

        _settings.CustomEqGains[index] = Math.Clamp(_settings.CustomEqGains[index] + delta, -12f, 12f);
        _settings.EqPreset = TerminalEqualizerPresets.CustomName;
        _engine.SetEq(_settings.CustomEqGains);
        _settingsStore.Save(_settings);
    }

    private async Task ApplyVolumeNormalizationAsync(bool enabled)
    {
        try
        {
            await _engine.SetVolumeNormalizationEnabledAsync(enabled).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CliLog.Warn("Audio", $"切换音量平衡失败 enabled={enabled}", ex);
        }
    }

    public PlaybackStateSnapshot GetSnapshot()
    {
        var player = _engine.Player;
        var current = CurrentSong;
        var duration = player.GetDuration();
        if (duration == TimeSpan.Zero && current?.DurationSeconds > 0)
            duration = TimeSpan.FromSeconds(current.DurationSeconds);

        var analysis = player.GetActiveAnalysisSnapshot();
        var position = player.GetPosition();
        var isPlaying = player.IsPlaying;
        var sleepSnapshot = _sleepTimer.GetSnapshot();
        var globalOffsetMs = GlobalLyricOffsetMs;
        var trackOffsetMs = CurrentTrackLyricOffsetMs;
        var effectiveOffsetMs = globalOffsetMs + trackOffsetMs;
        TickListening(position, isPlaying);

        _engine.Tick(analysis, runWatchdog: false);

        return new PlaybackStateSnapshot
        {
            CurrentSong = CurrentSong,
            Queue = Queue,
            IsPlaying = isPlaying,
            IsPaused = player.IsPaused,
            IsShuffle = _settings.Shuffle,
            IsRepeatOne = _settings.RepeatOne,
            EnableSurround = _settings.EnableSurround,
            AudioChannelMode = _settings.AudioChannelMode,
            EnableSeamlessTransition = _settings.EnableSeamlessTransition,
            IsCrossfading = player.IsCrossfading,
            PlaybackSpeed = _settings.PlaybackSpeed,
            EnableVolumeNormalization = _settings.EnableVolumeNormalization,
            EqPreset = _settings.EqPreset,
            AudioInfoText = BuildAudioInfoText(current, player),
            Volume = _settings.Volume,
            Position = position,
            Duration = duration,
            LyricMode = _settings.LyricMode,
            LyricWindow = _lyricsService.GetWindow(position, _settings.LyricMode, effectiveOffsetMs),
            LyricLines = _lyricsService.GetRichWindow(position, _settings.LyricMode, 5, effectiveOffsetMs),
            SpectrumBands = analysis.SpectrumBands ?? [],
            Rms = analysis.Rms,
            SleepTimerMode = sleepSnapshot.Mode,
            SleepTimerBadge = sleepSnapshot.FormatBadge(),
            SleepTimerFadeOutEnabled = sleepSnapshot.FadeOutEnabled,
            CurrentTrackLyricOffsetMs = trackOffsetMs,
            GlobalLyricOffsetMs = globalOffsetMs
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) == 1)
            return;

        _engine.QueueChanged -= SyncProjectionFromEngine;
        _engine.EntryChanged -= OnEngineEntryChanged;
        _engine.TrackStarted -= OnEngineTrackStarted;
        _engine.TrackCompleted -= OnEngineTrackCompleted;
        _engine.LoginRequired -= OnEngineLoginRequired;
        _engine.SourceFailure -= OnEngineSourceFailure;
        _engine.PlaybackError -= OnEnginePlaybackError;
        _engine.PreparedNextChanged -= OnEnginePreparedNextChanged;
        _engine.AutoCrossfadeCompleted -= OnEngineAutoCrossfadeCompleted;
        _engine.OutputDeviceDisconnectedPaused -= OnEngineOutputDeviceDisconnectedPaused;
        _sleepTimer.Triggered -= OnSleepTimerTriggered;
        _sleepTimer.Dispose();

        CancelPendingQueueCacheSave();
        if (_queueCacheStore != null && _hasQueueMutation && _personalFm is not { IsActive: true })
        {
            try
            {
                _engine.SaveQueueCache();
            }
            catch (Exception ex)
            {
                CliLog.Warn("Playback", "退出时保存播放队列缓存失败", ex);
            }
        }

        StopListeningSession();
        _engine.Dispose();
        if (_ownsCoordinator)
            _coordinator.Dispose();
    }

    private Task PlayCoreAsync(
        TerminalSongItem song,
        IReadOnlyList<TerminalSongItem>? context,
        bool isPersonalFm)
    {
        var isQueueSelfContext = false;
        lock (_projectionLock)
            isQueueSelfContext = ReferenceEquals(context, _queueProjection);

        IReadOnlyList<PlaybackQueueEntry>? contextEntries = null;
        if (!isQueueSelfContext && context is { Count: > 0 })
        {
            var built = new List<PlaybackQueueEntry>(context.Count);
            foreach (var item in context)
                built.Add(RegisterEntry(item, reuseExistingInstance: false));
            contextEntries = built;
        }

        var selectedEntry = RegisterEntry(song, reuseExistingInstance: isQueueSelfContext || contextEntries == null);
        StatusMessage = song.IsLocalFile
            ? $"正在加载（本地）：{song.Name}"
            : song.IsRemoteStream
                ? $"正在加载：{song.Name}"
                : $"正在获取播放地址：{song.Name}";

        return _engine.PlayEntryAsync(selectedEntry, contextEntries, preservePersonalFm: isPersonalFm);
    }

    private PlaybackQueueEntry RegisterEntry(TerminalSongItem song, bool reuseExistingInstance)
    {
        var id = GetOrCreateEntryId(song.QueueIdentity);
        var track = TerminalSongTrackMapper.ToTrack(song);
        lock (_projectionLock)
        {
            if (!_entriesById.TryGetValue(id, out var cached) || !reuseExistingInstance)
            {
                cached = reuseExistingInstance && ReferenceEquals(song, _currentSongProjection)
                    ? song
                    : CloneSong(song);
                if (!reuseExistingInstance && _entriesById.TryGetValue(id, out var existing))
                    cached = existing;
                else
                    _entriesById[id] = cached;
            }
        }

        return new PlaybackQueueEntry(id, track);
    }

    private Guid GetOrCreateEntryId(object queueIdentity) =>
        _identityToEntryId.GetValue(queueIdentity, static _ => new StrongBox<Guid>(Guid.NewGuid())).Value;

    private TerminalSongItem ResolveProjection(PlaybackQueueEntry entry)
    {
        lock (_projectionLock)
        {
            if (_entriesById.TryGetValue(entry.Id, out var existing))
                return existing;

            var created = TerminalSongTrackMapper.FromTrack(entry.Track);
            _identityToEntryId.AddOrUpdate(created.QueueIdentity, new StrongBox<Guid>(entry.Id));
            _entriesById[entry.Id] = created;
            return created;
        }
    }

    private void SyncProjectionFromEngine()
    {
        var entries = _engine.QueueEntries;
        var currentEntry = _engine.CurrentEntry;

        lock (_projectionLock)
        {
            var nextList = new List<TerminalSongItem>(entries.Count);
            foreach (var entry in entries)
            {
                if (!_entriesById.TryGetValue(entry.Id, out var item))
                {
                    item = TerminalSongTrackMapper.FromTrack(entry.Track);
                    _identityToEntryId.AddOrUpdate(item.QueueIdentity, new StrongBox<Guid>(entry.Id));
                    _entriesById[entry.Id] = item;
                }

                item.IsPlaying = currentEntry != null && entry.Id == currentEntry.Id;
                nextList.Add(item);
            }

            _queueProjection = nextList;
            _currentSongProjection = currentEntry != null && nextList.Count > 0
                ? _entriesById.GetValueOrDefault(currentEntry.Id)
                : null;
        }

        if (!_isRestoringCachedQueue)
        {
            _hasQueueMutation = true;
            ScheduleQueueCacheSave();
        }
    }

    private void ScheduleQueueCacheSave()
    {
        if (Volatile.Read(ref _disposeState) != 0 ||
            _queueCacheStore == null ||
            _isRestoringCachedQueue ||
            _personalFm is { IsActive: true })
        {
            return;
        }

        var nextCts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _queueCacheSaveCts, nextCts);
        if (previous != null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _ = SaveQueueCacheAfterDelayAsync(nextCts);
    }

    private async Task SaveQueueCacheAfterDelayAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), cts.Token).ConfigureAwait(false);
            if (Volatile.Read(ref _disposeState) == 0)
            {
                await Task.Run(_engine.SaveQueueCache, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            CliLog.Warn("Playback", "后台保存播放队列缓存失败", ex);
        }
        finally
        {
            if (ReferenceEquals(_queueCacheSaveCts, cts))
            {
                Interlocked.CompareExchange(ref _queueCacheSaveCts, null, cts);
            }

            cts.Dispose();
        }
    }

    private void CancelPendingQueueCacheSave()
    {
        var pending = Interlocked.Exchange(ref _queueCacheSaveCts, null);
        if (pending == null)
            return;

        try
        {
            pending.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnEngineEntryChanged(PlaybackQueueEntry? entry)
    {
        SyncProjectionFromEngine();
        if (entry != null)
        {
            var song = ResolveProjection(entry);
            CliLog.Info("Playback", $"切换当前曲目 song=\"{song.Name}\" quality={_settings.MusicQuality}");
        }
    }

    private void OnEngineTrackStarted(PlaybackQueueEntry entry)
    {
        var song = ResolveProjection(entry);
        ApplySettings();
        RecordTrackStarted(song);
        StatusMessage = song.IsLocalFile ? $"播放中（本地）：{song.Name}" : $"播放中：{song.Name}";
        NotifyPeersToPauseInBackground();
        _ = _lyricsService.LoadSongLyricsAsync(song);
    }

    private void OnEngineOutputDeviceDisconnectedPaused()
    {
        StatusMessage = "输出设备已断开，已自动暂停播放";
        StateNotice?.Invoke(StatusMessage);
    }

    private void OnSleepTimerTriggered(SleepTimerMode mode)
    {
        StatusMessage = mode == SleepTimerMode.AfterCurrentTrack
            ? "睡眠定时：当前歌曲播完，已自动暂停"
            : "睡眠定时时间已到，已自动暂停";
        StateNotice?.Invoke(StatusMessage);
    }

    private void NotifyPeersToPauseInBackground()
    {
        if (!_enablePeerHandoff || !_settings.EnableLocalIpcControl || Volatile.Read(ref _disposeState) != 0)
            return;

        var selfEndpoint = _selfIpcEndpointProvider?.Invoke();
        _ = NotifyPeersCoreAsync(selfEndpoint);
    }

    private async Task NotifyPeersCoreAsync(string? selfEndpoint)
    {
        try
        {
            await LocalPlaybackIpcClient
                .NotifyPeersToPauseAsync(Environment.ProcessId, selfEndpoint, _ipcBaseDir)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CliLog.Warn("IPC", "通知同机其他播放端自动暂停失败", ex);
        }
    }

    private void OnEngineTrackCompleted() => _listeningRecorder?.TrackCompleted();

    private void OnEngineLoginRequired(PlaybackQueueEntry entry)
    {
        var song = ResolveProjection(entry);
        StatusMessage = $"请先登录：登录后才能播放在线音乐《{song.Name}》（按 F5 扫码登录 / F6 短信登录）";
        LoginRequired?.Invoke(song);
    }

    private void OnEngineSourceFailure(CoreTrack track, PlaybackSourceFailureReason reason)
    {
        CliLog.Warn("Playback", $"获取播放地址失败 song=\"{track.Name}\" reason={reason} quality={_settings.MusicQuality}");
        StatusMessage = $"无法播放：{track.Name}";
    }

    private void OnEnginePlaybackError(CoreTrack track, string stage, string detail)
    {
        CliLog.Warn("Playback", $"播放失败 stage={stage} song=\"{track.Name}\" detail={detail}");
        StatusMessage = track.IsLocalFile
            ? $"本地音频加载失败：{track.Name}"
            : !string.IsNullOrWhiteSpace(track.RemoteUrl)
                ? $"远程音频加载失败：{track.Name}"
                : $"音频加载失败：{track.Name}";
    }

    private void OnEnginePreparedNextChanged(PlaybackQueueEntry? entry)
    {
        if (entry != null)
            StatusMessage = $"已预加载下一首：{entry.Track.Name}";
    }

    private void OnEngineAutoCrossfadeCompleted(PlaybackQueueEntry? previous, PlaybackQueueEntry current)
    {
        SyncProjectionFromEngine();
        StatusMessage = $"智能过渡：{previous?.Track.Name} -> {current.Track.Name}";
    }

    private void ApplySettings()
    {
        _engine.ApplyProcessingProfile(
            _engine.Player.ProcessingProfile
                .WithVolume(_settings.Volume)
                .WithPlaybackSpeed(_settings.PlaybackSpeed)
                .WithVolumeNormalization(_settings.EnableVolumeNormalization)
                .WithEq(_settings.CustomEqGains)
                .WithSurround(_settings.EnableSurround)
                .WithChannelMode(_settings.AudioChannelMode));

        if (_settings.OutputDeviceId != AudioOutputDevice.SystemDefault.DeviceId)
        {
            var devices = GetOutputDevices();
            if (devices.Any(d => d.DeviceId == _settings.OutputDeviceId))
            {
                _ = SetOutputDevice(_settings.OutputDeviceId);
            }
            else
            {
                _settings.OutputDeviceId = AudioOutputDevice.SystemDefault.DeviceId;
            }
        }
    }

    private string BuildAudioInfoText(TerminalSongItem? current, DualTrackAudioPlayer player)
    {
        var parts = new List<string>(4);
        if (current is { IsLocalFile: true, LocalFilePath: { Length: > 0 } localPath })
        {
            var localMeta = GetLocalAudioMetaSummary(localPath);
            parts.Add(string.IsNullOrWhiteSpace(localMeta) ? "本地音频" : localMeta);
        }
        else if (current is { IsRemoteStream: true })
        {
            parts.Add("远程流");
        }
        else
        {
            parts.Add(_settings.MusicQuality);
        }

        if (player.SourceChannelCount > 2 && !string.IsNullOrWhiteSpace(player.SourceChannelLayoutName))
        {
            var outputName = string.IsNullOrWhiteSpace(player.OutputChannelLayoutName)
                ? $"{player.OutputChannelCount}ch"
                : player.OutputChannelLayoutName;
            parts.Add($"{player.SourceChannelLayoutName}→{outputName}");
        }

        if (MathF.Abs(_settings.PlaybackSpeed - 1.0f) >= 0.01f)
            parts.Add($"{_settings.PlaybackSpeed:0.##}x");

        if (_settings.EnableVolumeNormalization)
            parts.Add("RG");

        return string.Join(" · ", parts);
    }

    private string GetLocalAudioMetaSummary(string filePath)
    {
        if (string.Equals(_cachedLocalMetaPath, filePath, StringComparison.Ordinal))
            return _cachedLocalMetaSummary;

        _cachedLocalMetaPath = filePath;
        try
        {
            var track = new ATL.Track(filePath);
            var ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
            var segments = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(ext))
                segments.Add(ext);
            if (track.SampleRate > 0)
                segments.Add($"{track.SampleRate / 1000.0:0.#}kHz");
            if (track.Bitrate > 0)
                segments.Add($"{track.Bitrate}kbps");
            _cachedLocalMetaSummary = string.Join(" ", segments);
        }
        catch
        {
            _cachedLocalMetaSummary = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        }

        return _cachedLocalMetaSummary;
    }

    private void RecordTrackStarted(TerminalSongItem song)
    {
        if (_listeningRecorder == null)
            return;

        var track = TerminalListeningTrackMapper.ToTrack(song);
        if (track != null)
            _listeningRecorder.TrackStarted(track);
        else
            _listeningRecorder.Stop();
    }

    private void TickListening(TimeSpan position, bool isPlaying)
    {
        if (_listeningRecorder == null)
            return;

        var counting = isPlaying && !_engine.HasPendingSeek && !_engine.Player.IsStalled;
        _listeningRecorder.Tick(position.TotalSeconds, _engine.Player.GetPlaybackSpeed(), counting);
    }

    private void StopListeningSession()
    {
        if (_listeningRecorder == null)
            return;

        _listeningRecorder.Tick(_engine.Player.GetPosition().TotalSeconds, _engine.Player.GetPlaybackSpeed(), counting: false);
        _listeningRecorder.Stop();
    }

    private static TerminalSongItem CloneSong(TerminalSongItem song) => new()
    {
        QueueIdentity = song.QueueIdentity,
        Name = song.Name,
        Singer = song.Singer,
        AlbumName = song.AlbumName,
        Hash = song.Hash,
        AlbumId = song.AlbumId,
        MixSongId = song.MixSongId,
        AudioId = song.AudioId,
        Cover = song.Cover,
        DurationSeconds = song.DurationSeconds,
        Source = song.Source,
        Privilege = song.Privilege,
        LocalFilePath = song.LocalFilePath,
        RemoteUrl = song.RemoteUrl,
        LocalSourceType = song.LocalSourceType,
        LocalTrackId = song.LocalTrackId,
        LocalLibraryPath = song.LocalLibraryPath,
        AuthorId = song.AuthorId,
        Singers = song.Singers,
        FileId = song.FileId,
        IsFavorite = song.IsFavorite
    };

    private sealed class LegacySongClientSourceRecovery(
        SongClient songClient,
        TerminalVipEntitlementService? vipEntitlement,
        Func<bool> isAuthenticated,
        Action<string> reportStatus) : ITrackSourceRecoveryService
    {
        public async Task<PlaybackSourceResult> ResolveWithRecoveryAsync(
            CoreTrack track,
            string quality,
            CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
                return PlaybackSourceResult.Local(track.LocalFilePath);

            if (!string.IsNullOrWhiteSpace(track.RemoteUrl))
                return PlaybackSourceResult.Remote(track.RemoteUrl, PlaybackSourceOrigin.Jellyfin);

            if (!isAuthenticated())
                return PlaybackSourceResult.Failed(PlaybackSourceFailureReason.LoginRequired, PlaybackSourceOrigin.KugouCatalog);

            var playData = await songClient.GetPlayInfoAsync(track.Hash, quality).ConfigureAwait(false);
            var url = playData?.Urls?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            if ((playData?.Status != 1 || string.IsNullOrWhiteSpace(url)) && vipEntitlement != null)
            {
                reportStatus($"正在恢复账号与 VIP 权益：{track.Name}");
                if (await vipEntitlement.TryRecoverPlaybackAccountAsync(cancellationToken).ConfigureAwait(false))
                {
                    playData = await songClient.GetPlayInfoAsync(track.Hash, quality).ConfigureAwait(false);
                    url = playData?.Urls?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
                }
            }

            if (playData?.Status != 1)
                return PlaybackSourceResult.Failed(PlaybackSourceFailureReason.Unavailable, PlaybackSourceOrigin.KugouCatalog);

            return string.IsNullOrWhiteSpace(url)
                ? PlaybackSourceResult.Failed(PlaybackSourceFailureReason.EmptyUrl, PlaybackSourceOrigin.KugouCatalog)
                : PlaybackSourceResult.Remote(url, PlaybackSourceOrigin.KugouCatalog);
        }
    }
}
