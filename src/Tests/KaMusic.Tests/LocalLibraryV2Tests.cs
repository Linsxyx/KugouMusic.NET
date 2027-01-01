using System.Net;
using System.Text;
using ATL;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KaMusic.Core.Storage;
using KugouPlayer.ListeningHistory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Track = ATL.Track;

namespace KaMusic.Tests;

public sealed class LocalLibraryV2Tests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("local-v2-tests-").FullName;

    [Fact]
    public async Task SqliteMigration_V1ToV2_PreservesManualPlaylistsAndMigratesSourcesLosslessly()
    {
        var dataDir = Path.Combine(_root, "mig-data");
        var cacheDir = Path.Combine(_root, "mig-cache");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, CoreStorageContext.DefaultDatabaseFileName);

        // 手工构造真实的 v1 表结构与存量数据（ImportedFolder + 2 个同库 Jellyfin 专辑歌单 + 1 个 Manual 自建歌单）
        var now = CoreStorageContext.FormatDateTime(DateTime.UtcNow);
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"""
                 CREATE TABLE kv_store (scope TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL, updated_at TEXT NOT NULL, PRIMARY KEY (scope, key));
                 CREATE TABLE tracks (
                     id INTEGER PRIMARY KEY AUTOINCREMENT, source_type TEXT NOT NULL, local_path TEXT NOT NULL UNIQUE,
                     title TEXT NOT NULL, artist TEXT NOT NULL, album TEXT NOT NULL, duration_seconds REAL NOT NULL,
                     cover_path TEXT NULL, remote_url TEXT NULL, file_size INTEGER NOT NULL,
                     last_write_time_utc TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL
                 );
                 CREATE TABLE playlists (
                     id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, cover_path TEXT NULL,
                     kind TEXT NOT NULL, source_ref TEXT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL
                 );
                 CREATE TABLE playlist_tracks (
                     playlist_id INTEGER NOT NULL, track_id INTEGER NOT NULL, position INTEGER NOT NULL, added_at TEXT NOT NULL,
                     PRIMARY KEY (playlist_id, track_id),
                     FOREIGN KEY (playlist_id) REFERENCES playlists(id) ON DELETE CASCADE,
                     FOREIGN KEY (track_id) REFERENCES tracks(id) ON DELETE CASCADE
                 );

                 INSERT INTO tracks (id, source_type, local_path, title, artist, album, duration_seconds, file_size, last_write_time_utc, created_at, updated_at)
                 VALUES
                     (1, 'LocalFile', '/music/jay/qingtian.flac', '晴天', '周杰伦', '叶惠美', 269, 30000000, '{now}', '{now}', '{now}'),
                     (2, 'Jellyfin', 'jellyfin://fp1/item1', '夜曲', '周杰伦', '十一月的萧邦', 226, 0, '{now}', '{now}', '{now}'),
                     (3, 'Jellyfin', 'jellyfin://fp1/item2', '富士山下', '陈奕迅', 'What''s Going On...?', 259, 0, '{now}', '{now}', '{now}');

                 INSERT INTO playlists (id, name, kind, source_ref, created_at, updated_at)
                 VALUES
                     (10, '我的本地目录', 'ImportedFolder', '/music/jay', '{now}', '{now}'),
                     (11, '十一月的萧邦', 'JellyfinLibrary', 'fp1:libA:album:1', '{now}', '{now}'),
                     (12, 'What''s Going On...?', 'JellyfinLibrary', 'fp1:libA:album:2', '{now}', '{now}'),
                     (13, '通勤最爱', 'Manual', NULL, '{now}', '{now}');

                 INSERT INTO playlist_tracks (playlist_id, track_id, position, added_at)
                 VALUES
                     (10, 1, 0, '{now}'),
                     (11, 2, 0, '{now}'),
                     (12, 3, 0, '{now}'),
                     (13, 1, 0, '{now}'),
                     (13, 2, 1, '{now}');
                 """;
            await cmd.ExecuteNonQueryAsync();
        }

        var storage = new CoreStorageContext(dataDir, cacheDir);
        try
        {
            var service = new LocalMusicLibraryService(
                new DummyJellyfinClient(),
                new FileSystemMusicScanner(),
                NullLogger<LocalMusicLibraryService>.Instance,
                storage);
            await service.InitializeAsync();

            // 验证 PRAGMA user_version == 2
            await using (var checkConn = storage.CreateConnection())
            await using (var verCmd = checkConn.CreateCommand())
            {
                verCmd.CommandText = "PRAGMA user_version;";
                Assert.Equal(2L, Convert.ToInt64(await verCmd.ExecuteScalarAsync()));
            }

            // 1. 原 Manual 歌单及 2 首曲目 100% 保留，且系统占位歌单已从 playlists 表移除
            var manualPlaylists = await service.GetManualPlaylistsAsync();
            var manual = Assert.Single(manualPlaylists);
            Assert.Equal("通勤最爱", manual.Name);
            Assert.Equal(2, manual.TrackCount);
            var manualTracks = await service.GetPlaylistTracksAsync(manual.Id);
            Assert.Equal(["晴天", "夜曲"], manualTracks.Select(t => t.Title).ToArray());

            // 2. ImportedFolder 迁为 1 个 LocalFolder 源，2 个同库 Jellyfin 专辑歌单归并为 1 个 JellyfinLibrary 源
            var sources = await service.GetSourcesAsync();
            Assert.Equal(2, sources.Count);
            var localSource = Assert.Single(sources, s => s.Kind == LocalMusicLibraryService.SourceKindLocalFolder);
            Assert.Equal("/music/jay", localSource.RootRef);
            Assert.Equal(1, localSource.TrackCount);
            var jfSource = Assert.Single(sources, s => s.Kind == LocalMusicLibraryService.SourceKindJellyfinLibrary);
            Assert.Equal("fp1:libA", jfSource.RootRef);
            Assert.Equal(2, jfSource.TrackCount);

            // 3. 曲目零丢失，且自动回填了拼音排序键与歌手关联表
            var allTracks = await service.GetTracksAsync(new LocalTrackQuery());
            Assert.Equal(3, allTracks.Count);
            var zjlSearch = await service.GetTracksAsync(new LocalTrackQuery { Keyword = "zjl" });
            Assert.Equal(2, zjlSearch.Count);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public void PinyinAndMetadataNormalizer_RespectWhitelistPracticalHiResAndNaturalSort()
    {
        // 1. 零依赖 NativeAOT 拼音（简繁通用 + 冠词剥离 + 显式 Sort* 标签覆盖）
        var zjl = PinyinSortHelper.Build("周杰伦");
        Assert.Equal("Z", zjl.SortBucket);
        Assert.Contains("zhoujielun", zjl.PinyinSearch);
        Assert.Contains("zjl", zjl.PinyinSearch);

        var gemTrad = PinyinSortHelper.Build("鄧紫棋");
        Assert.Equal("D", gemTrad.SortBucket);
        Assert.Contains("dzq", gemTrad.PinyinSearch);

        var easonTrad = PinyinSortHelper.Build("陳奕迅");
        Assert.Equal("C", easonTrad.SortBucket);

        var explicitOverride = PinyinSortHelper.Build("重庆森林", explicitSortTag: "chong qing sen lin");
        Assert.Equal("C", explicitOverride.SortBucket);

        var beatles = PinyinSortHelper.Build("The Beatles", stripLeadingArticle: true);
        Assert.Equal("B", beatles.SortBucket);
        Assert.StartsWith("beatles", beatles.SortKey);

        // 2. 实用母带 Hi-Res 判定 + BitDepth = -1 兜底
        Assert.Equal(LocalAudioQualityTier.Dsd, LocalMetadataNormalizer.ClassifyQualityTier("DSF", true, 1, 2_822_400));
        Assert.Equal(LocalAudioQualityTier.HiRes, LocalMetadataNormalizer.ClassifyQualityTier("FLAC", true, 24, 44_100));
        Assert.Equal(LocalAudioQualityTier.HiRes, LocalMetadataNormalizer.ClassifyQualityTier("FLAC", true, 16, 96_000));
        Assert.Equal(LocalAudioQualityTier.Lossless, LocalMetadataNormalizer.ClassifyQualityTier("FLAC", true, 16, 44_100));
        Assert.Equal(LocalAudioQualityTier.Lossy, LocalMetadataNormalizer.ClassifyQualityTier("MP3", false, -1, 44_100));

        // 3. 多歌手白名单保护与 feat. 角色拆分
        var acdc = LocalMetadataNormalizer.ExtractArtistContributions("AC/DC", "AC/DC", "Back in Black", false);
        Assert.Single(acdc, c => c.Role == LocalArtistRole.AlbumArtist && c.Name == "AC/DC");

        var ewf = LocalMetadataNormalizer.ExtractArtistContributions("Earth, Wind & Fire", "Earth, Wind & Fire", "September", false);
        Assert.Single(ewf, c => c.Role == LocalArtistRole.AlbumArtist && c.Name == "Earth, Wind & Fire");

        var collab = LocalMetadataNormalizer.ExtractArtistContributions("Jay Chou", "Jay Chou feat. A-Mei", "Shouldn't Be", false);
        Assert.Contains(collab, c => c.Role == LocalArtistRole.AlbumArtist && c.Name == "Jay Chou");
        Assert.Contains(collab, c => c.Role == LocalArtistRole.Featured && c.Name == "A-Mei");

        // 4. 自然排序
        var titles = new[] { "Track 10", "Track 2", "Track 1" };
        Array.Sort(titles, NaturalStringComparer.OrdinalIgnoreCase);
        Assert.Equal(["Track 1", "Track 2", "Track 10"], titles);

        // 5. 新增无损/现代格式扩展名支持
        Assert.True(LocalMusicLibraryService.IsSupportedAudioFile("song.opus", null));
        Assert.True(LocalMusicLibraryService.IsSupportedAudioFile("song.aiff", null));
        Assert.True(LocalMusicLibraryService.IsSupportedAudioFile("song.wv", null));
        Assert.True(LocalMusicLibraryService.IsSupportedAudioFile("song.wma", null));
        Assert.True(LocalMusicLibraryService.IsSupportedAudioFile("song.mka", null));
    }

    [Fact]
    public async Task IncrementalScan_OfflineGuard_Blacklist_AndMovedFileRelink()
    {
        var musicRoot = Directory.CreateDirectory(Path.Combine(_root, "music")).FullName;
        var albumDir = Directory.CreateDirectory(Path.Combine(musicRoot, "AlbumA")).FullName;
        var ignoredDir = Directory.CreateDirectory(Path.Combine(musicRoot, "VoiceMemos")).FullName;
        var movedDir = Directory.CreateDirectory(Path.Combine(musicRoot, "MovedAlbum")).FullName;

        var coverFile = Path.Combine(albumDir, "cover.jpg");
        await File.WriteAllBytesAsync(coverFile, [0xFF, 0xD8, 0xFF, 0xD9]);

        var track1 = CreateTaggedMp3(Path.Combine(albumDir, "01.mp3"), "Track 1", "周杰伦", "周杰伦", "范特西", 2001, "Pop", 1, 1);
        var track2 = CreateTaggedMp3(Path.Combine(albumDir, "02.mp3"), "Track 2", "周杰伦 feat. 温岚", "周杰伦", "范特西", 2001, "Pop", 2, 1);
        var track3 = CreateTaggedMp3(Path.Combine(albumDir, "10.mp3"), "Track 10", "周杰伦", "周杰伦", "范特西", 2001, "Pop", 1, 2, discSubtitle: "Bonus Disc");
        var memoTrack = CreateTaggedMp3(Path.Combine(ignoredDir, "memo.mp3"), "Memo", "Me", "Me", "Notes", 2024, "Spoken", 1, 1);

        var scanner = new ToggleableScanner();
        var storage = new CoreStorageContext(Path.Combine(_root, "scan-data"), Path.Combine(_root, "scan-cache"));
        try
        {
            var service = new LocalMusicLibraryService(
                new DummyJellyfinClient(),
                scanner,
                NullLogger<LocalMusicLibraryService>.Instance,
                storage);

            // 1. 首次扫描：验证外部目录 cover.jpg 优先于内嵌封面、完整元数据、多碟信息
            var firstScan = await service.ImportFolderSourceAsync(musicRoot);
            Assert.Equal(4, firstScan.TotalFiles);
            Assert.Equal(0, firstScan.SkippedUnchanged);
            Assert.Equal(4, firstScan.UpdatedFiles);
            Assert.False(firstScan.SkippedOffline);

            var albums = await service.GetAlbumsAsync();
            var fantasy = Assert.Single(albums, a => a.AlbumTitle == "范特西");
            Assert.Equal(2, fantasy.DiscCount);
            Assert.Equal(coverFile, fantasy.CoverPath);

            var fantasyTracks = await service.GetAlbumTracksAsync(fantasy.AlbumKey);
            Assert.Equal(["Track 1", "Track 2", "Track 10"], fantasyTracks.Select(t => t.Title).ToArray());
            Assert.Equal("Bonus Disc", fantasyTracks[2].DiscSubtitle);

            // 2. 二次增量扫描：未变更文件全部跳过 ATL
            var secondScan = await service.RefreshSourceAsync(firstScan.Source.Id);
            Assert.NotNull(secondScan);
            Assert.Equal(4, secondScan!.SkippedUnchanged);
            Assert.Equal(0, secondScan.UpdatedFiles);

            // 3. 外接盘根目录断盘离线保护：绝不删除任何曲目
            scanner.IsOnline = false;
            var offlineScan = await service.RefreshSourceAsync(firstScan.Source.Id);
            Assert.NotNull(offlineScan);
            Assert.True(offlineScan!.SkippedOffline);
            Assert.True(offlineScan.Source.IsOffline);
            Assert.Equal(4, (await service.GetTracksAsync(new LocalTrackQuery())).Count);
            scanner.IsOnline = true;

            // 4. 排除子目录黑名单 + 恢复
            await service.UpdateSourceExclusionsAsync(firstScan.Source.Id, [ignoredDir]);
            var afterExclude = await service.GetTracksAsync(new LocalTrackQuery());
            Assert.Equal(3, afterExclude.Count);
            Assert.DoesNotContain(afterExclude, t => t.LocalPath == memoTrack);

            // 5. 移动文件自动软缺失重连（保留 track.Id 与自建歌单关联！）
            var manual = await service.CreatePlaylistAsync("收藏");
            var originalId = fantasyTracks[0].Id;
            await service.AddTracksToManualPlaylistAsync(manual.Id, [originalId]);

            var newTrack1Path = Path.Combine(movedDir, "01-moved.mp3");
            File.Move(track1, newTrack1Path);
            var relinkScan = await service.RefreshSourceAsync(firstScan.Source.Id);
            Assert.NotNull(relinkScan);
            Assert.Equal(1, relinkScan!.RelinkedFiles);

            var manualAfterMove = await service.GetPlaylistTracksAsync(manual.Id);
            var relinked = Assert.Single(manualAfterMove);
            Assert.Equal(originalId, relinked.Id);
            Assert.Equal(newTrack1Path, relinked.LocalPath);

            // 验证全局搜索结果展开所在歌单/源时，同时包含自建歌单与所属曲库源
            var trackLocations = await service.GetTrackPlaylistsAsync(originalId);
            Assert.Contains(trackLocations, p => p.Id == manual.Id && p.Name == "收藏");
            Assert.Contains(trackLocations, p => p.Id == -firstScan.Source.Id && p.Kind == LocalMusicLibraryService.PlaylistKindImportedFolder);

            // 6. 歌手视图默认 AlbumArtist 与参与作品拆分
            var albumArtistsOnly = await service.GetArtistsAsync(includeAllTrackArtists: false);
            Assert.DoesNotContain(albumArtistsOnly, a => a.Name == "温岚");
            var allArtists = await service.GetArtistsAsync(includeAllTrackArtists: true);
            var wenlan = Assert.Single(allArtists, a => a.Name == "温岚");
            var wenlanDetail = await service.GetArtistDetailAsync(wenlan.Id);
            Assert.NotNull(wenlanDetail);
            Assert.Empty(wenlanDetail!.Albums);
            Assert.Equal("Track 2", Assert.Single(wenlanDetail.AppearsOnTracks).Title);

            // 7. 文件夹树形 & 平铺浏览
            var treeRoots = await service.GetFoldersAsync(LocalFolderBrowseMode.Tree);
            var rootNode = Assert.Single(treeRoots);
            var treeChildren = await service.GetFoldersAsync(LocalFolderBrowseMode.Tree, rootNode.FolderPath, rootNode.SourceId);
            Assert.Equal(2, treeChildren.Count); // AlbumA & MovedAlbum
            var flatLeafs = await service.GetFoldersAsync(LocalFolderBrowseMode.Flat);
            Assert.Equal(2, flatLeafs.Count);

            // 8. 5 个智能视图衔接 ListeningHistoryStore
            var historyStore = new ListeningHistoryStore(storage.CreateConnection);
            var listeningTrack = ListeningTrack.From(new ListeningTrackInput
            {
                Source = ListeningSource.Local,
                Name = "Track 1",
                SingerText = "周杰伦",
                AlbumName = "范特西",
                DurationSeconds = 2.5,
                LocalPath = newTrack1Path,
                LocalSourceType = LocalMusicLibraryService.SourceTypeLocalFile,
                LocalTrackId = originalId
            })!;
            historyStore.BeginPlay(
                "0",
                listeningTrack,
                DateTimeOffset.UtcNow,
                ListeningClients.Desktop);

            var overview = await service.GetOverviewAsync();
            Assert.True(overview.HasPlayHistory);
            Assert.Equal(originalId, Assert.Single(overview.MostPlayed).Id);
            Assert.Equal(originalId, Assert.Single(overview.RecentlyPlayed).Id);
            Assert.Equal(2, overview.NeverPlayed.Count);

            // 抑制未使用警告
            Assert.NotNull(track2);
            Assert.NotNull(track3);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    [Fact]
    public async Task JellyfinDualAuth_RichMetadata_AndFocusTriStateQuery()
    {
        using var handler = new FakeJellyfinHttpHandler();
        using var factory = new SingleHandlerHttpClientFactory(handler);
        var client = new JellyfinClient(factory);

        // 1. 账号密码认证 /Users/AuthenticateByName
        var authOptions = await client.AuthenticateByNameAsync("https://jf.local/", "alice", "secret");
        Assert.Equal("https://jf.local", authOptions.ServerUrl);
        Assert.Equal("user-99", authOptions.UserId);
        Assert.Equal("tok-xyz", authOptions.ApiKey);
        Assert.Contains("MediaBrowser", handler.LastAuthHeader);

        // 2. 拉取全量 MediaSources / Genres / ProductionYear / Disc / Track 元数据并落库
        var storage = new CoreStorageContext(Path.Combine(_root, "jf-v2-data"), Path.Combine(_root, "jf-v2-cache"));
        try
        {
            var service = new LocalMusicLibraryService(
                client,
                new FileSystemMusicScanner(),
                NullLogger<LocalMusicLibraryService>.Instance,
                storage);

            var source = await service.ImportJellyfinSourceAsync(authOptions, new JellyfinLibrary("lib-music", "NAS 无损"));
            Assert.Equal(2, source.TrackCount);

            // 验证 Focus 三态筛选：包含 HiRes + 排除 Classical
            var hiResPop = await service.GetTracksAsync(new LocalTrackQuery
            {
                SourceFilter = LocalSourceFilter.JellyfinOnly,
                IncludedQualityTiers = [LocalAudioQualityTier.HiRes],
                ExcludedGenres = ["Classical"]
            });
            var pop = Assert.Single(hiResPop);
            Assert.Equal("HiRes Pop Song", pop.Title);
            Assert.Equal("FLAC", pop.Codec);
            Assert.Equal(24, pop.BitDepth);
            Assert.Equal(96_000, pop.SampleRateHz);
            Assert.Equal(2023, pop.Year);
            Assert.Equal(2, pop.DiscNumber);
            Assert.Equal(3, pop.TrackNumber);

            var facets = await service.GetFacetsAsync(LocalSourceFilter.JellyfinOnly);
            Assert.Contains("FLAC", facets.Codecs);
            Assert.Contains("Pop", facets.Genres);
            Assert.Contains("2020s", facets.Decades);
        }
        finally
        {
            storage.CloseAllPools();
        }
    }

    private static string CreateTaggedMp3(
        string filePath,
        string title,
        string artist,
        string albumArtist,
        string album,
        int year,
        string genre,
        int trackNumber,
        int discNumber,
        string? discSubtitle = null)
    {
        var bytes = new byte[417 * 40];
        for (var offset = 0; offset < bytes.Length; offset += 417)
            new byte[] { 0xff, 0xfb, 0x90, 0x00 }.CopyTo(bytes, offset);
        File.WriteAllBytes(filePath, bytes);

        var track = new Track(filePath)
        {
            Title = title,
            Artist = artist,
            AlbumArtist = albumArtist,
            Album = album,
            Year = year,
            Genre = genre,
            TrackNumber = trackNumber,
            DiscNumber = discNumber
        };
        if (!string.IsNullOrWhiteSpace(discSubtitle))
            track.AdditionalFields["TSST"] = discSubtitle;
        Assert.True(track.Save());
        return filePath;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private sealed class ToggleableScanner : ILocalMusicScanner
    {
        private readonly FileSystemMusicScanner _inner = new();
        public bool IsOnline { get; set; } = true;
        public bool FolderExists(string folderPath) => IsOnline && _inner.FolderExists(folderPath);
        public string NormalizeFolderPath(string folderPath) => _inner.NormalizeFolderPath(folderPath);
        public IEnumerable<string> EnumerateFiles(string folderPath, CancellationToken cancellationToken) =>
            _inner.EnumerateFiles(folderPath, cancellationToken);
    }

    private sealed class DummyJellyfinClient : IJellyfinClient
    {
        public Task<JellyfinConnectionOptions> AuthenticateByNameAsync(string serverUrl, string username, string password, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<JellyfinLibrary>> GetMusicLibrariesAsync(JellyfinConnectionOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<JellyfinLibrary>>([]);
        public Task<IReadOnlyList<JellyfinAudioItem>> GetAudioItemsAsync(JellyfinConnectionOptions options, string libraryId, IProgress<JellyfinImportProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<JellyfinAudioItem>>([]);
        public string GetServerFingerprint(string serverUrl) => "fp1";
        public string BuildPseudoPath(string serverFingerprint, string itemId) => $"jellyfin://{serverFingerprint}/{itemId}";
        public string? BuildStreamUrlFromPseudoPath(string pseudoPath) => null;
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient _client = new(handler, disposeHandler: false);
        public HttpClient CreateClient(string name) => _client;
        public void Dispose() => _client.Dispose();
    }

    private sealed class FakeJellyfinHttpHandler : HttpMessageHandler
    {
        public string LastAuthHeader { get; private set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/Users/AuthenticateByName", StringComparison.OrdinalIgnoreCase))
            {
                if (request.Headers.TryGetValues("Authorization", out var vals))
                    LastAuthHeader = string.Join(" ", vals);

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"AccessToken":"tok-xyz","User":{"Id":"user-99","Name":"alice"}}""", Encoding.UTF8, "application/json")
                });
            }

            if (path.Contains("/Items", StringComparison.OrdinalIgnoreCase))
            {
                const string json =
                    """
                    {
                      "TotalRecordCount": 2,
                      "Items": [
                        {
                          "Id": "jf-1",
                          "Name": "HiRes Pop Song",
                          "Album": "Future Nostalgia",
                          "AlbumId": "alb-1",
                          "AlbumArtist": "Dua Lipa",
                          "Artists": ["Dua Lipa"],
                          "RunTimeTicks": 2100000000,
                          "ProductionYear": 2023,
                          "Genres": ["Pop"],
                          "IndexNumber": 3,
                          "ParentIndexNumber": 2,
                          "MediaSources": [{
                            "Container": "flac",
                            "Bitrate": 3200000,
                            "Size": 64000000,
                            "MediaStreams": [{
                              "Type": "Audio",
                              "Codec": "flac",
                              "BitRate": 3200000,
                              "SampleRate": 96000,
                              "BitDepth": 24,
                              "Channels": 2
                            }]
                          }]
                        },
                        {
                          "Id": "jf-2",
                          "Name": "Symphony No. 9",
                          "Album": "Beethoven",
                          "AlbumId": "alb-2",
                          "AlbumArtist": "Berlin Phil",
                          "Artists": ["Berlin Phil"],
                          "RunTimeTicks": 4200000000,
                          "ProductionYear": 1995,
                          "Genres": ["Classical"],
                          "IndexNumber": 1,
                          "ParentIndexNumber": 1,
                          "MediaSources": [{
                            "Container": "flac",
                            "Bitrate": 2800000,
                            "Size": 88000000,
                            "MediaStreams": [{
                              "Type": "Audio",
                              "Codec": "flac",
                              "BitRate": 2800000,
                              "SampleRate": 96000,
                              "BitDepth": 24,
                              "Channels": 2
                            }]
                          }]
                        }
                      ]
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
