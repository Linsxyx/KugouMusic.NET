using System.Runtime.CompilerServices;
using KaMusic.Cli.Models;
using KaMusic.Core.Contracts;
using KaMusic.Core.History;
using KaMusic.Core.Playback;
using KuGou.Net.Abstractions;
using KuGou.Net.Clients;
using KugouPlayer.ListeningHistory;
using SimpleAudio;

namespace KaMusic.Cli.Services;

/// <summary>
///     终端播放适配壳：队列、加载、音源恢复、串行 Seek 与无缝过渡全部委托至 <see cref="PlaybackEngine" />，
///     本类仅负责终端配置持久化、状态文案、歌词联动与 TUI 快照投影。
/// </summary>
internal sealed class TerminalPlaybackService : IDisposable
{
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
    private readonly IPlaybackCoordinator _coordinator;
    private readonly bool _ownsCoordinator;
    private readonly PlaybackEngine _engine;

    // 维护 TerminalSongItem.QueueIdentity 与 PlaybackQueueEntry.Id 的稳定双向映射，确保重复曲目和对象引用语义不变。
    private readonly ConditionalWeakTable<object, StrongBox<Guid>> _identityToEntryId = new();
    private readonly Dictionary<Guid, TerminalSongItem> _entriesById = [];
    private readonly Lock _projectionLock = new();
    private List<TerminalSongItem> _queueProjection = [];
    private TerminalSongItem? _currentSongProjection;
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
        PlaybackHistoryService? historyService = null)
    {
        _lyricsService = lyricsService;
        _settingsStore = settingsStore;
        _settings = settings;
        _personalFm = personalFm;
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
            queueCacheStore: null,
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
        if (_settings.RepeatOne)
            _engine.SetRepeatOneMode(true);
        else if (_settings.Shuffle)
            _engine.SetShuffleMode(true);

        _engine.QueueChanged += SyncProjectionFromEngine;
        _engine.EntryChanged += OnEngineEntryChanged;
        _engine.TrackStarted += OnEngineTrackStarted;
        _engine.TrackCompleted += OnEngineTrackCompleted;
        _engine.LoginRequired += OnEngineLoginRequired;
        _engine.SourceFailure += OnEngineSourceFailure;
        _engine.PlaybackError += OnEnginePlaybackError;
        _engine.PreparedNextChanged += OnEnginePreparedNextChanged;
        _engine.AutoCrossfadeCompleted += OnEngineAutoCrossfadeCompleted;

        ApplySettings();
    }

    public event Action<TerminalSongItem>? LoginRequired;

    public string StatusMessage { get; private set; } = "就绪";

    public bool IsRepeatOne => _settings.RepeatOne;
    public string MusicQuality => _settings.MusicQuality;
    public AudioChannelMode AudioChannelMode => _settings.AudioChannelMode;
    public float[] EqGains => _settings.CustomEqGains;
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

        await _engine.PlayPreviousAsync();
    }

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
                return;
            }
        }
        else if (_engine.Player.TryRecoverPlayback())
        {
            _engine.Resume(PlaybackTriggerSource.User);
            StatusMessage = "播放中";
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

    public void ChangeVolume(float delta)
    {
        _settings.Volume = Math.Clamp(_settings.Volume + delta, 0f, 1f);
        _engine.SetVolume(_settings.Volume);
        _settingsStore.Save(_settings);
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
        _engine.SetEq(_settings.CustomEqGains);
        _settingsStore.Save(_settings);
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
            Volume = _settings.Volume,
            Position = position,
            Duration = duration,
            LyricMode = _settings.LyricMode,
            LyricWindow = _lyricsService.GetWindow(position, _settings.LyricMode),
            LyricLines = _lyricsService.GetRichWindow(position, _settings.LyricMode, 5),
            SpectrumBands = analysis.SpectrumBands ?? [],
            Rms = analysis.Rms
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
            _currentSongProjection = currentEntry != null ? _entriesById.GetValueOrDefault(currentEntry.Id) : null;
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
        _ = _lyricsService.LoadSongLyricsAsync(song);
    }

    private void OnEngineTrackCompleted() => _listeningRecorder?.TrackCompleted();

    private void OnEngineLoginRequired(PlaybackQueueEntry entry)
    {
        var song = ResolveProjection(entry);
        StatusMessage = $"请先登录：登录后才能播放在线音乐《{song.Name}》（按 F5 扫码登录 / F6 短信登录）";
        LoginRequired?.Invoke(song);
    }

    private void OnEngineSourceFailure(Track track, PlaybackSourceFailureReason reason)
    {
        CliLog.Warn("Playback", $"获取播放地址失败 song=\"{track.Name}\" reason={reason} quality={_settings.MusicQuality}");
        StatusMessage = $"无法播放：{track.Name}";
    }

    private void OnEnginePlaybackError(Track track, string stage, string detail)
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
                .WithEq(_settings.CustomEqGains)
                .WithSurround(_settings.EnableSurround)
                .WithChannelMode(_settings.AudioChannelMode));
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
            Track track,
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
