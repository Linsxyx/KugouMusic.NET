using KuGou.Net.Abstractions;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KaMusic.Cli.Models;
using KugouPlayer.ListeningHistory;
using SimpleAudio;

namespace KaMusic.Cli.Services;

internal sealed class TerminalPlaybackService : IDisposable
{
    private const double AnalysisWindowSec = 15.0;
    private const double FallbackMixDurationSec = 6.8;
    private const double FallbackMixEntrySec = 4.6;
    private const double PreloadWindowSec = 18.0;
    private static readonly TimeSpan RemoteInitialLoadTimeout = TimeSpan.FromSeconds(30);
    private readonly SongClient _songClient;
    private readonly TerminalLyricsService _lyricsService;
    private readonly TerminalSettingsStore _settingsStore;
    private readonly TerminalAppSettings _settings;
    private readonly TerminalVipEntitlementService? _vipEntitlement;
    private readonly TerminalPersonalFmService? _personalFm;
    private readonly Func<bool> _isAuthenticated;
    private readonly ListeningRecorder? _listeningRecorder;
    private readonly DualTrackAudioPlayer _player = new();
    private readonly ITransitionAnalysisService _transitionAnalysisService = new ManagedBassTransitionAnalysisService();
    private readonly HttpClient _remoteAudioClient = CreateRemoteAudioClient();
    private readonly SemaphoreSlim _playLock = new(1, 1);

    private static HttpClient CreateRemoteAudioClient()
    {
        var handler = KgPrimaryHandler.Create();
        handler.MaxResponseDrainSize = 0;
        handler.ResponseDrainTimeout = TimeSpan.Zero;
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }
    private readonly Random _random = new();
    private List<TerminalSongItem> _queue = [];

    // 歌单原始顺序（未被随机播放打乱），用于关闭随机播放时恢复顺序。
    private List<TerminalSongItem> _queueDefaultOrder = [];
    private bool _isPersonalFmQueue;
    private TransitionProfile? _pendingTransitionProfile;
    private TerminalSongItem? _pendingTransitionSong;
    private PreparedTrack? _preparedNextTrack;
    private TerminalSongItem? _preparedNextSong;
    private string? _preparedNextSource;
    private string? _activeSource;
    private CancellationTokenSource? _loadCancellation;
    private CancellationTokenSource? _transitionCancellation;
    private readonly object _seekGate = new();
    private long _seekSequence;
    private TimeSpan? _pendingSeekTarget;
    private int _pendingSeekPlayVersion;
    private bool _isSeekWorkerRunning;
    private long _transitionCleanupSequence;
    private int _currentIndex = -1;
    private int _disposeState;
    private int _playVersion;
    private bool _autoTransitionStarted;
    private bool _isAnalyzingTransition;
    private bool _isPreparingNextTrack;

    public TerminalPlaybackService(
        SongClient songClient,
        TerminalLyricsService lyricsService,
        TerminalSettingsStore settingsStore,
        TerminalAppSettings settings,
        TerminalVipEntitlementService? vipEntitlement = null,
        Func<bool>? isAuthenticated = null,
        TerminalPersonalFmService? personalFm = null,
        ListeningRecorder? listeningRecorder = null)
    {
        _songClient = songClient;
        _lyricsService = lyricsService;
        _settingsStore = settingsStore;
        _settings = settings;
        _vipEntitlement = vipEntitlement;
        _isAuthenticated = isAuthenticated ?? (() => true);
        _personalFm = personalFm;
        _listeningRecorder = listeningRecorder;
        _player.PlaybackEnded += HandlePlaybackEnded;
        ApplySettings();
    }

    public event Action<TerminalSongItem>? LoginRequired;

    public string StatusMessage { get; private set; } = "就绪";

    public Task PlayAsync(TerminalSongItem song, IReadOnlyList<TerminalSongItem>? context = null) =>
        PlayCoreAsync(song, context, isPersonalFm: false);

    public async Task<bool> StartPersonalFmAsync(
        IReadOnlyList<TerminalSongItem> songs,
        TerminalPersonalFmMode mode,
        TerminalPersonalFmSongPoolId songPoolId,
        TerminalSongItem? startSong = null)
    {
        if (_personalFm == null || songs.Count == 0)
        {
            return false;
        }

        var request = await _personalFm.StartAsync(songs, mode, songPoolId, startSong);
        if (request == null)
        {
            return false;
        }

        await PlayCoreAsync(request.Song, request.ContextList, isPersonalFm: true);
        return true;
    }

    public async Task<bool> DislikeCurrentPersonalFmAsync()
    {
        if (Volatile.Read(ref _disposeState) != 0 || _personalFm is not { IsActive: true })
        {
            return false;
        }

        var result = await _personalFm.DislikeCurrentAsync();
        if (!string.IsNullOrWhiteSpace(result.UnavailableMessage))
        {
            StatusMessage = result.UnavailableMessage;
        }

        if (!result.Success || result.PlaybackRequest == null)
        {
            return false;
        }

        await PlayCoreAsync(result.PlaybackRequest.Song, result.PlaybackRequest.ContextList, isPersonalFm: true);
        return true;
    }

    private async Task PlayCoreAsync(
        TerminalSongItem song,
        IReadOnlyList<TerminalSongItem>? context,
        bool isPersonalFm)
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return;
        }

        if (song.RequiresOnlineAuth && !_isAuthenticated())
        {
            StatusMessage = $"请先登录：登录后才能播放在线音乐《{song.Name}》（按 F5 扫码登录 / F6 短信登录）";
            LoginRequired?.Invoke(song);
            return;
        }

        if (!isPersonalFm)
        {
            _personalFm?.Clear();
        }

        if (_playLock.CurrentCount == 0)
        {
            CancelLoadWork();
        }

        await AcquirePlayLockAsync("Play", song.Name);
        try
        {
            if (Volatile.Read(ref _disposeState) != 0)
            {
                return;
            }

            // 队列页选择只改变当前项；不能把随机后的队列当成新的歌单原序。
            if (ReferenceEquals(context, _queue))
            {
                context = null;
            }

            if (context is { Count: > 0 })
            {
                _queue = context.Select(CloneSong).ToList();
                // 与 PC PlaybackQueueManager 一样，两种顺序共享同一批队列条目。
                _queueDefaultOrder = _queue.ToList();
                _isPersonalFmQueue = isPersonalFm;

                // 先用对象引用精确定位（歌单里可能存在 Hash 相同的重复曲目），再退回按身份匹配。
                var index = ResolveSongIndex(context, song);
                _currentIndex = index >= 0 ? index : 0;
                if (!isPersonalFm && _settings.Shuffle)
                {
                    ShuffleQueue(_queue[_currentIndex]);
                }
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
                // 没有上下文时不要沿用旧队列：否则会把上一次（可能是每日推荐/私人 FM）的队列
                // 当成当前歌单继续播放，表现为“播放列表混入推荐音乐”。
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

    public Task PlayNextAsync() => PlayNextInternalAsync(trackFinished: false);

    internal async Task PlayNextInternalAsync(bool trackFinished)
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return;
        }

        if (_personalFm is { IsActive: true })
        {
            var playtimeSeconds = Math.Max(0, (int)Math.Floor(_player.GetPosition().TotalSeconds));
            var isOverplay = trackFinished || HasCurrentSongReachedTail();
            var result = await _personalFm.PlayNextAsync(playtimeSeconds, isOverplay, trackFinished);
            if (!string.IsNullOrWhiteSpace(result.UnavailableMessage))
            {
                StatusMessage = result.UnavailableMessage;
            }

            if (result.Success && result.PlaybackRequest != null)
            {
                await PlayCoreAsync(result.PlaybackRequest.Song, result.PlaybackRequest.ContextList, isPersonalFm: true);
            }

            return;
        }

        await AcquirePlayLockAsync(trackFinished ? "PlayNext(Auto)" : "PlayNext", CurrentSong?.Name);
        try
        {
            if (Volatile.Read(ref _disposeState) != 0 || _queue.Count == 0)
            {
                return;
            }

            if (trackFinished && _settings.RepeatOne)
            {
                _currentIndex = Math.Clamp(_currentIndex, 0, _queue.Count - 1);
            }
            else
            {
                _currentIndex = (_currentIndex + 1) % _queue.Count;
            }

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
        {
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

        await AcquirePlayLockAsync("PlayPrevious", CurrentSong?.Name);
        try
        {
            if (Volatile.Read(ref _disposeState) != 0 || _queue.Count == 0)
            {
                return;
            }

            _currentIndex--;
            if (_currentIndex < 0)
            {
                _currentIndex = _queue.Count - 1;
            }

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
            _player.Pause();
            StatusMessage = "已暂停";
            return;
        }

        if (_player.Play() || _player.TryRecoverPlayback())
        {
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
        Interlocked.Increment(ref _playVersion);
        StopListeningSession();
        CancelLoadWork();
        ResetTransitionStateOnly();
        ClearPendingSeek();
        _ = Task.Run(async () =>
        {
            if (Volatile.Read(ref _disposeState) != 0)
            {
                return;
            }

            await _playLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposeState) == 0)
                {
                    _player.Stop();
                }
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
        {
            return;
        }

        var duration = _player.GetDuration();
        if (duration <= TimeSpan.Zero && CurrentSong?.DurationSeconds > 0)
        {
            duration = TimeSpan.FromSeconds(CurrentSong.DurationSeconds);
        }

        if (duration <= TimeSpan.Zero)
        {
            return;
        }

        ResetTransitionStateOnly();
        var target = TimeSpan.FromSeconds(duration.TotalSeconds * Math.Clamp(ratio, 0.0, 1.0));
        EnqueueSeek(target, Volatile.Read(ref _playVersion));
        StatusMessage = $"跳转到 {target:mm\\:ss}";
    }

    public void SeekRelative(TimeSpan delta)
    {
        if (_player.IsStopped)
        {
            return;
        }

        ResetTransitionStateOnly();
        var playVersion = Volatile.Read(ref _playVersion);
        var duration = _player.GetDuration();
        var current = GetSeekBasePosition(playVersion);
        var target = current + delta;
        if (duration > TimeSpan.Zero)
        {
            target = TimeSpan.FromSeconds(Math.Clamp(target.TotalSeconds, 0, duration.TotalSeconds));
        }
        else if (target < TimeSpan.Zero)
        {
            target = TimeSpan.Zero;
        }

        EnqueueSeek(target, playVersion);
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
        {
            return;
        }

        ResetTransitionPipeline(cancelPreparedTrack: true);
        var removed = _queue[index];
        _queue.RemoveAt(index);
        _queueDefaultOrder.Remove(removed);
        if (index < _currentIndex)
        {
            _currentIndex--;
        }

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
            {
                CurrentSong.IsPlaying = true;
            }

            ResetTransitionPipeline(cancelPreparedTrack: true);
            StatusMessage = $"已加入私人 FM 下一首：{song.Name}";
            return;
        }

        var current = CurrentSong;
        // PC 的 AddToNext 会移动已存在的歌曲，而不是再追加一份。
        // 队列内操作优先按引用定位，避免移动同 Hash 的另一条记录。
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
        {
            _settings.RepeatOne = false;
        }

        ResetTransitionPipeline(cancelPreparedTrack: true);
        var current = CurrentSong;
        if (_settings.Shuffle && !_isPersonalFmQueue && current != null)
        {
            ShuffleQueue(current);
        }
        else if (!_settings.Shuffle && !_isPersonalFmQueue && _queueDefaultOrder.Count == _queue.Count)
        {
            // 关闭随机播放：回到歌单原始顺序，并重新定位当前歌曲。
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
        {
            ResetTransitionPipeline(cancelPreparedTrack: true);
        }

        StatusMessage = _settings.EnableSeamlessTransition ? "智能过渡已开启" : "智能过渡已关闭";
        _settingsStore.Save(_settings);
    }

    private static readonly AudioChannelMode[] ChannelModes =
    [
        AudioChannelMode.Auto,
        AudioChannelMode.HeadphoneSpatial,
        AudioChannelMode.ForceStereo,
        AudioChannelMode.Passthrough
    ];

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
        {
            return;
        }

        _settings.CustomEqGains[index] = Math.Clamp(_settings.CustomEqGains[index] + delta, -12f, 12f);
        _player.SetEQ(_settings.CustomEqGains);
        _settingsStore.Save(_settings);
    }

    public PlaybackStateSnapshot GetSnapshot()
    {
        var duration = _player.GetDuration();
        if (duration == TimeSpan.Zero && CurrentSong?.DurationSeconds > 0)
        {
            duration = TimeSpan.FromSeconds(CurrentSong.DurationSeconds);
        }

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

        UpdateTransitionPipeline(snapshot);
        return snapshot;
    }

    public bool IsRepeatOne => _settings.RepeatOne;

    public string MusicQuality => _settings.MusicQuality;

    public AudioChannelMode AudioChannelMode => _settings.AudioChannelMode;

    public float[] EqGains => _settings.CustomEqGains;

    public TerminalSongItem? CurrentSong =>
        _currentIndex >= 0 && _currentIndex < _queue.Count ? _queue[_currentIndex] : null;

    public IReadOnlyList<TerminalSongItem> Queue => _queue;

    // 根据歌曲来源（本地文件、远程流或在线酷狗曲目）校验登录状态并加载播放。
    private async Task PlayCurrentCoreAsync()
    {
        var song = CurrentSong;
        if (song == null)
        {
            return;
        }

        if (song.RequiresOnlineAuth && !_isAuthenticated())
        {
            StatusMessage = $"请先登录：登录后才能播放在线音乐《{song.Name}》（按 F5 扫码登录 / F6 短信登录）";
            LoginRequired?.Invoke(song);
            return;
        }

        foreach (var item in _queue)
        {
            item.IsPlaying = false;
        }

        song.IsPlaying = true;
        var requestVersion = Interlocked.Increment(ref _playVersion);
        ClearPendingSeek();
        var loadCts = ResetLoadCancellation();
        ResetTransitionStateOnly();
        var loadStartTick = Environment.TickCount64;
        var sourceKind = song.IsLocalFile ? "local" : song.IsRemoteStream ? "remote" : "online";
        CliLog.Info("Playback", $"开始加载 song=\"{song.Name}\" source={sourceKind} quality={_settings.MusicQuality}");

        if (song.IsLocalFile && !string.IsNullOrWhiteSpace(song.LocalFilePath))
        {
            StatusMessage = $"正在加载（本地）：{song.Name}";
            var localPath = song.LocalFilePath;
            var loaded = await Task.Run(() =>
            {
                _player.AbortCrossfade();
                _player.CancelPrepared();
                if (Volatile.Read(ref _disposeState) != 0 || requestVersion != Volatile.Read(ref _playVersion))
                {
                    return false;
                }

                return _player.Load(localPath);
            }).ConfigureAwait(false);
            if (Volatile.Read(ref _disposeState) != 0 || requestVersion != Volatile.Read(ref _playVersion) || !loaded)
            {
                if (Volatile.Read(ref _disposeState) == 0 && requestVersion == Volatile.Read(ref _playVersion))
                {
                    CliLog.Warn("Playback", $"本地音频加载失败 song=\"{song.Name}\"");
                    StatusMessage = $"本地音频加载失败：{song.Name}";
                }

                return;
            }

            LogIfSlowLoad(song.Name, loadStartTick);
            _activeSource = localPath;
            ApplySettings();
            if (_player.Play())
            {
                RecordTrackStarted(song);
            }

            StatusMessage = $"播放中（本地）：{song.Name}";
            _ = _lyricsService.LoadSongLyricsAsync(song);
            return;
        }

        if (_player.IsCrossfading || _player.HasPreparedTrack)
        {
            await Task.Run(() =>
            {
                _player.AbortCrossfade();
                _player.CancelPrepared();
            }).ConfigureAwait(false);
        }

        if (Volatile.Read(ref _disposeState) != 0 || requestVersion != Volatile.Read(ref _playVersion))
        {
            return;
        }

        if (song.IsRemoteStream && !string.IsNullOrWhiteSpace(song.RemoteUrl))
        {
            if (!await LoadRemoteAudioAsync(song.RemoteUrl, requestVersion, loadCts.Token).ConfigureAwait(false))
            {
                CliLog.Warn("Playback", $"远程音频加载失败 song=\"{song.Name}\" url={CliLog.SanitizeUrl(song.RemoteUrl)}");
                StatusMessage = $"远程音频加载失败：{song.Name}";
                return;
            }

            LogIfSlowLoad(song.Name, loadStartTick);
            _activeSource = _player.ActiveSource ?? song.RemoteUrl;
            ApplySettings();
            if (_player.Play())
            {
                RecordTrackStarted(song);
            }

            StatusMessage = $"播放中：{song.Name}";
            _ = _lyricsService.LoadSongLyricsAsync(song);
            return;
        }

        StatusMessage = $"正在获取播放地址：{song.Name}";

        var playData = await _songClient.GetPlayInfoAsync(song.Hash, _settings.MusicQuality);
        var url = playData?.Urls?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        if ((playData?.Status != 1 || string.IsNullOrWhiteSpace(url)) && _vipEntitlement != null)
        {
            StatusMessage = $"正在恢复账号与 VIP 权益：{song.Name}";
            if (await _vipEntitlement.TryRecoverPlaybackAccountAsync())
            {
                playData = await _songClient.GetPlayInfoAsync(song.Hash, _settings.MusicQuality);
                url = playData?.Urls?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            }
        }

        if (playData?.Status != 1 || string.IsNullOrWhiteSpace(url))
        {
            CliLog.Warn("Playback", $"获取播放地址失败 song=\"{song.Name}\" status={playData?.Status} quality={_settings.MusicQuality}");
            StatusMessage = $"无法播放：{song.Name}";
            return;
        }

        if (!await LoadRemoteAudioAsync(url, requestVersion, loadCts.Token).ConfigureAwait(false))
        {
            CliLog.Warn("Playback", $"在线音频加载失败 song=\"{song.Name}\" url={CliLog.SanitizeUrl(url)}");
            StatusMessage = $"音频加载失败：{song.Name}";
            return;
        }

        LogIfSlowLoad(song.Name, loadStartTick);
        _activeSource = _player.ActiveSource ?? url;
        ApplySettings();
        if (_player.Play())
        {
            RecordTrackStarted(song);
        }

        StatusMessage = $"播放中：{song.Name}";
        _ = _lyricsService.LoadSongLyricsAsync(song);
    }

    // 渐进式打开远程音频：命中本地缓存直接播放；未命中有限文件收到首块即出声；持续流走小块缓冲。
    private async Task<bool> LoadRemoteAudioAsync(string url, int requestVersion, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposeState) != 0 || requestVersion != Volatile.Read(ref _playVersion))
        {
            return false;
        }

        var safeUrl = CliLog.SanitizeUrl(url);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(RemoteInitialLoadTimeout);
            using var playbackSource = await RemoteAudioCache
                .OpenPlaybackSourceAsync(url, _remoteAudioClient, timeoutCts.Token)
                .ConfigureAwait(false);
            if (Volatile.Read(ref _disposeState) != 0 || requestVersion != Volatile.Read(ref _playVersion) || timeoutCts.IsCancellationRequested)
            {
                return false;
            }

            // 即使命中本地缓存同步完成，也在后台线程执行 BASS 加载，并绑定取消令牌以立即中止阻塞探测。
            using var abortRegistration = timeoutCts.Token.Register(playbackSource.Abort);
            var loaded = await Task.Run(() => _player.Load(playbackSource)).ConfigureAwait(false);
            if (loaded)
            {
                return true;
            }

            if (cancellationToken.IsCancellationRequested || requestVersion != Volatile.Read(ref _playVersion))
            {
                return false;
            }

            CliLog.Warn("Playback", $"渐进式音源 Load 返回 false，回退 BASS 直连 url={safeUrl}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            CliLog.Warn("Playback", $"渐进式远程音频首块加载超时 ({RemoteInitialLoadTimeout.TotalSeconds:0}s)，回退 BASS 直连 url={safeUrl}");
        }
        catch (Exception ex)
        {
            // 渐进式流打开失败时回退至 BASS 原生直连。
            CliLog.Warn("Playback", $"渐进式远程音频打开异常，回退 BASS 直连 url={safeUrl}", ex);
        }

        if (Volatile.Read(ref _disposeState) != 0 || requestVersion != Volatile.Read(ref _playVersion) || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var directLoaded = await Task.Run(() => _player.Load(url)).ConfigureAwait(false);
        if (!directLoaded)
        {
            CliLog.Warn("Playback", $"BASS 直连加载失败 url={safeUrl}");
        }

        return directLoaded;
    }

    private void UpdateTransitionPipeline(PlaybackStateSnapshot snapshot)
    {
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

        if (_autoTransitionStarted && !_player.IsCrossfading)
        {
            ResetTransitionPipeline(cancelPreparedTrack: false);
            return;
        }

        var remainingSec = Math.Max(0, snapshot.Duration.TotalSeconds - snapshot.Position.TotalSeconds);
        if (remainingSec <= PreloadWindowSec)
        {
            _ = EnsurePreparedNextTrackAsync(_playVersion);
        }

        if (remainingSec <= AnalysisWindowSec)
        {
            _ = EnsureTransitionAnalysisAsync(_playVersion);
        }

        TryStartAutoCrossfade(remainingSec);
    }

    private async Task EnsurePreparedNextTrackAsync(int requestVersion)
    {
        if (_autoTransitionStarted || _isPreparingNextTrack || _player.IsCrossfading)
        {
            return;
        }

        var nextSong = GetUpcomingSong();
        if (nextSong == null)
        {
            return;
        }

        if (_preparedNextSong != null && SameSong(_preparedNextSong, nextSong) && _player.HasPreparedTrack)
        {
            return;
        }

        _isPreparingNextTrack = true;
        try
        {
            var transitionToken = EnsureTransitionCancellation().Token;
            string? source;
            var isLocal = false;
            if (nextSong.IsLocalFile && !string.IsNullOrWhiteSpace(nextSong.LocalFilePath))
            {
                source = nextSong.LocalFilePath;
                isLocal = true;
            }
            else if (nextSong.IsRemoteStream && !string.IsNullOrWhiteSpace(nextSong.RemoteUrl))
            {
                source = nextSong.RemoteUrl;
            }
            else
            {
                if (nextSong.RequiresOnlineAuth && !_isAuthenticated())
                {
                    return;
                }

                var playData = await _songClient.GetPlayInfoAsync(nextSong.Hash, _settings.MusicQuality);
                source = playData?.Urls?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            }

            if (Volatile.Read(ref _disposeState) != 0 ||
                requestVersion != Volatile.Read(ref _playVersion) ||
                transitionToken.IsCancellationRequested ||
                string.IsNullOrWhiteSpace(source))
            {
                return;
            }

            if (!isLocal && RemoteAudioCache.IsHttpUrl(source))
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(transitionToken);
                timeoutCts.CancelAfter(RemoteInitialLoadTimeout);
                using var playbackSource = await RemoteAudioCache
                    .OpenPlaybackSourceAsync(source, _remoteAudioClient, timeoutCts.Token)
                    .ConfigureAwait(false);
                if (Volatile.Read(ref _disposeState) != 0 ||
                    requestVersion != Volatile.Read(ref _playVersion) ||
                    transitionToken.IsCancellationRequested)
                {
                    return;
                }

                // 切歌或取消过渡时立即中断探测，且始终在后台线程执行 PrepareNext，避免命中缓存时在主循环同步阻塞。
                using var abortRegistration = timeoutCts.Token.Register(playbackSource.Abort);
                var prepared = await Task.Run(() => _player.PrepareNext(playbackSource)).ConfigureAwait(false);
                if (!prepared)
                {
                    return;
                }

                if (Volatile.Read(ref _disposeState) != 0 ||
                    requestVersion != Volatile.Read(ref _playVersion) ||
                    transitionToken.IsCancellationRequested)
                {
                    _player.CancelPrepared();
                    return;
                }

                source = _player.PreparedSource ?? playbackSource.SourceDescription;
                isLocal = !RemoteAudioCache.IsHttpUrl(source) && File.Exists(source);
            }
            else
            {
                // 本地文件预加载同样卸载到后台线程，避免在渲染帧 GetSnapshot() 中同步打开音频文件造成卡帧。
                var localOrDirectSource = source;
                var prepared = await Task.Run(() => _player.PrepareNext(localOrDirectSource)).ConfigureAwait(false);
                if (!prepared)
                {
                    return;
                }

                if (Volatile.Read(ref _disposeState) != 0 ||
                    requestVersion != Volatile.Read(ref _playVersion) ||
                    transitionToken.IsCancellationRequested)
                {
                    _player.CancelPrepared();
                    return;
                }
            }

            _preparedNextSong = nextSong;
            _preparedNextSource = source;
            _preparedNextTrack = new PreparedTrack
            {
                Id = BuildSongTransitionKey(nextSong),
                Source = source,
                IsLocal = isLocal,
                DurationSeconds = nextSong.DurationSeconds
            };
            StatusMessage = $"已预加载下一首：{nextSong.Name}";
        }
        catch (OperationCanceledException)
        {
            // Preload cancellation is expected on track switch.
        }
        catch (ObjectDisposedException)
        {
            // Transition CTS may be disposed concurrently on track switch.
        }
        catch (Exception ex)
        {
            // Preload is opportunistic.
            CliLog.Warn("Playback", $"预加载下一首失败 song=\"{nextSong.Name}\"", ex);
        }
        finally
        {
            _isPreparingNextTrack = false;
        }
    }

    private async Task EnsureTransitionAnalysisAsync(int requestVersion)
    {
        var currentSong = CurrentSong;
        var nextSong = _preparedNextSong;
        var nextTrack = _preparedNextTrack;
        if (_autoTransitionStarted ||
            _isAnalyzingTransition ||
            _player.IsCrossfading ||
            _player.IsActiveLiveStream ||
            _player.IsPreparedLiveStream ||
            currentSong == null ||
            nextSong == null ||
            nextTrack == null ||
            string.IsNullOrWhiteSpace(_activeSource))
        {
            return;
        }

        if (_pendingTransitionProfile != null && _pendingTransitionSong != null && SameSong(_pendingTransitionSong, nextSong))
        {
            return;
        }

        _isAnalyzingTransition = true;
        try
        {
            var transitionToken = EnsureTransitionCancellation().Token;
            var currentIsLocal = currentSong.IsLocalFile || (!RemoteAudioCache.IsHttpUrl(_activeSource) && File.Exists(_activeSource));
            var currentTrack = new PreparedTrack
            {
                Id = BuildSongTransitionKey(currentSong),
                Source = _activeSource,
                IsLocal = currentIsLocal,
                DurationSeconds = currentSong.DurationSeconds
            };

            var profile = await _transitionAnalysisService.AnalyzeAsync(currentTrack, nextTrack, transitionToken);
            if (requestVersion != Volatile.Read(ref _playVersion) || transitionToken.IsCancellationRequested || nextSong != _preparedNextSong)
            {
                return;
            }

            _pendingTransitionSong = nextSong;
            _pendingTransitionProfile = profile;
            StatusMessage = $"智能过渡已就绪：{profile.MixDurationSec:0.0}s";
        }
        catch (OperationCanceledException)
        {
            _pendingTransitionSong = nextSong;
            _pendingTransitionProfile = BuildFallbackTransitionProfile(FallbackMixEntrySec);
        }
        catch (Exception ex)
        {
            CliLog.Warn("Playback", $"智能过渡分析失败，回退默认过渡 song=\"{nextSong.Name}\"", ex);
            _pendingTransitionSong = nextSong;
            _pendingTransitionProfile = BuildFallbackTransitionProfile(FallbackMixEntrySec);
        }
        finally
        {
            _isAnalyzingTransition = false;
        }
    }

    private void TryStartAutoCrossfade(double remainingSec)
    {
        if (_autoTransitionStarted || _preparedNextSong == null || !_player.HasPreparedTrack)
        {
            return;
        }

        if (_pendingTransitionProfile == null || _pendingTransitionSong == null || !SameSong(_pendingTransitionSong, _preparedNextSong))
        {
            if (remainingSec > FallbackMixEntrySec)
            {
                return;
            }

            _pendingTransitionSong = _preparedNextSong;
            _pendingTransitionProfile = BuildFallbackTransitionProfile(remainingSec);
        }

        if (remainingSec > _pendingTransitionProfile.MixEntrySec)
        {
            return;
        }

        if (!_player.StartCrossfade(_pendingTransitionProfile, remainingSec))
        {
            return;
        }

        var oldSong = CurrentSong;
        if (oldSong != null)
        {
            oldSong.IsPlaying = false;
        }

        if (_personalFm is { IsActive: true } && _personalFm.AdvanceForAutoTransition(_preparedNextSong))
        {
            _queue = _personalFm.GetQueueSongs().Select(CloneSong).ToList();
            _queueDefaultOrder = _queue.ToList();
            _isPersonalFmQueue = true;
            _currentIndex = _queue.Count > 0 ? 0 : -1;
        }
        else
        {
            var nextIndex = ResolveSongIndex(_queue, _preparedNextSong);
            if (nextIndex >= 0)
            {
                _currentIndex = nextIndex;
            }
        }

        if (CurrentSong != null)
        {
            CurrentSong.IsPlaying = true;
            _ = _lyricsService.LoadSongLyricsAsync(CurrentSong);
        }

        // 智能过渡等同于上一首播完、下一首开始。
        _listeningRecorder?.TrackCompleted();
        if (CurrentSong != null)
        {
            RecordTrackStarted(CurrentSong);
        }

        _autoTransitionStarted = true;
        _activeSource = _preparedNextSource;
        StatusMessage = $"智能过渡：{oldSong?.Name} -> {_preparedNextSong.Name}";
        _pendingTransitionProfile = null;
        _pendingTransitionSong = null;
        _preparedNextTrack = null;
        _preparedNextSong = null;
        _preparedNextSource = null;
    }

    private TerminalSongItem? GetUpcomingSong()
    {
        if (_personalFm is { IsActive: true })
        {
            return _personalFm.UpcomingSong;
        }

        if (_settings.RepeatOne || _queue.Count <= 1 || CurrentSong == null)
        {
            return null;
        }

        var nextIndex = (_currentIndex + 1) % _queue.Count;
        return nextIndex == _currentIndex ? null : _queue[nextIndex];
    }

    private bool HasCurrentSongReachedTail()
    {
        var duration = _player.GetDuration();
        if (duration <= TimeSpan.Zero && CurrentSong?.DurationSeconds > 0)
        {
            duration = TimeSpan.FromSeconds(CurrentSong.DurationSeconds);
        }

        if (duration <= TimeSpan.Zero)
        {
            return false;
        }

        return _player.GetPosition().TotalSeconds >= Math.Max(0, duration.TotalSeconds - 2);
    }

    private void ResetTransitionPipeline(bool cancelPreparedTrack)
    {
        var cleanupSeq = ResetTransitionStateOnly();
        if (cancelPreparedTrack)
        {
            ScheduleCancelPrepared(Volatile.Read(ref _playVersion), cleanupSeq);
        }
    }

    // 仅重置过渡内存状态并取消异步令牌（零 I/O、零 BASS 阻塞，可安全在主循环同步调用）。
    private long ResetTransitionStateOnly()
    {
        CancelTransitionWork();
        _autoTransitionStarted = false;
        _isAnalyzingTransition = false;
        _isPreparingNextTrack = false;
        _pendingTransitionProfile = null;
        _pendingTransitionSong = null;
        _preparedNextTrack = null;
        _preparedNextSong = null;
        _preparedNextSource = null;
        return Interlocked.Increment(ref _transitionCleanupSequence);
    }

    // 在后台线程串行中止淡入淡出与已预加载流，避免在主循环同步调用 Bass.StreamFree。
    private void ScheduleCancelPrepared(int playVersion, long cleanupSeq)
    {
        if (!_player.IsCrossfading && !_player.HasPreparedTrack)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (Volatile.Read(ref _disposeState) != 0 ||
                playVersion != Volatile.Read(ref _playVersion) ||
                cleanupSeq != Volatile.Read(ref _transitionCleanupSequence))
            {
                return;
            }

            await _playLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposeState) != 0 ||
                    playVersion != Volatile.Read(ref _playVersion) ||
                    cleanupSeq != Volatile.Read(ref _transitionCleanupSequence))
                {
                    return;
                }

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

    private TimeSpan GetSeekBasePosition(int playVersion)
    {
        lock (_seekGate)
        {
            if (_pendingSeekTarget.HasValue && _pendingSeekPlayVersion == playVersion)
            {
                return _pendingSeekTarget.Value;
            }
        }

        return _player.GetPosition();
    }

    private void ClearPendingSeek()
    {
        lock (_seekGate)
        {
            _pendingSeekTarget = null;
            _seekSequence++;
        }
    }

    // 将 Seek 请求合并并派发到后台单工作协程串行执行，避免在线渐进流 Range 探测阻塞主循环。
    private void EnqueueSeek(TimeSpan target, int playVersion)
    {
        var shouldStart = false;
        lock (_seekGate)
        {
            _pendingSeekTarget = target;
            _pendingSeekPlayVersion = playVersion;
            _seekSequence++;
            if (!_isSeekWorkerRunning)
            {
                _isSeekWorkerRunning = true;
                shouldStart = true;
            }
        }

        if (shouldStart)
        {
            _ = Task.Run(RunSeekWorkerAsync);
        }
    }

    private async Task RunSeekWorkerAsync()
    {
        while (true)
        {
            TimeSpan target;
            int playVersion;
            long sequence;
            lock (_seekGate)
            {
                if (Volatile.Read(ref _disposeState) != 0 || !_pendingSeekTarget.HasValue)
                {
                    _isSeekWorkerRunning = false;
                    return;
                }

                target = _pendingSeekTarget.Value;
                playVersion = _pendingSeekPlayVersion;
                sequence = _seekSequence;
            }

            if (playVersion != Volatile.Read(ref _playVersion))
            {
                lock (_seekGate)
                {
                    if (_seekSequence == sequence)
                    {
                        _pendingSeekTarget = null;
                        _isSeekWorkerRunning = false;
                        return;
                    }
                }

                continue;
            }

            await _playLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposeState) == 0 &&
                    playVersion == Volatile.Read(ref _playVersion) &&
                    sequence == Volatile.Read(ref _seekSequence))
                {
                    _player.AbortCrossfade();
                    _player.CancelPrepared();
                    _player.SetPosition(target);
                    _listeningRecorder?.ResetPosition();
                }
            }
            catch (Exception ex)
            {
                CliLog.Warn("Playback", $"后台进度跳转失败 target={target:mm\\:ss}", ex);
            }
            finally
            {
                _playLock.Release();
            }

            lock (_seekGate)
            {
                if (_seekSequence == sequence)
                {
                    _pendingSeekTarget = null;
                    _isSeekWorkerRunning = false;
                    return;
                }
            }
        }
    }

    private CancellationTokenSource ResetLoadCancellation()
    {
        CancelLoadWork();
        var cts = new CancellationTokenSource();
        _loadCancellation = cts;
        return cts;
    }

    private void CancelLoadWork()
    {
        var cts = Interlocked.Exchange(ref _loadCancellation, null);
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch
        {
            // Ignore cancellation races.
        }

        cts.Dispose();
    }

    private CancellationTokenSource EnsureTransitionCancellation()
    {
        var existing = Volatile.Read(ref _transitionCancellation);
        if (existing != null && !existing.IsCancellationRequested)
        {
            return existing;
        }

        CancelTransitionWork();
        var created = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _transitionCancellation, created);
        previous?.Dispose();
        return created;
    }

    private void CancelTransitionWork()
    {
        var cts = Interlocked.Exchange(ref _transitionCancellation, null);
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch
        {
            // Ignore cancellation races.
        }

        cts.Dispose();
    }

    private static TransitionProfile BuildFallbackTransitionProfile(double availableOverlapSec)
    {
        var overlapSec = Math.Clamp(Math.Min(availableOverlapSec, FallbackMixEntrySec), 2.4, FallbackMixEntrySec);
        var releaseSec = Math.Max(1.4, FallbackMixDurationSec - overlapSec);
        return TransitionProfile.Default with
        {
            MixEntrySec = FallbackMixEntrySec,
            MixDurationSec = overlapSec + releaseSec,
            OverlapSec = overlapSec,
            ReleaseSec = releaseSec,
            MixBreathSec = Math.Clamp(TransitionProfile.Default.MixBreathSec, 0.95, overlapSec * 0.68),
            IncomingSettleSec = overlapSec + releaseSec * 0.55,
            OutgoingDuckStrength = 0.5f,
            IncomingGainCap = 0.94f,
            OutgoingToneDepth = 0.42f,
            IncomingToneDepth = 0.18f,
            OutgoingReverbAmount = 0.08f,
            IncomingReverbAmount = 0.04f,
            StereoWidth = 0.07f,
            Confidence = 0.2f
        };
    }

    private static string BuildSongTransitionKey(TerminalSongItem song)
    {
        return $"{song.PlaybackIdentity}:{song.DurationSeconds:0.###}";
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

    // 获取播放互斥锁；若等待时间超过 500ms 则记录锁竞争告警，便于定位切歌阻塞。
    private async Task AcquirePlayLockAsync(string operation, string? songName)
    {
        if (_playLock.Wait(0))
        {
            return;
        }

        var startTick = Environment.TickCount64;
        await _playLock.WaitAsync();
        var waitedMs = Environment.TickCount64 - startTick;
        if (waitedMs >= 500)
        {
            CliLog.Warn("Playback", $"等待播放锁耗时过长 op={operation} waited={waitedMs}ms song=\"{songName}\"");
        }
    }

    private static void LogIfSlowLoad(string songName, long startTick)
    {
        var elapsedMs = Environment.TickCount64 - startTick;
        if (elapsedMs >= 3000)
        {
            CliLog.Warn("Playback", $"歌曲加载较慢 song=\"{songName}\" elapsed={elapsedMs}ms");
        }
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

    // 播放真正开始后开启一次听歌记录（每次播放都算一次）；无法识别的歌曲只结束上一首的会话。
    private void RecordTrackStarted(TerminalSongItem song)
    {
        if (_listeningRecorder == null)
        {
            return;
        }

        var track = TerminalListeningTrackMapper.ToTrack(song);
        if (track != null)
        {
            _listeningRecorder.TrackStarted(track);
        }
        else
        {
            _listeningRecorder.Stop();
        }
    }

    // 渲染循环里的进度采样：只做内存累加，暂停 / 缓冲 / 等待拖动完成时不计时。
    private void TickListening(TimeSpan position, bool isPlaying)
    {
        if (_listeningRecorder == null)
        {
            return;
        }

        bool seeking;
        lock (_seekGate)
        {
            seeking = _pendingSeekTarget.HasValue;
        }

        var counting = isPlaying && !seeking && !_player.IsStalled;
        _listeningRecorder.Tick(position.TotalSeconds, _player.GetPlaybackSpeed(), counting);
    }

    // 停止 / 退出前用一次非计时采样结算未满评估窗口的尾巴，再结束会话。
    private void StopListeningSession()
    {
        if (_listeningRecorder == null)
        {
            return;
        }

        _listeningRecorder.Tick(_player.GetPosition().TotalSeconds, _player.GetPlaybackSpeed(), counting: false);
        _listeningRecorder.Stop();
    }

    private static bool SameSong(TerminalSongItem a, TerminalSongItem b)
    {
        return a.IsSameTrack(b);
    }

    private static int ResolveSongIndex(IReadOnlyList<TerminalSongItem> songs, TerminalSongItem? song) =>
        TerminalPlaylistPaging.ResolveIndex(songs, song,
            static (left, right) => left.IsSameTrack(right),
            static (left, right) => ReferenceEquals(left.QueueIdentity, right.QueueIdentity));

    private static TerminalSongItem CloneSong(TerminalSongItem song)
    {
        return new TerminalSongItem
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) == 1)
        {
            return;
        }

        Interlocked.Increment(ref _playVersion);
        _player.PlaybackEnded -= HandlePlaybackEnded;
        StopListeningSession();
        CancelLoadWork();
        CancelTransitionWork();
        _remoteAudioClient.Dispose();
        _player.Dispose();
    }
}
