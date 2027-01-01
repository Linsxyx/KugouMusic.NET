using System.Diagnostics;
using KaMusic.LocalRec.Matching;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Pipeline;
using KaMusic.LocalRec.Sources;
using KaMusic.LocalRec.Storage;
using KuGou.Net.Abstractions.Models;

namespace KaMusic.LocalRec;

/// <summary>
///     Zero-server local cross-platform daily recommendation orchestrator.
///     Fetches bound platforms in parallel, matches Wave 1 (top 8 tracks) immediately for fast ~1.5s first paint,
///     streams remaining batches progressively, and persists 14-day cooldown history.
/// </summary>
public sealed class LocalDailyRecommendEngine
{
    public const int DefaultMaxTracksPerSource = 25;
    public const int DefaultCooldownDays = 14;
    public const int PriorityWaveCount = 8;
    public const int MatchBatchSize = 8;
    public const int MatchConcurrency = 6;

    private readonly LocalRecStore _store;
    private readonly IReadOnlyList<ILocalRecommendSource> _sources;
    private readonly KugouLocalTrackMatcher _matcher;
    private readonly int _maxTracksPerSource;
    private readonly int _cooldownDays;

    public LocalDailyRecommendEngine(
        LocalRecStore store,
        IReadOnlyList<ILocalRecommendSource> sources,
        KugouLocalTrackMatcher matcher,
        int maxTracksPerSource = DefaultMaxTracksPerSource,
        int cooldownDays = DefaultCooldownDays)
    {
        _store = store;
        _sources = sources;
        _matcher = matcher;
        _maxTracksPerSource = Math.Clamp(maxTracksPerSource, 5, 60);
        _cooldownDays = Math.Clamp(cooldownDays, 0, 60);
    }

    public async Task<LocalRecSyncResult> SyncAsync(
        Action<LocalRecProgress>? onProgress = null,
        bool useMatchCache = true,
        DateTimeOffset? nowOverride = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var now = nowOverride ?? DateTimeOffset.Now;
        var dateStr = now.ToString("yyyyMMdd");
        var dayOfYear = now.DayOfYear;

        // 1. Collect bound sources
        var bound = new List<(ILocalRecommendSource Source, PlatformCredential Cred, HashSet<string> RecentIds, HashSet<string> RecentHashes)>();
        foreach (var src in _sources)
        {
            var cred = _store.GetCredential(src.Name);
            if (cred == null || string.IsNullOrWhiteSpace(cred.RawSecret))
                continue;

            var (recentIds, recentHashes) = _store.GetRecentCooldown(src.Name, dateStr, _cooldownDays);
            bound.Add((src, cred, recentIds, recentHashes));
        }

        if (bound.Count == 0)
        {
            return new LocalRecSyncResult(
                dateStr,
                new Dictionary<string, DailyRecommendResponse>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal),
                [],
                new Dictionary<string, string>(StringComparer.Ordinal),
                0,
                new Dictionary<string, PlatformSyncDiagnostics>(StringComparer.Ordinal));
        }

        // 2. Fetch raw tracks across all bound platforms in parallel (with per-platform isolation & timeout)
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var fetchErrorDetails = new Dictionary<string, string>(StringComparer.Ordinal);
        var fetchResultsByPlatform = new Dictionary<string, SourceFetchResult>(StringComparer.Ordinal);
        var fetchedByPlatform = new Dictionary<string, SourceFetchResult>(StringComparer.Ordinal);
        var recentHashesByPlatform = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        var fetchTasks = bound.Select(async item =>
        {
            var timeout = item.Source.Name == LocalRecPlatforms.YtMusic
                ? TimeSpan.FromSeconds(12)
                : TimeSpan.FromSeconds(15);
            using var platformCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            platformCts.CancelAfter(timeout);

            var ctx = new SourceFetchContext(dateStr, dayOfYear, _maxTracksPerSource, item.RecentIds);
            try
            {
                var res = await item.Source.FetchAsync(item.Cred, ctx, platformCts.Token);
                return (item.Source.Name, item.RecentHashes, Result: (SourceFetchResult?)res, Error: (string?)null, ErrorDetail: (string?)null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                var hint = item.Source.Name == LocalRecPlatforms.YtMusic
                    ? "连接超时（请确认网络/代理可访问 YouTube Music）"
                    : "请求超时";
                return (item.Source.Name, item.RecentHashes, Result: null, Error: hint, ErrorDetail: $"{hint} (timeout={timeout.TotalSeconds:0}s)");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var detail = ex.InnerException is null
                    ? $"{ex.GetType().Name}: {ex.Message}"
                    : $"{ex.GetType().Name}: {ex.Message} (Inner={ex.InnerException.GetType().Name}: {ex.InnerException.Message})";
                return (item.Source.Name, item.RecentHashes, Result: null, Error: ex.Message, ErrorDetail: detail);
            }
        }).ToArray();

        var fetchOutcomes = await Task.WhenAll(fetchTasks);
        ct.ThrowIfCancellationRequested();

        foreach (var outcome in fetchOutcomes)
        {
            recentHashesByPlatform[outcome.Name] = outcome.RecentHashes;
            if (outcome.Error != null)
            {
                errors[outcome.Name] = outcome.Error;
                fetchErrorDetails[outcome.Name] = outcome.ErrorDetail ?? outcome.Error;
            }
            else if (outcome.Result != null)
            {
                fetchResultsByPlatform[outcome.Name] = outcome.Result;
                if (outcome.Result.Tracks.Count > 0)
                    fetchedByPlatform[outcome.Name] = outcome.Result;
            }
        }

        if (fetchedByPlatform.Count == 0)
        {
            var emptyDiagnostics = BuildDiagnostics(
                bound.Select(static b => b.Source.Name),
                fetchResultsByPlatform,
                fetchErrorDetails,
                matchCollectors: null,
                matchedSlots: null,
                finalResponses: null);
            return new LocalRecSyncResult(
                dateStr,
                new Dictionary<string, DailyRecommendResponse>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal),
                [],
                errors,
                Math.Round(sw.Elapsed.TotalSeconds, 2),
                emptyDiagnostics);
        }

        // 3. Interleave raw candidates across active platforms so Wave 1 (top 8) covers every active platform evenly
        var workItems = BuildInterleavedWorkQueue(fetchedByPlatform);
        var totalTracks = workItems.Count;

        // Track matched songs in original per-platform order
        var matchedSlots = new Dictionary<string, DailyRecommendSong?[]>(StringComparer.Ordinal);
        var matchCollectors = new Dictionary<string, MatchDiagnosticsCollector>(StringComparer.Ordinal);
        foreach (var (platform, res) in fetchedByPlatform)
        {
            matchedSlots[platform] = new DailyRecommendSong?[res.Tracks.Count];
            matchCollectors[platform] = new MatchDiagnosticsCollector();
        }

        var completedCount = 0;

        // 4. Progressive Wave 1 (first PriorityWaveCount tracks) -> fast first paint
        var wave1Count = Math.Min(PriorityWaveCount, workItems.Count);
        await MatchChunkAsync(workItems, 0, wave1Count, matchedSlots, matchCollectors, useMatchCache, ct);
        completedCount += wave1Count;

        if (onProgress != null && completedCount < totalTracks)
        {
            var (partialResponses, partialSubtitles) = BuildCurrentSnapshots(
                dateStr,
                matchedSlots,
                recentHashesByPlatform,
                applyFinalCooldown: false,
                progressLabel: $"正在匹配曲库 ({completedCount}/{totalTracks})...");
            if (partialResponses.Count > 0)
            {
                onProgress(new LocalRecProgress(
                    "matching",
                    completedCount,
                    totalTracks,
                    partialResponses,
                    partialSubtitles,
                    IsFinal: false));
            }
        }

        // 5. Progressive Waves 2..N
        for (var offset = wave1Count; offset < workItems.Count; offset += MatchBatchSize)
        {
            var count = Math.Min(MatchBatchSize, workItems.Count - offset);
            await MatchChunkAsync(workItems, offset, count, matchedSlots, matchCollectors, useMatchCache, ct);
            completedCount += count;

            if (onProgress != null && completedCount < totalTracks)
            {
                var (partialResponses, partialSubtitles) = BuildCurrentSnapshots(
                    dateStr,
                    matchedSlots,
                    recentHashesByPlatform,
                    applyFinalCooldown: false,
                    progressLabel: $"正在匹配曲库 ({completedCount}/{totalTracks})...");
                if (partialResponses.Count > 0)
                {
                    onProgress(new LocalRecProgress(
                        "matching",
                        completedCount,
                        totalTracks,
                        partialResponses,
                        partialSubtitles,
                        IsFinal: false));
                }
            }
        }

        // 6. Finalize per-source & merged responses with 14-day cooldown + persist cooldown history
        var (finalResponses, finalSubtitles) = BuildCurrentSnapshots(
            dateStr,
            matchedSlots,
            recentHashesByPlatform,
            applyFinalCooldown: true,
            progressLabel: null);

        var activePlatforms = new List<string>();
        foreach (var platform in LocalRecPlatforms.All)
        {
            if (finalResponses.TryGetValue(platform, out var resp) && resp.Songs.Count > 0)
            {
                activePlatforms.Add(platform);
                _store.RecordCooldown(
                    platform,
                    dateStr,
                    resp.Songs.Select(static s => s.SourceId),
                    resp.Songs.Select(static s => s.Hash));
            }
        }

        onProgress?.Invoke(new LocalRecProgress(
            "done",
            totalTracks,
            totalTracks,
            finalResponses,
            finalSubtitles,
            IsFinal: true));

        var diagnostics = BuildDiagnostics(
            bound.Select(static b => b.Source.Name),
            fetchResultsByPlatform,
            fetchErrorDetails,
            matchCollectors,
            matchedSlots,
            finalResponses);

        return new LocalRecSyncResult(
            dateStr,
            finalResponses,
            finalSubtitles,
            activePlatforms,
            errors,
            Math.Round(sw.Elapsed.TotalSeconds, 2),
            diagnostics);
    }

    private static Dictionary<string, PlatformSyncDiagnostics> BuildDiagnostics(
        IEnumerable<string> boundPlatforms,
        Dictionary<string, SourceFetchResult> fetchResults,
        Dictionary<string, string> fetchErrorDetails,
        Dictionary<string, MatchDiagnosticsCollector>? matchCollectors,
        Dictionary<string, DailyRecommendSong?[]>? matchedSlots,
        Dictionary<string, DailyRecommendResponse>? finalResponses)
    {
        var diagnostics = new Dictionary<string, PlatformSyncDiagnostics>(StringComparer.Ordinal);
        foreach (var platform in boundPlatforms)
        {
            fetchResults.TryGetValue(platform, out var fetchRes);
            fetchErrorDetails.TryGetValue(platform, out var fetchErr);
            MatchDiagnosticsCollector? collector = null;
            matchCollectors?.TryGetValue(platform, out collector);

            var matchedCount = 0;
            if (matchedSlots != null && matchedSlots.TryGetValue(platform, out var slots))
            {
                matchedCount = CooldownAndMixer.DeduplicateByHash(
                    slots.Where(static s => s != null).Select(static s => s!).ToList()).Count;
            }

            var finalCount = finalResponses != null && finalResponses.TryGetValue(platform, out var finalResp)
                ? finalResp.Songs.Count
                : 0;

            diagnostics[platform] = new PlatformSyncDiagnostics(
                Platform: platform,
                FetchedCount: fetchRes?.Tracks.Count ?? 0,
                MatchedCount: matchedCount,
                FinalCount: finalCount,
                CacheHitCount: collector?.CacheHitCount ?? 0,
                SearchErrorCount: collector?.SearchErrorCount ?? 0,
                AuthorSearchErrorCount: collector?.AuthorSearchErrorCount ?? 0,
                FetchMode: fetchRes?.Mode,
                FetchDiagnostic: fetchRes?.DiagnosticNote,
                Error: fetchErr,
                SampleMatchError: collector?.GetSampleErrors());
        }

        return diagnostics;
    }

    private async Task MatchChunkAsync(
        List<(string Platform, int Index, SourceTrack Track)> workItems,
        int offset,
        int count,
        Dictionary<string, DailyRecommendSong?[]> matchedSlots,
        Dictionary<string, MatchDiagnosticsCollector> matchCollectors,
        bool useMatchCache,
        CancellationToken ct)
    {
        using var matchBatch = _store.BeginMatchCacheBatch();
        using var sem = new SemaphoreSlim(MatchConcurrency, MatchConcurrency);
        var tasks = new Task[count];

        for (var i = 0; i < count; i++)
        {
            var item = workItems[offset + i];
            var collector = matchCollectors[item.Platform];
            tasks[i] = Task.Run(async () =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var matched = await _matcher.MatchOneAsync(item.Track, useMatchCache, collector, ct);
                    matchedSlots[item.Platform][item.Index] = matched;
                }
                finally
                {
                    sem.Release();
                }
            }, ct);
        }

        await Task.WhenAll(tasks);
    }

    private static List<(string Platform, int Index, SourceTrack Track)> BuildInterleavedWorkQueue(
        Dictionary<string, SourceFetchResult> fetchedByPlatform)
    {
        var orderedPlatforms = LocalRecPlatforms.All
            .Where(fetchedByPlatform.ContainsKey)
            .ToList();

        var maxLen = orderedPlatforms.Max(p => fetchedByPlatform[p].Tracks.Count);
        var queue = new List<(string Platform, int Index, SourceTrack Track)>();

        for (var i = 0; i < maxLen; i++)
        {
            foreach (var p in orderedPlatforms)
            {
                var list = fetchedByPlatform[p].Tracks;
                if (i < list.Count)
                    queue.Add((p, i, list[i]));
            }
        }

        return queue;
    }

    private (Dictionary<string, DailyRecommendResponse> Responses, Dictionary<string, string> Subtitles) BuildCurrentSnapshots(
        string dateStr,
        Dictionary<string, DailyRecommendSong?[]> matchedSlots,
        Dictionary<string, HashSet<string>> recentHashesByPlatform,
        bool applyFinalCooldown,
        string? progressLabel)
    {
        var responses = new Dictionary<string, DailyRecommendResponse>(StringComparer.Ordinal);
        var subtitles = new Dictionary<string, string>(StringComparer.Ordinal);
        var orderedForMix = new List<(string Platform, List<DailyRecommendSong> Songs)>();
        var activeDisplayNames = new List<string>();

        foreach (var platform in LocalRecPlatforms.All)
        {
            if (!matchedSlots.TryGetValue(platform, out var slots))
                continue;

            var matchedRaw = CooldownAndMixer.DeduplicateByHash(
                slots.Where(static s => s != null).Select(static s => s!).ToList());
            if (matchedRaw.Count == 0)
                continue;

            List<DailyRecommendSong> songs;
            if (applyFinalCooldown && recentHashesByPlatform.TryGetValue(platform, out var recentHashes))
            {
                (songs, _) = CooldownAndMixer.ApplyHashCooldown(matchedRaw, recentHashes, _maxTracksPerSource);
            }
            else
            {
                songs = matchedRaw.Take(_maxTracksPerSource).ToList();
            }

            if (songs.Count == 0)
                continue;

            var displayName = LocalRecPlatforms.GetDisplayName(platform);
            var sub = string.IsNullOrEmpty(progressLabel)
                ? $"{displayName}精选 · 已匹配 {songs.Count} 首"
                : $"{displayName} · {progressLabel}";

            responses[platform] = BuildResponse(dateStr, songs, sub);
            subtitles[platform] = sub;
            orderedForMix.Add((platform, songs));
            activeDisplayNames.Add(displayName);
        }

        if (orderedForMix.Count > 0)
        {
            var merged = CooldownAndMixer.InterleaveAndDedupe(orderedForMix);
            if (merged.Count > 0)
            {
                var allSub = string.IsNullOrEmpty(progressLabel)
                    ? $"由 {string.Join(" + ", activeDisplayNames)} 聚合 · 共 {merged.Count} 首"
                    : progressLabel;
                responses["all"] = BuildResponse(dateStr, merged, allSub);
                subtitles["all"] = allSub;
            }
        }

        return (responses, subtitles);
    }

    private static DailyRecommendResponse BuildResponse(string dateStr, List<DailyRecommendSong> songs, string subtitle)
    {
        return new DailyRecommendResponse
        {
            Status = 1,
            ErrorCode = 0,
            Date = dateStr,
            CoverUrl = songs.Count > 0 ? (songs[0].SizableCover ?? string.Empty) : string.Empty,
            SubTitle = subtitle,
            Songs = songs
        };
    }
}
