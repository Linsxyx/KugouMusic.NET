using System.IO.Compression;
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
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KuGou.Net.util;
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
    public async Task CsccProtocol_HandshakeEncryptsAndReusesSessionAndInvalidatesOnFailure()
    {
        const string fixedField2 = "11223344556677889900aabbccddeeff";
        var transport = new CsccStubTransport(fixedField2);
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "123456";
        session.Session.Token = "tok-cscc-test";
        session.Session.InstallGuid = "0123456789abcdef0123456789abcdef";
        session.Session.InstallDev = "TestDevice";

        var rawReportApi = new RawReportApi(transport) { CsccField2Factory = () => fixedField2 };
        var reportClient = new ReportClient(rawReportApi, session);

        var startRes = await reportClient.ReportListenEventAsync("start", 987654);
        Assert.True(startRes.Accepted);
        Assert.Equal("/v2/post", startRes.Stage);

        var endRes = await reportClient.ReportListenEventAsync("end", 987654, durationMs: 45_678, state: "完整播放");
        Assert.True(endRes.Accepted);

        // 会话被缓存复用：qrydid + gen 各只发一次，post 发两次
        Assert.Equal(1, transport.CountByPath("/v3/qrydid"));
        Assert.Equal(1, transport.CountByPath("/v2/gen"));
        Assert.Equal(2, transport.CountByPath("/v2/post"));

        // 核验请求隔离头与签名：ClearDefaultHeaders=true、qrydid 不带 KG-Rec/User-Agent、gen/post 带 Cscc UA
        var qryReq = transport.Requests.First(r => r.Path == "/v3/qrydid");
        Assert.True(qryReq.ClearDefaultHeaders);
        Assert.True(qryReq.ClearDefaultParams);
        Assert.True(qryReq.NotSignature);
        Assert.DoesNotContain("KG-Rec", qryReq.CustomHeaders!.Keys);
        Assert.Equal("and02", qryReq.Params["appid"]);

        var genReq = transport.Requests.First(r => r.Path == "/v2/gen");
        Assert.True(genReq.ClearDefaultHeaders);
        Assert.Equal("1", genReq.CustomHeaders!["KG-Rec"]);
        Assert.Contains("CsccGen", genReq.CustomHeaders!["User-Agent"]);

        var postReqs = transport.Requests.Where(r => r.Path == "/v2/post").ToList();
        Assert.Equal("1", postReqs[0].CustomHeaders!["KG-Rec"]);
        Assert.Contains("CsccPost", postReqs[0].CustomHeaders!["User-Agent"]);
        Assert.Contains("type_id=20431", transport.DecryptedPostEvents[0]);
        Assert.Contains("mixsongid=987654", transport.DecryptedPostEvents[0]);
        Assert.Contains("mod=TestDevice", transport.DecryptedPostEvents[0]);
        Assert.Contains("type_id=4", transport.DecryptedPostEvents[1]);
        Assert.Contains("duration=45678", transport.DecryptedPostEvents[1]);
        Assert.Contains("state=完整播放", transport.DecryptedPostEvents[1]);

        // 上游返回 1203 拒绝时作废会话且不自动重试；下一次上报重新建会话
        transport.FailNextPost = true;
        var failedRes = await reportClient.ReportListenEventAsync("start", 111222);
        Assert.False(failedRes.Accepted);
        Assert.Equal(1203, failedRes.ErrorCode);
        Assert.Equal(3, transport.CountByPath("/v2/post"));

        var afterFailRes = await reportClient.ReportListenEventAsync("start", 111222);
        Assert.True(afterFailRes.Accepted);
        Assert.Equal(2, transport.CountByPath("/v3/qrydid"));
        Assert.Equal(2, transport.CountByPath("/v2/gen"));
    }

    [Fact]
    public async Task YouthPlayHistory_UploadBatchDeleteTombstoneAndGradeHeadersAlignWithConceptProtocol()
    {
        var transport = new StubDomainTransport();
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "888";
        session.Session.Token = "tok888";
        session.Session.Dfid = "dfid-888";
        session.Session.Mid = "mid-888";

        var reportClient = new ReportClient(transport, session);
        var userClient = new UserClient(transport, session);

        // 1. 超过 100 首时自动按每批 100 首串行分批上传并逐条确认
        var entries = Enumerable.Range(1, 105)
            .Select(i => new PlayHistoryUploadEntry(10_000 + i, 1_700_000_000 + i, 1, 1))
            .ToList();
        var batchRes = await reportClient.UploadYouthPlayHistoryBatchAsync(entries);
        Assert.True(batchRes.Accepted);
        Assert.Equal(105, batchRes.UploadedMixSongIds.Count);
        Assert.Empty(batchRes.FailedMixSongIds);

        var uploadRequests = transport.CapturedRequests.Where(r => r.Path == "/playhistory/youth/v1/upload_songs").ToList();
        Assert.Equal(2, uploadRequests.Count);
        Assert.Equal(KuGouConfig.ConceptClientVer, uploadRequests[0].Params["clientver"]);
        Assert.Equal(KuGouConfig.AppId, uploadRequests[0].Params["appid"]);
        Assert.True(uploadRequests[0].ClearDefaultParams);

        // 2. 删除 op=0 墓碑逐条校验：未确认时必须返回 Accepted=false
        transport.YouthUploadRejectIds.Add(20_002);
        var deletePartial = await reportClient.RemoveYouthPlayHistoryAsync([20_001, 20_002], 1_700_001_000);
        Assert.False(deletePartial.Accepted);
        Assert.Equal([20_001L], deletePartial.UploadedMixSongIds);
        Assert.Equal([20_002L], deletePartial.FailedMixSongIds);

        // 3. 拉取概念版云端历史：保留 op=0 墓碑且规范化封面域名与协议
        var page = await userClient.GetPlayHistoryPageAsync("cursor-1");
        Assert.NotNull(page);
        Assert.Equal("cursor-2", page!.Cursor);
        Assert.True(page.HasMore);
        Assert.Equal(2, page.Items.Count);
        Assert.False(page.Items[0].IsTombstone);
        Assert.Equal("https://imge.kugou.com/cover/400.jpg", page.Items[0].Info!.Cover);
        Assert.True(page.Items[1].IsTombstone);
        Assert.Equal(456L, page.Items[1].MixSongId);

        // 4. GradeInfo 请求头与请求体 mid 必须一致，且 duration（分钟）回退换算为秒
        var grade = await reportClient.GetGradeInfoAsync();
        Assert.NotNull(grade);
        Assert.Equal(3600L, grade!.EffectiveListenSeconds);
        var gradeReq = transport.CapturedRequests.Last(r => r.Path == "/v2/get_grade_info");
        Assert.Equal("mid-888", gradeReq.CustomHeaders!["mid"]);
        Assert.Equal("mid-888", ((JsonObject)gradeReq.Body!)["mid"]!.GetValue<string>());

        var durationOnlyGrade = new GradeInfoModel { Status = 1, ErrorCode = 0, TotalListenSeconds = null, DurationSeconds = 120 };
        Assert.Equal(7200L, durationOnlyGrade.EffectiveListenSeconds);

        // 5. KgSignatureHandler 在 ClearDefaultHeaders=true 时不得注入默认酷狗网关头
        var capturedHttpRequests = new List<HttpRequestMessage>();
        var captureHandler = new CaptureHttpHandler(capturedHttpRequests);
        using var httpClient = KgHttpClientFactory.CreateHttpClient(new CookieContainer(), session, captureHandler);
        var realTransport = new KgHttpTransport(httpClient);
        await realTransport.SendBytesAsync(new KgRequest
        {
            Method = HttpMethod.Post,
            BaseUrl = "http://d.kugou.com",
            Path = "/v3/qrydid",
            Params = new Dictionary<string, string> { ["appid"] = "and02", ["_t"] = "1700000000", ["sign"] = "abc" },
            BinaryBody = Encoding.UTF8.GetBytes("{}"),
            ContentType = "application/octet-stream",
            ClearDefaultParams = true,
            ClearDefaultHeaders = true,
            NotSignature = true,
            SignatureType = SignatureType.None,
            CustomHeaders = new Dictionary<string, string>()
        });

        var sent = Assert.Single(capturedHttpRequests);
        Assert.False(sent.Headers.Contains("User-Agent"));
        Assert.False(sent.Headers.Contains("dfid"));
        Assert.False(sent.Headers.Contains("mid"));
        Assert.False(sent.Headers.Contains("kg-rc"));
        Assert.False(sent.Headers.Contains("kg-thash"));
        Assert.False(sent.Headers.Contains("kg-rec"));
        Assert.False(sent.Headers.Contains("kg-rf"));
        Assert.Equal("application/octet-stream", sent.Content!.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task CloudListeningSyncService_ImmediateYouthUploadAndDecoupledCsccAndGradeSync()
    {
        const string fixedField2 = "ffeeddccbbaa00998877665544332211";
        var now = 100.0;
        var transport = new CsccStubTransport(fixedField2);
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "777";
        session.Session.Token = "tok777";
        session.Session.InstallGuid = "abcdef0123456789abcdef0123456789";

        var rawReportApi = new RawReportApi(transport) { CsccField2Factory = () => fixedField2 };
        using var cloudSync = new CloudListeningSyncService(
            new ReportClient(rawReportApi, session),
            new UserClient(transport, session),
            new SongClient(transport, session),
            session,
            clock: () => now,
            delayAsync: (delay, _) =>
            {
                now += delay.TotalSeconds;
                return Task.CompletedTask;
            });

        var track = new Track
        {
            Hash = "SYNC1",
            Name = "Sync Track",
            Singer = "Sync Artist",
            AlbumAudioId = 556677,
            DurationSeconds = 200
        };

        // 起播即上传概念版云端历史并触发 CSCC start
        cloudSync.OnTrackStarted(track);

        var listeningTrack = TrackListeningMapper.ToListeningTrack(track)!;
        // 累计 60 秒实听：同时累计 CSCC 段时长与独立触发 60s /v2/get_grade_info 上报
        now += 60.0;
        cloudSync.OnListenTimeCredited(listeningTrack, 60_000);

        // 自然播完 -> CSCC end（完整播放）；随后 Stop 不重复发 end
        cloudSync.OnTrackCompleted();
        await cloudSync.FlushCsccAsync();
        cloudSync.OnPlaybackStopped();
        await cloudSync.FlushCsccAsync();

        for (var i = 0; i < 40 && transport.CountByPath("/v2/get_grade_info") < 2; i++)
            await Task.Delay(25);

        Assert.Equal(1, transport.CountByPath("/playhistory/youth/v1/upload_songs"));
        Assert.Equal(2, transport.CountByPath("/v2/post"));
        Assert.Contains("type_id=20431", transport.DecryptedPostEvents[0]);
        Assert.Contains("type_id=4", transport.DecryptedPostEvents[1]);
        Assert.Contains("duration=60000", transport.DecryptedPostEvents[1]);
        Assert.Contains("state=完整播放", transport.DecryptedPostEvents[1]);
        Assert.True(transport.CountByPath("/v2/get_grade_info") >= 2);
        // UI 展示值保持服务端真实确认值（不叠加本地乐观值），后台上报账本保持单调递增
        Assert.Equal(3600L, cloudSync.CurrentGrade?.TotalListenSeconds);
        Assert.Equal(3660L, cloudSync.GradeLedgerSeconds);

        // 上报接口直接解析服务端返回的 d_sec / 等级信息供诊断与对账
        var directReport = await new ReportClient(rawReportApi, session).ReportGradeProgressAsync(3600, 60);
        Assert.True(directReport.Accepted);
        Assert.Equal(3600L, directReport.ServerTotalSeconds);
        Assert.Equal(3600L, directReport.ServerEffectiveSeconds);
        Assert.Equal(5, directReport.ServerGrade);

        // 退出释放前必须把在途曲目的 CSCC end（中断播放）送出，避免最后一首歌丢失
        var closingTrack = new Track
        {
            Hash = "SYNC2",
            Name = "Closing Track",
            Singer = "Sync Artist",
            AlbumAudioId = 889900,
            DurationSeconds = 180
        };
        cloudSync.OnTrackStarted(closingTrack);
        now += 15.0;
        cloudSync.OnListenTimeCredited(TrackListeningMapper.ToListeningTrack(closingTrack)!, 15_000);
        cloudSync.Dispose();

        Assert.Equal(4, transport.CountByPath("/v2/post"));
        Assert.Contains("mixsongid=889900", transport.DecryptedPostEvents[2]);
        Assert.Contains("type_id=20431", transport.DecryptedPostEvents[2]);
        Assert.Contains("mixsongid=889900", transport.DecryptedPostEvents[3]);
        Assert.Contains("type_id=4", transport.DecryptedPostEvents[3]);
        Assert.Contains("state=中断播放", transport.DecryptedPostEvents[3]);
    }

    [Fact]
    public void CloudPlayHistoryReplayEngine_ReplaysMultiPageTombstonesWatermarksAndOrdering()
    {
        // 1. 多页日志重放：跨页更新、op=0 墓碑移除、缺 ot 重加与旧时间不得覆盖新时间
        var replay = new CloudPlayHistoryReplayEngine();
        replay.ApplyPage(
        [
            MakeCloudHistoryItem(123, playedAtSec: 1_760_000_000, playCount: 1, op: 1, name: "A-old"),
            MakeCloudHistoryItem(456, playedAtSec: 0, playCount: 0, op: 0, name: null),
            MakeCloudHistoryItem(999, playedAtSec: 1_760_000_020, playCount: 2, op: 1, name: "NewFirst")
        ]);
        replay.ApplyPage(
        [
            MakeCloudHistoryItem(123, playedAtSec: 1_760_000_005, playCount: 3, op: 1, name: "A-new"),
            MakeCloudHistoryItem(456, playedAtSec: 0, playCount: 1, op: 1, name: "Restored456"),
            MakeCloudHistoryItem(789, playedAtSec: 1_760_000_009, playCount: 1, op: 1, name: "B"),
            MakeCloudHistoryItem(999, playedAtSec: 1_760_000_001, playCount: 1, op: 1, name: "Stale999")
        ]);

        var records = replay.BuildSortedRecords();
        Assert.Equal([999L, 789L, 123L, 456L], records.Select(r => r.MixSongId).ToArray());
        Assert.Equal("NewFirst", records[0].Name);
        Assert.Equal(1_760_000_020L, records[0].PlayedAtUnixSeconds);
        Assert.Equal("A-new", records[2].Name);
        Assert.Equal(1_760_000_005L, records[2].PlayedAtUnixSeconds);

        // 2. 删除水位阻止早于/等于删除时间的过期快照复活；墓碑到达后解除水位，同秒或更晚的新播可恢复
        const long deletedAt = 1_700_000_000;
        var staleReplay = new CloudPlayHistoryReplayEngine(new Dictionary<long, long> { [123] = deletedAt });
        staleReplay.ApplyPage([MakeCloudHistoryItem(123, playedAtSec: deletedAt - 5, playCount: 1, op: 1, name: "Stale")]);
        Assert.Empty(staleReplay.BuildSortedRecords());
        Assert.True(staleReplay.RemainingDeletedWatermarks.ContainsKey(123));

        var sameSecReplay = new CloudPlayHistoryReplayEngine(new Dictionary<long, long> { [123] = deletedAt });
        sameSecReplay.ApplyPage(
        [
            MakeCloudHistoryItem(123, playedAtSec: deletedAt, playCount: 0, op: 0, name: null),
            MakeCloudHistoryItem(123, playedAtSec: deletedAt, playCount: 1, op: 1, name: "ReplayedSameSec")
        ]);
        var restored = Assert.Single(sameSecReplay.BuildSortedRecords());
        Assert.Equal(123L, restored.MixSongId);
        Assert.False(sameSecReplay.RemainingDeletedWatermarks.ContainsKey(123));

        // 3. 倒序分页场景：前面已看到较新 op=0 墓碑，后续页里更旧的 op=1 不得复活
        var reverseReplay = new CloudPlayHistoryReplayEngine();
        reverseReplay.ApplyPage([MakeCloudHistoryItem(321, playedAtSec: 1_700_000_200, playCount: 0, op: 0, name: null)]);
        reverseReplay.ApplyPage([MakeCloudHistoryItem(321, playedAtSec: 1_700_000_100, playCount: 1, op: 1, name: "OlderPlay")]);
        Assert.Empty(reverseReplay.BuildSortedRecords());
    }

    [Fact]
    public async Task CloudListeningSyncService_SyncsPersistsCacheHandlesStuckCursorAndDeletesWithWatermark()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "cloud-sync", "data"), Path.Combine(_root, "cloud-sync", "cache"));
        try
        {
            var kv = new SqliteKvStore(storage);
            var transport = new CloudHistorySyncStubTransport();
            var session = new KgSessionManager(new CookieContainer());
            session.Session.UserId = "101";
            session.Session.Token = "tok101";

            transport.PagesByCursor[""] = """
            {"status":1,"errcode":0,"data":{"bp":"p2","has_more":1,"songs":[
              {"mxid":1001,"ot":1760000100,"pc":2,"op":1,"info":{"name":"PC曲","singername":"歌手A","hash":"h1001","album_id":"1","album_name":"专1","image":"http://c1.kgimg.com/1/{size}.jpg","timelen":200000,"album_audio_id":1001}},
              {"mxid":1002,"ot":1760000050,"pc":1,"op":1,"info":{"name":"将被删曲","singername":"歌手B","hash":"h1002","album_audio_id":1002}}
            ]}}
            """;
            transport.PagesByCursor["p2"] = """
            {"status":1,"errcode":0,"data":{"bp":"p3","has_more":0,"songs":[
              {"mxid":1002,"ot":1760000060,"pc":0,"op":0},
              {"mxid":1003,"ot":1760000200,"pc":4,"op":1,"info":{"name":"手机曲","singername":"歌手C","hash":"h1003","album_audio_id":1003}}
            ]}}
            """;

            using (var sync1 = new CloudListeningSyncService(
                       new ReportClient(transport, session),
                       new UserClient(transport, session),
                       new SongClient(transport, session),
                       session,
                       kvStore: kv))
            {
                var res = await sync1.SyncCloudHistoryAsync(force: true);
                Assert.True(res.Success);
                Assert.Equal(2, res.PagesFetched);
                Assert.Equal([1003L, 1001L], res.Records.Select(r => r.MixSongId).ToArray());

                // 重复游标异常时停止翻页、返回明确报错并保留已有已同步记录
                transport.PagesByCursor.Clear();
                transport.PagesByCursor[""] = """{"status":1,"errcode":0,"data":{"bp":"stuck","has_more":1,"songs":[]}}""";
                transport.PagesByCursor["stuck"] = """{"status":1,"errcode":0,"data":{"bp":"stuck","has_more":1,"songs":[]}}""";
                var stuckRes = await sync1.SyncCloudHistoryAsync(force: true);
                Assert.False(stuckRes.Success);
                Assert.Contains("分页未前进", stuckRes.ErrorMessage);
                Assert.Equal([1003L, 1001L], sync1.GetCloudHistoryState().Records.Select(r => r.MixSongId).ToArray());
            }

            // 冷启动/离线重建实例：零网络请求直接从 SQLite KV 秒读缓存
            transport.ResetCounts();
            using var sync2 = new CloudListeningSyncService(
                new ReportClient(transport, session),
                new UserClient(transport, session),
                new SongClient(transport, session),
                session,
                kvStore: kv);

            var cached = sync2.GetCloudHistoryState();
            Assert.True(cached.IsFromCache);
            Assert.Equal([1003L, 1001L], cached.Records.Select(r => r.MixSongId).ToArray());
            Assert.Equal(0, transport.GetHistoryCallCount);

            // 双向删除：op=0 确认后立即更新缓存并写入删除水位，旧快照刷新不得复活
            var del = await sync2.RemoveCloudHistoryAsync([1003L], operatedAtUnixSeconds: 1_760_000_500);
            Assert.True(del.Accepted);
            Assert.Equal([1001L], sync2.GetCloudHistoryState().Records.Select(r => r.MixSongId).ToArray());

            transport.PagesByCursor.Clear();
            transport.PagesByCursor[""] = """
            {"status":1,"errcode":0,"data":{"bp":"end","has_more":0,"songs":[
              {"mxid":1003,"ot":1760000200,"pc":4,"op":1,"info":{"name":"手机曲","singername":"歌手C","hash":"h1003","album_audio_id":1003}},
              {"mxid":1001,"ot":1760000100,"pc":2,"op":1,"info":{"name":"PC曲","singername":"歌手A","hash":"h1001","album_audio_id":1001}}
            ]}}
            """;
            var afterDelSync = await sync2.SyncCloudHistoryAsync(force: true);
            Assert.True(afterDelSync.Success);
            Assert.Equal([1001L], afterDelSync.Records.Select(r => r.MixSongId).ToArray());

            // 账号切换严格隔离
            session.Session.UserId = "202";
            session.Session.Token = "tok202";
            sync2.NotifyAuthStateChanged(isLoggedIn: true);
            Assert.Empty(sync2.GetCloudHistoryState().Records);

            // 登出清空内存态
            session.Session.UserId = "0";
            session.Session.Token = "";
            sync2.NotifyAuthStateChanged(isLoggedIn: false);
            Assert.Empty(sync2.GetCloudHistoryState().Records);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task MergedHistoryTimelineSession_MergesLocalAndCloudAcrossDaysFiltersAndDeletesByIdentity()
    {
        var storage = new CoreStorageContext(Path.Combine(_root, "merged", "data"), Path.Combine(_root, "merged", "cache"));
        try
        {
            storage.EnsureDatabaseCreated();
            var tz = TimeZoneInfo.Utc;
            var store = new ListeningHistoryStore(storage.CreateConnection, tz);

            var day3 = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero); // Today
            var day2 = new DateTimeOffset(2026, 12, 21, 15, 0, 0, TimeSpan.Zero); // Yesterday (Cloud only)
            var day1 = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);  // 2 days ago (Local only)

            // 本地播放：Day3 有 MixSongId=501 的歌（缺封面）+ 仅 Hash 的旧在线记录（mixSongId=0, hash=h502）；Day1 有本地文件
            var local501 = ListeningTrack.From(new ListeningTrackInput
            {
                Source = ListeningSource.Online,
                Name = "共听曲501",
                SingerText = "歌手501",
                Hash = "h501",
                MixSongId = 501,
                Cover = null
            })!;
            var legacyHash502 = ListeningTrack.From(new ListeningTrackInput
            {
                Source = ListeningSource.Online,
                Name = "旧Hash曲502",
                SingerText = "歌手502",
                Hash = "h502",
                MixSongId = 0
            })!;
            var localFile = ListeningTrack.From(new ListeningTrackInput
            {
                Source = ListeningSource.Local,
                Name = "本地无损",
                SingerText = "本地歌手",
                LocalPath = "/music/local.flac"
            })!;

            store.BeginPlay("101", local501, day3, ListeningClients.Desktop);
            store.BeginPlay("101", legacyHash502, day3.AddMinutes(-30), ListeningClients.Desktop);
            store.BeginPlay("101", localFile, day1, ListeningClients.Desktop);

            var query = new ListeningStatsQuery(store);
            IReadOnlyList<CloudHistoryRecord> cloudRecords =
            [
                // Day3 同曲 501 在手机上更新播放（11:00 > 10:00）且有封面 -> 应合并为一行并补齐封面
                new CloudHistoryRecord
                {
                    RecordKey = "mxid:501",
                    MixSongId = 501,
                    PlayedAtUnixSeconds = day3.AddHours(1).ToUnixTimeSeconds(),
                    PlayCount = 5,
                    Name = "共听曲501",
                    SingerText = "歌手501",
                    Hash = "h501",
                    Cover = "https://imge.kugou.com/501.jpg"
                },
                // Day3 同 Hash 曲 502 在云端带 mixSongId=502 -> 应与本地旧 Hash 记录合并并回填 CloudMixSongId
                new CloudHistoryRecord
                {
                    RecordKey = "mxid:502",
                    MixSongId = 502,
                    PlayedAtUnixSeconds = day3.AddMinutes(-10).ToUnixTimeSeconds(),
                    PlayCount = 2,
                    Name = "旧Hash曲502",
                    SingerText = "歌手502",
                    Hash = "H502"
                },
                // Day2 仅手机播放（PC 零记录的一天）-> 应插在 Day3 与 Day1 之间
                new CloudHistoryRecord
                {
                    RecordKey = "mxid:600",
                    MixSongId = 600,
                    PlayedAtUnixSeconds = day2.ToUnixTimeSeconds(),
                    PlayCount = 3,
                    Name = "手机独享曲600",
                    SingerText = "手机歌手",
                    Hash = "h600"
                },
                // 无时间戳的更早云端记录 -> 仅在 ListeningRange.All 下排在末尾
                new CloudHistoryRecord
                {
                    RecordKey = "mxid:700",
                    MixSongId = 700,
                    PlayedAtUnixSeconds = 0,
                    PlayCount = 1,
                    Name = "早期无时间云端曲",
                    SingerText = "早期歌手",
                    Hash = "h700"
                }
            ];

            // 用 pageSize=2 测试多页两路归并，验证顺序、去重、补全与无漏项
            var allSession = new MergedHistoryTimelineSession(
                (cursor, size) => Task.FromResult(query.GetTimelinePage("101", ListeningRange.All, cursor, size)),
                cloudRecords,
                ListeningRange.All,
                HistorySourceFilter.All,
                localChunkSize: 2,
                timeZone: tz);

            var allMerged = new List<MergedTimelineEntry>();
            while (allSession.HasMore)
            {
                var page = await allSession.LoadNextPageAsync(pageSize: 2);
                if (page.Count == 0)
                    break;
                allMerged.AddRange(page);
            }

            Assert.Equal(5, allMerged.Count);
            // Day3: 501 (11:00) -> 502 (09:50)
            Assert.Equal(new DateOnly(2026, 12, 22), allMerged[0].Day);
            Assert.Equal("共听曲501", allMerged[0].Song.Name);
            Assert.True(allMerged[0].HasLocal && allMerged[0].HasCloud);
            Assert.Equal("https://imge.kugou.com/501.jpg", allMerged[0].Song.Cover);
            Assert.Equal(day3.AddHours(1), allMerged[0].LastPlayedAt);

            Assert.Equal(new DateOnly(2026, 12, 22), allMerged[1].Day);
            Assert.Equal("旧Hash曲502", allMerged[1].Song.Name);
            Assert.True(allMerged[1].HasLocal && allMerged[1].HasCloud);
            Assert.Equal(502L, allMerged[1].CloudMixSongId);

            // Day2: 手机独享曲 600
            Assert.Equal(new DateOnly(2026, 12, 21), allMerged[2].Day);
            Assert.True(allMerged[2].IsCloudOnly);
            Assert.Equal(600L, allMerged[2].CloudMixSongId);

            // Day1: 本地无损文件
            Assert.Equal(new DateOnly(2026, 12, 20), allMerged[3].Day);
            Assert.True(allMerged[3].HasLocal && !allMerged[3].HasCloud);

            // 末尾: 无时间云端曲
            Assert.Equal(DateOnly.MinValue, allMerged[4].Day);
            Assert.True(allMerged[4].IsCloudOnly);

            // 有界时间范围排除无时间云端曲，且严格过滤日期
            var last7 = ListeningRange.Create(ListeningRangeKind.Last7Days, new DateOnly(2026, 12, 22));
            var cloudOnlySession = new MergedHistoryTimelineSession(
                (cursor, size) => Task.FromResult(query.GetTimelinePage("101", last7, cursor, size)),
                cloudRecords,
                last7,
                HistorySourceFilter.CloudOnly,
                timeZone: tz);
            var cloudOnlyItems = await cloudOnlySession.LoadNextPageAsync(20);
            Assert.Equal([501L, 502L, 600L], cloudOnlyItems.Select(x => x.CloudMixSongId).ToArray());

            // LocalOnly 仅返回本机记录，不混入云端独享曲
            var localOnlySession = new MergedHistoryTimelineSession(
                (cursor, size) => Task.FromResult(query.GetTimelinePage("101", ListeningRange.All, cursor, size)),
                cloudRecords,
                ListeningRange.All,
                HistorySourceFilter.LocalOnly,
                timeZone: tz);
            var localOnlyItems = await localOnlySession.LoadNextPageAsync(20);
            Assert.Equal(["共听曲501", "旧Hash曲502", "本地无损"], localOnlyItems.Select(x => x.Song.Name).ToArray());

            // 按身份删除：删 502（含旧 hash 键）应清掉本地 legacyHash502，不伤及本地无损和 501
            var deleted = store.DeleteSongByIdentity("101", songKey: null, mixSongId: 502, hash: "H502");
            Assert.Equal(1, deleted);
            var remaining = query.GetTimelinePage("101", ListeningRange.All, null, 20);
            Assert.Equal(["共听曲501", "本地无损"], remaining.Items.Select(x => x.Song.Name).ToArray());
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task CommentProtocol_MainRankFloorSendReplyAndDeleteWorkEndToEnd()
    {
        var transport = new CommentStubTransport();
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "6688";
        session.Session.Token = "tok-cmt-6688";
        session.Session.Dfid = "dfid-cmt";
        session.Session.Mid = "mid-cmt";
        session.Session.Uuid = "uuid-cmt";

        var client = new CommentClient(transport, session);

        // 1. 全部评论走新版 /commentmain/v1/cmtlist，解析 star_cmts、weight_list、list、images、childrenid
        var all = await client.GetMusicCommentsAsync("90088", MusicCommentOrder.All, hash: "HASH88", page: 1, pageSize: 20);
        Assert.True(all.IsSuccess);
        Assert.Equal("sp-90088", all.ChildrenId);
        Assert.Equal(1234, all.Count);
        Assert.Single(all.StarComments);
        Assert.True(all.StarComments[0].IsStar);
        Assert.Single(all.HotComments);
        Assert.True(all.HotComments[0].IsHot);
        Assert.Equal("https://imge.kugou.com/cmt/480.jpg", all.HotComments[0].Images![0].Url);
        Assert.Single(all.Comments);
        Assert.Equal(88, all.Comments[0].LikeCount);

        var mainReq = transport.Captured.Last(r => r.Path == "/commentmain/v1/cmtlist");
        Assert.Equal(HttpMethod.Get, mainReq.Method);
        Assert.Equal("HASH88", mainReq.Params["extdata"]);
        Assert.Equal("6688", mainReq.Params["kugouid"]);

        // 2. 热度与最新分别走 /r/v1/rank/topliked 与 /r/v1/rank/newest
        var hot = await client.GetMusicCommentsAsync("90088", MusicCommentOrder.Hot, hash: "HASH88");
        Assert.Equal("热评第一", Assert.Single(hot.Comments).Content);
        var hotReq = transport.Captured.Last(r => r.Path == "/r/v1/rank/topliked");
        Assert.Equal("http://m.comment.service.kugou.com", hotReq.BaseUrl);
        Assert.Equal("HASH88", hotReq.Params["schash"]);

        var newest = await client.GetMusicCommentsAsync("90088", MusicCommentOrder.New, hash: "HASH88");
        Assert.Equal("最新第一", Assert.Single(newest.Comments).Content);
        Assert.Contains(transport.Captured, r => r.Path == "/r/v1/rank/newest");

        // 3. 发送主评论：省略 special_id 时自动反查解析，校验 signParamsKey 签名与 RawBody
        var tooLong = await client.SendMusicCommentAsync("90088", new string('评', 201));
        Assert.False(tooLong.Accepted);
        Assert.Contains("200", tooLong.ErrorMessage);

        var sendRes = await client.SendMusicCommentAsync("90088", "好听循环！");
        Assert.True(sendRes.Accepted);
        Assert.Equal("c-new-1", sendRes.CommentId);
        var lookupReq = transport.Captured.Last(r => r.Path == "/mcomment/v1/cmtlist");
        Assert.Equal("6", lookupReq.Params["ver"]);
        Assert.Equal(SignatureType.Default, lookupReq.SignatureType);
        Assert.False(lookupReq.Params.ContainsKey("appid"));

        var addReq = transport.Captured.Last(r => r.Params.TryGetValue("r", out var rVal) && rVal == "commentsv3/add");
        Assert.Equal("m.comment.service.kugou.com", addReq.SpecificRouter);
        Assert.True(addReq.ClearDefaultParams);
        Assert.True(addReq.NotSignature);
        Assert.Equal("sp-90088", addReq.Params["childrenid"]);
        Assert.Equal("mid-cmt", addReq.CustomHeaders?["mid"]);
        Assert.Equal("dfid-cmt", addReq.CustomHeaders?["dfid"]);
        Assert.Equal(addReq.Params["clienttime"], addReq.CustomHeaders?["clienttime"]);
        Assert.Equal(
            KgSigner.CalcParamsKey($"{addReq.Params["clienttime"]}mid-cmt{addReq.RawBody}"),
            addReq.Params["key"]);

        // 4. 楼层二级回复：拼接 //@被回复人:原内容，is_t=0，key=CalcParamsKey(ct+mid)
        var replyRes = await client.SendFloorReplyAsync(
            specialId: "sp-90088",
            tid: "7001",
            content: "深有同感",
            pid: "7002",
            replyUserName: "路人甲",
            replyContent: "前奏太顶了",
            songName: "测试歌");
        Assert.True(replyRes.Accepted);
        var replyReq = transport.Captured.Last(r => r.Params.TryGetValue("r", out var rVal) && rVal == "commentsv2/reply");
        Assert.Equal("0", replyReq.Params["is_t"]);
        Assert.Equal("7002", replyReq.Params["pid"]);
        Assert.Equal("深有同感//@路人甲:前奏太顶了", replyReq.Params["content"]);
        Assert.Equal("mid-cmt", replyReq.CustomHeaders?["mid"]);
        Assert.Equal("dfid-cmt", replyReq.CustomHeaders?["dfid"]);
        Assert.Equal(replyReq.Params["clienttime"], replyReq.CustomHeaders?["clienttime"]);
        Assert.Equal(
            KgSigner.CalcParamsKey($"{replyReq.Params["clienttime"]}mid-cmt"),
            replyReq.Params["key"]);

        // 5. 删除评论：GET commentsv2/delcomment，携带 cid 与可选 tid
        var delRes = await client.DeleteCommentAsync("7002", specialId: "sp-90088", tid: "7001");
        Assert.True(delRes.Accepted);
        var delReq = transport.Captured.Last(r => r.Params.TryGetValue("r", out var rVal) && rVal == "commentsv2/delcomment");
        Assert.Equal(HttpMethod.Get, delReq.Method);
        Assert.Equal("7002", delReq.Params["cid"]);
        Assert.Equal("7001", delReq.Params["tid"]);
        Assert.Equal("mid-cmt", delReq.CustomHeaders?["mid"]);
        Assert.Equal("dfid-cmt", delReq.CustomHeaders?["dfid"]);
        Assert.Equal(delReq.Params["clienttime"], delReq.CustomHeaders?["clienttime"]);

        // 6. 评论数容错解析
        var count = await client.GetSongCommentCountAsync("HASH88");
        Assert.Equal(5432, count);

        // 7. 未登录拦截写操作
        session.Session.Token = "";
        var unauth = await client.SendMusicCommentAsync("90088", "未登录测试", specialId: "sp-90088");
        Assert.False(unauth.Accepted);
        Assert.Equal(401, unauth.ErrorCode);
    }

    [Fact]
    public async Task CommentProtocol_HandlesZeroIdsDefaultUuidUnicodeLimitAndRiskErrors()
    {
        var transport = new CommentStubTransport();
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "6688";
        session.Session.Token = "tok-cmt-6688";
        session.Session.Dfid = "-";
        session.Session.Mid = "guid-derived-mid-12345678901234567890";
        session.Session.Uuid = "";

        var client = new CommentClient(transport, session);

        // 1. 传入占位 specialId="0" 必须触发反查，且 Header mid/dfid/clienttime 与 Query 保持一致、uuid 默认 "-"
        var sendWithZero = await client.SendMusicCommentAsync("90088", "测试零占位", specialId: "0");
        Assert.True(sendWithZero.Accepted);
        var addReq = transport.Captured.Last(r => r.Params.TryGetValue("r", out var rVal) && rVal == "commentsv3/add");
        Assert.Equal("sp-90088", addReq.Params["childrenid"]);
        Assert.Equal("-", addReq.Params["uuid"]);
        Assert.Equal("-", addReq.Params["dfid"]);
        Assert.Equal("guid-derived-mid-12345678901234567890", addReq.Params["mid"]);
        Assert.Equal(addReq.Params["mid"], addReq.CustomHeaders?["mid"]);
        Assert.Equal(addReq.Params["dfid"], addReq.CustomHeaders?["dfid"]);
        Assert.Equal(addReq.Params["clienttime"], addReq.CustomHeaders?["clienttime"]);

        // 2. Unicode 码点计数：200 个 emoji 允许，201 个拦截
        var okEmoji = await client.SendMusicCommentAsync("90088", string.Concat(Enumerable.Repeat("😀", 200)), specialId: "sp-90088");
        Assert.True(okEmoji.Accepted);
        var tooManyEmoji = await client.SendMusicCommentAsync("90088", string.Concat(Enumerable.Repeat("😀", 201)), specialId: "sp-90088");
        Assert.False(tooManyEmoji.Accepted);
        Assert.Contains("200", tooManyEmoji.ErrorMessage);

        // 3. 列表解析过滤 "0" 占位 childrenid / special_child_id / tid
        using (var listDoc = JsonDocument.Parse("""
               {
                 "status": 1,
                 "err_code": 0,
                 "childrenid": "0",
                 "list": [
                   {"id": 777, "tid": 0, "special_child_id": "0", "content": "正常主评"}
                 ]
               }
               """))
        {
            var parsed = MusicCommentParser.ParseList(listDoc.RootElement);
            Assert.Equal("", parsed.ChildrenId);
            var item = Assert.Single(parsed.Comments);
            Assert.Equal("777", item.Tid);
            Assert.Equal("", item.SpecialChildId);
        }

        // 4. 风控验证 20028 / 34139 与登录过期 20018 提示
        using (var riskDoc = JsonDocument.Parse("""{"status": 0, "error_code": 20028, "msg": "请先通过验证"}"""))
        {
            var res = MusicCommentParser.ParseOperation(riskDoc.RootElement);
            Assert.False(res.Accepted);
            Assert.Equal(20028, res.ErrorCode);
            Assert.Contains("安全验证", res.ErrorMessage);
        }

        using (var expiredDoc = JsonDocument.Parse("""{"status": 0, "error_code": 20018}"""))
        {
            var res = MusicCommentParser.ParseOperation(expiredDoc.RootElement);
            Assert.False(res.Accepted);
            Assert.Equal(20018, res.ErrorCode);
            Assert.Contains("登录状态已过期", res.ErrorMessage);
        }
    }

    private static CloudPlayHistoryItem MakeCloudHistoryItem(
        long mixSongId,
        long playedAtSec,
        int playCount,
        int op,
        string? name)
    {
        return new CloudPlayHistoryItem
        {
            MixSongId = mixSongId,
            PlayedAtUnixSeconds = playedAtSec,
            PlayCount = playCount,
            Operation = op,
            Info = name is null
                ? null
                : new CloudPlayHistorySongInfo
                {
                    MixSongId = mixSongId,
                    Name = name,
                    SingerText = "测试歌手",
                    Hash = $"hash_{mixSongId}"
                }
        };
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

    private sealed class CaptureHttpHandler(List<HttpRequestMessage> captured) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            captured.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("""{"status":1}"""))
            });
        }
    }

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
        public List<KgRequest> CapturedRequests { get; } = [];
        public HashSet<long> YouthUploadRejectIds { get; } = [];

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            CapturedRequests.Add(request);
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

                case "/playhistory/youth/v1/upload_songs":
                {
                    var uploadBody = request.Body as JsonObject;
                    var songsArr = uploadBody?["songs"] as JsonArray;
                    var uploaded = new List<long>();
                    var results = new List<object>();
                    if (songsArr is not null)
                    {
                        foreach (var item in songsArr)
                        {
                            var mxid = item?["mxid"]?.GetValue<long>() ?? 0;
                            if (mxid <= 0) continue;
                            if (YouthUploadRejectIds.Contains(mxid))
                                results.Add(new { mxid, status = 0, error_code = 1, error = "rejected" });
                            else
                                uploaded.Add(mxid);
                        }
                    }

                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        error_code = 0,
                        data = new
                        {
                            bp = "bp-next",
                            uploaded_mix_ids = uploaded,
                            upload_result = results
                        }
                    }));
                }

                case "/playhistory/youth/v1/get_songs":
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        error_code = 0,
                        data = new
                        {
                            bp = "cursor-2",
                            has_more = true,
                            songs = new object[]
                            {
                                new
                                {
                                    mxid = 123L,
                                    ot = 1_700_000_000L,
                                    pc = 3,
                                    op = 1,
                                    info = new
                                    {
                                        name = "概念云端曲",
                                        singername = "云端歌手",
                                        hash = "CLOUDHASH1",
                                        cover = "http://c1.kgimg.com/cover/{size}.jpg",
                                        timelen = 180_000L
                                    }
                                },
                                new
                                {
                                    mxid = 456L,
                                    op = 0,
                                    pc = 0
                                }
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

    private sealed class CsccStubTransport(string field2) : IKgTransport
    {
        private const string SessionCookie = "cscc-cookie-001";
        private const string SessionClientTime = "1700000123";
        private const string SessionServerStr = "srv-salt-xyz";

        private readonly Lock _gate = new();
        private string _lastUuid = "";
        public List<KgRequest> Requests { get; } = [];
        public List<string> DecryptedPostEvents { get; } = [];
        public bool FailNextPost { get; set; }

        public int CountByPath(string path)
        {
            lock (_gate)
                return Requests.Count(r => r.Path == path);
        }

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            lock (_gate)
                Requests.Add(request);

            return request.Path switch
            {
                "/playhistory/youth/v1/upload_songs" => Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    error_code = 0,
                    data = new
                    {
                        bp = "bp-1",
                        uploaded_mix_ids = ((JsonArray)((JsonObject)request.Body!)["songs"]!)
                            .Select(x => x!["mxid"]!.GetValue<long>()).ToArray()
                    }
                })),
                "/v2/get_grade_info" => Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    status = 1,
                    error_code = 0,
                    data = new { p_grade = 5, d_sec = 3600L }
                })),
                _ => Task.FromResult(JsonSerializer.SerializeToElement(new { status = 1 }))
            };
        }

        public Task<byte[]> SendBytesAsync(KgRequest request)
        {
            lock (_gate)
                Requests.Add(request);

            if (request.Path == "/v3/qrydid")
            {
                var qryText = Encoding.UTF8.GetString(request.BinaryBody!);
                var expectedSign = KgUtils.Md5($"_t{request.Params["_t"]}appidand02pbKC7zn{{4U*ydo2M1Rir{qryText}");
                Assert.Equal(expectedSign, request.Params["sign"]);
                var qryJson = JsonElement.Parse(qryText);
                _lastUuid = qryJson.GetProperty("uuid").GetString()!;
                return Task.FromResult(Encoding.UTF8.GetBytes("""{"status":1,"data":{"deviceid":"dev-001"}}"""));
            }

            if (request.Path == "/v2/gen")
            {
                var expectedSign = KgUtils.Md5($"_t{request.Params["_t"]}appid3116s{request.Params["s"]}{KuGouConfig.LiteSalt}");
                Assert.Equal(expectedSign, request.Params["sign"]);
                var sessionJson = $$"""{"cookie":"{{SessionCookie}}","clienttime":{{SessionClientTime}},"serverstr":"{{SessionServerStr}}"}""";
                var encrypted = KgCrypto.Aes256CbcEncryptBytes(
                    Encoding.UTF8.GetBytes(sessionJson),
                    Encoding.UTF8.GetBytes(field2),
                    Encoding.UTF8.GetBytes(_lastUuid[..16]));
                var payload = JsonSerializer.Serialize(new { status = 1, data = Convert.ToBase64String(encrypted) });
                return Task.FromResult(Encoding.UTF8.GetBytes(payload));
            }

            if (request.Path == "/v2/post")
            {
                var encrypted = request.BinaryBody!;
                var sortedPrefix = string.Concat(
                    request.Params
                        .Where(kv => kv.Key != "sign")
                        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => kv.Key + kv.Value)) + KuGouConfig.LiteSalt;
                var prefixBytes = Encoding.UTF8.GetBytes(sortedPrefix);
                var signBuf = new byte[prefixBytes.Length + encrypted.Length];
                Buffer.BlockCopy(prefixBytes, 0, signBuf, 0, prefixBytes.Length);
                Buffer.BlockCopy(encrypted, 0, signBuf, prefixBytes.Length, encrypted.Length);
                Assert.Equal(KgUtils.Md5(signBuf), request.Params["sign"]);

                var aesKey = KgUtils.Md5(_lastUuid + SessionClientTime + field2 + SessionServerStr);
                var deflatedPlain = KgCrypto.Aes256CbcDecryptBytes(
                    encrypted,
                    Encoding.UTF8.GetBytes(aesKey),
                    Encoding.UTF8.GetBytes(_lastUuid[..16]));
                var plain = ZlibDecompress(deflatedPlain);
                Assert.Equal(plain.Length.ToString(), request.Params["length"]);

                var separator = Encoding.UTF8.GetBytes("\r\n");
                var firstLineEnd = FindBytes(plain, separator, 0);
                var secondLineEnd = FindBytes(plain, separator, firstLineEnd + 2);
                var compressedEvent = plain[(secondLineEnd + 2)..];
                var eventText = Encoding.UTF8.GetString(ZlibDecompress(compressedEvent));
                lock (_gate)
                    DecryptedPostEvents.Add(eventText);

                if (FailNextPost)
                {
                    FailNextPost = false;
                    return Task.FromResult(Encoding.UTF8.GetBytes("""{"status":0,"errcode":1203,"msg":"throttled"}"""));
                }

                return Task.FromResult(Encoding.UTF8.GetBytes("""{"status":1,"errcode":0}"""));
            }

            return Task.FromResult(Encoding.UTF8.GetBytes("""{"status":1}"""));
        }

        private static byte[] ZlibDecompress(byte[] compressed)
        {
            using var input = new MemoryStream(compressed);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }

        private static int FindBytes(byte[] haystack, byte[] needle, int startIndex)
        {
            for (var i = startIndex; i <= haystack.Length - needle.Length; i++)
            {
                var match = true;
                for (var j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return i;
            }
            return -1;
        }
    }

    private sealed class CloudHistorySyncStubTransport : IKgTransport
    {
        public Dictionary<string, string> PagesByCursor { get; } = new(StringComparer.Ordinal);
        public int GetHistoryCallCount { get; private set; }

        public void ResetCounts() => GetHistoryCallCount = 0;

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            if (request.Path == "/playhistory/youth/v1/get_songs")
            {
                GetHistoryCallCount++;
                var cursor = request.Params.TryGetValue("bp", out var bp) ? bp ?? "" : "";
                if (PagesByCursor.TryGetValue(cursor, out var json))
                    return Task.FromResult(Parse(json));
                return Task.FromResult(Parse("""{"status":1,"errcode":0,"data":{"bp":"","has_more":0,"songs":[]}}"""));
            }

            if (request.Path == "/playhistory/youth/v1/upload_songs")
            {
                var uploaded = new JsonArray();
                if (request.Body is JsonObject obj && obj["songs"] is JsonArray songs)
                {
                    foreach (var item in songs)
                    {
                        var mxid = item?["mxid"]?.GetValue<long>() ?? 0;
                        if (mxid > 0)
                            uploaded.Add(mxid);
                    }
                }
                return Task.FromResult(Parse($$$"""{"status":1,"errcode":0,"data":{"bp":"ack","uploaded_mix_ids":{{{uploaded.ToJsonString()}}}}}"""));
            }

            return Task.FromResult(Parse("""{"status":1,"errcode":0,"data":{}}"""));
        }

        public Task<byte[]> SendBytesAsync(KgRequest request) =>
            Task.FromResult(Encoding.UTF8.GetBytes("""{"status":1,"errcode":0,"data":{}}"""));

        private static JsonElement Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
    }

    private sealed class CommentStubTransport : IKgTransport
    {
        public List<KgRequest> Captured { get; } = [];

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            Captured.Add(request);

            if (request.Path == "/commentmain/v1/cmtlist")
            {
                return Task.FromResult(Parse("""
                {
                  "status": 1,
                  "err_code": 0,
                  "childrenid": "sp-90088",
                  "count": 1234,
                  "maxPage": 5,
                  "star_cmts": {
                    "list": [
                      {"id": "5001", "user_id": 100, "user_name": "歌手本人", "content": "谢谢大家喜欢", "addtime": "2026-12-23 12:00:00", "like": {"count": 999}}
                    ]
                  },
                  "weight_list": [
                    {"id": 6001, "user_id": "200", "user_name": "热评侠", "content": "神曲", "images": [{"url": "http://imge.kugou.com/cmt/{size}.jpg", "width": 400, "height": 300}], "like_count": 321, "reply_num": 12}
                  ],
                  "list": [
                    {"id": "7001", "user_id": 6688, "user_name": "我自己", "content": "打卡", "like": {"count": 88}, "location": "上海", "special_child_id": "sp-90088", "special_child_name": "测试歌"}
                  ]
                }
                """));
            }

            if (request.Path == "/mcomment/v1/cmtlist")
            {
                return Task.FromResult(Parse("""
                {"status":1,"err_code":0,"childrenid":"sp-90088","count":1,"list":[{"id":7001,"special_child_id":"sp-90088","special_child_name":"测试歌","content":"打卡"}]}
                """));
            }

            if (request.Path == "/r/v1/rank/topliked")
                return Task.FromResult(Parse("""{"status":1,"err_code":0,"count":10,"list":[{"id":8001,"user_name":"榜一","content":"热评第一","like_count":500}]}"""));

            if (request.Path == "/r/v1/rank/newest")
                return Task.FromResult(Parse("""{"status":1,"err_code":0,"count":10,"list":[{"id":8002,"user_name":"沙发","content":"最新第一"}]}"""));

            if (request.Path == "/index.php" && request.Params.TryGetValue("r", out var r))
            {
                if (r == "comments/getcommentsnum")
                    return Task.FromResult(Parse("""{"HASH88": 5432}"""));
                if (r == "commentsv3/add")
                    return Task.FromResult(Parse("""{"status": 1, "err_code": 0, "data": {"id": "c-new-1"}}"""));
                if (r is "commentsv2/reply" or "commentsv2/delcomment")
                    return Task.FromResult(Parse("""{"status": 1, "err_code": 0}"""));
            }

            return Task.FromResult(Parse("""{"status": 1, "err_code": 0}"""));
        }

        private static JsonElement Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
    }
}
