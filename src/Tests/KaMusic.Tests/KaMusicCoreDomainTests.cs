using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KaMusic.Core;
using KaMusic.Core.Contracts;
using KaMusic.Core.Favorites;
using KaMusic.Core.History;
using KaMusic.Core.Library;
using KaMusic.Core.Radio;
using KaMusic.Core.Recommendations;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouPlayer.ListeningHistory;

namespace KaMusic.Tests;

/// <summary>
///     核心领域服务与 <see cref="KaMusicRuntime" /> 隔离单测。
/// </summary>
public sealed class KaMusicCoreDomainTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"kamusic-domain-{Guid.NewGuid():N}");

    public KaMusicCoreDomainTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task KaMusicRuntimeBuildsIsolatedInstancesWithoutStaticCrossTalk()
    {
        var storageA = new CoreStorageContext(Path.Combine(_root, "rt-a", "data"), Path.Combine(_root, "rt-a", "cache"));
        var storageB = new CoreStorageContext(Path.Combine(_root, "rt-b", "data"), Path.Combine(_root, "rt-b", "cache"));

        try
        {
            using var rtA = new KaMusicRuntime(new KaMusicRuntimeOptions
            {
                Storage = storageA,
                Transport = new StubDomainTransport(),
                ClientName = ListeningClients.Desktop
            });
            using var rtB = new KaMusicRuntime(new KaMusicRuntimeOptions
            {
                Storage = storageB,
                Transport = new StubDomainTransport(),
                ClientName = ListeningClients.Mobile
            });

            rtA.SessionPersistence.Save(new KgSession { UserId = "1001", Token = "tok-a" });
            rtB.SessionPersistence.Save(new KgSession { UserId = "2002", Token = "tok-b" });

            Assert.Equal("1001", rtA.SessionPersistence.Load()?.UserId);
            Assert.Equal("2002", rtB.SessionPersistence.Load()?.UserId);

            var plA = await rtA.LocalLibrary.CreatePlaylistAsync("Playlist A");
            var plB = await rtB.LocalLibrary.CreatePlaylistAsync("Playlist B");
            Assert.Equal("Playlist A", Assert.Single(await rtA.LocalLibrary.GetPlaylistsAsync()).Name);
            Assert.Equal("Playlist B", Assert.Single(await rtB.LocalLibrary.GetPlaylistsAsync()).Name);
            Assert.NotEqual(plA.Name, plB.Name);
        }
        finally
        {
            storageA.CloseAllPools();
            storageB.CloseAllPools();
        }
    }

    [Fact]
    public async Task FavoriteLibraryServiceReturnsStructuredOperationResultsWithoutUi()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "fav", "data"), Path.Combine(_root, "fav", "cache"));
        try
        {
            var kvStore = new SqliteKvStore(storage);
            var transport = new StubDomainTransport();
            var session = new KgSessionManager(new CookieContainer());
            session.Session.UserId = "77";
            session.Session.Token = "tok";

            var cache = new UserCreatedPlaylistCacheService();
            var favorites = new FavoriteLibraryService(
                new UserClient(transport, session),
                new PlaylistClient(transport, session),
                session,
                cache,
                storage,
                kvStore);
            favorites.UnlikeRetryDelay = TimeSpan.Zero;

            // 1. 30227 未初始化歌单返回结构化错误码
            transport.PlaylistErrorCode = 30227;
            var notInit = await favorites.EnsureCreatedPlaylistsLoadedAsync();
            Assert.False(notInit.Succeeded);
            Assert.Equal(FavoriteLibraryService.ErrorCodePlaylistNotInitialized, notInit.ErrorCode);
            Assert.Equal(OperationSeverity.Error, notInit.Severity);

            // 2. 正常加载歌单并缓存
            transport.PlaylistErrorCode = 0;
            var loaded = await favorites.EnsureCreatedPlaylistsLoadedAsync();
            Assert.True(loaded.Succeeded);
            Assert.Equal(2, loaded.Value!.Count);

            // 3. 单曲加歌与批量部分失败返回结构化 OperationResult
            var track = new Track { Hash = "H001", Name = "Core Song", Singer = "Core Artist", AlbumId = "A1" };
            var singleAdd = await favorites.AddTrackToPlaylistAsync(track, "10", "My List");
            Assert.True(singleAdd.Succeeded);
            Assert.Equal(OperationSeverity.Success, singleAdd.Severity);

            var noHashBatch = await favorites.AddTracksToPlaylistsAsync(
                [new Track { Name = "Local Only" }],
                [new PlaylistTarget("10", "My List")]);
            Assert.False(noHashBatch.Succeeded);
            Assert.Equal(FavoriteLibraryService.ErrorCodeNoValidTracks, noHashBatch.ErrorCode);

            transport.FailPlaylistId = "20";
            var partial = await favorites.AddTracksToPlaylistsAsync(
                [track],
                [new PlaylistTarget("10", "Good"), new PlaylistTarget("20", "Bad")]);
            Assert.True(partial.Succeeded);
            Assert.Equal(OperationSeverity.Warning, partial.Severity);
            Assert.Equal(["Good"], partial.Value!.SucceededPlaylists);
            Assert.Equal(["Bad"], partial.Value!.FailedPlaylists);

            // 4. 红心切换与纯 Track 快照
            Assert.True(await favorites.ToggleLikeAsync(track, currentIsLiked: false));
            Assert.True(favorites.IsLiked("h001"));
            Assert.True(favorites.TryGetLikePlaylistSnapshot(out var snapshot));
            Assert.True(snapshot.Playlist.IsLikePlaylist);
            Assert.Equal("H001", Assert.Single(snapshot.Tracks).Hash);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public void JellyfinClientResolvesStreamUrlFromCorePreferences()
    {
        var prefs = new StubCorePreferences();
        var client = new JellyfinClient(new StubHttpClientFactory(), prefs);
        var fp = client.GetServerFingerprint("https://jf.example.com/");
        prefs.Servers[fp] = new JellyfinConnectionOptions("https://jf.example.com/", "u42", "secret-key");

        var pseudo = client.BuildPseudoPath(fp, "item-9");
        var streamUrl = client.BuildStreamUrlFromPseudoPath(pseudo);

        Assert.Equal("jellyfin://" + fp + "/item-9", pseudo);
        Assert.Equal("https://jf.example.com/Audio/item-9/stream?static=true&api_key=secret-key", streamUrl);
        Assert.Null(client.BuildStreamUrlFromPseudoPath("jellyfin://missing/item-9"));
    }

    [Fact]
    public async Task PersonalFmEngineManagesPureTrackQueueWithoutSongItem()
    {
        var transport = new StubDomainTransport();
        var session = new KgSessionManager(new CookieContainer());
        var storage = new CoreStorageContext(Path.Combine(_root, "fm", "data"), Path.Combine(_root, "fm", "cache"));
        try
        {
            var kv = new SqliteKvStore(storage);
            var localRec = new LocalDailyRecommendService(
                new SearchClient(transport, session),
                new StubHttpClientFactory(),
                new DailyRecommendCacheService(kv),
                kvStore: kv);

            using var engine = new PersonalFmEngine(new RecommendClient(transport, session), localRec);

            var preview = await engine.FetchPreviewAsync(PersonalFmMode.Normal, PersonalFmSongPoolId.Taste);
            Assert.Equal(2, preview.Count);
            Assert.All(preview, t => Assert.Equal(TrackPlaybackSource.PersonalFm, t.PlaybackSource));

            var started = await engine.StartAsync(preview, PersonalFmMode.Normal, PersonalFmSongPoolId.Taste);
            Assert.NotNull(started);
            Assert.Equal("FM1", started!.Track.Hash);

            var next = await engine.PlayNextAsync(playtimeSeconds: 30, isOverplay: false, trackFinished: false);
            Assert.True(next.Success);
            Assert.Equal("FM2", next.PlaybackRequest!.Track.Hash);

            var prev = await engine.PlayPreviousAsync();
            Assert.NotNull(prev);
            Assert.Equal("FM1", prev!.Track.Hash);

            Assert.True(engine.AdvanceForAutoTransition(preview[1]));
            Assert.Equal("FM2", engine.CurrentTrack?.Hash);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task PlaybackHistoryAndCloudSyncWorkWithIsolatedStorageAndTracks()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "hist", "data"), Path.Combine(_root, "hist", "cache"));
        try
        {
            var transport = new StubDomainTransport();
            var session = new KgSessionManager(new CookieContainer());
            session.Session.UserId = "88";
            session.Session.Token = "tok88";

            using var cloudSync = new CloudListeningSyncService(
                new ReportClient(transport, session),
                new UserClient(transport, session),
                new SongClient(transport, session),
                session);
            using var history = new PlaybackHistoryService(
                session,
                cloudSync,
                storage: storage,
                kvStore: new SqliteKvStore(storage),
                clientName: ListeningClients.Desktop);

            history.OnTrackStarted(new Track
            {
                Hash = "HIST1",
                Name = "History Track",
                Singer = "History Artist",
                AlbumAudioId = 9001,
                DurationSeconds = 180
            });
            history.Tick(10, 1.0, counting: true);
            history.Tick(25, 1.0, counting: true);
            history.OnPlaybackStopped();
            await history.DrainAsync();

            var page = await history.GetTimelinePageAsync(ListeningRange.All, cursor: null, pageSize: 10);
            Assert.Single(page.Items);
            Assert.Equal("History Track", page.Items[0].Song.Name);

            var grade = await cloudSync.RefreshGradeInfoAsync(force: true);
            Assert.NotNull(grade);
            Assert.Equal(3600, grade!.TotalListenSeconds);

            cloudSync.NotifyAuthStateChanged(isLoggedIn: false);
            Assert.Null(cloudSync.CurrentGrade);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task DailyRecommendOrchestratorProbesCachesHidesMissingAndFallsBackToNative()
    {
        Assert.Equal(["all", "netease", "qqmusic", "kugou"],
            DailyRecommendOrchestrator.BuildAvailableSourceKeys(new HashSet<string> { "all", "qqmusic", "netease" }));
        Assert.Equal(["netease", "kugou"],
            DailyRecommendOrchestrator.BuildAvailableSourceKeys(new HashSet<string> { "all", "netease" }));
        Assert.Equal(["kugou"],
            DailyRecommendOrchestrator.BuildAvailableSourceKeys(new HashSet<string>()));

        var storage = new CoreStorageContext(Path.Combine(_root, "daily", "data"), Path.Combine(_root, "daily", "cache"));
        try
        {
            var kv = new SqliteKvStore(storage);
            var cache = new DailyRecommendCacheService(kv);
            var session = new KgSessionManager(new CookieContainer());
            session.Session.UserId = "99";
            var transport = new StubDomainTransport();

            var feeds = new Dictionary<string, string?>
            {
                ["all"] = BuildDailyJson("聚合", "ALL1", "聚合曲"),
                ["netease"] = BuildDailyJson("网易云", "NE1", "网易云曲"),
                ["qqmusic"] = BuildDailyJson("QQ 音乐", "QQ1", "QQ 曲"),
                ["ytmusic"] = null // HTTP 404
            };
            var handler = new DailyFeedStubHandler(feeds);
            using var http = new HttpClient(handler);
            var orchestrator = new DailyRecommendOrchestrator(
                new RecommendClient(transport, session),
                new CustomDailyRecommendClient(http, disposeClient: false),
                localRecService: null,
                cache,
                session);

            const string url = "https://example.invalid/sub/core-test/all.json";
            var cfg = new DailyRecommendSourceConfig(true, false, url, "tok", "qqmusic");

            // 1. 首次并发探测：隐藏 404 的 ytmusic，选中 qqmusic
            var first = await orchestrator.LoadAsync(cfg, "qqmusic", forceRefresh: false, probeAllCustomSources: true);
            Assert.Equal(["all", "netease", "qqmusic", "kugou"], first.AvailableSourceKeys);
            Assert.Equal("qqmusic", first.ResolvedSource);
            Assert.Equal("QQ 曲", Assert.Single(first.Response!.Songs).Name);
            var countAfterProbe = handler.RequestCount;

            // 2. 切换到 netease 命中缓存，零新增 HTTP 请求
            var switched = await orchestrator.LoadAsync(cfg, "netease", forceRefresh: false, probeAllCustomSources: true);
            Assert.Equal("netease", switched.ResolvedSource);
            Assert.Equal("网易云曲", Assert.Single(switched.Response!.Songs).Name);
            Assert.Equal(countAfterProbe, handler.RequestCount);

            // 3. 强刷且 qqmusic 变 404 -> 隐藏 qqmusic 与冗余 all，自动切到 netease 并驱逐旧缓存
            feeds["qqmusic"] = null;
            var refreshed = await orchestrator.LoadAsync(cfg, "qqmusic", forceRefresh: true, probeAllCustomSources: true);
            Assert.Equal(["netease", "kugou"], refreshed.AvailableSourceKeys);
            Assert.Equal("netease", refreshed.ResolvedSource);
            Assert.False(cache.TryGetFresh(DailyRecommendCachePolicy.BuildCustomKey(url, "qqmusic"), out _));

            // 4. 单源直拉模式（CLI）失败时直接回退酷狗原生且不额外并发探测
            feeds["ytmusic"] = null;
            var beforeSingle = handler.RequestCount;
            var singleFallback = await orchestrator.LoadAsync(cfg, "ytmusic", forceRefresh: true, probeAllCustomSources: false);
            Assert.Equal(beforeSingle + 1, handler.RequestCount);
            Assert.True(singleFallback.FellBackToNative);
            Assert.NotNull(singleFallback.FallbackNotice);
            Assert.Equal("酷狗原生曲", Assert.Single(singleFallback.Response!.Songs).Name);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task FavoriteLibraryServicePaginatesLargeLikePlaylistContiguouslyAt300PerPage()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "fav-page", "data"), Path.Combine(_root, "fav-page", "cache"));
        try
        {
            var kv = new SqliteKvStore(storage);
            var transport = new StubDomainTransport { LargeLikeTotalCount = 650 };
            var session = new KgSessionManager(new CookieContainer());
            session.Session.UserId = "505";
            session.Session.Token = "tok-505";

            var favorites = new FavoriteLibraryService(
                new UserClient(transport, session),
                new PlaylistClient(transport, session),
                session,
                storage: storage,
                kvStore: kv);

            Assert.True(await favorites.EnsureLikeListLoadedAsync());
            Assert.Equal([(0, 300), (300, 300), (600, 300)], transport.LikeSongWindows);
            Assert.True(favorites.IsLiked("like-hash-0"));
            Assert.True(favorites.IsLiked("like-hash-649"));

            // 非强制重复调用命中同账号已同步状态，不发新请求
            Assert.True(await favorites.EnsureLikeListLoadedAsync(force: false));
            Assert.Equal(3, transport.LikeSongWindows.Count);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    private static string BuildDailyJson(string subtitle, string hash, string name) =>
        JsonSerializer.Serialize(new
        {
            status = 1,
            error_code = 0,
            data = new
            {
                creation_date = "20261222",
                sub_title = subtitle,
                song_list = new[]
                {
                    new { songname = name, author_name = "测试歌手", hash, time_length = 200 }
                }
            }
        });

    private sealed class DailyFeedStubHandler(Dictionary<string, string?> feeds) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var file = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "all.json";
            var source = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? file[..^5] : "all";
            if (!feeds.TryGetValue(source, out var json) || json is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubCorePreferences : ICorePreferences
    {
        public Dictionary<string, JellyfinConnectionOptions> Servers { get; } = new(StringComparer.Ordinal);
        public bool IsLocalDailyRecommendEnabled => false;
        public JellyfinConnectionOptions? TryGetJellyfinServer(string fingerprint) =>
            Servers.TryGetValue(fingerprint, out var opt) ? opt : null;
        public IReadOnlyList<LegacyLocalFolderEntry> GetLegacyLocalFolders() => [];
        public void RemoveLegacyLocalFolder(string folderPath) { }
        public void Save() { }
    }

    private sealed class StubDomainTransport : IKgTransport
    {
        public int PlaylistErrorCode { get; set; }
        public string? FailPlaylistId { get; set; }
        public int LargeLikeTotalCount { get; set; }
        public List<(int BeginIdx, int PageSize)> LikeSongWindows { get; } = [];

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            switch (request.Path)
            {
                case "/v7/get_all_list":
                    if (PlaylistErrorCode != 0)
                    {
                        return Task.FromResult(JsonSerializer.SerializeToElement(new
                        {
                            status = 0,
                            error_code = PlaylistErrorCode
                        }));
                    }

                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new
                        {
                            list_count = 2,
                            info = new[]
                            {
                                new { listid = 2, name = "我喜欢", list_create_gid = "gid-like", type = 0, is_def = 2 },
                                new { listid = 10, name = "My List", list_create_gid = "gid-10", type = 0, is_def = 0 }
                            }
                        }
                    }));

                case "/pubsongs/v2/get_other_list_file_nofilt":
                    var beginIdx = int.Parse(request.Params["begin_idx"]);
                    var pageSize = int.Parse(request.Params["pagesize"]);
                    LikeSongWindows.Add((beginIdx, pageSize));
                    var total = LargeLikeTotalCount;
                    var count = Math.Max(0, Math.Min(pageSize, total - beginIdx));
                    var songs = Enumerable.Range(beginIdx, count)
                        .Select(i => new { name = $"Like {i}", hash = $"like-hash-{i}", fileid = i + 1 })
                        .ToArray();
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new { count = total, songs }
                    }));

                case "/everyday_song_recommend":
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        error_code = 0,
                        data = new
                        {
                            creation_date = "20261222",
                            sub_title = "酷狗原生",
                            song_list = new[]
                            {
                                new { songname = "酷狗原生曲", author_name = "原生歌手", hash = "KG_NATIVE_1", time_length = 210 }
                            }
                        }
                    }));

                case "/cloudlist.service/v6/add_song":
                    var body = request.Body as JsonObject;
                    var listId = body?["listid"]?.ToString();
                    var ok = !string.Equals(listId, FailPlaylistId, StringComparison.Ordinal);
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { status = ok ? 1 : 0 }));

                case "/v2/personal_recommend":
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new
                        {
                            song_list = new[]
                            {
                                new { songname = "FM Song 1", author_name = "FM Artist", hash = "FM1", audio_id = 101L, time_length = 180 },
                                new { songname = "FM Song 2", author_name = "FM Artist", hash = "FM2", audio_id = 102L, time_length = 200 }
                            }
                        }
                    }));

                case "/v2/get_grade_info":
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        errcode = 0,
                        data = new { p_grade = 5, d_sec = 3600L }
                    }));

                default:
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { status = 1 }));
            }
        }
    }
}
