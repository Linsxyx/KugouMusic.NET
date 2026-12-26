using System.Globalization;
using KaMusic.Core.Contracts;
using KaMusic.Core.Recommendations;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZLinq;

namespace KaMusic.Core.Radio;

/// <summary>
///     私人 FM 状态机（酷狗 FM 与网易云心动模式低水位后台补货）。
/// </summary>
public sealed class PersonalFmEngine(
    RecommendClient discoveryClient,
    LocalDailyRecommendService localRecService,
    ILogger<PersonalFmEngine>? logger = null)
    : IDisposable
{
    private const int NeteaseHeartbeatBatchSize = 5;
    private const int NeteaseHeartbeatLowWaterMark = 3;
    private const int MaxTrackedNeteaseSourceIds = 2048;

    private readonly ILogger<PersonalFmEngine> _logger = logger ?? NullLogger<PersonalFmEngine>.Instance;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Lock _sourceIdLock = new();
    private readonly Dictionary<string, string> _neteaseSourceIds = new(StringComparer.Ordinal);
    private readonly SessionState _session = new();
    private int _sessionVersion;
    private int _neteaseReplenishInFlight;
    private bool _isDisposed;

    public event Action? StateChanged;

    public bool IsActive => _session is { IsActive: true, CurrentTrack: not null };
    public PersonalFmMode CurrentMode => _session.Mode;
    public PersonalFmSongPoolId CurrentSongPoolId => _session.SongPoolId;
    public Track? CurrentTrack => _session.CurrentTrack;
    public Track? UpcomingTrack => _session.UpcomingTracks.AsValueEnumerable().FirstOrDefault();
    public int HistoryCount => _session.HistoryTracks.Count;
    public int UpcomingCount => _session.UpcomingTracks.Count;

    public IReadOnlyList<Track> GetDisplayTracks(int limit = 5) => _session.GetDisplayTracks(limit);

    public IReadOnlyList<Track> GetQueueTracks() =>
        _session.GetDisplayTracks(Math.Max(1, _session.UpcomingTracks.Count + 1));

    public async Task<List<Track>> FetchPreviewAsync(
        PersonalFmMode mode,
        PersonalFmSongPoolId songPoolId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (mode == PersonalFmMode.NeteaseHeartbeat)
        {
            var freshOnly = songPoolId == PersonalFmSongPoolId.Style;
            var batch = await localRecService.FetchNeteaseHeartbeatBatchAsync(
                freshOnly: freshOnly,
                count: NeteaseHeartbeatBatchSize,
                forceNewSeed: false,
                ct: cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            return MapAndDeduplicateNeteaseBatch(batch, NeteaseHeartbeatBatchSize);
        }

        var response = await discoveryClient.GetPersonalRecommendFMAsync(
            mode: PersonalFmPresentation.GetModeApiValue(mode),
            songPoolId: (int)songPoolId);

        cancellationToken.ThrowIfCancellationRequested();

        if (response?.Songs == null || response.Songs.Count == 0)
            return [];

        return response.Songs
            .AsValueEnumerable().Select(MapPersonalFmSong)
            .GroupBy(BuildTrackIdentityKey)
            .Select(group => group.AsValueEnumerable().First())
            .Take(5)
            .ToList();
    }

    public void MarkNeteaseHeartbeatDisliked(Track? track)
    {
        if (track == null)
            return;

        MarkNeteaseTrackDislikedCore(track);
    }

    public async Task<PersonalFmTrackRequest?> StartAsync(
        IReadOnlyList<Track> tracks,
        PersonalFmMode mode,
        PersonalFmSongPoolId songPoolId,
        Track? startTrack = null)
    {
        if (tracks.Count == 0)
            return null;

        await _lock.WaitAsync();
        try
        {
            var preparedTracks = tracks
                .AsValueEnumerable().Select(PreparePersonalFmTrack)
                .ToList();

            var targetTrack = startTrack == null
                ? preparedTracks[0]
                : preparedTracks.AsValueEnumerable().FirstOrDefault(track =>
                      BuildTrackIdentityKey(track) == BuildTrackIdentityKey(startTrack)) ??
                  preparedTracks[0];

            Interlocked.Increment(ref _sessionVersion);
            _session.Reset(mode, songPoolId, preparedTracks, targetTrack);
            if (mode == PersonalFmMode.NeteaseHeartbeat)
                TriggerNeteaseReplenishIfLowLocked(forceNewSeed: false);
            RaiseStateChanged();
            return BuildPlaybackRequest(targetTrack);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<PersonalFmTrackAdvanceResult> DislikeCurrentAsync()
    {
        if (!IsActive || _session.CurrentTrack == null)
            return new PersonalFmTrackAdvanceResult(false);

        await _lock.WaitAsync();
        try
        {
            var current = _session.CurrentTrack;
            if (current == null)
                return new PersonalFmTrackAdvanceResult(false);

            if (_session.Mode == PersonalFmMode.NeteaseHeartbeat)
            {
                MarkNeteaseTrackDislikedCore(current);
                string? fetchError = null;
                if (_session.UpcomingTracks.Count == 0)
                    fetchError = await ReplenishNeteaseSynchronouslyLockedAsync(forceNewSeed: false);

                var result = AdvanceCore(trackFinished: false, unavailableOverride: fetchError);
                if (result.Success)
                    TriggerNeteaseReplenishIfLowLocked(forceNewSeed: false);
                return result;
            }

            await ReportActionAsync(new ActionContext
            {
                Track = current,
                Action = "garbage",
                RemainSongCount = _session.UpcomingTracks.Count
            });
            return AdvanceCore(trackFinished: false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<PersonalFmTrackAdvanceResult> PlayNextAsync(int playtimeSeconds, bool isOverplay, bool trackFinished)
    {
        if (!IsActive || _session.CurrentTrack == null)
            return new PersonalFmTrackAdvanceResult(false);

        await _lock.WaitAsync();
        try
        {
            var current = _session.CurrentTrack;
            if (current == null)
                return new PersonalFmTrackAdvanceResult(false);

            if (_session.Mode == PersonalFmMode.NeteaseHeartbeat)
            {
                string? fetchError = null;
                if (_session.UpcomingTracks.Count == 0)
                    fetchError = await ReplenishNeteaseSynchronouslyLockedAsync(forceNewSeed: false);

                var result = AdvanceCore(trackFinished, unavailableOverride: fetchError);
                if (result.Success)
                    TriggerNeteaseReplenishIfLowLocked(forceNewSeed: false);
                return result;
            }

            await ReportActionAsync(new ActionContext
            {
                Track = current,
                Action = "play",
                RemainSongCount = _session.UpcomingTracks.Count,
                PlaytimeSeconds = playtimeSeconds,
                IsOverplay = isOverplay
            });
            return AdvanceCore(trackFinished);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<PersonalFmTrackRequest?> PlayPreviousAsync()
    {
        if (!IsActive || _session.HistoryTracks.Count == 0 || _session.CurrentTrack == null)
            return null;

        await _lock.WaitAsync();
        try
        {
            var oldCurrent = _session.CurrentTrack;
            var previous = _session.HistoryTracks[^1];
            _session.HistoryTracks.RemoveAt(_session.HistoryTracks.Count - 1);
            _session.UpcomingTracks.Insert(0, oldCurrent);
            _session.CurrentTrack = previous;
            RaiseStateChanged();

            return BuildPlaybackRequest(previous);
        }
        finally
        {
            _lock.Release();
        }
    }

    public bool Clear()
    {
        if (!_session.IsActive && _session.CurrentTrack == null &&
            _session.UpcomingTracks.Count == 0 && _session.HistoryTracks.Count == 0)
            return false;

        Interlocked.Increment(ref _sessionVersion);
        _session.Clear();
        RaiseStateChanged();
        return true;
    }

    public bool AddToNext(Track? track)
    {
        if (!IsActive || _session.CurrentTrack == null || track == null)
            return false;

        var incomingTrack = PreparePersonalFmTrack(track);
        var incomingKey = BuildTrackIdentityKey(incomingTrack);
        if (BuildTrackIdentityKey(_session.CurrentTrack) == incomingKey)
            return false;

        _session.UpcomingTracks.RemoveAll(item => BuildTrackIdentityKey(item) == incomingKey);
        _session.HistoryTracks.RemoveAll(item => BuildTrackIdentityKey(item) == incomingKey);
        _session.UpcomingTracks.Insert(0, incomingTrack);
        RaiseStateChanged();
        return true;
    }

    public bool AdvanceForAutoTransition(Track? nextTrack)
    {
        if (!IsActive || _session.CurrentTrack == null || nextTrack == null)
            return false;

        var nextKey = BuildTrackIdentityKey(nextTrack);
        var upcomingIndex = _session.UpcomingTracks.FindIndex(track => BuildTrackIdentityKey(track) == nextKey);
        if (upcomingIndex < 0)
            return false;

        var oldCurrent = _session.CurrentTrack;
        _session.HistoryTracks.Add(oldCurrent);
        _session.CurrentTrack = _session.UpcomingTracks[upcomingIndex];
        _session.UpcomingTracks.RemoveAt(upcomingIndex);

        var shouldReplenish = _session.Mode == PersonalFmMode.NeteaseHeartbeat
                              && _session.UpcomingTracks.Count <= NeteaseHeartbeatLowWaterMark;
        var expectedVersion = Volatile.Read(ref _sessionVersion);
        var expectedPool = _session.SongPoolId;

        RaiseStateChanged();

        if (shouldReplenish)
            TriggerNeteaseReplenishBackground(expectedVersion, expectedPool, forceNewSeed: false);

        return true;
    }

    public static string BuildTrackIdentityKey(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.Hash))
            return $"hash:{track.Hash}";

        if (track.AudioId > 0)
            return $"audio:{track.AudioId}";

        return $"name:{track.Name}:{track.Singer}:{track.DurationSeconds:0.###}";
    }

    public void Dispose()
    {
        Volatile.Write(ref _isDisposed, true);
        Interlocked.Increment(ref _sessionVersion);
        _lock.Dispose();
    }

    private PersonalFmTrackAdvanceResult AdvanceCore(bool trackFinished, string? unavailableOverride = null)
    {
        if (_session.CurrentTrack == null)
            return new PersonalFmTrackAdvanceResult(false);

        if (_session.UpcomingTracks.Count == 0)
        {
            var message = !string.IsNullOrWhiteSpace(unavailableOverride)
                ? unavailableOverride
                : trackFinished
                    ? "私人 FM 暂时没有新的推荐歌曲"
                    : "没有可切换的私人 FM 歌曲";
            return new PersonalFmTrackAdvanceResult(false, UnavailableMessage: message);
        }

        var oldCurrent = _session.CurrentTrack;
        _session.HistoryTracks.Add(oldCurrent);

        var nextTrack = _session.UpcomingTracks[0];
        _session.UpcomingTracks.RemoveAt(0);
        _session.CurrentTrack = nextTrack;

        RaiseStateChanged();
        return new PersonalFmTrackAdvanceResult(true, BuildPlaybackRequest(nextTrack));
    }

    private async Task ReportActionAsync(ActionContext context)
    {
        if (context.Track == null)
            return;

        try
        {
            var response = await discoveryClient.GetPersonalRecommendFMAsync(
                hash: context.Track.Hash,
                songid: context.Track.AudioId > 0 ? context.Track.AudioId.ToString() : null,
                playtime: context.PlaytimeSeconds,
                action: context.Action,
                mode: PersonalFmPresentation.GetModeApiValue(_session.Mode),
                songPoolId: (int)_session.SongPoolId,
                isOverplay: context.IsOverplay ?? false,
                remainSongCount: Math.Max(0, context.RemainSongCount));

            if (response?.Songs == null || response.Songs.Count == 0)
                return;

            foreach (var track in response.Songs.AsValueEnumerable().Select(MapPersonalFmSong))
            {
                var songKey = BuildTrackIdentityKey(track);
                if (_session.CurrentTrack != null && BuildTrackIdentityKey(_session.CurrentTrack) == songKey)
                    continue;

                if (_session.HistoryTracks.AsValueEnumerable().Any(item => BuildTrackIdentityKey(item) == songKey))
                    continue;

                if (_session.UpcomingTracks.AsValueEnumerable().Any(item => BuildTrackIdentityKey(item) == songKey))
                    continue;

                _session.UpcomingTracks.Add(track);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "私人 FM 行为上报失败");
        }
    }

    private async Task<string?> ReplenishNeteaseSynchronouslyLockedAsync(bool forceNewSeed)
    {
        var expectedVersion = Volatile.Read(ref _sessionVersion);
        var freshOnly = _session.SongPoolId == PersonalFmSongPoolId.Style;
        try
        {
            var batch = await localRecService.FetchNeteaseHeartbeatBatchAsync(
                freshOnly: freshOnly,
                count: NeteaseHeartbeatBatchSize,
                forceNewSeed: forceNewSeed);

            if (Volatile.Read(ref _sessionVersion) != expectedVersion ||
                _session.Mode != PersonalFmMode.NeteaseHeartbeat)
                return null;

            AppendNeteaseTracksLocked(batch);
            return _session.UpcomingTracks.Count == 0 ? "网易云心动模式暂时没有更多可匹配歌曲" : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "网易云心动模式同步补货失败");
            return $"网易云心动模式获取失败：{ex.Message}";
        }
    }

    private void TriggerNeteaseReplenishIfLowLocked(bool forceNewSeed)
    {
        if (_session.Mode != PersonalFmMode.NeteaseHeartbeat ||
            _session.UpcomingTracks.Count > NeteaseHeartbeatLowWaterMark)
            return;

        TriggerNeteaseReplenishBackground(
            Volatile.Read(ref _sessionVersion),
            _session.SongPoolId,
            forceNewSeed);
    }

    private void TriggerNeteaseReplenishBackground(
        int expectedVersion,
        PersonalFmSongPoolId expectedPool,
        bool forceNewSeed)
    {
        if (Volatile.Read(ref _isDisposed))
            return;

        if (Interlocked.CompareExchange(ref _neteaseReplenishInFlight, 1, 0) != 0)
            return;

        var freshOnly = expectedPool == PersonalFmSongPoolId.Style;
        _ = Task.Run(async () =>
        {
            try
            {
                var batch = await localRecService.FetchNeteaseHeartbeatBatchAsync(
                    freshOnly: freshOnly,
                    count: NeteaseHeartbeatBatchSize,
                    forceNewSeed: forceNewSeed);

                if (Volatile.Read(ref _isDisposed) ||
                    Volatile.Read(ref _sessionVersion) != expectedVersion ||
                    batch.Count == 0)
                    return;

                var lockTaken = false;
                try
                {
                    await _lock.WaitAsync();
                    lockTaken = true;
                    if (Volatile.Read(ref _isDisposed) ||
                        Volatile.Read(ref _sessionVersion) != expectedVersion ||
                        !_session.IsActive ||
                        _session.Mode != PersonalFmMode.NeteaseHeartbeat ||
                        _session.SongPoolId != expectedPool)
                        return;

                    if (AppendNeteaseTracksLocked(batch) > 0)
                        RaiseStateChanged();
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    if (lockTaken)
                    {
                        try
                        {
                            _lock.Release();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "网易云心动模式后台补货失败");
            }
            finally
            {
                Volatile.Write(ref _neteaseReplenishInFlight, 0);
            }
        });
    }

    private int AppendNeteaseTracksLocked(IReadOnlyList<DailyRecommendSong> batch)
    {
        var added = 0;
        var mapped = MapAndDeduplicateNeteaseBatch(batch, batch.Count);
        foreach (var track in mapped)
        {
            var key = BuildTrackIdentityKey(track);
            if (_session.CurrentTrack != null && BuildTrackIdentityKey(_session.CurrentTrack) == key)
                continue;

            var existsInHistory = false;
            foreach (var item in _session.HistoryTracks)
            {
                if (BuildTrackIdentityKey(item) == key)
                {
                    existsInHistory = true;
                    break;
                }
            }

            if (existsInHistory)
                continue;

            var existsInUpcoming = false;
            foreach (var item in _session.UpcomingTracks)
            {
                if (BuildTrackIdentityKey(item) == key)
                {
                    existsInUpcoming = true;
                    break;
                }
            }

            if (existsInUpcoming)
                continue;

            _session.UpcomingTracks.Add(track);
            added++;
        }

        return added;
    }

    private List<Track> MapAndDeduplicateNeteaseBatch(IReadOnlyList<DailyRecommendSong> batch, int limit)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Track>(Math.Min(batch.Count, limit));
        foreach (var item in batch)
        {
            var track = MapDailyRecommendSong(item);
            var key = BuildTrackIdentityKey(track);
            if (!seen.Add(key))
                continue;

            if (!string.IsNullOrWhiteSpace(item.SourceId))
            {
                lock (_sourceIdLock)
                {
                    if (_neteaseSourceIds.Count >= MaxTrackedNeteaseSourceIds)
                        _neteaseSourceIds.Clear();
                    _neteaseSourceIds[key] = item.SourceId;
                }
            }

            result.Add(track);
            if (result.Count >= limit)
                break;
        }

        return result;
    }

    private void MarkNeteaseTrackDislikedCore(Track track)
    {
        string? sourceId = null;
        var key = BuildTrackIdentityKey(track);
        lock (_sourceIdLock)
        {
            _neteaseSourceIds.TryGetValue(key, out sourceId);
        }

        localRecService.MarkNeteaseHeartbeatDisliked(sourceId, track.Hash);
    }

    private static Track MapDailyRecommendSong(DailyRecommendSong song)
    {
        return new Track
        {
            Name = song.Name,
            Singer = song.SingerName,
            Hash = song.Hash,
            AlbumId = song.AlbumId,
            AlbumAudioId = song.MixSongId,
            AlbumName = song.AlbumName,
            AudioId = song.AudioId,
            Singers = song.Singers ?? [],
            CoverUrl = string.IsNullOrWhiteSpace(song.SizableCover) ? null : song.SizableCover,
            DurationSeconds = song.Duration,
            PlaybackSource = TrackPlaybackSource.PersonalFm
        };
    }

    private PersonalFmTrackRequest BuildPlaybackRequest(Track track) =>
        new(track, BuildContextList());

    private List<Track> BuildContextList()
    {
        var tracks = new List<Track>();
        if (_session.CurrentTrack != null)
            tracks.Add(_session.CurrentTrack);

        tracks.AddRange(_session.UpcomingTracks);
        return tracks;
    }

    private static Track PreparePersonalFmTrack(Track track) =>
        track.PlaybackSource == TrackPlaybackSource.PersonalFm
            ? track
            : track with { PlaybackSource = TrackPlaybackSource.PersonalFm };

    private static Track MapPersonalFmSong(PersonalFmSong song)
    {
        _ = long.TryParse(song.MixSongId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mixSongId);
        var cover = song.TransParam?.UnionCover;
        return new Track
        {
            Name = song.Name,
            Singer = song.SingerName,
            Hash = song.Hash,
            AlbumId = song.AlbumId,
            AlbumAudioId = mixSongId,
            AudioId = song.AudioId,
            Singers = song.Singers ?? [],
            CoverUrl = string.IsNullOrWhiteSpace(cover) ? null : cover.Replace("{size}", "400"),
            DurationSeconds = song.DurationSeconds,
            PlaybackSource = TrackPlaybackSource.PersonalFm
        };
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    private sealed class ActionContext
    {
        public Track? Track { get; init; }
        public string Action { get; init; } = "play";
        public int RemainSongCount { get; init; }
        public int? PlaytimeSeconds { get; init; }
        public bool? IsOverplay { get; init; }
    }

    private sealed class SessionState
    {
        public PersonalFmMode Mode { get; set; } = PersonalFmMode.Normal;
        public PersonalFmSongPoolId SongPoolId { get; set; } = PersonalFmSongPoolId.Taste;
        public bool IsActive { get; set; }
        public Track? CurrentTrack { get; set; }
        public List<Track> UpcomingTracks { get; } = [];
        public List<Track> HistoryTracks { get; } = [];

        public void Reset(PersonalFmMode mode, PersonalFmSongPoolId songPoolId, IEnumerable<Track> tracks, Track? currentTrack)
        {
            Mode = mode;
            SongPoolId = songPoolId;
            IsActive = currentTrack != null;
            CurrentTrack = currentTrack;
            UpcomingTracks.Clear();
            HistoryTracks.Clear();

            var skippedCurrent = false;
            foreach (var track in tracks)
            {
                if (!skippedCurrent && currentTrack != null && ReferenceEquals(track, currentTrack))
                {
                    skippedCurrent = true;
                    continue;
                }

                UpcomingTracks.Add(track);
            }
        }

        public void Clear()
        {
            IsActive = false;
            CurrentTrack = null;
            UpcomingTracks.Clear();
            HistoryTracks.Clear();
        }

        public IReadOnlyList<Track> GetDisplayTracks(int limit = 5)
        {
            var result = new List<Track>(Math.Max(limit, 1));
            if (CurrentTrack != null)
                result.Add(CurrentTrack);

            foreach (var track in UpcomingTracks)
            {
                if (result.Count >= limit)
                    break;

                result.Add(track);
            }

            return result;
        }
    }
}
