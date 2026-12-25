using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core.Contracts;
using KaMusic.Core.Radio;
using KaMusic.Core.Recommendations;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.Services;

public sealed record PersonalFmPlaybackRequest(SongItem Song, IReadOnlyList<SongItem> ContextList);

public sealed record PersonalFmAdvanceResult(
    bool Success,
    PersonalFmPlaybackRequest? PlaybackRequest = null,
    string? UnavailableMessage = null);

/// <summary>
///     Avalonia 私人 FM 适配层：全部状态流转、行为上报与网易云心动补货委托至 <see cref="PersonalFmEngine" />，
///     本类仅负责将纯领域 <see cref="Track" /> 映射为 UI 可绑定的 <see cref="SongItem" /> 实例。
/// </summary>
public sealed class PersonalFmService : IDisposable
{
    private readonly PersonalFmEngine _engine;
    private readonly bool _ownsEngine;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, SongItem> _songCache = new(StringComparer.Ordinal);
    private SongItem? _lastCurrentSong;

    public PersonalFmService(PersonalFmEngine engine)
        : this(engine, ownsEngine: false)
    {
    }

    internal PersonalFmService(
        RecommendClient discoveryClient,
        LocalDailyRecommendService localRecService,
        ILogger<PersonalFmService> logger)
        : this(
            new PersonalFmEngine(
                discoveryClient,
                localRecService,
                new LoggerForwarder<PersonalFmEngine>(logger)),
            ownsEngine: true)
    {
    }

    private PersonalFmService(PersonalFmEngine engine, bool ownsEngine)
    {
        _engine = engine;
        _ownsEngine = ownsEngine;
        _engine.StateChanged += OnEngineStateChanged;
    }

    public event Action? StateChanged;

    internal PersonalFmEngine Engine => _engine;

    public bool IsActive => _engine.IsActive;
    public PersonalFmMode CurrentMode => _engine.CurrentMode;
    public PersonalFmSongPoolId CurrentSongPoolId => _engine.CurrentSongPoolId;
    public SongItem? UpcomingSong => _engine.UpcomingTrack is { } track ? ResolveSongItem(track) : null;

    public IReadOnlyList<SongItem> GetDisplaySongs(int limit = 5) =>
        _engine.GetDisplayTracks(limit).AsValueEnumerable().Select(ResolveSongItem).ToList();

    public IReadOnlyList<SongItem> GetQueueSongs() =>
        _engine.GetQueueTracks().AsValueEnumerable().Select(ResolveSongItem).ToList();

    public async Task<List<SongItem>> FetchPreviewAsync(
        PersonalFmMode mode,
        PersonalFmSongPoolId songPoolId,
        CancellationToken cancellationToken = default)
    {
        var tracks = await _engine.FetchPreviewAsync(mode, songPoolId, cancellationToken);
        return tracks.AsValueEnumerable().Select(ResolveSongItem).ToList();
    }

    public void MarkNeteaseHeartbeatDisliked(SongItem? song)
    {
        if (song is null)
            return;

        _engine.MarkNeteaseHeartbeatDisliked(song.ToTrack());
    }

    public async Task<PersonalFmPlaybackRequest?> StartAsync(
        IReadOnlyList<SongItem> songs,
        PersonalFmMode mode,
        PersonalFmSongPoolId songPoolId,
        SongItem? startSong = null)
    {
        if (songs.Count == 0)
            return null;

        lock (_cacheLock)
        {
            _songCache.Clear();
            foreach (var song in songs)
            {
                song.PlaybackSource = SongPlaybackSource.PersonalFm;
                _songCache[PersonalFmEngine.BuildTrackIdentityKey(song.ToTrack())] = song;
            }
        }

        var tracks = songs.AsValueEnumerable().Select(static song => song.ToTrack()).ToArray();
        var request = await _engine.StartAsync(tracks, mode, songPoolId, startSong?.ToTrack());
        SyncCurrentSongIsPlaying();
        return request is null ? null : MapRequest(request);
    }

    public async Task<PersonalFmAdvanceResult> DislikeCurrentAsync()
    {
        var result = await _engine.DislikeCurrentAsync();
        SyncCurrentSongIsPlaying();
        return MapAdvanceResult(result);
    }

    public async Task<PersonalFmAdvanceResult> PlayNextAsync(int playtimeSeconds, bool isOverplay, bool trackFinished)
    {
        var result = await _engine.PlayNextAsync(playtimeSeconds, isOverplay, trackFinished);
        SyncCurrentSongIsPlaying();
        return MapAdvanceResult(result);
    }

    public async Task<PersonalFmPlaybackRequest?> PlayPreviousAsync()
    {
        var request = await _engine.PlayPreviousAsync();
        SyncCurrentSongIsPlaying();
        return request is null ? null : MapRequest(request);
    }

    public bool Clear()
    {
        var cleared = _engine.Clear();
        if (cleared)
        {
            lock (_cacheLock)
            {
                _lastCurrentSong = null;
                _songCache.Clear();
            }
        }

        return cleared;
    }

    public bool AddToNext(SongItem? song)
    {
        if (song is null)
            return false;

        song.PlaybackSource = SongPlaybackSource.PersonalFm;
        var track = song.ToTrack();
        lock (_cacheLock)
            _songCache[PersonalFmEngine.BuildTrackIdentityKey(track)] = song;

        return _engine.AddToNext(track);
    }

    public bool AdvanceForAutoTransition(SongItem? nextSong)
    {
        if (nextSong is null)
            return false;

        var advanced = _engine.AdvanceForAutoTransition(nextSong.ToTrack());
        if (advanced)
            SyncCurrentSongIsPlaying();

        return advanced;
    }

    public void Dispose()
    {
        _engine.StateChanged -= OnEngineStateChanged;
        if (_ownsEngine)
            _engine.Dispose();
    }

    private void OnEngineStateChanged()
    {
        SyncCurrentSongIsPlaying();
        StateChanged?.Invoke();
    }

    private void SyncCurrentSongIsPlaying()
    {
        var currentTrack = _engine.CurrentTrack;
        var currentSong = currentTrack is null ? null : ResolveSongItem(currentTrack);
        lock (_cacheLock)
        {
            if (_lastCurrentSong is not null && !ReferenceEquals(_lastCurrentSong, currentSong))
                _lastCurrentSong.IsPlaying = false;
            _lastCurrentSong = currentSong;
        }
    }

    private PersonalFmPlaybackRequest MapRequest(PersonalFmTrackRequest request) =>
        new(
            ResolveSongItem(request.Track),
            request.ContextTracks.AsValueEnumerable().Select(ResolveSongItem).ToList());

    private PersonalFmAdvanceResult MapAdvanceResult(PersonalFmTrackAdvanceResult result) =>
        new(
            result.Success,
            result.PlaybackRequest is null ? null : MapRequest(result.PlaybackRequest),
            result.UnavailableMessage);

    private SongItem ResolveSongItem(Track track)
    {
        var key = PersonalFmEngine.BuildTrackIdentityKey(track);
        lock (_cacheLock)
        {
            if (_songCache.TryGetValue(key, out var existing))
                return existing;

            var created = SongItem.FromTrack(track);
            if (string.IsNullOrWhiteSpace(track.CoverUrl))
                created.Cover = CoverAssets.Default;
            created.PlaybackSource = SongPlaybackSource.PersonalFm;
            _songCache[key] = created;
            return created;
        }
    }
}
