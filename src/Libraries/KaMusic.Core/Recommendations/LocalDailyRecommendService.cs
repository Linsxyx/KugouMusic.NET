using KaMusic.Core.Contracts;
using KaMusic.Core.Storage;
using KaMusic.LocalRec;
using KaMusic.LocalRec.Matching;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Pipeline;
using KaMusic.LocalRec.Sources;
using KaMusic.LocalRec.Storage;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.Recommendations;

internal sealed class SqliteLocalRecKeyValueStore(SqliteKvStore kvStore) : ILocalRecKeyValueStore
{
    public string? Load(string scope, string key) => kvStore.LoadValue(scope, key);
    public void Save(string scope, string key, string value) => kvStore.SaveValue(scope, key, value);
    public void Delete(string scope, string key) => kvStore.DeleteValue(scope, key);
}

/// <summary>
///     本地多平台每日推荐服务（聚合 KaMusic.LocalRec、实例化 SQLite KV、日推缓存与酷狗搜索匹配器）。
/// </summary>
public sealed class LocalDailyRecommendService
{
    private static readonly string[] AllLocalSources = ["all", LocalRecPlatforms.Netease, LocalRecPlatforms.QqMusic, LocalRecPlatforms.YtMusic];

    private readonly LocalRecStore _store;
    private readonly NeteaseLocalSource _netease;
    private readonly QqMusicLocalSource _qqMusic;
    private readonly YtMusicLocalSource _ytMusic;
    private readonly NeteaseHeartbeatSessionBuffer _heartbeatBuffer;
    private readonly LocalDailyRecommendEngine _engine;
    private readonly DailyRecommendCacheService _dailyCache;
    private readonly ICorePreferences _preferences;
    private readonly ILogger<LocalDailyRecommendService> _logger;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private int _warmupStarted;

    public LocalDailyRecommendService(
        SearchClient searchClient,
        IHttpClientFactory httpClientFactory,
        DailyRecommendCacheService dailyCache,
        ILogger<LocalDailyRecommendService>? logger = null,
        SqliteKvStore? kvStore = null,
        ICorePreferences? preferences = null)
        : this(
            new SqliteLocalRecKeyValueStore(kvStore ?? SqliteKvStore.Default),
            (keyword, pageSize, _) => searchClient.SearchRawAsync(keyword, page: 1, pageSize: pageSize, type: "song"),
            () => httpClientFactory.CreateClient(nameof(LocalDailyRecommendService)),
            dailyCache,
            logger ?? NullLogger<LocalDailyRecommendService>.Instance,
            heartbeatClient: null,
            preferences: preferences)
    {
    }

    internal LocalDailyRecommendService(
        ILocalRecKeyValueStore kvStore,
        KugouRawSearchDelegate searchRawAsync,
        Func<HttpClient> httpClientFactory,
        DailyRecommendCacheService dailyCache,
        ILogger<LocalDailyRecommendService> logger,
        INeteaseHeartbeatClient? heartbeatClient = null,
        ICorePreferences? preferences = null)
    {
        _store = new LocalRecStore(kvStore);
        _dailyCache = dailyCache;
        _preferences = preferences ?? NullCorePreferences.Instance;
        _logger = logger;

        _netease = new NeteaseLocalSource(httpClientFactory);
        _qqMusic = new QqMusicLocalSource(httpClientFactory, onCredentialRefreshed: _store.SaveCredential);
        _ytMusic = new YtMusicLocalSource(httpClientFactory);

        var matcher = new KugouLocalTrackMatcher(searchRawAsync, _store);
        _heartbeatBuffer = new NeteaseHeartbeatSessionBuffer(heartbeatClient ?? _netease, matcher);
        _engine = new LocalDailyRecommendEngine(
            _store,
            [_netease, _qqMusic, _ytMusic],
            matcher);
    }

    internal LocalRecStore Store => _store;

    public static string BuildLocalCacheKey(string sourceKey) =>
        $"local:{CustomDailyRecommendClient.NormalizeSource(sourceKey)}";

    public List<PlatformAuthStatus> GetAllStatuses() => _store.GetAllStatuses();

    public List<string> GetBoundPlatforms()
    {
        var bound = new List<string>(3);
        foreach (var status in _store.GetAllStatuses())
        {
            if (status.IsBound)
                bound.Add(status.Platform);
        }

        return bound;
    }

    public bool HasAnyBoundPlatform() => GetBoundPlatforms().Count > 0;

    public bool IsNeteaseBound()
    {
        var cred = _store.GetCredential(LocalRecPlatforms.Netease);
        return cred != null && !string.IsNullOrWhiteSpace(cred.RawSecret);
    }

    public long GetNeteaseCredentialVersion()
    {
        var cred = _store.GetCredential(LocalRecPlatforms.Netease);
        if (cred == null || string.IsNullOrWhiteSpace(cred.RawSecret))
            return 0;

        return cred.UpdatedAtUnix > 0 ? cred.UpdatedAtUnix : 1;
    }

    public Task<List<DailyRecommendSong>> FetchNeteaseHeartbeatBatchAsync(
        bool freshOnly,
        int count = 5,
        bool forceNewSeed = false,
        CancellationToken ct = default)
    {
        var cred = _store.GetCredential(LocalRecPlatforms.Netease);
        if (cred == null || string.IsNullOrWhiteSpace(cred.RawSecret))
            throw new InvalidOperationException("尚未绑定网易云账号，请先在设置中绑定网易云音乐");

        return _heartbeatBuffer.NextMatchedBatchAsync(cred, freshOnly, count, forceNewSeed, ct);
    }

    public void MarkNeteaseHeartbeatDisliked(string? sourceId, string? kugouHash) =>
        _heartbeatBuffer.MarkDisliked(sourceId, kugouHash);

    public void ResetNeteaseHeartbeatBuffer() => _heartbeatBuffer.Reset();

    public string BuildBoundSignature()
    {
        var statuses = _store.GetAllStatuses();
        return string.Join("|", statuses.Where(static s => s.IsBound).Select(static s => $"{s.Platform}:{s.UpdatedAtUnix}"));
    }

    public Task<QrLoginSession> StartNeteaseQrAsync(CancellationToken ct = default) =>
        _netease.CreateQrSessionAsync(ct);

    public async Task<QrPollResult> PollNeteaseQrAsync(QrLoginSession session, CancellationToken ct = default)
    {
        var result = await _netease.PollQrSessionAsync(session, ct);
        if (result.State == QrPollState.Confirmed && result.Credential != null)
        {
            _store.SaveCredential(result.Credential);
            ResetNeteaseHeartbeatBuffer();
            EvictLocalDailyCaches();
        }

        return result;
    }

    public Task<QrLoginSession> StartQqWeChatQrAsync(CancellationToken ct = default) =>
        _qqMusic.CreateWeChatQrSessionAsync(ct);

    public Task<QrLoginSession> StartQqQrAsync(CancellationToken ct = default) =>
        _qqMusic.CreateQqQrSessionAsync(ct);

    public async Task<QrPollResult> PollQqQrAsync(QrLoginSession session, CancellationToken ct = default)
    {
        var result = await _qqMusic.PollQrSessionAsync(session, ct);
        if (result.State == QrPollState.Confirmed && result.Credential != null)
        {
            _store.SaveCredential(result.Credential);
            ResetNeteaseHeartbeatBuffer();
            EvictLocalDailyCaches();
        }

        return result;
    }

    public async Task<CredentialVerifyResult> BindByRawCredentialAsync(
        string platform,
        string rawInput,
        CancellationToken ct = default)
    {
        var norm = LocalRecPlatforms.Normalize(platform);
        ILocalRecommendSource? source = norm switch
        {
            LocalRecPlatforms.Netease => _netease,
            LocalRecPlatforms.QqMusic => _qqMusic,
            LocalRecPlatforms.YtMusic => _ytMusic,
            _ => null
        };

        if (source == null)
            return new CredentialVerifyResult(false, string.Empty, $"不支持的平台：{platform}", null);

        var verify = await source.VerifyCredentialAsync(rawInput, ct);
        if (verify.Ok && verify.NormalizedCredential != null)
        {
            _store.SaveCredential(verify.NormalizedCredential);
            if (norm == LocalRecPlatforms.Netease)
                ResetNeteaseHeartbeatBuffer();
            EvictLocalDailyCaches();
        }

        return verify;
    }

    public void UnbindPlatform(string platform)
    {
        var norm = LocalRecPlatforms.Normalize(platform);
        if (string.IsNullOrEmpty(norm))
            return;

        _store.DeleteCredential(norm);
        if (norm == LocalRecPlatforms.Netease)
            ResetNeteaseHeartbeatBuffer();
        _dailyCache.Remove(BuildLocalCacheKey(norm));
        _dailyCache.Remove(BuildLocalCacheKey("all"));
    }

    public void EvictLocalDailyCaches()
    {
        foreach (var src in AllLocalSources)
            _dailyCache.Remove(BuildLocalCacheKey(src));
    }

    public async Task<LocalRecSyncResult> SyncAsync(
        Action<LocalRecProgress>? onProgress = null,
        bool useMatchCache = true,
        CancellationToken ct = default)
    {
        await _syncGate.WaitAsync(ct);
        try
        {
            var result = await _engine.SyncAsync(onProgress, useMatchCache, ct: ct);

            foreach (var source in AllLocalSources)
            {
                var cacheKey = BuildLocalCacheKey(source);
                if (result.Responses.TryGetValue(source, out var resp) && resp.Songs.Count > 0)
                {
                    var sub = result.Subtitles.TryGetValue(source, out var s) && !string.IsNullOrWhiteSpace(s)
                        ? s
                        : resp.SubTitle;
                    _dailyCache.Save(cacheKey, sub, resp);
                }
                else
                {
                    _dailyCache.Remove(cacheKey);
                }
            }

            if (result.Errors.Count > 0)
            {
                foreach (var (plat, err) in result.Errors)
                    _logger.LogWarning("本地日推平台同步异常 platform={Platform}: {Error}", plat, err);
            }

            _logger.LogInformation(
                "本地日推同步完成 active={Active}, elapsed={Elapsed}s",
                string.Join(",", result.ActivePlatforms),
                result.ElapsedSeconds);

            return result;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>
    ///     Non-blocking background warmup when local mode is enabled and today's cache is not yet warm.
    /// </summary>
    public void TriggerBackgroundWarmupIfNeeded()
    {
        if (!_preferences.IsLocalDailyRecommendEnabled)
            return;

        var bound = GetBoundPlatforms();
        if (bound.Count == 0)
            return;

        var checkKey = bound.Count > 1 ? BuildLocalCacheKey("all") : BuildLocalCacheKey(bound[0]);
        if (_dailyCache.TryGetFresh(checkKey, out _))
            return;

        if (Interlocked.CompareExchange(ref _warmupStarted, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await SyncAsync(onProgress: null, useMatchCache: true, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "后台预热本地每日推荐失败");
            }
            finally
            {
                Volatile.Write(ref _warmupStarted, 0);
            }
        });
    }
}
