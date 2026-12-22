using KaMusic.Cli.Models;
using KaMusic.Core.Playback;
using KuGou.Net.Abstractions;
using KuGou.Net.Clients;
using KugouPlayer.ListeningHistory;
using SimpleAudio;

namespace KaMusic.Cli.Services;

/// <summary>
///     终端播放控制器：音频流协调、音源恢复、串行 Seek 与无缝过渡管线委托至 <see cref="KaMusic.Core.Playback" />，
///     本类保留终端双顺序队列（支持重复曲目身份）、设置持久化与非阻塞 TUI 主循环适配。
/// </summary>
internal sealed class TerminalPlaybackService : IDisposable
{
    private static readonly TimeSpan LocalLoadTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RemoteInitialLoadTimeout = TimeSpan.FromSeconds(30);
    private static readonly AudioChannelMode[] ChannelModes =
    [
        AudioChannelMode.Auto,
        AudioChannelMode.HeadphoneSpatial,
        AudioChannelMode.ForceStereo,
        AudioChannelMode.Passthrough
    ];

    private readonly SongClient _songClient;
    private readonly TerminalLyricsService _lyricsService;
    private readonly TerminalSettingsStore _settingsStore;
    private readonly TerminalAppSettings _settings;
    private readonly TerminalVipEntitlementService? _vipEntitlement;
    private readonly TerminalPersonalFmService? _personalFm;
    private readonly Func<bool> _isAuthenticated;
    private readonly ListeningRecorder? _listeningRecorder;
    private readonly ITrackSourceRecoveryService? _sourceRecovery;
    private readonly IPlaybackCoordinator _coordinator;
    private readonly bool _ownsCoordinator;
    private readonly DualTrackAudioPlayer _player;
    private readonly PlaybackAudioEffectsController _audioEffects;
    private readonly PlaybackGuard _playbackGuard = new();
    private readonly SeekScheduler _seekScheduler;
    private readonly SeamlessTransitionController<TerminalSongItem> _transitionController;
    private readonly SemaphoreSlim _playLock = new(1, 1);
    private readonly Random _random = new();

    private List<TerminalSongItem> _queue = [];
    // 歌单原始顺序（未被随机播放打乱），用于关闭随机播放时恢复顺序。
    private List<TerminalSongItem> _queueDefaultOrder = [];
    private bool _isPersonalFmQueue;
    private CancellationTokenSource? _loadCancellation;
    private long _transitionCleanupSequence;
    private int _currentIndex = -1;
    private int _disposeState;
    private int _playVersion;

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
        ITrackSourceRecoveryService? sourceRecovery = null)
    {
        _songClient = songClient;
        _lyricsService = lyricsService;
        _settingsStore = settingsStore;
        _settings = settings;
        _vipEntitlement = vipEntitlement;
        _isAuthenticated = isAuthenticated ?? (() => true);
        _personalFm = personalFm;
        _listeningRecorder = listeningRecorder;
        _sourceRecovery = sourceRecovery;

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

        _player = _coordinator.Player;
        _audioEffects = new PlaybackAudioEffectsController(_coordinator);
        _seekScheduler = new SeekScheduler(
            ApplySeekTarget,
            () => Volatile.Read(ref _playVersion),
            CliLog.CreateLogger("Playback"));
        _transitionController = new SeamlessTransitionController<TerminalSongItem>(
            () => _coordinator,
            _audioEffects,
            new ManagedBassTransitionAnalysisService(),
            TerminalSongTrackMapper.ToTrack,
            ResolveSourceForTransitionAsync,
            GetLoadTimeout,
            CliLog.CreateLogger("Playback"));

        _transitionController.PreparedNextChanged += OnPreparedNextChanged;
        _player.PlaybackEnded += HandlePlaybackEnded;
        ApplySettings();
    }

    public event Action<TerminalSongItem>? LoginRequired;

    public string StatusMessage { get; private set; } = "就绪";

    public bool IsRepeatOne => _settings.RepeatOne;
    public string MusicQuality => _settings.MusicQuality;
    public AudioChannelMode AudioChannelMode => _settings.AudioChannelMode;
    public float[] EqGains => _settings.CustomEqGains;
    public TerminalSongItem? CurrentSong =>
        _currentIndex >= 0 && _currentIndex < _queue.Count ? _queue[_currentIndex] : null;
    public IReadOnlyList<TerminalSongItem> Queue => _queue;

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
            var playtimeSeconds = Math.Max(0, (int)Math.Floor(_player.GetPosition().TotalSeconds));
            var isOverplay = trackFinished || HasCurrentSongReachedTail();
            var result = await _personalFm.PlayNextAsync(playtimeSeconds, isOverplay, trackFinished);
            if (!string.IsNullOrWhiteSpace(result.UnavailableMessage))
                StatusMessage = result.UnavailableMessage;

            if (result.Success && result.PlaybackRequest != null)
                await PlayCoreAsync(result.PlaybackRequest.Song, result.PlaybackRequest.ContextList, isPersonalFm: true);

            return;
        }

        await AcquirePlayLockAsync(trackFinished ? "PlayNext(Auto)" : "PlayNext", CurrentSong?.Name);
        try
        {
            if (Volatile.Read(ref _disposeState) != 0 || _queue.Count == 0)
                return;

            if (trackFinished && _settings.RepeatOne)
                _currentIndex = Math.Clamp(_currentIndex, 0, _queue.Count - 1);
            else
                _currentIndex = (_currentIndex + 1) % _queue.Count;

            await PlayCurrentCoreAsync();
        }
        finally
        {
            _playLock.Release();
        }
    }

    public async Task PlayPreviousAsync()
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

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

        await AcquirePlayLockAsync("PlayPrevious", CurrentSong?.Name);
        try
        {
            if (Volatile.Read(ref _disposeState) != 0 || _queue.Count == 0)
                return;

            _currentIndex--;
            if (_currentIndex < 0)
                _currentIndex = _queue.Count - 1;

            await PlayCurrentCoreAsync();
        }
        finally
        {
            _playLock.Release();
        }
    }

    public void TogglePlayPause()
    {
        if (_player.IsPlaying)
        {
            _playbackGuard.OnUserPaused();
            _player.Pause();
            StatusMessage = "已暂停";
            return;
        }

        if (_player.Play() || _player.TryRecoverPlayback())
        {
            _playbackGuard.OnPlaybackStarted(PlaybackTriggerSource.User);
            StatusMessage = "播放中";
            return;
        }

        if (CurrentSong != null)
        {
            StatusMessage = $"正在恢复播放：{CurrentSong.Name}";
            _ = PlayAsync(CurrentSong, _queue);
        }
    }

    public void Stop()
    {
        _playbackGuard.OnStopped();
        Interlocked.Increment(ref _playVersion);
        StopListeningSession();
        CancelLoadWork();
        ResetTransitionStateOnly();
        _seekScheduler.Clear();
        _ = Task.Run(async () =>
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            await _playLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposeState) == 0)
                    _player.Stop();
            }
            finally
            {
                _playLock.Release();
            }
        });
        StatusMessage = "已停止";
    }

    public void SeekToRatio(double ratio)
    {
        if (_player.IsStopped)
            return;

        var duration = _player.GetDuration();
        if (duration <= TimeSpan.Zero && CurrentSong?.DurationSeconds > 0)
            duration = TimeSpan.FromSeconds(CurrentSong.DurationSeconds);

        if (duration <= TimeSpan.Zero)
            return;

        ResetTransitionStateOnly();
        var target = TimeSpan.FromSeconds(duration.TotalSeconds * Math.Clamp(ratio, 0.0, 1.0));
        _seekScheduler.Schedule(target);
        StatusMessage = $"跳转到 {target:mm\\:ss}";
    }

    public void SeekRelative(TimeSpan delta)
    {
        if (_player.IsStopped)
            return;

        ResetTransitionStateOnly();
        var playVersion = Volatile.Read(ref _playVersion);
        var duration = _player.GetDuration();
        var current = _seekScheduler.TryGetPendingTarget(playVersion, out var pending)
            ? pending
            : _player.GetPosition();
        var target = current + delta;
        if (duration > TimeSpan.Zero)
            target = TimeSpan.FromSeconds(Math.Clamp(target.TotalSeconds, 0, duration.TotalSeconds));
        else if (target < TimeSpan.Zero)
            target = TimeSpan.Zero;

        _seekScheduler.Schedule(target);
        StatusMessage = delta.TotalSeconds >= 0 ? $"快进到 {target:mm\\:ss}" : $"快退到 {target:mm\\:ss}";
    }

    public void ChangeVolume(float delta)
    {
        _settings.Volume = Math.Clamp(_settings.Volume + delta, 0f, 1f);
        _player.SetVolume(_settings.Volume);
        _settingsStore.Save(_settings);
    }

    public void RemoveFromQueueAt(int index)
    {
        if (index < 0 || index >= _queue.Count || index == _currentIndex)
            return;

        ResetTransitionPipeline(cancelPreparedTrack: true);
        var removed = _queue[index];
        _queue.RemoveAt(index);
        _queueDefaultOrder.Remove(removed);
        if (index < _currentIndex)
            _currentIndex--;

        StatusMessage = $"已从队列移除：{removed.Name}";
    }

    public void EnqueueNext(TerminalSongItem song)
    {
        if (_personalFm is { IsActive: true } && _personalFm.AddToNext(song))
        {
            _queue = _personalFm.GetQueueSongs().Select(CloneSong).ToList();
            _queueDefaultOrder = _queue.ToList();
            _isPersonalFmQueue = true;
            _currentIndex = _queue.Count > 0 ? 0 : -1;
            if (CurrentSong != null)
                CurrentSong.IsPlaying = true;

            ResetTransitionPipeline(cancelPreparedTrack: true);
            StatusMessage = $"已加入私人 FM 下一首：{song.Name}";
            return;
        }

        var current = CurrentSong;
        // 与 PC 端一致：移动已存在条目而不是重复追加；队列内操作优先按引用定位，避免误动同 Hash 副本。
        var existingIndex = ResolveSongIndex(_queue, song);
        var entry = existingIndex >= 0 ? _queue[existingIndex] : CloneSong(song);
        if (existingIndex >= 0)
        {
            _queue.RemoveAt(existingIndex);
            _queueDefaultOrder.Remove(entry);
        }

        var playIndex = current == null ? -1 : _queue.IndexOf(current);
        var originalIndex = current == null ? -1 : _queueDefaultOrder.IndexOf(current);
        _queue.Insert(playIndex >= 0 ? playIndex + 1 : _queue.Count, entry);
        _queueDefaultOrder.Insert(originalIndex >= 0 ? originalIndex + 1 : _queueDefaultOrder.Count, entry);
        _currentIndex = current == null ? -1 : _queue.IndexOf(current);

        ResetTransitionPipeline(cancelPreparedTrack: true);
        StatusMessage = $"已加入下一首：{song.Name}";
    }

    public void ToggleShuffle()
    {
        _settings.Shuffle = !_settings.Shuffle;
        if (_settings.Shuffle)
            _settings.RepeatOne = false;

        ResetTransitionPipeline(cancelPreparedTrack: true);
        var current = CurrentSong;
        if (_settings.Shuffle && !_isPersonalFmQueue && current != null)
        {
            ShuffleQueue(current);
        }
        else if (!_settings.Shuffle && !_isPersonalFmQueue && _queueDefaultOrder.Count == _queue.Count)
        {
            var index = ResolveSongIndex(_queueDefaultOrder, current);
            if (index >= 0)
            {
                _queue = _queueDefaultOrder.ToList();
                _currentIndex = index;
            }
        }
        else if (current != null)
        {
            _currentIndex = _queue.IndexOf(current);
        }

        StatusMessage = _settings.Shuffle ? "随机播放已开启" : "随机播放已关闭";
        _settingsStore.Save(_settings);
    }

    public void ToggleRepeatOne()
    {
        _settings.RepeatOne = !_settings.RepeatOne;
        ResetTransitionPipeline(cancelPreparedTrack: true);
        if (_settings.RepeatOne && _settings.Shuffle)
        {
            _settings.Shuffle = false;
            var current = CurrentSong;
            if (!_isPersonalFmQueue && _queueDefaultOrder.Count == _queue.Count)
            {
                var index = ResolveSongIndex(_queueDefaultOrder, current);
                if (index >= 0)
                {
                    _queue = _queueDefaultOrder.ToList();
                    _currentIndex = index;
                }
            }
            else if (current != null)
            {
                _currentIndex = _queue.IndexOf(current);
            }
        }

        StatusMessage = _settings.RepeatOne ? "单曲循环已开启" : "单曲循环已关闭";
        _settingsStore.Save(_settings);
    }

    public void ToggleSurround()
    {
        _settings.EnableSurround = !_settings.EnableSurround;
        _player.SetSurround(_settings.EnableSurround);
        _settingsStore.Save(_settings);
    }

    public void ToggleSeamlessTransition()
    {
        _settings.EnableSeamlessTransition = !_settings.EnableSeamlessTransition;
        if (!_settings.EnableSeamlessTransition)
            ResetTransitionPipeline(cancelPreparedTrack: true);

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
        _player.SetChannelMode(_settings.AudioChannelMode);
        StatusMessage = $"多声道适配：{FormatChannelMode(_settings.AudioChannelMode)}";
        _settingsStore.Save(_settings);
    }

    public void CycleQuality()
    {
        _settings.MusicQuality = AudioQuality.GetNext(_settings.MusicQuality);
        ResetTransitionPipeline(cancelPreparedTrack: true);
        StatusMessage = $"音质已切换到 {_settings.MusicQuality}";
        _settingsStore.Save(_settings);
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
        _player.SetEQ(_settings.CustomEqGains);
        _settingsStore.Save(_settings);
    }

    public PlaybackStateSnapshot GetSnapshot()
    {
        var duration = _player.GetDuration();
        if (duration == TimeSpan.Zero && CurrentSong?.DurationSeconds > 0)
            duration = TimeSpan.FromSeconds(CurrentSong.DurationSeconds);

        var analysis = _player.GetActiveAnalysisSnapshot();
        var position = _player.GetPosition();
        var isPlaying = _player.IsPlaying;
        TickListening(position, isPlaying);

        var snapshot = new PlaybackStateSnapshot
        {
            CurrentSong = CurrentSong,
            Queue = _queue,
            IsPlaying = isPlaying,
            IsPaused = _player.IsPaused,
            IsShuffle = _settings.Shuffle,
            IsRepeatOne = _settings.RepeatOne,
            EnableSurround = _settings.EnableSurround,
            AudioChannelMode = _settings.AudioChannelMode,
            EnableSeamlessTransition = _settings.EnableSeamlessTransition,
            IsCrossfading = _player.IsCrossfading,
            Volume = _settings.Volume,
            Position = position,
            Duration = duration,
            LyricMode = _settings.LyricMode,
            LyricWindow = _lyricsService.GetWindow(position, _settings.LyricMode),
            LyricLines = _lyricsService.GetRichWindow(position, _settings.LyricMode, 5),
            SpectrumBands = analysis.SpectrumBands ?? [],
            Rms = analysis.Rms
        };

        UpdateTransitionPipeline(snapshot, analysis);
        return snapshot;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) == 1)
            return;

        Interlocked.Increment(ref _playVersion);
        _transitionController.PreparedNextChanged -= OnPreparedNextChanged;
        _player.PlaybackEnded -= HandlePlaybackEnded;
        StopListeningSession();
        CancelLoadWork();
        _transitionController.Dispose();
        _seekScheduler.Dispose();
        if (_ownsCoordinator)
            _coordinator.Dispose();
    }

    private async Task PlayCoreAsync(
        TerminalSongItem song,
        IReadOnlyList<TerminalSongItem>? context,
        bool isPersonalFm)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        if (song.RequiresOnlineAuth && !_isAuthenticated())
        {
            StatusMessage = $"请先登录：登录后才能播放在线音乐《{song.Name}》（按 F5 扫码登录 / F6 短信登录）";
            LoginRequired?.Invoke(song);
            return;
        }

        if (!isPersonalFm)
            _personalFm?.Clear();

        if (_playLock.CurrentCount == 0)
            CancelLoadWork();

        await AcquirePlayLockAsync("Play", song.Name);
        try
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            // 队列页选择只改变当前项；不能把随机后的队列当成新的歌单原序。
            if (ReferenceEquals(context, _queue))
                context = null;

            if (context is { Count: > 0 })
            {
                _queue = context.Select(CloneSong).ToList();
                _queueDefaultOrder = _queue.ToList();
                _isPersonalFmQueue = isPersonalFm;

                var index = ResolveSongIndex(context, song);
                _currentIndex = index >= 0 ? index : 0;
                if (!isPersonalFm && _settings.Shuffle)
                    ShuffleQueue(_queue[_currentIndex]);
            }
            else if (_queue.Count == 0)
            {
                _queue = [CloneSong(song)];
                _queueDefaultOrder = _queue.ToList();
                _currentIndex = 0;
                _isPersonalFmQueue = isPersonalFm;
            }
            else
            {
                var existingIndex = ResolveSongIndex(_queue, song);
                if (existingIndex < 0)
                {
                    _queue = [CloneSong(song)];
                    _queueDefaultOrder = _queue.ToList();
                    _currentIndex = 0;
                    _isPersonalFmQueue = isPersonalFm;
                }
                else
                {
                    _currentIndex = existingIndex;
                    _isPersonalFmQueue = isPersonalFm;
                }
            }

            await PlayCurrentCoreAsync();
        }
        finally
        {
            _playLock.Release();
        }
    }

    private async Task PlayCurrentCoreAsync()
    {
        var song = CurrentSong;
        if (song == null)
            return;

        if (song.RequiresOnlineAuth && !_isAuthenticated())
        {
            StatusMessage = $"请先登录：登录后才能播放在线音乐《{song.Name}》（按 F5 扫码登录 / F6 短信登录）";
            LoginRequired?.Invoke(song);
            return;
        }

        foreach (var item in _queue)
            item.IsPlaying = false;

        song.IsPlaying = true;
        var requestVersion = Interlocked.Increment(ref _playVersion);
        _seekScheduler.Clear();
        var loadCts = ResetLoadCancellation();
        ResetTransitionStateOnly();
        _transitionController.ResetTailTelemetry();
        var loadStartTick = Environment.TickCount64;
        var sourceKind = song.IsLocalFile ? "local" : song.IsRemoteStream ? "remote" : "online";
        CliLog.Info("Playback", $"开始加载 song=\"{song.Name}\" source={sourceKind} quality={_settings.MusicQuality}");

        if (_player.IsCrossfading || _player.HasPreparedTrack)
        {
            await Task.Run(() =>
            {
                _player.AbortCrossfade();
                _player.CancelPrepared();
            }).ConfigureAwait(false);
        }

        if (Volatile.Read(ref _disposeState) != 0 || requestVersion != Volatile.Read(ref _playVersion))
            return;

        if (song.IsLocalFile && !string.IsNullOrWhiteSpace(song.LocalFilePath))
            StatusMessage = $"正在加载（本地）：{song.Name}";
        else if (!song.IsRemoteStream)
            StatusMessage = $"正在获取播放地址：{song.Name}";

        var sourceInfo = await ResolveSourceAsync(song, loadCts.Token).ConfigureAwait(false);
        if (Volatile.Read(ref _disposeState) != 0 || requestVersion != Volatile.Read(ref _playVersion) || loadCts.IsCancellationRequested)
            return;

        if (!sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
        {
            CliLog.Warn("Playback", $"获取播放地址失败 song=\"{song.Name}\" reason={sourceInfo.FailureReason} quality={_settings.MusicQuality}");
            StatusMessage = $"无法播放：{song.Name}";
            return;
        }

        var loaded = await _coordinator.LoadAsync(
            sourceInfo.Source,
            song.Name,
            normalizationGain: 1.0f,
            GetLoadTimeout(sourceInfo.IsLocal),
            loadCts.Token).ConfigureAwait(false);

        if (Volatile.Read(ref _disposeState) != 0 || requestVersion != Volatile.Read(ref _playVersion) || loadCts.IsCancellationRequested)
        {
            if (loaded)
                _player.Stop();
            return;
        }

        if (!loaded)
        {
            CliLog.Warn("Playback", $"音频加载失败 song=\"{song.Name}\" url={CliLog.SanitizeUrl(sourceInfo.Source)}");
            StatusMessage = sourceInfo.IsLocal
                ? $"本地音频加载失败：{song.Name}"
                : song.IsRemoteStream
                    ? $"远程音频加载失败：{song.Name}"
                    : $"音频加载失败：{song.Name}";
            return;
        }

        LogIfSlowLoad(song.Name, loadStartTick);
        ApplySettings();
        if (_player.Play())
        {
            _playbackGuard.OnPlaybackStarted(PlaybackTriggerSource.User);
            RecordTrackStarted(song);
        }

        StatusMessage = sourceInfo.IsLocal ? $"播放中（本地）：{song.Name}" : $"播放中：{song.Name}";
        _ = _lyricsService.LoadSongLyricsAsync(song);
    }

    private async Task<PlaybackSourceResult> ResolveSourceAsync(TerminalSongItem song, CancellationToken cancellationToken)
    {
        if (song.IsLocalFile && !string.IsNullOrWhiteSpace(song.LocalFilePath))
            return PlaybackSourceResult.Local(song.LocalFilePath);

        if (song.IsRemoteStream && !string.IsNullOrWhiteSpace(song.RemoteUrl))
            return PlaybackSourceResult.Remote(song.RemoteUrl, PlaybackSourceOrigin.Jellyfin);

        if (song.RequiresOnlineAuth && !_isAuthenticated())
            return PlaybackSourceResult.Failed(PlaybackSourceFailureReason.LoginRequired, PlaybackSourceOrigin.KugouCatalog);

        if (_sourceRecovery != null)
        {
            return await _sourceRecovery
                .ResolveWithRecoveryAsync(TerminalSongTrackMapper.ToTrack(song), _settings.MusicQuality, cancellationToken)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var playData = await _songClient.GetPlayInfoAsync(song.Hash, _settings.MusicQuality).ConfigureAwait(false);
        var url = playData?.Urls?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        if ((playData?.Status != 1 || string.IsNullOrWhiteSpace(url)) && _vipEntitlement != null)
        {
            StatusMessage = $"正在恢复账号与 VIP 权益：{song.Name}";
            if (await _vipEntitlement.TryRecoverPlaybackAccountAsync(cancellationToken).ConfigureAwait(false))
            {
                playData = await _songClient.GetPlayInfoAsync(song.Hash, _settings.MusicQuality).ConfigureAwait(false);
                url = playData?.Urls?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            }
        }

        if (playData?.Status != 1)
            return PlaybackSourceResult.Failed(PlaybackSourceFailureReason.Unavailable, PlaybackSourceOrigin.KugouCatalog);

        return string.IsNullOrWhiteSpace(url)
            ? PlaybackSourceResult.Failed(PlaybackSourceFailureReason.EmptyUrl, PlaybackSourceOrigin.KugouCatalog)
            : PlaybackSourceResult.Remote(url, PlaybackSourceOrigin.KugouCatalog);
    }

    private Task<PlaybackSourceResult> ResolveSourceForTransitionAsync(TerminalSongItem song, CancellationToken cancellationToken) =>
        ResolveSourceAsync(song, cancellationToken);

    private void UpdateTransitionPipeline(PlaybackStateSnapshot snapshot, AudioAnalysisSnapshot analysis)
    {
        _transitionController.TryCompleteFinishedCrossfade();

        if (!_settings.EnableSeamlessTransition ||
            (_settings.RepeatOne && !_isPersonalFmQueue) ||
            _player.IsStopped ||
            _player.IsCrossfading ||
            _player.IsActiveLiveStream ||
            snapshot.Duration <= TimeSpan.Zero ||
            _queue.Count <= 1 ||
            CurrentSong == null)
        {
            return;
        }

        _transitionController.CaptureTailTelemetry(analysis);
        var remainingSec = Math.Max(0, snapshot.Duration.TotalSeconds - snapshot.Position.TotalSeconds);
        var requestVersion = Volatile.Read(ref _playVersion);
        var loadCts = Volatile.Read(ref _loadCancellation);
        if (loadCts == null || loadCts.IsCancellationRequested)
            return;

        if (remainingSec <= SeamlessTransitionPlanner.PreloadWindowSec)
        {
            _ = _transitionController.EnsurePreparedNextAsync(
                GetUpcomingSong(),
                requestVersion,
                () => Volatile.Read(ref _playVersion),
                isEnabled: true,
                loadCts.Token);
        }

        if (remainingSec <= SeamlessTransitionPlanner.AnalysisWindowSec)
        {
            _ = _transitionController.EnsureTransitionAnalysisAsync(
                CurrentSong,
                snapshot.Duration.TotalSeconds,
                requestVersion,
                () => Volatile.Read(ref _playVersion),
                loadCts.Token);
        }

        if (_transitionController.TryStartAutoCrossfade(
                remainingSec,
                snapshot.Position.TotalSeconds,
                preserveOutro: false,
                GetUpcomingSong(),
                snapshot.IsPlaying,
                _playbackGuard,
                out var commit))
        {
            var oldSong = CurrentSong;
            if (oldSong != null)
                oldSong.IsPlaying = false;

            if (_personalFm is { IsActive: true } && _personalFm.AdvanceForAutoTransition(commit.Track))
            {
                _queue = _personalFm.GetQueueSongs().Select(CloneSong).ToList();
                _queueDefaultOrder = _queue.ToList();
                _isPersonalFmQueue = true;
                _currentIndex = _queue.Count > 0 ? 0 : -1;
            }
            else
            {
                var nextIndex = ResolveSongIndex(_queue, commit.Track);
                if (nextIndex >= 0)
                    _currentIndex = nextIndex;
            }

            if (CurrentSong != null)
            {
                CurrentSong.IsPlaying = true;
                _ = _lyricsService.LoadSongLyricsAsync(CurrentSong);
            }

            _listeningRecorder?.TrackCompleted();
            if (CurrentSong != null)
                RecordTrackStarted(CurrentSong);

            _playbackGuard.OnPlaybackStarted(PlaybackTriggerSource.AutoAdvance);
            StatusMessage = $"智能过渡：{oldSong?.Name} -> {commit.Track.Name}";
        }
    }

    private void OnPreparedNextChanged(TerminalSongItem? nextSong)
    {
        if (nextSong != null)
            StatusMessage = $"已预加载下一首：{nextSong.Name}";
    }

    private TerminalSongItem? GetUpcomingSong()
    {
        if (_personalFm is { IsActive: true })
            return _personalFm.UpcomingSong;

        if (_settings.RepeatOne || _queue.Count <= 1 || CurrentSong == null)
            return null;

        var nextIndex = (_currentIndex + 1) % _queue.Count;
        return nextIndex == _currentIndex ? null : _queue[nextIndex];
    }

    private bool HasCurrentSongReachedTail()
    {
        var duration = _player.GetDuration();
        if (duration <= TimeSpan.Zero && CurrentSong?.DurationSeconds > 0)
            duration = TimeSpan.FromSeconds(CurrentSong.DurationSeconds);

        if (duration <= TimeSpan.Zero)
            return false;

        return _player.GetPosition().TotalSeconds >= Math.Max(0, duration.TotalSeconds - 2);
    }

    private void ResetTransitionPipeline(bool cancelPreparedTrack)
    {
        var cleanupSeq = ResetTransitionStateOnly();
        if (cancelPreparedTrack)
            ScheduleCancelPrepared(Volatile.Read(ref _playVersion), cleanupSeq);
    }

    // 仅重置过渡内存状态并取消异步令牌（零 BASS 阻塞，可安全在主循环同步调用）。
    private long ResetTransitionStateOnly()
    {
        _transitionController.Reset(cancelPreparedTrack: false);
        return Interlocked.Increment(ref _transitionCleanupSequence);
    }

    // 在后台线程串行中止淡入淡出与已预加载流，避免在主循环同步调用 Bass.StreamFree。
    private void ScheduleCancelPrepared(int playVersion, long cleanupSeq)
    {
        if (!_player.IsCrossfading && !_player.HasPreparedTrack)
            return;

        _ = Task.Run(async () =>
        {
            if (Volatile.Read(ref _disposeState) != 0 ||
                playVersion != Volatile.Read(ref _playVersion) ||
                cleanupSeq != Volatile.Read(ref _transitionCleanupSequence))
                return;

            await _playLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposeState) != 0 ||
                    playVersion != Volatile.Read(ref _playVersion) ||
                    cleanupSeq != Volatile.Read(ref _transitionCleanupSequence))
                    return;

                _player.AbortCrossfade();
                _player.CancelPrepared();
            }
            catch (Exception ex)
            {
                CliLog.Warn("Playback", "后台清理过渡预加载流失败", ex);
            }
            finally
            {
                _playLock.Release();
            }
        });
    }

    private void ApplySeekTarget(TimeSpan target)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        _playLock.Wait();
        try
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            _player.AbortCrossfade();
            _player.CancelPrepared();
            _player.SetPosition(target);
            _listeningRecorder?.ResetPosition();
        }
        finally
        {
            _playLock.Release();
        }
    }

    private CancellationTokenSource ResetLoadCancellation()
    {
        CancelLoadWork();
        var cts = new CancellationTokenSource();
        Volatile.Write(ref _loadCancellation, cts);
        return cts;
    }

    private void CancelLoadWork()
    {
        var cts = Interlocked.Exchange(ref _loadCancellation, null);
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
            _coordinator.InvalidatePendingLoads();
        }
        catch
        {
            // Ignore cancellation races.
        }

        cts.Dispose();
    }

    private void ApplySettings()
    {
        _player.ApplyProcessingProfile(
            _player.ProcessingProfile
                .WithVolume(_settings.Volume)
                .WithEq(_settings.CustomEqGains)
                .WithSurround(_settings.EnableSurround)
                .WithChannelMode(_settings.AudioChannelMode));
    }

    private void ShuffleQueue(TerminalSongItem current)
    {
        var index = ResolveSongIndex(_queue, current);
        _queue = TerminalPlaylistPaging.ShuffleKeepingCurrent(_queue, index, _random);
        _currentIndex = 0;
    }

    private async Task AcquirePlayLockAsync(string operation, string? songName)
    {
        if (_playLock.Wait(0))
            return;

        var startTick = Environment.TickCount64;
        await _playLock.WaitAsync();
        var waitedMs = Environment.TickCount64 - startTick;
        if (waitedMs >= 500)
            CliLog.Warn("Playback", $"等待播放锁耗时过长 op={operation} waited={waitedMs}ms song=\"{songName}\"");
    }

    private static void LogIfSlowLoad(string songName, long startTick)
    {
        var elapsedMs = Environment.TickCount64 - startTick;
        if (elapsedMs >= 3000)
            CliLog.Warn("Playback", $"歌曲加载较慢 song=\"{songName}\" elapsed={elapsedMs}ms");
    }

    private void HandlePlaybackEnded()
    {
        _listeningRecorder?.TrackCompleted();
        _ = Task.Run(async () =>
        {
            try
            {
                await PlayNextInternalAsync(trackFinished: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                CliLog.Error("Playback", "曲目播完后自动切歌失败", ex);
            }
        });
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

        var counting = isPlaying && !_seekScheduler.HasPending && !_player.IsStalled;
        _listeningRecorder.Tick(position.TotalSeconds, _player.GetPlaybackSpeed(), counting);
    }

    private void StopListeningSession()
    {
        if (_listeningRecorder == null)
            return;

        _listeningRecorder.Tick(_player.GetPosition().TotalSeconds, _player.GetPlaybackSpeed(), counting: false);
        _listeningRecorder.Stop();
    }

    private static TimeSpan GetLoadTimeout(bool isLocal) => isLocal ? LocalLoadTimeout : RemoteInitialLoadTimeout;

    private static int ResolveSongIndex(IReadOnlyList<TerminalSongItem> songs, TerminalSongItem? song) =>
        TerminalPlaylistPaging.ResolveIndex(songs, song,
            static (left, right) => left.IsSameTrack(right),
            static (left, right) => ReferenceEquals(left.QueueIdentity, right.QueueIdentity));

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
}
