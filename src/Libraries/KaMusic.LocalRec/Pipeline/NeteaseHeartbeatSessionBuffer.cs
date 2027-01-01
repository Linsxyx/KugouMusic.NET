using KaMusic.LocalRec.Matching;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Sources;
using KuGou.Net.Abstractions.Models;
using Microsoft.Extensions.Logging;

namespace KaMusic.LocalRec.Pipeline;

/// <summary>
///     In-memory + cooldown-aware NetEase Heartbeat Mode stream:
///     - Mixed mode (1:2 cadence: 1 liked + 2 algorithmic discoveries): samples liked songs uniformly across the
///       entire "My Favorite Music" list via song/detail (breaking NetEase's sticky top-of-playlist bias) and
///       interleaves them with shuffled recommended tracks from playmode/intelligence/list.
///     - FreshOnly mode: emits only shuffled recommended discoveries outside LikedSongIdSet.
///     - Persists recently emitted source IDs in LocalRecStore (7-day sliding window) so restarts do not replay
///       the same tracks, while gracefully recycling oldest tracks once the entire pool has been heard.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
public sealed class NeteaseHeartbeatSessionBuffer(
    INeteaseHeartbeatClient client,
    KugouLocalTrackMatcher matcher,
    Func<int, int>? randomIndexProvider = null,
    Func<long>? nowUnixProvider = null,
    ILogger? logger = null)
{
    private const int MatchConcurrency = 6;
    private const int MaxRefillAttemptsPerBatch = 3;
    private const int LikedDetailBatchSize = 18;
    private const int MixedCadenceCycle = 3; // slot % 3 == 0 => Liked, slot % 3 in {1, 2} => Recommended (1:2)

    // _stateLock 仅用于微秒级内存状态访问，严禁跨 HTTP/SQLite await 持有；
    // _fetchGate 仅串行化并发 NextMatchedBatchAsync 请求，Reset()/MarkDisliked() 绝不等待它。
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _fetchGate = new(1, 1);
    private readonly Func<int, int> _nextRandomIndex = randomIndexProvider ?? (max => Random.Shared.Next(max));
    private readonly Func<long> _nowUnix = nowUnixProvider ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private readonly HashSet<string> _usedSeeds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sampledLikedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedSourceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dislikedSourceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dislikedHashes = new(StringComparer.OrdinalIgnoreCase);

    private readonly Queue<SourceTrack> _likedRawBuffer = new();
    private readonly Queue<SourceTrack> _fallbackLikedRawBuffer = new();
    private readonly Queue<SourceTrack> _recommendedRawBuffer = new();
    private readonly Queue<DailyRecommendSong> _matchedLikedOverflow = new();
    private readonly Queue<DailyRecommendSong> _matchedRecOverflow = new();

    private Dictionary<string, long> _persistedRecent = new(StringComparer.Ordinal);
    private bool _persistedRecentLoaded;
    private NeteaseHeartbeatProfile? _profile;
    private long _credentialVersion;
    private bool _lastFreshOnly;
    private int _mixedCadenceStep;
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
            bool needLoadRecent;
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
                    _recommendedRawBuffer.Clear();
                    _matchedRecOverflow.Clear();
                    _lastFreshOnly = freshOnly;
                }
                else if (forceNewSeed)
                {
                    _recommendedRawBuffer.Clear();
                    _matchedRecOverflow.Clear();
                }

                profile = _profile;
                needLoadRecent = !_persistedRecentLoaded;
            }

            if (needLoadRecent)
            {
                Dictionary<string, long> loadedRecent;
                try
                {
                    loadedRecent = matcher.Store.LoadHeartbeatRecent(nowUnixOverride: _nowUnix());
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "读取网易云心动模式历史冷却记录失败，将从空冷却记录继续。");
                    loadedRecent = new Dictionary<string, long>(StringComparer.Ordinal);
                }

                lock (_stateLock)
                {
                    if (_sessionEpoch != myEpoch)
                        return [];
                    _persistedRecent = loadedRecent;
                    _persistedRecentLoaded = true;
                }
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
                DrainMatchedOverflowsLocked(matchedOutput, desiredCount, freshOnly, allowFallbackAcrossPools: false);
            }

            var attempts = 0;
            while (matchedOutput.Count < desiredCount && attempts < MaxRefillAttemptsPerBatch)
            {
                opToken.ThrowIfCancellationRequested();

                int needLiked;
                int needRec;
                bool needRefillLiked;
                bool needRefillRec;
                lock (_stateLock)
                {
                    if (_sessionEpoch != myEpoch)
                        return [];

                    CountNeededSlots(desiredCount - matchedOutput.Count, freshOnly, _mixedCadenceStep, out needLiked, out needRec);
                    var likedShortfall = Math.Max(0, needLiked - _matchedLikedOverflow.Count);
                    var recShortfall = Math.Max(0, needRec - _matchedRecOverflow.Count);
                    var hasLikedInProfile = profile.LikedSongIds.Count > 0;
                    needRefillLiked = !freshOnly && hasLikedInProfile && likedShortfall > 0 && _likedRawBuffer.Count < likedShortfall + 1;
                    needRefillRec = recShortfall > 0 && _recommendedRawBuffer.Count < recShortfall + 2;
                }

                var likedExhausted = false;
                var recExhausted = false;
                if (needRefillLiked || needRefillRec)
                {
                    attempts++;
                    await RefillRawPoolsAsync(credential, profile, needRefillLiked, needRefillRec, myEpoch, opToken)
                        .ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        if (_sessionEpoch != myEpoch)
                            return [];
                        likedExhausted = needRefillLiked && _likedRawBuffer.Count == 0 && _matchedLikedOverflow.Count == 0;
                        recExhausted = needRefillRec && _recommendedRawBuffer.Count == 0 && _matchedRecOverflow.Count == 0;
                    }
                }

                var candidates = DequeueTaggedCandidates(profile, freshOnly, desiredCount - matchedOutput.Count, myEpoch, out var epochValid);
                if (!epochValid)
                    return [];

                if (candidates.Count == 0)
                {
                    // If no candidates could be dequeued even after refill, fall back to whichever overflow remains and exit.
                    lock (_stateLock)
                    {
                        if (_sessionEpoch != myEpoch)
                            return [];
                        DrainMatchedOverflowsLocked(matchedOutput, desiredCount, freshOnly, allowFallbackAcrossPools: true);
                    }
                    break;
                }

                var batchMatches = await MatchCandidatesAsync(candidates, opToken).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (_sessionEpoch != myEpoch)
                        return [];

                    for (var i = 0; i < batchMatches.Length; i++)
                    {
                        var song = batchMatches[i];
                        if (song == null || string.IsNullOrWhiteSpace(song.Hash))
                            continue;

                        var hashUpper = song.Hash.ToUpperInvariant();
                        if (_dislikedHashes.Contains(hashUpper) || _emittedHashes.Contains(hashUpper))
                            continue;
                        if (!string.IsNullOrWhiteSpace(song.SourceId) &&
                            (_dislikedSourceIds.Contains(song.SourceId) || _emittedSourceIds.Contains(song.SourceId)))
                            continue;

                        if (candidates[i].IsLiked && !freshOnly)
                            _matchedLikedOverflow.Enqueue(song);
                        else
                            _matchedRecOverflow.Enqueue(song);
                    }

                    var isLastAttempt = attempts >= MaxRefillAttemptsPerBatch;
                    DrainMatchedOverflowsLocked(
                        matchedOutput,
                        desiredCount,
                        freshOnly,
                        allowFallbackAcrossPools: isLastAttempt || likedExhausted || recExhausted);
                }
            }

            if (matchedOutput.Count > 0)
            {
                var emittedIds = new List<string>(matchedOutput.Count);
                var nowUnix = _nowUnix();
                lock (_stateLock)
                {
                    if (_sessionEpoch == myEpoch)
                    {
                        foreach (var song in matchedOutput)
                        {
                            if (!string.IsNullOrWhiteSpace(song.SourceId))
                            {
                                _persistedRecent[song.SourceId] = nowUnix;
                                emittedIds.Add(song.SourceId);
                            }
                        }
                    }
                }

                if (emittedIds.Count > 0)
                {
                    try
                    {
                        matcher.Store.RecordHeartbeatRecent(emittedIds, nowUnixOverride: nowUnix);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex, "持久化网易云心动模式冷却记录失败。");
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

    private void DrainMatchedOverflowsLocked(
        List<DailyRecommendSong> output,
        int desiredCount,
        bool freshOnly,
        bool allowFallbackAcrossPools)
    {
        while (output.Count < desiredCount)
        {
            if (freshOnly)
            {
                if (!TryDequeueAcceptableLocked(_matchedRecOverflow, out var recSong))
                    break;
                output.Add(recSong!);
                continue;
            }

            var wantLiked = _mixedCadenceStep % MixedCadenceCycle == 0;
            var primary = wantLiked ? _matchedLikedOverflow : _matchedRecOverflow;
            var secondary = wantLiked ? _matchedRecOverflow : _matchedLikedOverflow;

            if (TryDequeueAcceptableLocked(primary, out var picked))
            {
                output.Add(picked!);
                _mixedCadenceStep++;
                continue;
            }

            if (allowFallbackAcrossPools && TryDequeueAcceptableLocked(secondary, out var fallback))
            {
                output.Add(fallback!);
                _mixedCadenceStep++;
                continue;
            }

            break;
        }
    }

    private bool TryDequeueAcceptableLocked(Queue<DailyRecommendSong> queue, out DailyRecommendSong? accepted)
    {
        while (queue.Count > 0)
        {
            var candidate = queue.Dequeue();
            if (TryAcceptMatchedLocked(candidate))
            {
                accepted = candidate;
                return true;
            }
        }

        accepted = null;
        return false;
    }

    private static void CountNeededSlots(int stillNeed, bool freshOnly, int startStep, out int needLiked, out int needRec)
    {
        if (freshOnly)
        {
            needLiked = 0;
            needRec = stillNeed;
            return;
        }

        needLiked = 0;
        needRec = 0;
        for (var i = 0; i < stillNeed; i++)
        {
            if ((startStep + i) % MixedCadenceCycle == 0)
                needLiked++;
            else
                needRec++;
        }
    }

    private List<(SourceTrack Track, bool IsLiked)> DequeueTaggedCandidates(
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
            CountNeededSlots(stillNeed, freshOnly, _mixedCadenceStep, out var needLiked, out var needRec);
            var likedToMatch = Math.Max(0, needLiked - _matchedLikedOverflow.Count);
            var recToMatch = Math.Max(0, needRec - _matchedRecOverflow.Count);

            if (!freshOnly && likedToMatch > 0 && _likedRawBuffer.Count == 0 && _matchedLikedOverflow.Count == 0)
            {
                recToMatch += likedToMatch;
                likedToMatch = 0;
            }
            else if (!freshOnly && recToMatch > 0 && _recommendedRawBuffer.Count == 0 && _matchedRecOverflow.Count == 0)
            {
                likedToMatch += recToMatch;
                recToMatch = 0;
            }

            var targetLiked = likedToMatch > 0 ? Math.Min(_likedRawBuffer.Count, likedToMatch + 1) : 0;
            var targetRec = recToMatch > 0 ? Math.Min(_recommendedRawBuffer.Count, recToMatch + 2) : 0;
            var candidates = new List<(SourceTrack Track, bool IsLiked)>(targetLiked + targetRec);

            var addedLiked = 0;
            while (addedLiked < targetLiked && _likedRawBuffer.Count > 0)
            {
                var track = _likedRawBuffer.Dequeue();
                if (IsBlockedSourceLocked(track.ExternalId))
                    continue;
                candidates.Add((track, true));
                addedLiked++;
            }

            var addedRec = 0;
            while (addedRec < targetRec && _recommendedRawBuffer.Count > 0)
            {
                var track = _recommendedRawBuffer.Dequeue();
                if (IsBlockedSourceLocked(track.ExternalId))
                    continue;
                if (freshOnly && !string.IsNullOrEmpty(track.ExternalId) && profile.LikedSongIdSet.Contains(track.ExternalId))
                    continue;
                candidates.Add((track, false));
                addedRec++;
            }

            return candidates;
        }
    }

    private async Task RefillRawPoolsAsync(
        PlatformCredential credential,
        NeteaseHeartbeatProfile profile,
        bool needRefillLiked,
        bool needRefillRec,
        long expectedEpoch,
        CancellationToken ct)
    {
        List<string> sampledLikedIds = [];
        string? seedId = null;

        lock (_stateLock)
        {
            if (_sessionEpoch != expectedEpoch)
                return;

            if (needRefillLiked && profile.LikedSongIds.Count > 0)
                sampledLikedIds = SampleLikedIdsLocked(profile.LikedSongIds, LikedDetailBatchSize);

            if (needRefillRec && profile.LikePlaylistId > 0 && profile.LikedSongIds.Count > 0)
                seedId = PickNextSeedLocked(profile.LikedSongIds);
        }

        Task<List<SourceTrack>>? likedTask = null;
        Task<List<NeteaseHeartbeatTrack>>? intelTask = null;

        if (sampledLikedIds.Count > 0)
            likedTask = FetchLikedDetailsSafeAsync(credential, sampledLikedIds, ct);

        if (needRefillRec && seedId != null)
            intelTask = client.FetchIntelligenceListAsync(credential, profile.LikePlaylistId, seedId, ct);

        if (likedTask != null && intelTask != null)
            await Task.WhenAll(likedTask, intelTask).ConfigureAwait(false);
        else if (likedTask != null)
            await likedTask.ConfigureAwait(false);
        else if (intelTask != null)
            await intelTask.ConfigureAwait(false);

        var likedDetails = likedTask != null ? await likedTask.ConfigureAwait(false) : [];
        var intelTracks = intelTask != null ? await intelTask.ConfigureAwait(false) : [];

        bool needRadioFallback;
        lock (_stateLock)
        {
            if (_sessionEpoch != expectedEpoch)
                return;

            if (intelTracks.Count > 0)
                IngestIntelligenceTracksLocked(intelTracks, profile);

            if (likedDetails.Count > 0)
            {
                var orderedLiked = OrderTracksByCooldownAndShuffleLocked(likedDetails);
                foreach (var tr in orderedLiked)
                    _likedRawBuffer.Enqueue(tr);
            }
            else if (needRefillLiked && _likedRawBuffer.Count == 0 && _fallbackLikedRawBuffer.Count > 0)
            {
                while (_fallbackLikedRawBuffer.Count > 0)
                    _likedRawBuffer.Enqueue(_fallbackLikedRawBuffer.Dequeue());
            }

            needRadioFallback = needRefillRec && _recommendedRawBuffer.Count == 0;
        }

        // Fallback to NetEase Personal Radio (v1/radio/get) when user has no liked songs,
        // or when intelligence/list yielded zero fresh recommended tracks.
        if (needRadioFallback)
        {
            var collectedRadio = new List<SourceTrack>();
            for (var r = 0; r < 2 && collectedRadio.Count < 6; r++)
            {
                var radioTracks = await client.FetchPersonalRadioFallbackAsync(credential, ct).ConfigureAwait(false);
                if (radioTracks.Count == 0)
                    break;
                foreach (var rt in radioTracks)
                {
                    if (!profile.LikedSongIdSet.Contains(rt.Track.ExternalId))
                        collectedRadio.Add(rt.Track);
                }
            }

            lock (_stateLock)
            {
                if (_sessionEpoch != expectedEpoch)
                    return;

                if (collectedRadio.Count > 0)
                {
                    var orderedRadio = OrderTracksByCooldownAndShuffleLocked(collectedRadio);
                    foreach (var tr in orderedRadio)
                        _recommendedRawBuffer.Enqueue(tr);
                }
                else if (intelTracks.Count > 0 && _emittedSourceIds.Count > 0)
                {
                    // Tiny-playlist wrap-around: clear session emitted set while keeping disliked songs blocked.
                    _emittedSourceIds.Clear();
                    _emittedHashes.Clear();
                    IngestIntelligenceTracksLocked(intelTracks, profile);
                }
            }
        }
    }

    private async Task<List<SourceTrack>> FetchLikedDetailsSafeAsync(
        PlatformCredential credential,
        List<string> sampledLikedIds,
        CancellationToken ct)
    {
        try
        {
            return await client.FetchSongDetailsByIdsAsync(credential, sampledLikedIds, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("过期", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception ex)
        {
            // Non-auth detail failure falls back cleanly to liked tracks from intelligence/list.
            logger?.LogWarning(ex, "网易云心动模式批量拉取红心歌曲详情失败，已降级使用 intelligence/list 候选。");
            return [];
        }
    }

    private void IngestIntelligenceTracksLocked(
        IReadOnlyList<NeteaseHeartbeatTrack> raw,
        NeteaseHeartbeatProfile profile)
    {
        var seenRec = new HashSet<string>(StringComparer.Ordinal);
        var seenFallbackLiked = new HashSet<string>(StringComparer.Ordinal);
        var recTracks = new List<SourceTrack>(raw.Count);
        var fallbackLiked = new List<SourceTrack>();

        foreach (var item in raw)
        {
            var sid = item.Track.ExternalId;
            if (IsBlockedSourceLocked(sid))
                continue;

            var isLiked = !item.IsRecommended || (!string.IsNullOrEmpty(sid) && profile.LikedSongIdSet.Contains(sid));
            if (isLiked)
            {
                if (string.IsNullOrEmpty(sid) || seenFallbackLiked.Add(sid))
                    fallbackLiked.Add(item.Track);
            }
            else
            {
                if (string.IsNullOrEmpty(sid) || seenRec.Add(sid))
                    recTracks.Add(item.Track);
            }
        }

        foreach (var tr in OrderTracksByCooldownAndShuffleLocked(recTracks))
            _recommendedRawBuffer.Enqueue(tr);

        if (fallbackLiked.Count > 0 && _fallbackLikedRawBuffer.Count < 40)
        {
            foreach (var tr in OrderTracksByCooldownAndShuffleLocked(fallbackLiked))
                _fallbackLikedRawBuffer.Enqueue(tr);
        }
    }

    private List<string> SampleLikedIdsLocked(List<string> likedIds, int count)
    {
        var freshUnused = new List<string>(likedIds.Count);
        var recentUnused = new List<(string Id, long LastTs)>();

        void Collect(bool ignoreSampled)
        {
            freshUnused.Clear();
            recentUnused.Clear();
            foreach (var id in likedIds)
            {
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                if (_dislikedSourceIds.Contains(id) || _emittedSourceIds.Contains(id))
                    continue;
                if (!ignoreSampled && _sampledLikedIds.Contains(id))
                    continue;

                if (_persistedRecent.TryGetValue(id, out var ts))
                    recentUnused.Add((id, ts));
                else
                    freshUnused.Add(id);
            }
        }

        Collect(ignoreSampled: false);
        if (freshUnused.Count + recentUnused.Count == 0 && _sampledLikedIds.Count > 0)
        {
            _sampledLikedIds.Clear();
            Collect(ignoreSampled: true);
        }

        ShuffleLocked(freshUnused);

        // Sort recently played liked songs oldest-first (LRU) with intra-timestamp shuffle.
        if (recentUnused.Count > 1)
        {
            ShuffleLocked(recentUnused);
            recentUnused.Sort(static (a, b) => a.LastTs.CompareTo(b.LastTs));
        }

        var picked = new List<string>(Math.Min(count, freshUnused.Count + recentUnused.Count));
        foreach (var id in freshUnused)
        {
            if (picked.Count >= count)
                break;
            picked.Add(id);
            _sampledLikedIds.Add(id);
        }

        if (picked.Count < count)
        {
            foreach (var (id, _) in recentUnused)
            {
                if (picked.Count >= count)
                    break;
                picked.Add(id);
                _sampledLikedIds.Add(id);
            }
        }

        return picked;
    }

    private List<SourceTrack> OrderTracksByCooldownAndShuffleLocked(List<SourceTrack> tracks)
    {
        if (tracks.Count <= 1)
            return tracks;

        var fresh = new List<SourceTrack>(tracks.Count);
        var recent = new List<(SourceTrack Track, long LastTs)>();

        foreach (var tr in tracks)
        {
            var sid = tr.ExternalId;
            if (!string.IsNullOrEmpty(sid) && _persistedRecent.TryGetValue(sid, out var ts))
                recent.Add((tr, ts));
            else
                fresh.Add(tr);
        }

        ShuffleLocked(fresh);
        if (recent.Count > 1)
        {
            ShuffleLocked(recent);
            recent.Sort(static (a, b) => a.LastTs.CompareTo(b.LastTs));
        }

        var ordered = new List<SourceTrack>(tracks.Count);
        ordered.AddRange(fresh);
        foreach (var (tr, _) in recent)
            ordered.Add(tr);
        return ordered;
    }

    private void ShuffleLocked<T>(List<T> items)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = Math.Clamp(_nextRandomIndex(i + 1), 0, i);
            (items[i], items[j]) = (items[j], items[i]);
        }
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
        List<(SourceTrack Track, bool IsLiked)> candidates,
        CancellationToken ct)
    {
        using var matchBatch = matcher.Store.BeginMatchCacheBatch();
        var results = new DailyRecommendSong?[candidates.Count];
        using var sem = new SemaphoreSlim(MatchConcurrency, MatchConcurrency);
        var tasks = new Task[candidates.Count];

        for (var i = 0; i < candidates.Count; i++)
        {
            var idx = i;
            var track = candidates[idx].Track;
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
        _persistedRecentLoaded = false;
        _persistedRecent.Clear();
        _likedRawBuffer.Clear();
        _fallbackLikedRawBuffer.Clear();
        _recommendedRawBuffer.Clear();
        _matchedLikedOverflow.Clear();
        _matchedRecOverflow.Clear();
        _usedSeeds.Clear();
        _sampledLikedIds.Clear();
        _emittedSourceIds.Clear();
        _emittedHashes.Clear();
        _dislikedSourceIds.Clear();
        _dislikedHashes.Clear();
        _mixedCadenceStep = 0;
    }
}
