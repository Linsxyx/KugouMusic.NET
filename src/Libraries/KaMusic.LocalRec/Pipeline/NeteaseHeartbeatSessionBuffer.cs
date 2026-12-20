using KaMusic.LocalRec.Matching;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Sources;
using KuGou.Net.Abstractions.Models;

namespace KaMusic.LocalRec.Pipeline;

/// <summary>
///     In-memory buffered NetEase Heartbeat Mode stream:
///     fetches a full intelligence list (typically 30-60 tracks) per seed, filters by Mixed / FreshOnly,
///     rotates red-heart seeds cleanly when drained, falls back to personal radio (v1/radio/get) when the user
///     has no liked songs, and matches only the requested small batch (e.g. 5 tracks) against KuGou on demand.
/// </summary>
public sealed class NeteaseHeartbeatSessionBuffer(
    INeteaseHeartbeatClient client,
    KugouLocalTrackMatcher matcher,
    Func<int, int>? randomIndexProvider = null)
{
    private const int MatchConcurrency = 6;
    private const int MaxRefillAttemptsPerBatch = 3;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<int, int> _nextRandomIndex = randomIndexProvider ?? (max => Random.Shared.Next(max));
    private readonly HashSet<string> _usedSeeds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedSourceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dislikedSourceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dislikedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<NeteaseHeartbeatTrack> _rawBuffer = new();
    private readonly Queue<DailyRecommendSong> _matchedOverflow = new();

    private NeteaseHeartbeatProfile? _profile;
    private long _credentialVersion;
    private bool _lastFreshOnly;

    public void Reset()
    {
        _gate.Wait();
        try
        {
            ClearAllStateLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void MarkDisliked(string? sourceId, string? kugouHash)
    {
        _gate.Wait();
        try
        {
            if (!string.IsNullOrWhiteSpace(sourceId))
                _dislikedSourceIds.Add(sourceId.Trim());
            if (!string.IsNullOrWhiteSpace(kugouHash))
                _dislikedHashes.Add(kugouHash.Trim().ToUpperInvariant());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<DailyRecommendSong>> NextMatchedBatchAsync(
        PlatformCredential credential,
        bool freshOnly,
        int desiredCount = 5,
        bool forceNewSeed = false,
        CancellationToken ct = default)
    {
        desiredCount = Math.Clamp(desiredCount, 1, 20);
        await _gate.WaitAsync(ct);
        try
        {
            var credVersion = credential.UpdatedAtUnix;
            if (_profile != null && _credentialVersion != credVersion)
                ClearAllStateLocked();

            if (_lastFreshOnly != freshOnly)
            {
                _rawBuffer.Clear();
                _matchedOverflow.Clear();
                _lastFreshOnly = freshOnly;
            }
            else if (forceNewSeed)
            {
                _rawBuffer.Clear();
                _matchedOverflow.Clear();
            }

            if (_profile == null)
            {
                _profile = await client.FetchHeartbeatProfileAsync(credential, ct);
                _credentialVersion = credVersion;
            }

            var matchedOutput = new List<DailyRecommendSong>(desiredCount);
            while (matchedOutput.Count < desiredCount && _matchedOverflow.Count > 0)
            {
                var buffered = _matchedOverflow.Dequeue();
                if (TryAcceptMatchedLocked(buffered))
                    matchedOutput.Add(buffered);
            }

            var attempts = 0;

            while (matchedOutput.Count < desiredCount && attempts < MaxRefillAttemptsPerBatch)
            {
                ct.ThrowIfCancellationRequested();

                if (_rawBuffer.Count == 0)
                {
                    attempts++;
                    await RefillRawBufferLockedAsync(credential, _profile, freshOnly, ct);
                    if (_rawBuffer.Count == 0)
                        break;
                }

                var stillNeed = desiredCount - matchedOutput.Count;
                var candidateCount = Math.Min(_rawBuffer.Count, stillNeed + 2);
                var candidates = new List<SourceTrack>(candidateCount);
                for (var i = 0; i < candidateCount; i++)
                {
                    var item = _rawBuffer.Dequeue();
                    if (IsBlockedSourceLocked(item.Track.ExternalId))
                        continue;
                    if (freshOnly && (!item.IsRecommended || _profile.LikedSongIdSet.Contains(item.Track.ExternalId)))
                        continue;
                    candidates.Add(item.Track);
                }

                if (candidates.Count == 0)
                    continue;

                var batchMatches = await MatchCandidatesAsync(candidates, ct);
                foreach (var song in batchMatches)
                {
                    if (song == null || string.IsNullOrWhiteSpace(song.Hash))
                        continue;

                    if (matchedOutput.Count < desiredCount)
                    {
                        if (TryAcceptMatchedLocked(song))
                            matchedOutput.Add(song);
                    }
                    else
                    {
                        var hashUpper = song.Hash.ToUpperInvariant();
                        if (!_dislikedHashes.Contains(hashUpper) &&
                            (string.IsNullOrWhiteSpace(song.SourceId) || !_dislikedSourceIds.Contains(song.SourceId)))
                        {
                            _matchedOverflow.Enqueue(song);
                        }
                    }
                }
            }

            return matchedOutput;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefillRawBufferLockedAsync(
        PlatformCredential credential,
        NeteaseHeartbeatProfile profile,
        bool freshOnly,
        CancellationToken ct)
    {
        var fetched = new List<NeteaseHeartbeatTrack>();

        if (profile.LikePlaylistId > 0 && profile.LikedSongIds.Count > 0)
        {
            var seedId = PickNextSeedLocked(profile.LikedSongIds);
            var list = await client.FetchIntelligenceListAsync(credential, profile.LikePlaylistId, seedId, ct);
            fetched.AddRange(list);
        }

        var filtered = FilterFetchedLocked(fetched, profile, freshOnly);

        // Fallback to NetEase Personal Radio (v1/radio/get) if user has no liked songs,
        // or if Heartbeat returned zero usable tracks (e.g. freshOnly filtered all liked tracks out).
        if (filtered.Count == 0)
        {
            for (var r = 0; r < 2 && filtered.Count < 6; r++)
            {
                var radioTracks = await client.FetchPersonalRadioFallbackAsync(credential, ct);
                if (radioTracks.Count == 0)
                    break;
                filtered.AddRange(FilterFetchedLocked(radioTracks, profile, freshOnly));
            }
        }

        // If every track in a tiny playlist was already emitted in this session, allow a fresh cycle
        // while keeping explicitly disliked songs blocked.
        if (filtered.Count == 0 && fetched.Count > 0 && _emittedSourceIds.Count > 0)
        {
            _emittedSourceIds.Clear();
            _emittedHashes.Clear();
            filtered = FilterFetchedLocked(fetched, profile, freshOnly);
        }

        foreach (var tr in filtered)
            _rawBuffer.Enqueue(tr);
    }

    private List<NeteaseHeartbeatTrack> FilterFetchedLocked(
        IReadOnlyList<NeteaseHeartbeatTrack> raw,
        NeteaseHeartbeatProfile profile,
        bool freshOnly)
    {
        var seenInBatch = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<NeteaseHeartbeatTrack>(raw.Count);

        foreach (var item in raw)
        {
            var sid = item.Track.ExternalId;
            if (!string.IsNullOrEmpty(sid) && !seenInBatch.Add(sid))
                continue;
            if (IsBlockedSourceLocked(sid))
                continue;
            if (freshOnly && (!item.IsRecommended || (!string.IsNullOrEmpty(sid) && profile.LikedSongIdSet.Contains(sid))))
                continue;

            result.Add(item);
        }

        return result;
    }

    private string PickNextSeedLocked(List<string> likedIds)
    {
        var unused = new List<string>(likedIds.Count);
        foreach (var id in likedIds)
        {
            if (!_usedSeeds.Contains(id) && !_dislikedSourceIds.Contains(id))
                unused.Add(id);
        }

        if (unused.Count == 0)
        {
            _usedSeeds.Clear();
            foreach (var id in likedIds)
            {
                if (!_dislikedSourceIds.Contains(id))
                    unused.Add(id);
            }
        }

        var pool = unused.Count > 0 ? unused : likedIds;
        var idx = Math.Clamp(_nextRandomIndex(pool.Count), 0, pool.Count - 1);
        var picked = pool[idx];
        _usedSeeds.Add(picked);
        return picked;
    }

    private bool IsBlockedSourceLocked(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
            return false;
        return _dislikedSourceIds.Contains(sourceId) || _emittedSourceIds.Contains(sourceId);
    }

    private async Task<DailyRecommendSong?[]> MatchCandidatesAsync(
        List<SourceTrack> candidates,
        CancellationToken ct)
    {
        var results = new DailyRecommendSong?[candidates.Count];
        using var sem = new SemaphoreSlim(MatchConcurrency, MatchConcurrency);
        var tasks = new Task[candidates.Count];

        for (var i = 0; i < candidates.Count; i++)
        {
            var idx = i;
            var track = candidates[idx];
            tasks[idx] = Task.Run(async () =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    results[idx] = await matcher.MatchOneAsync(track, useCache: true, ct);
                }
                finally
                {
                    sem.Release();
                }
            }, ct);
        }

        await Task.WhenAll(tasks);
        return results;
    }

    private bool TryAcceptMatchedLocked(DailyRecommendSong song)
    {
        if (string.IsNullOrWhiteSpace(song.Hash))
            return false;

        var hashUpper = song.Hash.ToUpperInvariant();
        if (_dislikedHashes.Contains(hashUpper) || _emittedHashes.Contains(hashUpper))
            return false;

        if (!string.IsNullOrWhiteSpace(song.SourceId) &&
            (_dislikedSourceIds.Contains(song.SourceId) || _emittedSourceIds.Contains(song.SourceId)))
            return false;

        _emittedHashes.Add(hashUpper);
        if (!string.IsNullOrWhiteSpace(song.SourceId))
            _emittedSourceIds.Add(song.SourceId);
        return true;
    }

    private void ClearAllStateLocked()
    {
        _profile = null;
        _credentialVersion = 0;
        _rawBuffer.Clear();
        _matchedOverflow.Clear();
        _usedSeeds.Clear();
        _emittedSourceIds.Clear();
        _emittedHashes.Clear();
        _dislikedSourceIds.Clear();
        _dislikedHashes.Clear();
    }
}
