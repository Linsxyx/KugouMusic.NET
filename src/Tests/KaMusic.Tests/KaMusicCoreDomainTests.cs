using System.Net;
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
///     Step 3B 纯无 UI 核心领域服务与 KaMusicRuntime 并发隔离单测（不加 App storage 串行锁）。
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
