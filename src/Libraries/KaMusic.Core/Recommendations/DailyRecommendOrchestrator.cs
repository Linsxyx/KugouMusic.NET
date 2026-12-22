using System.Net;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZLinq;

namespace KaMusic.Core.Recommendations;

/// <summary>
///     每日推荐数据源配置快照（本地多平台直连、远程自定义源或酷狗原生）。
/// </summary>
public sealed record DailyRecommendSourceConfig(
    bool Enabled,
    bool IsLocalMode,
    string Url,
    string BearerToken,
    string DefaultSource);

/// <summary>
///     根据当前配置与本地缓存计算出的可用分源与选中策略。
/// </summary>
public sealed record DailyRecommendSourceSyncResult(
    bool IsCustomEnabled,
    string[] AvailableSourceKeys,
    string SelectedSource,
    bool ResolveToAvailable);

/// <summary>
///     每日推荐加载失败或自定义源无数据时回退酷狗原生的提示信息。
/// </summary>
public sealed record DailyRecommendFallbackNotice(string Title, string Message);

/// <summary>
///     每日推荐加载过程中的可选回调，供宿主实时接收缓存命中、流式同步进度与分源列表更新。
/// </summary>
public sealed class DailyRecommendLoadCallbacks
{
    public Func<DailyRecommendResponse, string, Task>? OnImmediateDataAsync { get; init; }
    public Action<DailyRecommendResponse, string>? OnStreamingProgress { get; init; }
    public Func<string[], string, bool, Task<string>>? OnAvailableSourcesResolvedAsync { get; init; }
    public Action<bool, string?>? OnLoadingStateChanged { get; init; }
    public Func<string>? GetCurrentSelectedSource { get; init; }
}

/// <summary>
///     一次每日推荐编排加载的结果。
/// </summary>
public sealed record DailyRecommendLoadResult(
    string ResolvedSource,
    string[] AvailableSourceKeys,
    DailyRecommendResponse? Response,
    string Subtitle,
    bool AppliedViaImmediateCache,
    bool FellBackToNative,
    DailyRecommendFallbackNotice? FallbackNotice,
    Exception? Error = null);

/// <summary>
///     多源每日推荐编排器：统一调度本地多平台直连、远程自定义多源探测（含 404 隐藏与单源回退）以及酷狗原生推荐与双层缓存。
/// </summary>
public sealed class DailyRecommendOrchestrator
{
    public const string DefaultNativeSubtitle = "今天为你精选的好音乐";
    public const string DefaultCustomSubtitle = "来自自定义每日推荐源";

    public static readonly string[] CustomPlatformSources = ["netease", "qqmusic", "ytmusic"];
    public static readonly string[] ProbeCustomSources = ["all", "netease", "qqmusic", "ytmusic"];

    private readonly Func<RecommendClient> _recommendClientProvider;
    private readonly Func<CustomDailyRecommendClient> _customClientProvider;
    private readonly Func<LocalDailyRecommendService?> _localRecServiceProvider;
    private readonly Func<IDailyRecommendCacheStore> _cacheStoreProvider;
    private readonly Func<KgSessionManager> _sessionManagerProvider;
    private readonly ILogger<DailyRecommendOrchestrator> _logger;
    private readonly object _snapshotGate = new();
    private CustomSourceProbeSnapshot? _probeSnapshot;
    private int _probeGeneration;

    private sealed record CustomSourceProbeSnapshot(
        string SubscriptionKey,
        string LocalDate,
        bool AfterCutoff,
        HashSet<string> AvailableCustomSources);

    private sealed record CustomSourceProbeOutcome(
        string SourceKey,
        DailyRecommendResponse? Response,
        string Subtitle,
        bool IsAvailable,
        Exception? Error);

    public DailyRecommendOrchestrator(
        RecommendClient recommendClient,
        CustomDailyRecommendClient customClient,
        LocalDailyRecommendService? localRecService,
        IDailyRecommendCacheStore cacheStore,
        KgSessionManager sessionManager,
        ILogger<DailyRecommendOrchestrator>? logger = null)
        : this(
            () => recommendClient,
            () => customClient,
            () => localRecService,
            () => cacheStore,
            () => sessionManager,
            logger)
    {
        ArgumentNullException.ThrowIfNull(recommendClient);
        ArgumentNullException.ThrowIfNull(customClient);
        ArgumentNullException.ThrowIfNull(cacheStore);
        ArgumentNullException.ThrowIfNull(sessionManager);
    }

    public DailyRecommendOrchestrator(
        Func<RecommendClient> recommendClientProvider,
        Func<CustomDailyRecommendClient> customClientProvider,
        Func<LocalDailyRecommendService?> localRecServiceProvider,
        Func<IDailyRecommendCacheStore> cacheStoreProvider,
        Func<KgSessionManager> sessionManagerProvider,
        ILogger<DailyRecommendOrchestrator>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(recommendClientProvider);
        ArgumentNullException.ThrowIfNull(customClientProvider);
        ArgumentNullException.ThrowIfNull(localRecServiceProvider);
        ArgumentNullException.ThrowIfNull(cacheStoreProvider);
        ArgumentNullException.ThrowIfNull(sessionManagerProvider);

        _recommendClientProvider = recommendClientProvider;
        _customClientProvider = customClientProvider;
        _localRecServiceProvider = localRecServiceProvider;
        _cacheStoreProvider = cacheStoreProvider;
        _sessionManagerProvider = sessionManagerProvider;
        _logger = logger ?? NullLogger<DailyRecommendOrchestrator>.Instance;
    }

    public static string[] BuildAvailableSourceKeys(IReadOnlySet<string>? availableCustomSources)
    {
        var platforms = new List<string>(CustomPlatformSources.Length);
        if (availableCustomSources != null)
        {
            foreach (var platform in CustomPlatformSources)
            {
                if (availableCustomSources.Contains(platform))
                    platforms.Add(platform);
            }
        }

        var hasAll = availableCustomSources != null && availableCustomSources.Contains("all");
        // 仅 1 个自定义平台有数据时隐藏冗余的「全部聚合」；>=2 个或仅存在聚合接口时才保留「全部聚合」。
        var includeAll = hasAll && platforms.Count != 1;

        var result = new List<string>(platforms.Count + (includeAll ? 2 : 1));
        if (includeAll)
            result.Add("all");

        foreach (var platform in platforms)
            result.Add(platform);

        result.Add("kugou");
        return [.. result];
    }

    public static string ResolvePreferredSource(
        IReadOnlyList<string> availableKeys,
        string? preferredSource,
        bool resolveToAvailable)
    {
        var normalized = CustomDailyRecommendClient.NormalizeSource(preferredSource);
        for (var i = 0; i < availableKeys.Count; i++)
        {
            if (string.Equals(availableKeys[i], normalized, StringComparison.Ordinal))
                return availableKeys[i];
        }

        if (resolveToAvailable && availableKeys.Count > 0)
            return availableKeys[0];

        return normalized;
    }

    public static string BuildSubscriptionKey(string? url, string? bearerToken) =>
        $"{(url ?? string.Empty).Trim()}|{(bearerToken ?? string.Empty).Trim()}";

    public static bool TryBuildCustomCacheKeys(
        string rawUrl,
        out Dictionary<string, string> cacheKeys)
    {
        cacheKeys = new Dictionary<string, string>(ProbeCustomSources.Length, StringComparer.Ordinal);
        try
        {
            foreach (var source in ProbeCustomSources)
                cacheKeys[source] = DailyRecommendCachePolicy.BuildCustomKey(rawUrl, source);
            return true;
        }
        catch (ArgumentException)
        {
            cacheKeys.Clear();
            return false;
        }
    }

    public static bool IsAfterDailyCutoff(DateTimeOffset localNow)
    {
        var cutoff = new DateTimeOffset(
            localNow.Year,
            localNow.Month,
            localNow.Day,
            DailyRecommendCachePolicy.DailyRefreshCutoff.Hour,
            DailyRecommendCachePolicy.DailyRefreshCutoff.Minute,
            0,
            localNow.Offset);
        return localNow >= cutoff;
    }

    public void InvalidateProbeSnapshot()
    {
        Interlocked.Increment(ref _probeGeneration);
        lock (_snapshotGate)
            _probeSnapshot = null;
    }

    public DailyRecommendSourceSyncResult SyncSettings(
        DailyRecommendSourceConfig? config,
        string currentSelectedSource,
        bool wasCustomEnabled,
        bool resetSelectedSource,
        DateTimeOffset? now = null)
    {
        var localRec = _localRecServiceProvider();
        var isLocalMode = config is { Enabled: true, IsLocalMode: true } && localRec != null;
        var enabled = isLocalMode
            ? localRec!.HasAnyBoundPlatform()
            : config is { Enabled: true } && !string.IsNullOrWhiteSpace(config.Url);

        if (!enabled)
        {
            InvalidateProbeSnapshot();
            return new DailyRecommendSourceSyncResult(
                IsCustomEnabled: false,
                AvailableSourceKeys: ["kugou"],
                SelectedSource: "kugou",
                ResolveToAvailable: true);
        }

        var subscriptionKey = isLocalMode
            ? $"local:{localRec!.BuildBoundSignature()}"
            : BuildSubscriptionKey(config!.Url, config.BearerToken);

        CustomSourceProbeSnapshot? currentSnapshot;
        bool subscriptionChanged;
        lock (_snapshotGate)
        {
            subscriptionChanged = _probeSnapshot != null
                                  && !string.Equals(_probeSnapshot.SubscriptionKey, subscriptionKey, StringComparison.Ordinal);
            if (subscriptionChanged)
            {
                Interlocked.Increment(ref _probeGeneration);
                _probeSnapshot = null;
            }

            currentSnapshot = _probeSnapshot;
        }

        var preferredSource = resetSelectedSource || !wasCustomEnabled || subscriptionChanged
            ? CustomDailyRecommendClient.NormalizeSource(config!.DefaultSource)
            : CustomDailyRecommendClient.NormalizeSource(currentSelectedSource);

        var localNow = now ?? DateTimeOffset.Now;
        if (currentSnapshot != null && IsProbeSnapshotFresh(currentSnapshot, localNow))
        {
            var snapshotKeys = BuildAvailableSourceKeys(currentSnapshot.AvailableCustomSources);
            return new DailyRecommendSourceSyncResult(
                IsCustomEnabled: true,
                AvailableSourceKeys: snapshotKeys,
                SelectedSource: ResolvePreferredSource(snapshotKeys, preferredSource, resolveToAvailable: true),
                ResolveToAvailable: true);
        }

        var cacheStore = _cacheStoreProvider();
        if (isLocalMode)
        {
            var localSources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in ProbeCustomSources)
            {
                if (cacheStore.TryGetFresh(LocalDailyRecommendService.BuildLocalCacheKey(source), out var cached) && cached != null)
                    localSources.Add(source);
            }

            if (localSources.Count == 0)
            {
                var bound = localRec!.GetBoundPlatforms();
                foreach (var platform in bound)
                    localSources.Add(platform);
                if (bound.Count > 1)
                    localSources.Add("all");
            }

            var localKeys = BuildAvailableSourceKeys(localSources);
            return new DailyRecommendSourceSyncResult(
                IsCustomEnabled: true,
                AvailableSourceKeys: localKeys,
                SelectedSource: ResolvePreferredSource(localKeys, preferredSource, resolveToAvailable: true),
                ResolveToAvailable: true);
        }

        if (TryBuildCustomCacheKeys(config!.Url, out var cacheKeys))
        {
            var cachedCustomSources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in ProbeCustomSources)
            {
                if (cacheStore.TryGetFresh(cacheKeys[source], out var cached) && cached != null)
                    cachedCustomSources.Add(source);
            }

            if (cachedCustomSources.Count > 0)
            {
                var cachedAvailable = BuildAvailableSourceKeys(cachedCustomSources);
                if (ContainsKey(cachedAvailable, preferredSource))
                {
                    return new DailyRecommendSourceSyncResult(
                        IsCustomEnabled: true,
                        AvailableSourceKeys: cachedAvailable,
                        SelectedSource: preferredSource,
                        ResolveToAvailable: false);
                }
            }
        }

        return new DailyRecommendSourceSyncResult(
            IsCustomEnabled: true,
            AvailableSourceKeys: ["kugou"],
            SelectedSource: preferredSource,
            ResolveToAvailable: false);
    }

    public async Task<DailyRecommendLoadResult> LoadAsync(
        DailyRecommendSourceConfig? config,
        string requestedSource,
        bool forceRefresh = false,
        bool probeAllCustomSources = true,
        DailyRecommendLoadCallbacks? callbacks = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedRequested = CustomDailyRecommendClient.NormalizeSource(requestedSource);
        var sessionManager = _sessionManagerProvider();
        var nativeCacheKey = DailyRecommendCachePolicy.BuildNativeKey(sessionManager.Session.UserId);
        var localRec = _localRecServiceProvider();

        var isLocalActive = config is { Enabled: true, IsLocalMode: true }
                            && localRec != null
                            && localRec.HasAnyBoundPlatform();
        if (isLocalActive)
        {
            return await LoadLocalAsync(
                localRec!,
                normalizedRequested,
                nativeCacheKey,
                forceRefresh,
                callbacks,
                cancellationToken);
        }

        var isRemoteActive = config is { Enabled: true, IsLocalMode: false }
                             && !string.IsNullOrWhiteSpace(config.Url);
        if (!isRemoteActive || !TryBuildCustomCacheKeys(config!.Url, out var customCacheKeys))
        {
            return await LoadNativeAsync(
                nativeCacheKey,
                forceRefresh,
                availableSourceKeys: ["kugou"],
                fellBackToNative: false,
                fallbackNotice: null,
                callbacks,
                cancellationToken);
        }

        if (!probeAllCustomSources)
        {
            return await LoadSingleModeRemoteAsync(
                config,
                normalizedRequested,
                customCacheKeys,
                nativeCacheKey,
                forceRefresh,
                callbacks,
                cancellationToken);
        }

        return await LoadProbedRemoteAsync(
            config,
            normalizedRequested,
            customCacheKeys,
            nativeCacheKey,
            forceRefresh,
            callbacks,
            cancellationToken);
    }

    private async Task<DailyRecommendLoadResult> LoadSingleModeRemoteAsync(
        DailyRecommendSourceConfig config,
        string requestedSource,
        IReadOnlyDictionary<string, string> customCacheKeys,
        string nativeCacheKey,
        bool forceRefresh,
        DailyRecommendLoadCallbacks? callbacks,
        CancellationToken cancellationToken)
    {
        if (requestedSource == "kugou")
        {
            return await LoadNativeAsync(
                nativeCacheKey,
                forceRefresh,
                availableSourceKeys: ["kugou"],
                fellBackToNative: false,
                fallbackNotice: null,
                callbacks,
                cancellationToken);
        }

        var cacheStore = _cacheStoreProvider();
        var customCacheKey = customCacheKeys[requestedSource];
        if (!forceRefresh && cacheStore.TryGetFresh(customCacheKey, out var cached) && cached != null)
        {
            return new DailyRecommendLoadResult(
                ResolvedSource: requestedSource,
                AvailableSourceKeys: [requestedSource, "kugou"],
                Response: cached.Response,
                Subtitle: cached.Subtitle,
                AppliedViaImmediateCache: false,
                FellBackToNative: false,
                FallbackNotice: null);
        }

        DailyRecommendFallbackNotice? fallbackNotice = null;
        try
        {
            var response = await _customClientProvider().FetchAsync(
                new CustomDailyRecommendOptions(config.Url, config.BearerToken, requestedSource),
                cancellationToken);
            if (response?.Songs is { Count: > 0 })
            {
                var subtitle = string.IsNullOrWhiteSpace(response.SubTitle)
                    ? DefaultCustomSubtitle
                    : response.SubTitle;
                cacheStore.Save(customCacheKey, subtitle, response);
                return new DailyRecommendLoadResult(
                    ResolvedSource: requestedSource,
                    AvailableSourceKeys: [requestedSource, "kugou"],
                    Response: response,
                    Subtitle: subtitle,
                    AppliedViaImmediateCache: false,
                    FellBackToNative: false,
                    FallbackNotice: null);
            }

            fallbackNotice = new DailyRecommendFallbackNotice(
                "自定义每日推荐",
                "自定义日推源返回空列表，已回退到酷狗原生推荐。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            fallbackNotice = new DailyRecommendFallbackNotice(
                "自定义每日推荐",
                $"获取自定义日推失败，已回退到酷狗原生推荐：{ex.Message}");
        }

        return await LoadNativeAsync(
            nativeCacheKey,
            forceRefresh,
            availableSourceKeys: ["kugou"],
            fellBackToNative: true,
            fallbackNotice: fallbackNotice,
            callbacks,
            cancellationToken);
    }

    private async Task<DailyRecommendLoadResult> LoadProbedRemoteAsync(
        DailyRecommendSourceConfig config,
        string requestedSource,
        IReadOnlyDictionary<string, string> customCacheKeys,
        string nativeCacheKey,
        bool forceRefresh,
        DailyRecommendLoadCallbacks? callbacks,
        CancellationToken cancellationToken)
    {
        var cacheStore = _cacheStoreProvider();
        var subscriptionKey = BuildSubscriptionKey(config.Url, config.BearerToken);
        var now = DateTimeOffset.Now;

        CustomSourceProbeSnapshot? currentSnapshot;
        lock (_snapshotGate)
            currentSnapshot = _probeSnapshot;

        var snapshotFresh = !forceRefresh
                            && currentSnapshot != null
                            && string.Equals(currentSnapshot.SubscriptionKey, subscriptionKey, StringComparison.Ordinal)
                            && IsProbeSnapshotFresh(currentSnapshot, now);

        if (snapshotFresh)
        {
            var availableKeys = BuildAvailableSourceKeys(currentSnapshot!.AvailableCustomSources);
            if (requestedSource == "kugou")
            {
                return await LoadNativeAsync(
                    nativeCacheKey,
                    forceRefresh: false,
                    availableSourceKeys: availableKeys,
                    fellBackToNative: false,
                    fallbackNotice: null,
                    callbacks,
                    cancellationToken);
            }

            var sourceCacheKey = customCacheKeys[requestedSource];
            if (cacheStore.TryGetFresh(sourceCacheKey, out var cached) && cached != null)
            {
                _logger.LogInformation("命中每日推荐本地缓存。key={CacheKey}, count={Count}", sourceCacheKey, cached.Response.Songs.Count);
                return new DailyRecommendLoadResult(
                    ResolvedSource: requestedSource,
                    AvailableSourceKeys: availableKeys,
                    Response: cached.Response,
                    Subtitle: cached.Subtitle,
                    AppliedViaImmediateCache: false,
                    FellBackToNative: false,
                    FallbackNotice: null);
            }

            return await LoadSingleCustomSourceOrFallbackAsync(
                config,
                subscriptionKey,
                requestedSource,
                sourceCacheKey,
                nativeCacheKey,
                callbacks,
                cancellationToken);
        }

        var cachedEntries = new Dictionary<string, DailyRecommendCacheEntry>(StringComparer.Ordinal);
        if (!forceRefresh)
        {
            foreach (var source in ProbeCustomSources)
            {
                if (cacheStore.TryGetFresh(customCacheKeys[source], out var entry) && entry != null)
                    cachedEntries[source] = entry;
            }
        }

        var showedImmediateCache = false;
        DailyRecommendResponse? immediateResponse = null;
        var immediateSubtitle = DefaultNativeSubtitle;
        if (!forceRefresh)
        {
            if (requestedSource == "kugou"
                && cacheStore.TryGetFresh(nativeCacheKey, out var nativeCached)
                && nativeCached != null)
            {
                immediateResponse = nativeCached.Response;
                immediateSubtitle = nativeCached.Subtitle;
                if (callbacks?.OnImmediateDataAsync != null)
                    await callbacks.OnImmediateDataAsync(nativeCached.Response, nativeCached.Subtitle);
                showedImmediateCache = true;
            }
            else if (requestedSource != "kugou" && cachedEntries.TryGetValue(requestedSource, out var cachedTarget))
            {
                immediateResponse = cachedTarget.Response;
                immediateSubtitle = cachedTarget.Subtitle;
                if (callbacks?.OnImmediateDataAsync != null)
                    await callbacks.OnImmediateDataAsync(cachedTarget.Response, cachedTarget.Subtitle);
                showedImmediateCache = true;
            }
        }

        var sourcesToProbe = ProbeCustomSources
            .AsValueEnumerable()
            .Where(source => !cachedEntries.ContainsKey(source))
            .ToArray();

        if (sourcesToProbe.Length == 0)
        {
            var cachedAvailableKeys = new HashSet<string>(cachedEntries.Keys, StringComparer.Ordinal);
            var (resolvedSource, availableKeys) = await CommitProbeSnapshotAsync(
                subscriptionKey,
                now,
                cachedAvailableKeys,
                preferredSource: requestedSource,
                callbacks);

            if (showedImmediateCache && resolvedSource == requestedSource)
            {
                return new DailyRecommendLoadResult(
                    ResolvedSource: resolvedSource,
                    AvailableSourceKeys: availableKeys,
                    Response: immediateResponse,
                    Subtitle: immediateSubtitle,
                    AppliedViaImmediateCache: true,
                    FellBackToNative: false,
                    FallbackNotice: null);
            }

            return await ResolveAfterProbeAsync(
                resolvedSource,
                availableKeys,
                cachedEntries,
                nativeCacheKey,
                forceRefresh: false,
                fellBackToNative: false,
                firstError: null,
                callbacks,
                cancellationToken);
        }

        var probeGeneration = Interlocked.Increment(ref _probeGeneration);
        Task<DailyRecommendLoadResult>? nativeLoadTask = null;

        if (requestedSource == "kugou" && !showedImmediateCache)
        {
            nativeLoadTask = LoadNativeAsync(
                nativeCacheKey,
                forceRefresh,
                availableSourceKeys: ["kugou"],
                fellBackToNative: false,
                fallbackNotice: null,
                callbacks,
                cancellationToken);
        }
        else if (!showedImmediateCache)
        {
            callbacks?.OnLoadingStateChanged?.Invoke(true, null);
        }

        try
        {
            _logger.LogInformation("正在探测自定义每日推荐可用分源... targets={Targets}, force={Force}",
                string.Join(",", sourcesToProbe), forceRefresh);

            var probeTasks = new Task<CustomSourceProbeOutcome>[sourcesToProbe.Length];
            for (var i = 0; i < sourcesToProbe.Length; i++)
            {
                var source = sourcesToProbe[i];
                probeTasks[i] = ProbeSingleCustomSourceAsync(config, source, customCacheKeys[source], cancellationToken);
            }

            await Task.WhenAll(probeTasks);

            cancellationToken.ThrowIfCancellationRequested();
            if (probeGeneration != Volatile.Read(ref _probeGeneration))
                throw new OperationCanceledException(cancellationToken);

            var availableSet = new HashSet<string>(cachedEntries.Keys, StringComparer.Ordinal);
            Exception? firstError = null;
            foreach (var task in probeTasks)
            {
                var outcome = task.Result;
                if (outcome.IsAvailable && outcome.Response != null)
                {
                    availableSet.Add(outcome.SourceKey);
                    cachedEntries[outcome.SourceKey] = DailyRecommendCachePolicy.CreateEntry(
                        outcome.Subtitle, outcome.Response, now);
                }
                else if (outcome.Error != null && firstError == null)
                {
                    firstError = outcome.Error;
                }
            }

            var preferredAfterProbe = callbacks?.GetCurrentSelectedSource != null
                ? CustomDailyRecommendClient.NormalizeSource(callbacks.GetCurrentSelectedSource())
                : requestedSource;

            var (resolvedSource, availableKeys) = await CommitProbeSnapshotAsync(
                subscriptionKey,
                now,
                availableSet,
                preferredSource: preferredAfterProbe,
                callbacks);

            if (nativeLoadTask != null)
            {
                var nativeResult = await nativeLoadTask;
                return nativeResult with
                {
                    ResolvedSource = resolvedSource,
                    AvailableSourceKeys = availableKeys
                };
            }

            if (showedImmediateCache && resolvedSource == requestedSource)
            {
                return new DailyRecommendLoadResult(
                    ResolvedSource: resolvedSource,
                    AvailableSourceKeys: availableKeys,
                    Response: immediateResponse,
                    Subtitle: immediateSubtitle,
                    AppliedViaImmediateCache: true,
                    FellBackToNative: false,
                    FallbackNotice: null);
            }

            var fellBackToNative = requestedSource != "kugou" && resolvedSource == "kugou";
            return await ResolveAfterProbeAsync(
                resolvedSource,
                availableKeys,
                cachedEntries,
                nativeCacheKey,
                forceRefresh,
                fellBackToNative,
                firstError,
                callbacks,
                cancellationToken);
        }
        finally
        {
            if (nativeLoadTask != null && !nativeLoadTask.IsCompleted)
            {
                try
                {
                    await nativeLoadTask;
                }
                catch
                {
                }
            }
        }
    }

    private async Task<DailyRecommendLoadResult> LoadLocalAsync(
        LocalDailyRecommendService localRec,
        string requestedSource,
        string nativeCacheKey,
        bool forceRefresh,
        DailyRecommendLoadCallbacks? callbacks,
        CancellationToken cancellationToken)
    {
        var cacheStore = _cacheStoreProvider();
        var subscriptionKey = $"local:{localRec.BuildBoundSignature()}";
        var now = DateTimeOffset.Now;

        if (requestedSource == "kugou" && !forceRefresh)
        {
            return await LoadNativeAsync(
                nativeCacheKey,
                forceRefresh: false,
                availableSourceKeys: BuildAvailableSourceKeys(null),
                fellBackToNative: false,
                fallbackNotice: null,
                callbacks,
                cancellationToken);
        }

        if (!forceRefresh)
        {
            var cachedEntries = new Dictionary<string, DailyRecommendCacheEntry>(StringComparer.Ordinal);
            foreach (var source in ProbeCustomSources)
            {
                if (cacheStore.TryGetFresh(LocalDailyRecommendService.BuildLocalCacheKey(source), out var entry) && entry != null)
                    cachedEntries[source] = entry;
            }

            if (cachedEntries.Count > 0)
            {
                var (resolved, availableKeys) = await CommitProbeSnapshotAsync(
                    subscriptionKey,
                    now,
                    new HashSet<string>(cachedEntries.Keys, StringComparer.Ordinal),
                    preferredSource: requestedSource,
                    callbacks);

                if (resolved != "kugou" && cachedEntries.TryGetValue(resolved, out var targetEntry))
                {
                    _logger.LogInformation("命中本地直连日推缓存。source={Source}, count={Count}", resolved, targetEntry.Response.Songs.Count);
                    return new DailyRecommendLoadResult(
                        ResolvedSource: resolved,
                        AvailableSourceKeys: availableKeys,
                        Response: targetEntry.Response,
                        Subtitle: targetEntry.Subtitle,
                        AppliedViaImmediateCache: false,
                        FellBackToNative: false,
                        FallbackNotice: null);
                }
            }
        }

        var probeGeneration = Interlocked.Increment(ref _probeGeneration);
        callbacks?.OnLoadingStateChanged?.Invoke(true, "正在拉取各平台今日推荐...");

        try
        {
            var result = await localRec.SyncAsync(
                onProgress: progress =>
                {
                    if (progress.IsFinal || cancellationToken.IsCancellationRequested || callbacks?.OnStreamingProgress == null)
                        return;

                    var activeTab = callbacks.GetCurrentSelectedSource != null
                        ? CustomDailyRecommendClient.NormalizeSource(callbacks.GetCurrentSelectedSource())
                        : requestedSource;
                    if (activeTab == "kugou")
                        return;

                    DailyRecommendResponse? resp = null;
                    string? sub = null;
                    if (progress.PartialResponses.TryGetValue(activeTab, out var exact))
                    {
                        resp = exact;
                        progress.PartialSubtitles.TryGetValue(activeTab, out sub);
                    }
                    else if (progress.PartialResponses.TryGetValue("all", out var allResp))
                    {
                        resp = allResp;
                        progress.PartialSubtitles.TryGetValue("all", out sub);
                    }
                    else
                    {
                        foreach (var kv in progress.PartialResponses)
                        {
                            if (kv.Value != null)
                            {
                                resp = kv.Value;
                                progress.PartialSubtitles.TryGetValue(kv.Key, out sub);
                                break;
                            }
                        }
                    }

                    if (resp?.Songs is { Count: > 0 })
                    {
                        callbacks.OnStreamingProgress(
                            resp,
                            string.IsNullOrWhiteSpace(sub) ? resp.SubTitle : sub);
                    }
                },
                useMatchCache: true,
                ct: cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (probeGeneration != Volatile.Read(ref _probeGeneration))
                throw new OperationCanceledException(cancellationToken);

            var availableSet = new HashSet<string>(result.Responses.Keys, StringComparer.Ordinal);
            var preferredAfterSync = callbacks?.GetCurrentSelectedSource != null
                ? CustomDailyRecommendClient.NormalizeSource(callbacks.GetCurrentSelectedSource())
                : requestedSource;

            var (resolvedSource, availableKeys) = await CommitProbeSnapshotAsync(
                subscriptionKey,
                DateTimeOffset.Now,
                availableSet,
                preferredSource: preferredAfterSync,
                callbacks);

            if (resolvedSource != "kugou" && result.Responses.TryGetValue(resolvedSource, out var finalResp))
            {
                var finalSub = result.Subtitles.TryGetValue(resolvedSource, out var s) && !string.IsNullOrWhiteSpace(s)
                    ? s
                    : finalResp.SubTitle;
                return new DailyRecommendLoadResult(
                    ResolvedSource: resolvedSource,
                    AvailableSourceKeys: availableKeys,
                    Response: finalResp,
                    Subtitle: finalSub,
                    AppliedViaImmediateCache: false,
                    FellBackToNative: false,
                    FallbackNotice: null);
            }

            DailyRecommendFallbackNotice? fallbackNotice = null;
            if (requestedSource != "kugou")
            {
                string errMsg;
                if (result.Errors.Count > 0)
                {
                    var parts = new List<string>(result.Errors.Count);
                    foreach (var kv in result.Errors)
                        parts.Add($"{kv.Key}: {kv.Value}");
                    errMsg = string.Join("；", parts);
                }
                else
                {
                    errMsg = "已绑定的平台暂未获取到可匹配歌曲";
                }

                fallbackNotice = new DailyRecommendFallbackNotice(
                    "多平台每日推荐",
                    $"{errMsg}，已回退酷狗原生推荐");
            }

            return await LoadNativeAsync(
                nativeCacheKey,
                forceRefresh: false,
                availableSourceKeys: availableKeys,
                fellBackToNative: requestedSource != "kugou",
                fallbackNotice: fallbackNotice,
                callbacks,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "本地直连每日推荐同步失败");
            var fallbackNotice = new DailyRecommendFallbackNotice(
                "多平台每日推荐",
                $"同步失败，已回退酷狗原生：{ex.Message}");
            return await LoadNativeAsync(
                nativeCacheKey,
                forceRefresh: false,
                availableSourceKeys: ["kugou"],
                fellBackToNative: true,
                fallbackNotice: fallbackNotice,
                callbacks,
                cancellationToken,
                error: ex);
        }
    }

    private async Task<DailyRecommendLoadResult> LoadSingleCustomSourceOrFallbackAsync(
        DailyRecommendSourceConfig config,
        string subscriptionKey,
        string sourceKey,
        string sourceCacheKey,
        string nativeCacheKey,
        DailyRecommendLoadCallbacks? callbacks,
        CancellationToken cancellationToken)
    {
        callbacks?.OnLoadingStateChanged?.Invoke(true, null);

        var outcome = await ProbeSingleCustomSourceAsync(config, sourceKey, sourceCacheKey, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (outcome.IsAvailable && outcome.Response != null)
        {
            CustomSourceProbeSnapshot? current;
            lock (_snapshotGate)
                current = _probeSnapshot;
            var availableKeys = current != null
                ? BuildAvailableSourceKeys(current.AvailableCustomSources)
                : BuildAvailableSourceKeys(new HashSet<string>(StringComparer.Ordinal) { sourceKey });

            return new DailyRecommendLoadResult(
                ResolvedSource: sourceKey,
                AvailableSourceKeys: availableKeys,
                Response: outcome.Response,
                Subtitle: outcome.Subtitle,
                AppliedViaImmediateCache: false,
                FellBackToNative: false,
                FallbackNotice: null);
        }

        string[] nextAvailableKeys = ["kugou"];
        CustomSourceProbeSnapshot? snapshot;
        lock (_snapshotGate)
            snapshot = _probeSnapshot;

        if (snapshot != null && string.Equals(snapshot.SubscriptionKey, subscriptionKey, StringComparison.Ordinal))
        {
            var updated = new HashSet<string>(snapshot.AvailableCustomSources, StringComparer.Ordinal);
            updated.Remove(sourceKey);
            var (resolvedSource, availableKeys) = await CommitProbeSnapshotAsync(
                subscriptionKey,
                DateTimeOffset.Now,
                updated,
                preferredSource: sourceKey,
                callbacks);
            nextAvailableKeys = availableKeys;

            if (resolvedSource != "kugou"
                && TryBuildCustomCacheKeys(config.Url, out var keys)
                && _cacheStoreProvider().TryGetFresh(keys[resolvedSource], out var fallbackCached)
                && fallbackCached != null)
            {
                return new DailyRecommendLoadResult(
                    ResolvedSource: resolvedSource,
                    AvailableSourceKeys: availableKeys,
                    Response: fallbackCached.Response,
                    Subtitle: fallbackCached.Subtitle,
                    AppliedViaImmediateCache: false,
                    FellBackToNative: false,
                    FallbackNotice: null);
            }
        }

        var notice = outcome.Error != null
            ? new DailyRecommendFallbackNotice("自定义每日推荐", $"请求失败，已回退酷狗原生：{outcome.Error.Message}")
            : new DailyRecommendFallbackNotice("自定义每日推荐", "当前来源暂无数据，已回退到酷狗原生推荐");

        return await LoadNativeAsync(
            nativeCacheKey,
            forceRefresh: false,
            availableSourceKeys: nextAvailableKeys,
            fellBackToNative: true,
            fallbackNotice: notice,
            callbacks,
            cancellationToken,
            error: outcome.Error);
    }

    private async Task<DailyRecommendLoadResult> ResolveAfterProbeAsync(
        string resolvedSource,
        string[] availableKeys,
        IReadOnlyDictionary<string, DailyRecommendCacheEntry> resolvedCustomEntries,
        string nativeCacheKey,
        bool forceRefresh,
        bool fellBackToNative,
        Exception? firstError,
        DailyRecommendLoadCallbacks? callbacks,
        CancellationToken cancellationToken)
    {
        if (resolvedSource != "kugou" && resolvedCustomEntries.TryGetValue(resolvedSource, out var customEntry))
        {
            return new DailyRecommendLoadResult(
                ResolvedSource: resolvedSource,
                AvailableSourceKeys: availableKeys,
                Response: customEntry.Response,
                Subtitle: customEntry.Subtitle,
                AppliedViaImmediateCache: false,
                FellBackToNative: false,
                FallbackNotice: null);
        }

        DailyRecommendFallbackNotice? notice = null;
        if (fellBackToNative)
        {
            notice = firstError != null
                ? new DailyRecommendFallbackNotice("自定义每日推荐", $"请求失败，已回退酷狗原生：{firstError.Message}")
                : new DailyRecommendFallbackNotice("自定义每日推荐", "自定义来源暂无可用数据，已回退到酷狗原生推荐");
        }

        return await LoadNativeAsync(
            nativeCacheKey,
            forceRefresh,
            availableSourceKeys: availableKeys,
            fellBackToNative: fellBackToNative,
            fallbackNotice: notice,
            callbacks,
            cancellationToken,
            error: firstError);
    }

    private async Task<DailyRecommendLoadResult> LoadNativeAsync(
        string nativeCacheKey,
        bool forceRefresh,
        string[] availableSourceKeys,
        bool fellBackToNative,
        DailyRecommendFallbackNotice? fallbackNotice,
        DailyRecommendLoadCallbacks? callbacks,
        CancellationToken cancellationToken,
        Exception? error = null)
    {
        var cacheStore = _cacheStoreProvider();
        if (!forceRefresh && cacheStore.TryGetFresh(nativeCacheKey, out var cached) && cached != null)
        {
            _logger.LogInformation("命中每日推荐本地缓存。key={CacheKey}, count={Count}", nativeCacheKey, cached.Response.Songs.Count);
            return new DailyRecommendLoadResult(
                ResolvedSource: "kugou",
                AvailableSourceKeys: availableSourceKeys,
                Response: cached.Response,
                Subtitle: cached.Subtitle,
                AppliedViaImmediateCache: false,
                FellBackToNative: fellBackToNative,
                FallbackNotice: fallbackNotice,
                Error: error);
        }

        _logger.LogInformation("正在获取酷狗原生每日推荐... force={Force}", forceRefresh);
        callbacks?.OnLoadingStateChanged?.Invoke(true, null);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await _recommendClientProvider().GetRecommendedSongsAsync();
            if (response?.Songs is { Count: > 0 })
                cacheStore.Save(nativeCacheKey, DefaultNativeSubtitle, response);

            return new DailyRecommendLoadResult(
                ResolvedSource: "kugou",
                AvailableSourceKeys: availableSourceKeys,
                Response: response,
                Subtitle: DefaultNativeSubtitle,
                AppliedViaImmediateCache: false,
                FellBackToNative: fellBackToNative,
                FallbackNotice: fallbackNotice,
                Error: error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取每日推荐失败");
            return new DailyRecommendLoadResult(
                ResolvedSource: "kugou",
                AvailableSourceKeys: availableSourceKeys,
                Response: null,
                Subtitle: DefaultNativeSubtitle,
                AppliedViaImmediateCache: false,
                FellBackToNative: fellBackToNative,
                FallbackNotice: fallbackNotice,
                Error: ex);
        }
    }

    private async Task<CustomSourceProbeOutcome> ProbeSingleCustomSourceAsync(
        DailyRecommendSourceConfig config,
        string sourceKey,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        var cacheStore = _cacheStoreProvider();
        try
        {
            var response = await _customClientProvider().FetchAsync(
                new CustomDailyRecommendOptions(config.Url, config.BearerToken, sourceKey),
                cancellationToken);

            if (response?.Songs is { Count: > 0 })
            {
                var subtitle = string.IsNullOrWhiteSpace(response.SubTitle)
                    ? DefaultCustomSubtitle
                    : response.SubTitle;
                cacheStore.Save(cacheKey, subtitle, response);
                return new CustomSourceProbeOutcome(sourceKey, response, subtitle, true, null);
            }

            cacheStore.Remove(cacheKey);
            return new CustomSourceProbeOutcome(sourceKey, null, DefaultNativeSubtitle, false, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            cacheStore.Remove(cacheKey);
            _logger.LogInformation("自定义日推分源不存在（HTTP 404），已隐藏。source={Source}", sourceKey);
            return new CustomSourceProbeOutcome(sourceKey, null, DefaultNativeSubtitle, false, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "探测自定义日推分源失败。source={Source}", sourceKey);
            return new CustomSourceProbeOutcome(sourceKey, null, DefaultNativeSubtitle, false, ex);
        }
    }

    private async Task<(string ResolvedSource, string[] AvailableKeys)> CommitProbeSnapshotAsync(
        string subscriptionKey,
        DateTimeOffset now,
        HashSet<string> availableCustomSources,
        string preferredSource,
        DailyRecommendLoadCallbacks? callbacks)
    {
        var snapshot = new CustomSourceProbeSnapshot(
            subscriptionKey,
            now.ToString("yyyyMMdd"),
            IsAfterDailyCutoff(now),
            availableCustomSources);
        lock (_snapshotGate)
            _probeSnapshot = snapshot;

        var nextKeys = BuildAvailableSourceKeys(availableCustomSources);
        if (callbacks?.OnAvailableSourcesResolvedAsync != null)
        {
            var resolved = await callbacks.OnAvailableSourcesResolvedAsync(nextKeys, preferredSource, true);
            return (CustomDailyRecommendClient.NormalizeSource(resolved), nextKeys);
        }

        return (ResolvePreferredSource(nextKeys, preferredSource, resolveToAvailable: true), nextKeys);
    }

    private static bool IsProbeSnapshotFresh(CustomSourceProbeSnapshot snapshot, DateTimeOffset localNow)
    {
        if (!string.Equals(snapshot.LocalDate, localNow.ToString("yyyyMMdd"), StringComparison.Ordinal))
            return false;

        if (!snapshot.AfterCutoff && IsAfterDailyCutoff(localNow))
            return false;

        return true;
    }

    private static bool ContainsKey(IReadOnlyList<string> keys, string target)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            if (string.Equals(keys[i], target, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
