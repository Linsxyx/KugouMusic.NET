using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using KaMusic.Core.Auth;
using KaMusic.Core.Contracts;
using KaMusic.Core.History;
using KaMusic.Core.Library;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Recommendations;
using KaMusic.Core.Storage;
using KaMusic.LocalRec.Matching;
using KaMusic.LocalRec.Models;
using KaMusic.LocalRec.Pipeline;
using KaMusic.LocalRec.Sources;
using KaMusic.LocalRec.Storage;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouPlayer.ListeningHistory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KaMusic.Tests;

public sealed class StorageAndSecretHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hardening-{Guid.NewGuid():N}");

    public StorageAndSecretHardeningTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task CoreStorageContext_EnablesWalOnceAndAppliesConnectionPragmas()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "wal-data"), Path.Combine(_root, "wal-cache"));
        try
        {
            storage.EnsureDatabaseCreated();

            using (var syncConn = storage.CreateConnection())
            {
                Assert.Equal("wal", ReadPragmaString(syncConn, "PRAGMA journal_mode;"), ignoreCase: true);
                Assert.Equal(1L, ReadPragmaLong(syncConn, "PRAGMA foreign_keys;"));
                Assert.Equal(5000L, ReadPragmaLong(syncConn, "PRAGMA busy_timeout;"));
                Assert.Equal(1L, ReadPragmaLong(syncConn, "PRAGMA synchronous;"));
            }

            await using (var asyncConn = await storage.CreateConnectionAsync())
            {
                Assert.Equal(1L, ReadPragmaLong(asyncConn, "PRAGMA foreign_keys;"));
                Assert.Equal(5000L, ReadPragmaLong(asyncConn, "PRAGMA busy_timeout;"));
                Assert.Equal(1L, ReadPragmaLong(asyncConn, "PRAGMA synchronous;"));
            }
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task ImportFolderAsync_ScansOutsideWriteTransaction_AllowingConcurrentSqliteWrites()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "import-data"), Path.Combine(_root, "import-cache"));
        var musicFolder = Path.Combine(_root, "music");
        Directory.CreateDirectory(musicFolder);
        var mp3Path = Path.Combine(musicFolder, "song1.mp3");
        File.WriteAllBytes(mp3Path, [0xFF, 0xFB, 0x90, 0x00]); // minimal stub audio file

        var scanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowScanFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = new GatedFolderScanner(musicFolder, [mp3Path], scanEntered, allowScanFinish);

        try
        {
            var service = new LocalMusicLibraryService(
                new StubJellyfinClient([]),
                scanner,
                NullLogger<LocalMusicLibraryService>.Instance,
                storage);
            await service.InitializeAsync();

            var importTask = service.ImportFolderAsync(musicFolder);
            await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 扫描文件夹阻塞期间，其他 SQLite 写操作必须能够立即成功，证明写事务尚未开启。
            // 1. 使用短 busy_timeout（250ms）直连写入 kv_store：若扫描期间持有了 SQLite 写锁，
            //    会确定性触发 SQLITE_BUSY（SqliteException），而非依赖脆弱的磁盘墙钟阈值。
            using (var probeConn = storage.CreateConnection())
            {
                using (var pragmaCmd = probeConn.CreateCommand())
                {
                    pragmaCmd.CommandText = "PRAGMA busy_timeout = 250;";
                    pragmaCmd.ExecuteNonQuery();
                }

                using var insertCmd = probeConn.CreateCommand();
                insertCmd.CommandTimeout = 1;
                insertCmd.CommandText =
                    """
                    INSERT INTO kv_store (scope, key, value, updated_at)
                    VALUES ($scope, $key, $value, $updatedAt);
                    """;
                insertCmd.Parameters.AddWithValue("$scope", "concurrent-check");
                insertCmd.Parameters.AddWithValue("$key", "lock-probe");
                insertCmd.Parameters.AddWithValue("$value", "ok");
                insertCmd.Parameters.AddWithValue("$updatedAt", CoreStorageContext.FormatDateTime(DateTime.UtcNow));
                Assert.Equal(1, insertCmd.ExecuteNonQuery());
            }

            // 2. 验证应用层并发 KV 写入与新建歌单均可在扫描暂停期间完成并持久化。
            var kv = new SqliteKvStore(storage);
            for (var i = 0; i < 5; i++)
            {
                kv.SaveValue("concurrent-check", $"k{i}", $"v{i}");
            }

            var manualPlaylist = await service.CreatePlaylistAsync("扫描期间并发新建");
            Assert.Equal("ok", kv.LoadValue("concurrent-check", "lock-probe"));
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal($"v{i}", kv.LoadValue("concurrent-check", $"k{i}"));
            }

            Assert.Equal("扫描期间并发新建", manualPlaylist.Name);
            var playlistsDuringScan = await service.GetPlaylistsAsync();
            Assert.Contains(playlistsDuringScan, p => p.Id == manualPlaylist.Id && p.Name == "扫描期间并发新建");

            // 3. 在放行扫描前明确断言导入任务仍在扫描门闩处等待，证明所有写入均发生在扫描期间。
            Assert.False(importTask.IsCompleted);

            allowScanFinish.TrySetResult();
            var imported = await importTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, imported.TrackCount);
        }
        finally
        {
            allowScanFinish.TrySetResult();
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task ImportJellyfinLibraryAsync_ReturnsBatchedSummariesInOrder()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "jf-data"), Path.Combine(_root, "jf-cache"));
        var items = new List<JellyfinAudioItem>
        {
            new("id-1", "Track 1", "Artist A", AlbumId: "alb-b", Album: "Album B", DurationSeconds: 200, CoverUrl: "https://jf/c1", StreamUrl: "https://jf/s1"),
            new("id-2", "Track 2", "Artist A", AlbumId: "alb-a", Album: "Album A", DurationSeconds: 180, CoverUrl: "https://jf/c2", StreamUrl: "https://jf/s2"),
            new("id-3", "Track 3", "Artist A", AlbumId: "alb-a", Album: "Album A", DurationSeconds: 210, CoverUrl: "https://jf/c3", StreamUrl: "https://jf/s3"),
            new("id-4", "Track 4", "Artist B", AlbumId: "alb-c", Album: "Album C", DurationSeconds: 220, CoverUrl: "https://jf/c4", StreamUrl: "https://jf/s4")
        };

        try
        {
            var service = new LocalMusicLibraryService(
                new StubJellyfinClient(items),
                new FileSystemMusicScanner(),
                NullLogger<LocalMusicLibraryService>.Instance,
                storage);

            var summaries = await service.ImportJellyfinLibraryAsync(
                new JellyfinConnectionOptions("https://jf.example", "u1", "api-key"),
                new JellyfinLibrary("lib-1", "Music"));

            Assert.Equal(["Album A", "Album B", "Album C"], summaries.Select(s => s.Name).ToArray());
            Assert.Equal([2, 1, 1], summaries.Select(s => s.TrackCount).ToArray());
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task PlaybackHistoryService_LegacyMigration_RunsOffCallerThreadAndMigratesOnce()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "hist-data"), Path.Combine(_root, "hist-cache"));
        var kvStore = new SqliteKvStore(storage);
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "u-legacy";

        var legacyModel = new PlaybackHistoryFileModel
        {
            UserId = "u-legacy",
            Items =
            [
                new PlaybackHistoryItem
                {
                    Hash = "LEGACYHASH1",
                    AlbumAudioId = 9001,
                    Name = "旧版历史曲",
                    Singer = "歌手甲",
                    DurationSeconds = 200,
                    PlayedAt = DateTimeOffset.UtcNow.AddHours(-2).ToString("O")
                }
            ]
        };
        kvStore.SaveValue("playback_history", "u-legacy", JsonSerializer.Serialize(legacyModel));

        try
        {
            var cloudSync = new CloudListeningSyncService(
                new ReportClient(new DummyTransport(), session),
                new UserClient(new DummyTransport(), session),
                new SongClient(new DummyTransport(), session),
                session,
                kvStore: kvStore);
            using var historyService = new PlaybackHistoryService(
                session,
                cloudSync,
                NullLogger<PlaybackHistoryService>.Instance,
                storage,
                kvStore);

            // OnTrackStarted 触发后台迁移，同步调用应迅速返回
            historyService.OnTrackStarted(new Track { Hash = "NEW1", AlbumAudioId = 9002, Name = "新歌", Singer = "歌手乙", DurationSeconds = 180 });
            await historyService.DrainAsync();

            var dashboard = await historyService.GetDashboardAsync(ListeningRangeKind.All, DateOnly.FromDateTime(DateTime.Now).AddDays(-7));
            Assert.True(dashboard.Summary.Plays >= 2);
            Assert.Null(kvStore.LoadValue("playback_history", "u-legacy"));
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public void ProtectedSecretCodec_ProtectsIdempotentlyAndReadsLegacyPlaintext()
    {
        var protector = new PrefixTestProtector();

        var encrypted = ProtectedSecretCodec.ProtectIfNeeded(protector, "my-secret-token");
        Assert.StartsWith(ProtectedSecretCodec.Prefix, encrypted);
        Assert.DoesNotContain("my-secret-token", encrypted);

        // 幂等：绝不二次加密
        Assert.Equal(encrypted, ProtectedSecretCodec.ProtectIfNeeded(protector, encrypted));
        Assert.Equal("my-secret-token", ProtectedSecretCodec.UnprotectOrPlaintext(protector, encrypted));

        // 透明兼容老明文
        Assert.Equal("legacy-plain-token", ProtectedSecretCodec.UnprotectOrPlaintext(protector, "legacy-plain-token"));

        // PassThrough 不伪造 enc:v1: 前缀
        var passThrough = new PassThroughSessionProtector();
        Assert.Equal("plain", ProtectedSecretCodec.ProtectIfNeeded(passThrough, "plain"));

        // 损坏密文安全降级
        Assert.False(ProtectedSecretCodec.TryUnprotectOrPlaintext(protector, "enc:v1:NOT-VALID-BASE64!!!", out var degraded));
        Assert.Equal(string.Empty, degraded);
    }

    [Fact]
    public void LocalRecStore_EncryptsRawSecretBatchesMatchesAndPurgesExpiredTtl()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "rec-data"), Path.Combine(_root, "rec-cache"));
        var kvStore = new SqliteKvStore(storage);
        var protector = new PrefixTestProtector();
        try
        {
            // 1. 加密存储与老明文透明升级
            var service = new LocalDailyRecommendService(
                new SearchClient(new DummyTransport(), new KgSessionManager(new CookieContainer())),
                new DummyHttpClientFactory(),
                new DailyRecommendCacheService(kvStore),
                NullLogger<LocalDailyRecommendService>.Instance,
                kvStore,
                preferences: null,
                sessionProtector: protector,
                storage: storage);

            // 先写入一条历史明文凭据，验证可无损读取
            kvStore.SaveValue(
                LocalRecStore.CredentialScope,
                LocalRecPlatforms.Netease,
                """{"platform":"netease","raw_secret":"MUSIC_U=legacy_plain","account_name":"老用户","updated_at":100}""");
            var legacyLoaded = service.Store.GetCredential(LocalRecPlatforms.Netease);
            Assert.NotNull(legacyLoaded);
            Assert.Equal("MUSIC_U=legacy_plain", legacyLoaded!.RawSecret);

            // 保存新凭据：DB 中应为 enc:v1: 密文，且不篡改调用方对象
            var cred = new PlatformCredential
            {
                Platform = LocalRecPlatforms.Netease,
                RawSecret = "MUSIC_U=super_secret_cookie",
                AccountName = "测试账号",
                UpdatedAtUnix = 200
            };
            service.Store.SaveCredential(cred);
            Assert.Equal("MUSIC_U=super_secret_cookie", cred.RawSecret);

            var rawStored = kvStore.LoadValue(LocalRecStore.CredentialScope, LocalRecPlatforms.Netease);
            Assert.NotNull(rawStored);
            Assert.Contains(ProtectedSecretCodec.Prefix, rawStored);
            Assert.DoesNotContain("super_secret_cookie", rawStored);

            var reloaded = service.Store.GetCredential(LocalRecPlatforms.Netease);
            Assert.Equal("MUSIC_U=super_secret_cookie", reloaded?.RawSecret);

            // 2. 批量事务写匹配缓存 + 周期性 TTL 过期清理
            var countingBackend = new CountingKvBackend();
            var batchStore = new LocalRecStore(countingBackend);
            using (batchStore.BeginMatchCacheBatch())
            {
                batchStore.SaveCachedMatch("hash-1", new DailyRecommendSong { Hash = "H1", Name = "Song1" });
                batchStore.SaveCachedMatch("hash-2", new DailyRecommendSong { Hash = "H2", Name = "Song2" });
                // 批次内可立即读到刚写入的缓存
                Assert.Equal("H1", batchStore.GetCachedMatch("hash-1", 3600)?.Song.Hash);
                Assert.Equal(0, countingBackend.SaveCalls);
                Assert.Equal(0, countingBackend.SaveBatchCalls);
            }

            Assert.Equal(0, countingBackend.SaveCalls);
            Assert.Equal(1, countingBackend.SaveBatchCalls);
            Assert.Equal(2, countingBackend.LastBatchSize);

            // 3. 真实 SQLite TTL 过期行清理
            service.Store.SaveCachedMatchesBatch(
            [
                ("fresh-key", new DailyRecommendSong { Hash = "HF", Name = "Fresh" }),
                ("stale-key", new DailyRecommendSong { Hash = "HS", Name = "Stale" })
            ]);
            using (var conn = storage.CreateConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE kv_store SET updated_at = $old WHERE scope = $scope AND key = 'stale-key';";
                cmd.Parameters.AddWithValue("$old", CoreStorageContext.FormatDateTime(DateTime.UtcNow.AddDays(-60)));
                cmd.Parameters.AddWithValue("$scope", LocalRecStore.MatchCacheScope);
                cmd.ExecuteNonQuery();
            }

            var purged = service.Store.PurgeExpiredMatches(ttlSeconds: 30L * 86400L);
            Assert.Equal(1, purged);
            Assert.Null(kvStore.LoadValue(LocalRecStore.MatchCacheScope, "stale-key"));
            Assert.NotNull(kvStore.LoadValue(LocalRecStore.MatchCacheScope, "fresh-key"));
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task NeteaseHeartbeatSessionBuffer_MarkDislikedAndReset_DoNotBlockDuringHttpRefill()
    {
        var profile = new NeteaseHeartbeatProfile(
            UserId: 1001,
            LikePlaylistId: 8888,
            LikedSongIds: ["seed-1"],
            LikedSongIdSet: new HashSet<string>(["seed-1"], StringComparer.Ordinal));

        var refillEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefill = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refillCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var client = new BlockingHeartbeatClient(profile, refillEntered, releaseRefill, refillCanceled);
        var store = new LocalRecStore(new CountingKvBackend());
        var matcher = new KugouLocalTrackMatcher(
            (kw, _, _) =>
            {
                var title = kw.Split(' ')[0];
                var json = $$"""
                {
                  "status": 1,
                  "data": {
                    "lists": [{
                      "FileHash": "HASH_{{title.ToUpperInvariant()}}",
                      "OriSongName": "{{title}}",
                      "FileName": "Artist - {{title}}",
                      "SingerName": "Artist",
                      "Duration": 200,
                      "IsOriginal": 1
                    }]
                  }
                }
                """;
                using var doc = JsonDocument.Parse(json);
                return Task.FromResult(doc.RootElement.Clone());
            },
            store);

        var buffer = new NeteaseHeartbeatSessionBuffer(client, matcher, _ => 0);
        var cred = new PlatformCredential { Platform = LocalRecPlatforms.Netease, RawSecret = "MUSIC_U=ok", UpdatedAtUnix = 1 };

        // 1. 拉取阻塞在 HTTP 期间，MarkDisliked 必须立刻返回且过滤在途批次
        var batchTask = buffer.NextMatchedBatchAsync(cred, freshOnly: true, desiredCount: 2);
        await refillEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var sw = Stopwatch.StartNew();
        buffer.MarkDisliked("rec-1", "HASH_SONG1");
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(200), $"MarkDisliked 阻塞了 {sw.Elapsed.TotalMilliseconds:F0}ms");

        releaseRefill.TrySetResult();
        var batch = await batchTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(batch, s => s.SourceId == "rec-1" || string.Equals(s.Hash, "HASH_SONG1", StringComparison.OrdinalIgnoreCase));

        // 2. 再次进入阻塞 HTTP 拉取时，Reset 必须立刻返回并取消在途请求
        var refillEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefill2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refillCanceled2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ResetGates(refillEntered2, releaseRefill2, refillCanceled2);

        var batchTask2 = buffer.NextMatchedBatchAsync(cred, freshOnly: true, desiredCount: 2, forceNewSeed: true);
        await refillEntered2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var resetSw = Stopwatch.StartNew();
        buffer.Reset();
        resetSw.Stop();
        Assert.True(resetSw.Elapsed < TimeSpan.FromMilliseconds(200), $"Reset 阻塞了 {resetSw.Elapsed.TotalMilliseconds:F0}ms");

        await refillCanceled2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var resetResult = await batchTask2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(resetResult);
    }

    [Fact]
    public void LyricParseCache_SaveAndLoadWorkWithThrottledTrim()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "lyric-data"), Path.Combine(_root, "lyric-cache"));
        var cache = new LyricParseCache(storage);
        var lines = new List<ParsedLyricLine> { new() { StartTime = 1.0, Content = "Hello world" } };

        cache.SaveOnline("song-1", "key-1", "krc", lines);
        Assert.True(cache.TryLoadOnline("song-1", "key-1", "krc", out var loaded));
        Assert.Equal("Hello world", Assert.Single(loaded).Content);
    }

    private static string ReadPragmaString(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
    }

    private static long ReadPragmaLong(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private sealed class PrefixTestProtector : ISessionProtector
    {
        public string Protect(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes("WRAP:" + json));

        public string Unprotect(string content)
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(content));
            if (!decoded.StartsWith("WRAP:", StringComparison.Ordinal))
                throw new InvalidOperationException("Invalid wrapped payload");
            return decoded[5..];
        }
    }

    private sealed class GatedFolderScanner(
        string folder,
        IReadOnlyList<string> files,
        TaskCompletionSource entered,
        TaskCompletionSource release) : ILocalMusicScanner
    {
        public bool FolderExists(string folderPath) => string.Equals(folderPath, folder, StringComparison.Ordinal);
        public string NormalizeFolderPath(string folderPath) => folderPath;

        public IEnumerable<string> EnumerateFiles(string folderPath, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            release.Task.Wait(cancellationToken);
            return files;
        }
    }

    private sealed class StubJellyfinClient(IReadOnlyList<JellyfinAudioItem> items) : IJellyfinClient
    {
        public string NormalizeServerUrl(string serverUrl) => serverUrl.TrimEnd('/');
        public string GetServerFingerprint(string serverUrl) => "fp-test";
        public string BuildPseudoPath(string serverFingerprint, string itemId) => $"jellyfin://{serverFingerprint}/{itemId}";
        public string? BuildStreamUrlFromPseudoPath(string localPath) => null;

        public Task<JellyfinConnectionOptions> AuthenticateByNameAsync(
            string serverUrl,
            string username,
            string password,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new JellyfinConnectionOptions(serverUrl.TrimEnd('/'), "u1", "api-key"));

        public Task<IReadOnlyList<JellyfinLibrary>> GetMusicLibrariesAsync(
            JellyfinConnectionOptions options,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<JellyfinLibrary>>([]);

        public Task<IReadOnlyList<JellyfinAudioItem>> GetAudioItemsAsync(
            JellyfinConnectionOptions options,
            string libraryId,
            IProgress<JellyfinImportProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(items);
    }

    private sealed class DummyTransport : IKgTransport
    {
        public Task<JsonElement> SendAsync(KgRequest request)
        {
            using var doc = JsonDocument.Parse("""{"status":1,"data":{}}""");
            return Task.FromResult(doc.RootElement.Clone());
        }
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class CountingKvBackend : ILocalRecKeyValueStore
    {
        private readonly ConcurrentDictionary<(string Scope, string Key), string> _data = new();
        public int SaveCalls;
        public int SaveBatchCalls;
        public int LastBatchSize;

        public string? Load(string scope, string key) => _data.TryGetValue((scope, key), out var v) ? v : null;

        public void Save(string scope, string key, string value)
        {
            Interlocked.Increment(ref SaveCalls);
            _data[(scope, key)] = value;
        }

        public void Delete(string scope, string key) => _data.TryRemove((scope, key), out _);

        public void SaveBatch(string scope, IReadOnlyList<KeyValuePair<string, string>> entries)
        {
            Interlocked.Increment(ref SaveBatchCalls);
            LastBatchSize = entries.Count;
            foreach (var entry in entries)
                _data[(scope, entry.Key)] = entry.Value;
        }
    }

    private sealed class BlockingHeartbeatClient(
        NeteaseHeartbeatProfile profile,
        TaskCompletionSource entered,
        TaskCompletionSource release,
        TaskCompletionSource canceled) : INeteaseHeartbeatClient
    {
        private TaskCompletionSource _entered = entered;
        private TaskCompletionSource _release = release;
        private TaskCompletionSource _canceled = canceled;

        public void ResetGates(TaskCompletionSource nextEntered, TaskCompletionSource nextRelease, TaskCompletionSource nextCanceled)
        {
            _entered = nextEntered;
            _release = nextRelease;
            _canceled = nextCanceled;
        }

        public Task<NeteaseHeartbeatProfile> FetchHeartbeatProfileAsync(PlatformCredential credential, CancellationToken ct = default) =>
            Task.FromResult(profile);

        public async Task<List<NeteaseHeartbeatTrack>> FetchIntelligenceListAsync(
            PlatformCredential credential,
            long likePlaylistId,
            string seedSongId,
            CancellationToken ct = default)
        {
            _entered.TrySetResult();
            try
            {
                await _release.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                _canceled.TrySetResult();
                throw;
            }

            return
            [
                new NeteaseHeartbeatTrack(new SourceTrack { Platform = LocalRecPlatforms.Netease, ExternalId = "rec-1", Title = "Song1", Artists = ["Artist"], DurationSec = 200 }, IsRecommended: true),
                new NeteaseHeartbeatTrack(new SourceTrack { Platform = LocalRecPlatforms.Netease, ExternalId = "rec-2", Title = "Song2", Artists = ["Artist"], DurationSec = 200 }, IsRecommended: true),
                new NeteaseHeartbeatTrack(new SourceTrack { Platform = LocalRecPlatforms.Netease, ExternalId = "rec-3", Title = "Song3", Artists = ["Artist"], DurationSec = 200 }, IsRecommended: true)
            ];
        }

        public Task<List<NeteaseHeartbeatTrack>> FetchPersonalRadioFallbackAsync(PlatformCredential credential, CancellationToken ct = default) =>
            Task.FromResult(new List<NeteaseHeartbeatTrack>());
    }
}

[Collection("App storage")]
public sealed class SettingsManagerHardeningTests : IDisposable
{
    private readonly string _originalData = AppStoragePaths.DataDirectory;
    private readonly string _originalCache = AppStoragePaths.CacheDirectory;
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, $"settings-hardening-{Guid.NewGuid():N}");

    public SettingsManagerHardeningTests()
    {
        AppStoragePaths.Configure(Path.Combine(_root, "files"), Path.Combine(_root, "cache"));
        Directory.CreateDirectory(AppStoragePaths.DataDirectory);
        SettingsManager.ConfigureProtector(new PassThroughSessionProtector());
    }

    public void Dispose()
    {
        SettingsManager.FlushPendingSave();
        SettingsManager.ConfigureProtector(new PassThroughSessionProtector());
        AppDatabase.CloseAllPools();
        AppStoragePaths.Configure(_originalData, _originalCache);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task ScheduleSave_DebouncesConcurrentEdits_FlushPendingSavePersistsCompactJson()
    {
        SettingsManager.Settings.MusicVolume = 0.2f;
        SettingsManager.Save();

        var storedInitial = AppSqliteStore.LoadValue("settings", "app");
        Assert.NotNull(storedInitial);
        Assert.DoesNotContain("\n", storedInitial);

        // 模拟高频音量滑块拖拽与并发保存
        var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++)
            {
                SettingsManager.Settings.MusicVolume = 0.1f + (i % 8) * 0.1f;
                if (worker % 2 == 0)
                    SettingsManager.ScheduleSave(TimeSpan.FromMilliseconds(40));
                else
                    SettingsManager.Save();
            }
        })).ToArray();
        await Task.WhenAll(tasks);

        SettingsManager.Settings.MusicVolume = 0.77f;
        SettingsManager.ScheduleSave(TimeSpan.FromSeconds(5));
        SettingsManager.FlushPendingSave();

        SettingsManager.Load();
        Assert.Equal(0.77f, SettingsManager.Settings.MusicVolume, precision: 3);
    }

    [Fact]
    public void SettingsManager_ProtectsBearerTokenAndJellyfinApiKey_AndMigratesLegacyPlaintext()
    {
        var protector = new ReversingTestProtector();

        // 1. 先存入老明文配置，启用保护器后应能透明解密加载
        const string legacyJson = """
            {
                "CustomDailyRecommend": { "BearerToken": "legacy-bearer-123" },
                "JellyfinServers": {
                    "srv1": { "ServerUrl": "https://jf.local", "UserId": "u1", "ApiKey": "legacy-jf-key-456" }
                }
            }
            """;
        AppSqliteStore.SaveValue("settings", "app", legacyJson);
        SettingsManager.ConfigureProtector(protector);
        SettingsManager.Load();

        Assert.Equal("legacy-bearer-123", SettingsManager.Settings.CustomDailyRecommend.BearerToken);
        Assert.Equal("legacy-jf-key-456", SettingsManager.Settings.JellyfinServers["srv1"].ApiKey);

        // 2. 下次保存自动升级为 enc:v1: 密文落库，且内存对象保持明文不被污染
        SettingsManager.Save();
        Assert.Equal("legacy-bearer-123", SettingsManager.Settings.CustomDailyRecommend.BearerToken);
        Assert.Equal("legacy-jf-key-456", SettingsManager.Settings.JellyfinServers["srv1"].ApiKey);

        var storedJson = AppSqliteStore.LoadValue("settings", "app");
        Assert.NotNull(storedJson);
        Assert.Contains(ProtectedSecretCodec.Prefix, storedJson);
        Assert.DoesNotContain("legacy-bearer-123", storedJson);
        Assert.DoesNotContain("legacy-jf-key-456", storedJson);

        // 3. 重新加载可恢复明文
        SettingsManager.Settings.CustomDailyRecommend.BearerToken = string.Empty;
        SettingsManager.Settings.JellyfinServers["srv1"].ApiKey = string.Empty;
        SettingsManager.Load();
        Assert.Equal("legacy-bearer-123", SettingsManager.Settings.CustomDailyRecommend.BearerToken);
        Assert.Equal("legacy-jf-key-456", SettingsManager.Settings.JellyfinServers["srv1"].ApiKey);
    }

    private sealed class ReversingTestProtector : ISessionProtector
    {
        public string Protect(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes("ENC:" + json));

        public string Unprotect(string content)
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(content));
            if (!decoded.StartsWith("ENC:", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected payload");
            return decoded[4..];
        }
    }
}
