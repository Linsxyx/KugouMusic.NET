using KaMusic.Cli.Models;
using KaMusic.Core.Contracts;
using KaMusic.Core.Radio;

namespace KaMusic.Cli.Services;

/// <summary>
///     终端私人 FM 适配壳：会话队列、上报与动态补货委托至 <see cref="PersonalFmEngine" />。
/// </summary>
internal sealed class TerminalPersonalFmService : IDisposable
{
    private readonly PersonalFmEngine _engine;
    private readonly Func<string?, bool> _isLiked;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, TerminalSongItem> _songCache = new(StringComparer.Ordinal);

    public TerminalPersonalFmService(TerminalKugouClients clients, Func<string?, bool> isLiked)
    {
        _engine = clients.Runtime.PersonalFm;
        _isLiked = isLiked;
        _engine.StateChanged += OnEngineStateChanged;
    }

    public event Action? StateChanged;

    internal PersonalFmEngine CoreEngine => _engine;

    public bool IsActive => _engine.IsActive;
    public TerminalPersonalFmMode CurrentMode => FromCoreMode(_engine.CurrentMode);
    public TerminalPersonalFmSongPoolId CurrentSongPoolId => FromCoreSongPoolId(_engine.CurrentSongPoolId);
    public TerminalSongItem? CurrentSong => _engine.CurrentTrack is { } track ? ResolveSongItem(track) : null;
    public TerminalSongItem? UpcomingSong => _engine.UpcomingTrack is { } track ? ResolveSongItem(track) : null;
    public int HistoryCount => _engine.HistoryCount;
    public int UpcomingCount => _engine.UpcomingCount;

    public IReadOnlyList<TerminalSongItem> GetDisplaySongs(int limit = 5) =>
        _engine.GetDisplayTracks(limit).Select(ResolveSongItem).ToList();

    public IReadOnlyList<TerminalSongItem> GetQueueSongs() =>
        _engine.GetQueueTracks().Select(ResolveSongItem).ToList();

    public async Task<List<TerminalSongItem>> FetchPreviewAsync(
        TerminalPersonalFmMode mode,
        TerminalPersonalFmSongPoolId songPoolId,
        CancellationToken cancellationToken = default)
    {
        var tracks = await _engine.FetchPreviewAsync(
            ToCoreMode(mode),
            ToCoreSongPoolId(songPoolId),
            cancellationToken).ConfigureAwait(false);

        return tracks.Select(ResolveSongItem).ToList();
    }

    public async Task<TerminalPersonalFmPlaybackRequest?> StartAsync(
        IReadOnlyList<TerminalSongItem> songs,
        TerminalPersonalFmMode mode,
        TerminalPersonalFmSongPoolId songPoolId,
        TerminalSongItem? startSong = null)
    {
        if (songs.Count == 0)
            return null;

        var tracks = new List<Track>(songs.Count);
        foreach (var song in songs)
        {
            song.Source = "私人 FM";
            var track = TerminalSongTrackMapper.ToTrack(song);
            RememberSong(track, song);
            tracks.Add(track);
        }

        Track? startTrack = null;
        if (startSong != null)
        {
            startSong.Source = "私人 FM";
            startTrack = TerminalSongTrackMapper.ToTrack(startSong);
            RememberSong(startTrack, startSong);
        }

        var request = await _engine.StartAsync(
            tracks,
            ToCoreMode(mode),
            ToCoreSongPoolId(songPoolId),
            startTrack).ConfigureAwait(false);

        return request == null ? null : MapPlaybackRequest(request);
    }

    public async Task<TerminalPersonalFmAdvanceResult> DislikeCurrentAsync()
    {
        var result = await _engine.DislikeCurrentAsync().ConfigureAwait(false);
        return MapAdvanceResult(result);
    }

    public async Task<TerminalPersonalFmAdvanceResult> PlayNextAsync(
        int playtimeSeconds,
        bool isOverplay,
        bool trackFinished)
    {
        var result = await _engine.PlayNextAsync(playtimeSeconds, isOverplay, trackFinished).ConfigureAwait(false);
        return MapAdvanceResult(result);
    }

    public async Task<TerminalPersonalFmPlaybackRequest?> PlayPreviousAsync()
    {
        var request = await _engine.PlayPreviousAsync().ConfigureAwait(false);
        return request == null ? null : MapPlaybackRequest(request);
    }

    public bool Clear()
    {
        var cleared = _engine.Clear();
        if (cleared)
        {
            lock (_cacheLock)
                _songCache.Clear();
        }

        return cleared;
    }

    public bool AddToNext(TerminalSongItem? song)
    {
        if (song == null)
            return false;

        song.Source = "私人 FM";
        var track = TerminalSongTrackMapper.ToTrack(song);
        RememberSong(track, song);
        return _engine.AddToNext(track);
    }

    public bool AdvanceForAutoTransition(TerminalSongItem? nextSong) =>
        nextSong != null && _engine.AdvanceForAutoTransition(TerminalSongTrackMapper.ToTrack(nextSong));

    public void Dispose()
    {
        _engine.StateChanged -= OnEngineStateChanged;
    }

    private void OnEngineStateChanged() => StateChanged?.Invoke();

    private TerminalPersonalFmAdvanceResult MapAdvanceResult(PersonalFmTrackAdvanceResult result) =>
        new(
            result.Success,
            result.PlaybackRequest == null ? null : MapPlaybackRequest(result.PlaybackRequest),
            result.UnavailableMessage);

    private TerminalPersonalFmPlaybackRequest MapPlaybackRequest(PersonalFmTrackRequest request) =>
        new(
            ResolveSongItem(request.Track),
            request.ContextTracks.Select(ResolveSongItem).ToList());

    private TerminalSongItem ResolveSongItem(Track track)
    {
        var key = BuildTrackKey(track);
        lock (_cacheLock)
        {
            if (_songCache.TryGetValue(key, out var existing))
            {
                existing.IsFavorite = _isLiked(existing.Hash);
                return existing;
            }

            var created = TerminalSongTrackMapper.FromTrack(track, _isLiked, defaultSource: "私人 FM");
            _songCache[key] = created;
            return created;
        }
    }

    private void RememberSong(Track track, TerminalSongItem song)
    {
        var key = BuildTrackKey(track);
        lock (_cacheLock)
            _songCache[key] = song;
    }

    private static string BuildTrackKey(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.Hash))
            return $"hash:{track.Hash}";
        if (track.AudioId > 0)
            return $"audio:{track.AudioId}";
        return $"name:{track.Name}:{track.Singer}:{track.DurationSeconds:0.###}";
    }

    private static PersonalFmMode ToCoreMode(TerminalPersonalFmMode mode) => mode switch
    {
        TerminalPersonalFmMode.Small => PersonalFmMode.Small,
        TerminalPersonalFmMode.Peak => PersonalFmMode.Peak,
        _ => PersonalFmMode.Normal
    };

    private static TerminalPersonalFmMode FromCoreMode(PersonalFmMode mode) => mode switch
    {
        PersonalFmMode.Small => TerminalPersonalFmMode.Small,
        PersonalFmMode.Peak => TerminalPersonalFmMode.Peak,
        _ => TerminalPersonalFmMode.Normal
    };

    private static PersonalFmSongPoolId ToCoreSongPoolId(TerminalPersonalFmSongPoolId poolId) =>
        poolId == TerminalPersonalFmSongPoolId.Style ? PersonalFmSongPoolId.Style : PersonalFmSongPoolId.Taste;

    private static TerminalPersonalFmSongPoolId FromCoreSongPoolId(PersonalFmSongPoolId poolId) =>
        poolId == PersonalFmSongPoolId.Style ? TerminalPersonalFmSongPoolId.Style : TerminalPersonalFmSongPoolId.Taste;
}
