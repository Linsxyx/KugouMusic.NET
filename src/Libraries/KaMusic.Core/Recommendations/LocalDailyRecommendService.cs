using KaMusic.Core.Auth;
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
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.Recommendations;

internal sealed class SqliteLocalRecKeyValueStore(SqliteKvStore kvStore, CoreStorageContext? storage = null) : ILocalRecKeyValueStore
{
    private readonly CoreStorageContext? _storage =
        storage ?? (ReferenceEquals(kvStore, SqliteKvStore.Default) ? CoreStorageContext.Default : null);

    public string? Load(string scope, string key) => kvStore.LoadValue(scope, key);
    public void Save(string scope, string key, string value) => kvStore.SaveValue(scope, key, value);
    public void Delete(string scope, string key) => kvStore.DeleteValue(scope, key);

    public void SaveBatch(string scope, IReadOnlyList<KeyValuePair<string, string>> entries)
    {
        if (entries.Count == 0)
            return;

        if (_storage == null)
        {
            foreach (var entry in entries)
                kvStore.SaveValue(scope, entry.Key, entry.Value);
            return;
        }

        _storage.EnsureDatabaseCreated();
        using var connection = _storage.CreateConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO kv_store (scope, key, value, updated_at)
            VALUES ($scope, $key, $value, $updatedAt)
            ON CONFLICT(scope, key) DO UPDATE SET
                value = excluded.value,
                updated_at = excluded.updated_at;
            """;
        var pScope = command.Parameters.Add("$scope", SqliteType.Text);
        var pKey = command.Parameters.Add("$key", SqliteType.Text);
        var pValue = command.Parameters.Add("$value", SqliteType.Text);
        var pUpdatedAt = command.Parameters.Add("$updatedAt", SqliteType.Text);

        var updatedAt = CoreStorageContext.FormatDateTime(DateTime.UtcNow);
        pScope.Value = scope;
        pUpdatedAt.Value = updatedAt;

        foreach (var entry in entries)
        {
            pKey.Value = entry.Key;
            pValue.Value = entry.Value;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public int DeleteExpiredByUpdatedAt(string scope, DateTime olderThanUtc)
    {
        if (_storage == null)
            return 0;

        _storage.EnsureDatabaseCreated();
        using var connection = _storage.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM kv_store WHERE scope = $scope AND updated_at < $cutoff;";
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$cutoff", CoreStorageContext.FormatDateTime(olderThanUtc));
        return command.ExecuteNonQuery();
    }
}

internal sealed class SessionProtectorLocalRecAdapter(
    ISessionProtector protector,
    ILogger logger) : ILocalRecSecretProtector
{
    public string Protect(string rawSecret) =>
        ProtectedSecretCodec.ProtectIfNeeded(protector, rawSecret);

    public string Unprotect(string storedSecret)
    {
        if (ProtectedSecretCodec.TryUnprotectOrPlaintext(protector, storedSecret, out var plaintext))
            return plaintext;

        logger.LogWarning("解密本地推荐平台凭据失败，已忽略损坏密文。");
        return string.Empty;
    }
}

/// <summary>
///     本地多平台每日推荐服务（聚合 KaMusic.LocalRec、实例化 SQLite KV、日推缓存与酷狗搜索匹配器）。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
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
        ICorePreferences? preferences = null,
        ISessionProtector? sessionProtector = null,
        CoreStorageContext? storage = null)
        : this(
            new SqliteLocalRecKeyValueStore(kvStore ?? SqliteKvStore.Default, storage),
            (keyword, pageSize, _) => searchClient.SearchRawAsync(keyword, page: 1, pageSize: pageSize, type: "song"),
            () => httpClientFactory.CreateClient(nameof(LocalDailyRecommendService)),
            dailyCache,
            logger ?? NullLogger<LocalDailyRecommendService>.Instance,
            heartbeatClient: null,
            preferences: preferences,
            sessionProtector: sessionProtector ?? ProtectedSecretCodec.TryGetStoreProtector(kvStore ?? SqliteKvStore.Default),
            searchAuthorRawAsync: (keyword, pageSize, _) => searchClient.SearchRawAsync(keyword, page: 1, pageSize: pageSize, type: "author"))
    {
    }

    internal LocalDailyRecommendService(
        ILocalRecKeyValueStore kvStore,
        KugouRawSearchDelegate searchRawAsync,
        Func<HttpClient> httpClientFactory,
        DailyRecommendCacheService dailyCache,
        ILogger<LocalDailyRecommendService> logger,
        INeteaseHeartbeatClient? heartbeatClient = null,
        ICorePreferences? preferences = null,
        ISessionProtector? sessionProtector = null,
        KugouRawAuthorSearchDelegate? searchAuthorRawAsync = null)
    {
        var secretAdapter = sessionProtector is not null and not PassThroughSessionProtector
            ? new SessionProtectorLocalRecAdapter(sessionProtector, logger)
            : null;
        _store = new LocalRecStore(kvStore, secretAdapter, logger);
        _dailyCache = dailyCache;
        _preferences = preferences ?? NullCorePreferences.Instance;
        _logger = logger;

        _netease = new NeteaseLocalSource(httpClientFactory, logger);
        _qqMusic = new QqMusicLocalSource(httpClientFactory, onCredentialRefreshed: _store.SaveCredential, logger: logger);
        _ytMusic = new YtMusicLocalSource(httpClientFactory);

        var matcher = new KugouLocalTrackMatcher(searchRawAsync, _store, searchAuthorRawAsync, logger);
        _heartbeatBuffer = new NeteaseHeartbeatSessionBuffer(heartbeatClient ?? _netease, matcher, logger: logger);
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

    public async Task<List<DailyRecommendSong>> FetchNeteaseHeartbeatBatchAsync(
        bool freshOnly,
        int count = 5,
        bool forceNewSeed = false,
        CancellationToken ct = default)
    {
        var cred = _store.GetCredential(LocalRecPlatforms.Netease);
        if (cred == null || string.IsNullOrWhiteSpace(cred.RawSecret))
        {
            _logger.LogWarning("拉取网易云心动模式批次失败：未找到有效网易云凭据。");
            throw new InvalidOperationException("尚未绑定网易云账号，请先在设置中绑定网易云音乐");
        }

        var batch = await _heartbeatBuffer.NextMatchedBatchAsync(cred, freshOnly, count, forceNewSeed, ct);
        if (batch.Count == 0 && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "网易云心动模式本批次未匹配到可用歌曲: freshOnly={FreshOnly}, requested={Requested}, forceNewSeed={ForceNewSeed}",
                freshOnly,
                count,
                forceNewSeed);
        }

        return batch;
    }

    public void MarkNeteaseHeartbeatDisliked(string? sourceId, string? kugouHash) =>
        _heartbeatBuffer.MarkDisliked(sourceId, kugouHash);

    public void ResetNeteaseHeartbeatBuffer(bool clearPersistedHistory = false)
    {
        _heartbeatBuffer.Reset();
        if (clearPersistedHistory)
            _store.ClearHeartbeatRecent();
    }

    public string BuildBoundSignature()
    {
        var statuses = _store.GetAllStatuses();
        return string.Join("|", statuses.Where(static s => s.IsBound).Select(static s => $"{s.Platform}:{s.UpdatedAtUnix}"));
    }

    public async Task<QrLoginSession> StartNeteaseQrAsync(CancellationToken ct = default)
    {
        try
        {
            return await _netease.CreateQrSessionAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "获取本地推荐平台登录二维码失败 platform={Platform}, method={Method}", LocalRecPlatforms.Netease, "netease_qr");
            throw;
        }
    }

    public async Task<QrPollResult> PollNeteaseQrAsync(QrLoginSession session, CancellationToken ct = default)
    {
        try
        {
            var result = await _netease.PollQrSessionAsync(session, ct);
            if (result.State == QrPollState.Confirmed && result.Credential != null)
            {
                _store.SaveCredential(result.Credential);
                ResetNeteaseHeartbeatBuffer();
                EvictLocalDailyCaches();
                _logger.LogInformation(
                    "本地推荐平台扫码绑定成功 platform={Platform}, account={Account}",
                    LocalRecPlatforms.Netease,
                    result.AccountName ?? result.Credential.AccountName);
            }
            else if (result.State == QrPollState.Error)
            {
                _logger.LogWarning(
                    "本地推荐平台扫码绑定异常 platform={Platform}, message={Message}",
                    LocalRecPlatforms.Netease,
                    result.Message);
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "轮询本地推荐平台扫码状态异常 platform={Platform}", LocalRecPlatforms.Netease);
            throw;
        }
    }

    public async Task<QrLoginSession> StartQqWeChatQrAsync(CancellationToken ct = default)
    {
        try
        {
            return await _qqMusic.CreateWeChatQrSessionAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "获取本地推荐平台登录二维码失败 platform={Platform}, method={Method}", LocalRecPlatforms.QqMusic, "wx");
            throw;
        }
    }

    public async Task<QrLoginSession> StartQqQrAsync(CancellationToken ct = default)
    {
        try
        {
            return await _qqMusic.CreateQqQrSessionAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "获取本地推荐平台登录二维码失败 platform={Platform}, method={Method}", LocalRecPlatforms.QqMusic, "qq");
            throw;
        }
    }

    public async Task<QrPollResult> PollQqQrAsync(QrLoginSession session, CancellationToken ct = default)
    {
        try
        {
            var result = await _qqMusic.PollQrSessionAsync(session, ct);
            if (result.State == QrPollState.Confirmed && result.Credential != null)
            {
                _store.SaveCredential(result.Credential);
                ResetNeteaseHeartbeatBuffer();
                EvictLocalDailyCaches();
                _logger.LogInformation(
                    "本地推荐平台扫码绑定成功 platform={Platform}, account={Account}",
                    LocalRecPlatforms.QqMusic,
                    result.AccountName ?? result.Credential.AccountName);
            }
            else if (result.State == QrPollState.Error)
            {
                _logger.LogWarning(
                    "本地推荐平台扫码绑定异常 platform={Platform}, message={Message}",
                    LocalRecPlatforms.QqMusic,
                    result.Message);
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "轮询本地推荐平台扫码状态异常 platform={Platform}", LocalRecPlatforms.QqMusic);
            throw;
        }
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
        {
            _logger.LogWarning("本地推荐平台手动绑定失败：不支持的平台 platform={Platform}", platform);
            return new CredentialVerifyResult(false, string.Empty, $"不支持的平台：{platform}", null);
        }

        var verify = await source.VerifyCredentialAsync(rawInput, ct);
        if (verify.Ok && verify.NormalizedCredential != null)
        {
            _store.SaveCredential(verify.NormalizedCredential);
            if (norm == LocalRecPlatforms.Netease)
                ResetNeteaseHeartbeatBuffer();
            EvictLocalDailyCaches();
            _logger.LogInformation(
                "本地推荐平台手动绑定成功 platform={Platform}, account={Account}",
                norm,
                verify.AccountName);
        }
        else
        {
            _logger.LogWarning(
                "本地推荐平台手动绑定校验失败 platform={Platform}, message={Message}",
                norm,
                verify.Message);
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
            ResetNeteaseHeartbeatBuffer(clearPersistedHistory: true);
        _dailyCache.Remove(BuildLocalCacheKey(norm));
        _dailyCache.Remove(BuildLocalCacheKey("all"));
        _logger.LogInformation("已解绑本地推荐平台 platform={Platform}", norm);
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

            if (result.Diagnostics is { Count: > 0 } diagnostics)
            {
                var boundList = new List<string>(diagnostics.Count);
                var statParts = new List<string>(diagnostics.Count);

                foreach (var plat in LocalRecPlatforms.All)
                {
                    if (!diagnostics.TryGetValue(plat, out var diag))
                        continue;

                    boundList.Add(plat);
                    statParts.Add(
                        $"{plat}:fetched={diag.FetchedCount}/matched={diag.MatchedCount}/final={diag.FinalCount}/cache={diag.CacheHitCount}/searchErr={diag.SearchErrorCount}/authorErr={diag.AuthorSearchErrorCount}");

                    if (!string.IsNullOrWhiteSpace(diag.Error))
                    {
                        _logger.LogWarning(
                            "本地日推平台同步异常 platform={Platform}: {Error}",
                            plat,
                            diag.Error);
                    }
                    else if (diag.FetchedCount == 0)
                    {
                        _logger.LogWarning(
                            "本地日推平台拉取结果为空 platform={Platform}, mode={Mode}, detail={Detail}",
                            plat,
                            diag.FetchMode ?? "unknown",
                            diag.FetchDiagnostic ?? "empty");
                    }
                    else if (diag.MatchedCount == 0)
                    {
                        _logger.LogWarning(
                            "本地日推平台曲库匹配全部失败 platform={Platform}, fetched={Fetched}, cacheHits={CacheHits}, searchErrors={SearchErrors}, authorErrors={AuthorErrors}, sampleError={SampleError}",
                            plat,
                            diag.FetchedCount,
                            diag.CacheHitCount,
                            diag.SearchErrorCount,
                            diag.AuthorSearchErrorCount,
                            diag.SampleMatchError ?? "none");
                    }
                    else if (diag.SearchErrorCount > 0 || diag.AuthorSearchErrorCount > 0)
                    {
                        _logger.LogWarning(
                            "本地日推平台匹配期间存在酷狗搜索异常 platform={Platform}, fetched={Fetched}, matched={Matched}, searchErrors={SearchErrors}, authorErrors={AuthorErrors}, sampleError={SampleError}",
                            plat,
                            diag.FetchedCount,
                            diag.MatchedCount,
                            diag.SearchErrorCount,
                            diag.AuthorSearchErrorCount,
                            diag.SampleMatchError ?? "none");
                    }
                }

                _logger.LogInformation(
                    "本地日推同步完成 bound={Bound}, active={Active}, stats=[{Stats}], elapsed={Elapsed}s",
                    string.Join(",", boundList),
                    string.Join(",", result.ActivePlatforms),
                    string.Join("; ", statParts),
                    result.ElapsedSeconds);
            }
            else
            {
                if (result.Errors.Count > 0)
                {
                    foreach (var (plat, err) in result.Errors)
                        _logger.LogWarning("本地日推平台同步异常 platform={Platform}: {Error}", plat, err);
                }

                _logger.LogInformation(
                    "本地日推同步完成 bound=none, active={Active}, elapsed={Elapsed}s",
                    string.Join(",", result.ActivePlatforms),
                    result.ElapsedSeconds);
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "本地日推同步过程发生未处理异常。");
            throw;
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
                _logger.LogWarning(ex, "后台预热本地每日推荐失败");
            }
            finally
            {
                Volatile.Write(ref _warmupStarted, 0);
            }
        });
    }
}
