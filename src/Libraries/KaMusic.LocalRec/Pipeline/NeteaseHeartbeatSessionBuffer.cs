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
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
public sealed class NeteaseHeartbeatSessionBuffer(
    INeteaseHeartbeatClient client,
    KugouLocalTrackMatcher matcher,
    Func<int, int>? randomIndexProvider = null)
{
    private const int MatchConcurrency = 6;
    private const int MaxRefillAttemptsPerBatch = 3;

    // _stateLock 仅用于微秒级内存状态访问，严禁跨 HTTP/I/O await 持有；
    // _fetchGate 仅串行化并发 NextMatchedBatchAsync 请求，Reset()/MarkDisliked() 绝不等待它。
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _fetchGate = new(1, 1);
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
    private long _sessionEpoch;
    private CancellationTokenSource? _inflightResetCts;

    public void Reset()
    {
        CancellationTokenSource? ctsToCancel;
        lock (_stateLock)
        {
            _sessionEpoch++;
            ClearAllStateLocked();
            ctsToCancel = _inflightResetCts;
            _inflightResetCts = null;
        }

        if (ctsToCancel != null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void MarkDisliked(string? sourceId, string? kugouHash)
    {
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(sourceId))
                _dislikedSourceIds.Add(sourceId.Trim());
            if (!string.IsNullOrWhiteSpace(kugouHash))
                _dislikedHashes.Add(kugouHash.Trim().ToUpperInvariant());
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
        await _fetchGate.WaitAsync(ct).ConfigureAwait(false);
        CancellationTokenSource? epochCts = null;
        CancellationTokenSource? linkedCts = null;
        try
        {
            long myEpoch;
            NeteaseHeartbeatProfile? profile;
            var credVersion = credential.UpdatedAtUnix;
            lock (_stateLock)
            {
                myEpoch = _sessionEpoch;
                epochCts = new CancellationTokenSource();
                _inflightResetCts = epochCts;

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

                profile = _profile;
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, epochCts.Token);
            var opToken = linkedCts.Token;

            if (profile == null)
            {
                var fetchedProfile = await client.FetchHeartbeatProfileAsync(credential, opToken).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (_sessionEpoch != myEpoch)
                        return [];

                    _profile = fetchedProfile;
                    _credentialVersion = credVersion;
                    profile = fetchedProfile;
                }
            }

            var matchedOutput = new List<DailyRecommendSong>(desiredCount);
            lock (_stateLock)
            {
                if (_sessionEpoch != myEpoch)
                    return [];

                while (matchedOutput.Count < desiredCount && _matchedOverflow.Count > 0)
                {
                    var buffered = _matchedOverflow.Dequeue();
                    if (TryAcceptMatchedLocked(buffered))
                        matchedOutput.Add(buffered);
                }
            }

            var attempts = 0;

            while (matchedOutput.Count < desiredCount && attempts < MaxRefillAttemptsPerBatch)
            {
                opToken.ThrowIfCancellationRequested();

                bool needsRefill;
                lock (_stateLock)
                {
                    if (_sessionEpoch != myEpoch)
                        return [];
                    needsRefill = _rawBuffer.Count == 0;
                }

                if (needsRefill)
                {
                    attempts++;
                    var refilledAny = await RefillRawBufferAsync(credential, profile, freshOnly, myEpoch, opToken)
                        .ConfigureAwait(false);
                    if (!refilledAny)
                        break;
                }

                var candidates = DequeueCandidates(profile, freshOnly, desiredCount - matchedOutput.Count, myEpoch, out var epochValid);
                if (!epochValid)
                    return [];
                if (candidates.Count == 0)
                    continue;

                var batchMatches = await MatchCandidatesAsync(candidates, opToken).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (_sessionEpoch != myEpoch)
                        return [];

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
            }

            return matchedOutput;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && epochCts is { IsCancellationRequested: true })
        {
            // 被 Reset() 主动取消在途拉取时，安全返回空批次而非向外抛未处理取消异常。
            return [];
        }
        finally
        {
            if (epochCts != null)
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_inflightResetCts, epochCts))
                        _inflightResetCts = null;
                }
            }

            linkedCts?.Dispose();
            epochCts?.Dispose();
            _fetchGate.Release();
        }
    }

    private List<SourceTrack> DequeueCandidates(
        NeteaseHeartbeatProfile profile,
        bool freshOnly,
        int stillNeed,
        long expectedEpoch,
        out bool epochValid)
    {
        lock (_stateLock)
        {
            if (_sessionEpoch != expectedEpoch)
            {
                epochValid = false;
                return [];
            }

            epochValid = true;
            var candidateCount = Math.Min(_rawBuffer.Count, stillNeed + 2);
            var candidates = new List<SourceTrack>(candidateCount);
            for (var i = 0; i < candidateCount; i++)
            {
                var item = _rawBuffer.Dequeue();
                if (IsBlockedSourceLocked(item.Track.ExternalId))
                    continue;
                if (freshOnly && (!item.IsRecommended || profile.LikedSongIdSet.Contains(item.Track.ExternalId)))
                    continue;
                candidates.Add(item.Track);
            }

            return candidates;
        }
    }

    private async Task<bool> RefillRawBufferAsync(
        PlatformCredential credential,
        NeteaseHeartbeatProfile profile,
        bool freshOnly,
        long expectedEpoch,
        CancellationToken ct)
    {
        var fetched = new List<NeteaseHeartbeatTrack>();

        if (profile.LikePlaylistId > 0 && profile.LikedSongIds.Count > 0)
        {
            string? seedId;
            lock (_stateLock)
            {
                if (_sessionEpoch != expectedEpoch)
                    return false;
                seedId = PickNextSeedLocked(profile.LikedSongIds);
            }

            var list = await client.FetchIntelligenceListAsync(credential, profile.LikePlaylistId, seedId, ct)
                .ConfigureAwait(false);
            fetched.AddRange(list);
        }

        List<NeteaseHeartbeatTrack> filtered;
        lock (_stateLock)
        {
            if (_sessionEpoch != expectedEpoch)
                return false;
            filtered = FilterFetchedLocked(fetched, profile, freshOnly);
        }

        // Fallback to NetEase Personal Radio (v1/radio/get) if user has no liked songs,
        // or if Heartbeat returned zero usable tracks (e.g. freshOnly filtered all liked tracks out).
        if (filtered.Count == 0)
        {
            for (var r = 0; r < 2 && filtered.Count < 6; r++)
            {
                var radioTracks = await client.FetchPersonalRadioFallbackAsync(credential, ct)
                    .ConfigureAwait(false);
                if (radioTracks.Count == 0)
                    break;

                lock (_stateLock)
                {
                    if (_sessionEpoch != expectedEpoch)
                        return false;
                    filtered.AddRange(FilterFetchedLocked(radioTracks, profile, freshOnly));
                }
            }
        }

        lock (_stateLock)
        {
            if (_sessionEpoch != expectedEpoch)
                return false;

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

            return _rawBuffer.Count > 0;
        }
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
        using var matchBatch = matcher.Store.BeginMatchCacheBatch();
        var results = new DailyRecommendSong?[candidates.Count];
        using var sem = new SemaphoreSlim(MatchConcurrency, MatchConcurrency);
        var tasks = new Task[candidates.Count];

        for (var i = 0; i < candidates.Count; i++)
        {
            var idx = i;
            var track = candidates[idx];
            tasks[idx] = Task.Run(async () =>
            {
                await sem.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    results[idx] = await matcher.MatchOneAsync(track, useCache: true, ct).ConfigureAwait(false);
                }
                finally
                {
                    sem.Release();
                }
            }, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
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
