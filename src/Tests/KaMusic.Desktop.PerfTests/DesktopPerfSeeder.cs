using System.Globalization;
using AvaloniaLyrics;
using KaMusic.Core.Library;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Microsoft.Data.Sqlite;

namespace KaMusic.Desktop.PerfTests;

/// <summary>
///     Deterministic high-density dataset generator for desktop headless performance testing.
///     Seeds both real SQLite tables (LocalMusicLibrary v2 + ListeningHistory) and online ViewModels.
/// </summary>
internal static class DesktopPerfSeeder
{
    private static readonly string[] ArtistNames =
    [
        "周杰伦", "陈奕迅", "林俊杰", "邓紫棋", "毛不易", "薛之谦", "陶喆", "王力宏", "方大同", "孙燕姿",
        "蔡健雅", "梁静茹", "五月天", "告五人", "草东没有派对", "落日飞车", "坂本龙一", "久石让", "米津玄师", "YOASOBI",
        "宇多田光", "Aimer", "RADWIMPS", "Coldplay", "Radiohead", "Daft Punk", "Taylor Swift", "Billie Eilish", "Lana Del Rey", "Hans Zimmer"
    ];

    private static readonly string[] AlbumPrefixes =
    [
        "十一月的萧邦", "叶惠美", "范特西", "七里香", "摩杰座", "富士山下", "黑白灰", "江南", "曹操", "黑键",
        "平凡的一天", "丑奴儿", "爱人错过", "Jinji Kikko", "Thousand Knives", "STRAY SHEEP", "THE BOOK", "First Love",
        "Parachutes", "OK Computer", "Random Access Memories", "Folklore", "Midnight Echoes", "Neon Horizon",
        "City Pop Nights", "Velvet Static", "Glass Symphony", "Paper Satellites", "Rain Over Kyoto", "Solaris Suite",
        "Amber Drift", "Monochrome Tape", "Silent Harbor", "Northern Lights", "Electric Bloom", "Afterglow",
        "Cloud Atlas", "Analog Dreams", "Moonlight Etude", "Winter Sonata"
    ];

    private static readonly string[] SongTitleParts =
    [
        "夜曲", "晴天", "七里香", "稻香", "搁浅", "富士山下", "十年", "浮夸", "江南", "修炼爱情",
        "光年之外", "消愁", "像我这样的人", "演员", "流沙", "普通朋友", "爱爱爱", "遇见", "天黑黑", "红色高跟鞋",
        "突然好想你", "知足", "披星戴月的想你", "大风吹", "My Jinji", "Lemon", "夜に駆ける", "First Love",
        "Yellow", "No Surprises", "Instant Crush", "Cardigan"
    ];

    private static readonly string[] LyricSampleLines =
    [
        "一群嗜血的蚂蚁被腐肉所吸引",
        "我面无表情看孤独的风景",
        "失去你爱恨开始分明",
        "失去你还有什么事好关心",
        "当鸽子不再象征和平",
        "我终于被提醒广场上喂食的是秃鹰",
        "我用漂亮的押韵形容被掠夺一空的爱情",
        "为你弹奏萧邦的夜曲纪念我死去的爱情",
        "跟夜风一样的声音心碎的很好听",
        "手在键盘敲很轻我给的思念很小心"
    ];

    public static void SeedSqlite(CoreStorageContext storage, SyntheticCoverStore covers, string fakeMusicRoot)
    {
        storage.EnsureDatabaseCreated();
        SeedLocalMusicLibrarySqlite(storage, covers, fakeMusicRoot);
        SeedListeningHistorySqlite(storage, covers);
    }

    private static void SeedLocalMusicLibrarySqlite(
        CoreStorageContext storage,
        SyntheticCoverStore covers,
        string fakeMusicRoot)
    {
        const int sourceCount = 4;
        const int artistCount = 30;
        const int albumCount = 40;
        const int trackCount = 600;
        const int manualPlaylistCount = 6;

        var now = CoreStorageContext.FormatDateTime(DateTime.UtcNow);
        using var conn = storage.CreateConnection();
        using var tx = conn.BeginTransaction();

        var sourceIds = new long[sourceCount];
        string[] folderNames = ["Lossless-FLAC", "HiRes-24bit", "ACG-OST", "Classical-Archive"];
        for (var s = 0; s < sourceCount; s++)
        {
            var rootRef = Path.Combine(fakeMusicRoot, folderNames[s]);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO library_sources (kind, name, root_ref, is_enabled, is_offline, excluded_subpaths_json, last_scan_utc, created_at, updated_at)
                VALUES ('LocalFolder', $name, $root, 1, 0, '[]', $now, $now, $now);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$name", folderNames[s]);
            cmd.Parameters.AddWithValue("$root", rootRef);
            cmd.Parameters.AddWithValue("$now", now);
            sourceIds[s] = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var artistIds = new long[artistCount];
        for (var a = 0; a < artistCount; a++)
        {
            var name = ArtistNames[a % ArtistNames.Length];
            var normalized = name.ToLowerInvariant();
            var bucket = char.IsAsciiLetter(name[0]) ? char.ToUpperInvariant(name[0]).ToString() : ((char)('A' + (a % 26))).ToString();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO artists (name, normalized_name, sort_key, sort_bucket)
                VALUES ($name, $norm, $sort, $bucket);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$norm", normalized);
            cmd.Parameters.AddWithValue("$sort", $"{bucket}_{a:000}_{normalized}");
            cmd.Parameters.AddWithValue("$bucket", bucket);
            artistIds[a] = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var trackIds = new long[trackCount];
        using (var insertTrack = conn.CreateCommand())
        using (var insertLink = conn.CreateCommand())
        {
            insertTrack.Transaction = tx;
            insertTrack.CommandText =
                """
                INSERT INTO tracks (
                    source_id, source_type, local_path, title, artist, artist_display, album_artist, album,
                    year, genre, track_number, disc_number, disc_subtitle, is_compilation,
                    duration_seconds, bitrate_kbps, sample_rate_hz, bit_depth, channels, codec, quality_tier,
                    directory_path, cover_path, cover_hash, file_size, last_write_time_utc,
                    sort_title, sort_artist, sort_album, sort_bucket, pinyin_search,
                    is_missing, created_at, updated_at
                )
                VALUES (
                    $sourceId, 'LocalFile', $localPath, $title, $artist, $artistDisplay, $albumArtist, $album,
                    $year, $genre, $trackNo, $discNo, '', 0,
                    $duration, $bitrate, $sampleRate, $bitDepth, 2, $codec, $tier,
                    $dirPath, $coverPath, $coverHash, $fileSize, $now,
                    $sortTitle, $sortArtist, $sortAlbum, $bucket, $pinyin,
                    0, $now, $now
                );
                SELECT last_insert_rowid();
                """;

            insertLink.Transaction = tx;
            insertLink.CommandText =
                "INSERT OR IGNORE INTO track_artists (track_id, artist_id, role, ord) VALUES ($tid, $aid, 0, 0);";

            for (var i = 0; i < trackCount; i++)
            {
                var sourceIdx = i % sourceCount;
                var albumIdx = i % albumCount;
                var artistIdx = albumIdx % artistCount;
                var artist = ArtistNames[artistIdx];
                var album = AlbumPrefixes[albumIdx];
                var title = $"{SongTitleParts[i % SongTitleParts.Length]} #{i + 1:000}";
                var dirPath = Path.Combine(fakeMusicRoot, folderNames[sourceIdx], $"Album_{albumIdx:00}");
                var localPath = Path.Combine(dirPath, $"track_{i + 1:000}.flac");
                var coverPath = covers.GetLocalCoverPath(albumIdx);
                var bucket = ((char)('A' + (i % 26))).ToString();
                var isHiRes = i % 3 == 0;

                insertTrack.Parameters.Clear();
                insertTrack.Parameters.AddWithValue("$sourceId", sourceIds[sourceIdx]);
                insertTrack.Parameters.AddWithValue("$localPath", localPath);
                insertTrack.Parameters.AddWithValue("$title", title);
                insertTrack.Parameters.AddWithValue("$artist", artist);
                insertTrack.Parameters.AddWithValue("$artistDisplay", artist);
                insertTrack.Parameters.AddWithValue("$albumArtist", artist);
                insertTrack.Parameters.AddWithValue("$album", album);
                insertTrack.Parameters.AddWithValue("$year", 2004 + (albumIdx % 22));
                insertTrack.Parameters.AddWithValue("$genre", i % 2 == 0 ? "流行" : "独立摇滚");
                insertTrack.Parameters.AddWithValue("$trackNo", (i / albumCount) + 1);
                insertTrack.Parameters.AddWithValue("$discNo", 1);
                insertTrack.Parameters.AddWithValue("$duration", 185.0 + (i % 130));
                insertTrack.Parameters.AddWithValue("$bitrate", isHiRes ? 2800 : 1024);
                insertTrack.Parameters.AddWithValue("$sampleRate", isHiRes ? 96000 : 44100);
                insertTrack.Parameters.AddWithValue("$bitDepth", isHiRes ? 24 : 16);
                insertTrack.Parameters.AddWithValue("$codec", "FLAC");
                insertTrack.Parameters.AddWithValue("$tier", isHiRes ? 3 : 2);
                insertTrack.Parameters.AddWithValue("$dirPath", dirPath);
                insertTrack.Parameters.AddWithValue("$coverPath", coverPath);
                insertTrack.Parameters.AddWithValue("$coverHash", $"hash_{albumIdx:00}");
                insertTrack.Parameters.AddWithValue("$fileSize", isHiRes ? 68_000_000L : 28_000_000L);
                insertTrack.Parameters.AddWithValue("$now", now);
                insertTrack.Parameters.AddWithValue("$sortTitle", $"{bucket}_{i:0000}");
                insertTrack.Parameters.AddWithValue("$sortArtist", $"{bucket}_{artistIdx:000}");
                insertTrack.Parameters.AddWithValue("$sortAlbum", $"{bucket}_{albumIdx:000}");
                insertTrack.Parameters.AddWithValue("$bucket", bucket);
                insertTrack.Parameters.AddWithValue("$pinyin", $"{title} {artist} {album}".ToLowerInvariant());

                var trackId = Convert.ToInt64(insertTrack.ExecuteScalar(), CultureInfo.InvariantCulture);
                trackIds[i] = trackId;

                insertLink.Parameters.Clear();
                insertLink.Parameters.AddWithValue("$tid", trackId);
                insertLink.Parameters.AddWithValue("$aid", artistIds[artistIdx]);
                insertLink.ExecuteNonQuery();
            }
        }

        for (var p = 0; p < manualPlaylistCount; p++)
        {
            using var pCmd = conn.CreateCommand();
            pCmd.Transaction = tx;
            pCmd.CommandText =
                """
                INSERT INTO playlists (name, cover_path, kind, source_ref, created_at, updated_at)
                VALUES ($name, $cover, 'Manual', NULL, $now, $now);
                SELECT last_insert_rowid();
                """;
            pCmd.Parameters.AddWithValue("$name", $"本地精选歌单 #{p + 1}");
            pCmd.Parameters.AddWithValue("$cover", covers.GetLocalCoverPath(p * 3));
            pCmd.Parameters.AddWithValue("$now", now);
            var playlistId = Convert.ToInt64(pCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            using var linkCmd = conn.CreateCommand();
            linkCmd.Transaction = tx;
            linkCmd.CommandText =
                "INSERT INTO playlist_tracks (playlist_id, track_id, position, added_at) VALUES ($pid, $tid, $pos, $now);";

            for (var k = 0; k < 80; k++)
            {
                var trackId = trackIds[(p * 40 + k) % trackCount];
                linkCmd.Parameters.Clear();
                linkCmd.Parameters.AddWithValue("$pid", playlistId);
                linkCmd.Parameters.AddWithValue("$tid", trackId);
                linkCmd.Parameters.AddWithValue("$pos", k);
                linkCmd.Parameters.AddWithValue("$now", now);
                linkCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    private static void SeedListeningHistorySqlite(CoreStorageContext storage, SyntheticCoverStore covers)
    {
        var store = new ListeningHistoryStore(storage.CreateConnection);
        var now = DateTimeOffset.Now;
        const int eventCount = 320;
        const int uniqueSongs = 64;

        var tracks = new ListeningTrack[uniqueSongs];
        for (var i = 0; i < uniqueSongs; i++)
        {
            var artistIdx = i % 20;
            var albumIdx = i % 16;
            tracks[i] = ListeningTrack.From(new ListeningTrackInput
            {
                Source = ListeningSource.Online,
                Name = $"{SongTitleParts[i % SongTitleParts.Length]} · 历史曲目 {i + 1:00}",
                SingerText = ArtistNames[artistIdx],
                Singers = [(1000 + artistIdx, ArtistNames[artistIdx], covers.GetRemoteCoverUrl(artistIdx))],
                AlbumId = (5000 + albumIdx).ToString(CultureInfo.InvariantCulture),
                AlbumName = AlbumPrefixes[albumIdx],
                Cover = covers.GetRemoteCoverUrl(i),
                DurationSeconds = 210 + (i % 90),
                Hash = $"PERF_HIST_HASH_{i:0000}",
                MixSongId = 900_000 + i
            })!;
        }

        // Seed 320 play events distributed across the past 70 days and all 24 hours.
        for (var e = 0; e < eventCount; e++)
        {
            var daysAgo = (e * 70) / eventCount;
            var hourOffset = (e * 7) % 24;
            var startedAt = now.AddDays(-daysAgo).Date.AddHours(hourOffset).AddMinutes((e * 11) % 60);
            var track = tracks[(e * e + e) % uniqueSongs];
            var eventId = store.BeginPlay("0", track, new DateTimeOffset(startedAt, now.Offset), ListeningClients.Desktop);
            store.AddListenTime(eventId, 160_000 + (e % 90) * 1000L);
            if (e % 3 != 0)
                store.MarkCompleted(eventId);
        }
    }

    public static List<SongItem> BuildSongs(int count, SyntheticCoverStore covers, string prefix, int seedOffset = 0)
    {
        var list = new List<SongItem>(count);
        for (var i = 0; i < count; i++)
        {
            var idx = i + seedOffset;
            var artistIdx = idx % ArtistNames.Length;
            var albumIdx = idx % AlbumPrefixes.Length;
            var song = new SongItem
            {
                Name = $"{prefix} · {SongTitleParts[idx % SongTitleParts.Length]} ({i + 1:000})",
                Singer = ArtistNames[artistIdx],
                AlbumName = AlbumPrefixes[albumIdx],
                AlbumId = (10000 + albumIdx).ToString(CultureInfo.InvariantCulture),
                AlbumAudioId = 500_000 + idx,
                AudioId = 600_000 + idx,
                Hash = $"PERF_{prefix.ToUpperInvariant()}_{idx:00000}",
                DurationSeconds = 195 + (idx % 120),
                Cover = covers.GetRemoteCoverUrl(idx)
            };
            song.Singers.Add(new SingerLite
            {
                Id = 1000 + artistIdx,
                Name = ArtistNames[artistIdx],
                SingerPic = covers.GetRemoteCoverUrl(artistIdx)
            });
            list.Add(song);
        }

        return list;
    }

    public static void SeedOnlineViewModels(
        MainWindowViewModel main,
        DailyRecommendViewModel daily,
        DiscoverViewModel discover,
        RankViewModel rank,
        UserCloudViewModel cloud,
        MyPlaylistsViewModel playlists,
        SearchViewModel search,
        PlayerViewModel player,
        LyricsService lyricsService,
        SyntheticCoverStore covers)
    {
        // Logged-in appearance so sidebar user header, playlists, and cloud views render realistic desktop UI.
        main.IsLoggedIn = true;
        main.UserName = "KA Perf Tester";
        main.UserAvatar = covers.GetRemoteCoverUrl(1);

        // 1. Daily Recommend (60 songs + FM card)
        daily.IsDailyRecommendationsLoading = false;
        daily.ClearLoadError();
        daily.Songs.Clear();
        daily.Songs.AddRange(BuildSongs(60, covers, "日推", seedOffset: 0));

        // 2. Discover (6 TopCards, 60 playlists, 8 rank cards)
        discover.IsLoading = false;
        discover.IsTopCardsLoading = false;
        discover.IsPlaylistsLoading = false;
        discover.IsRanksLoading = false;
        discover.ClearLoadError();

        discover.TopCards.Clear();
        string[] cardTitles = ["私人专属好歌", "经典怀旧金曲", "热门好歌精选", "小众宝藏佳作", "潮流尝鲜", "VIP 专属推荐"];
        string[] cardTags = ["私人定制", "时光金曲", "热播精选", "小众宝藏", "前沿新声", "VIP 甄选"];
        for (var c = 0; c < cardTitles.Length; c++)
        {
            var card = new DiscoverTopCard
            {
                CardId = c + 1,
                Title = cardTitles[c],
                TagLabel = cardTags[c],
                Description = "根据你的近期听歌偏好实时生成",
                SongSummary = $"{SongTitleParts[c]} · {ArtistNames[c]}",
                Cover = covers.GetRemoteCoverUrl(c + 2),
                IsActive = c == 0
            };
            var cardSongs = BuildSongs(24, covers, $"精选{c + 1}", seedOffset: c * 17);
            card.Songs.AddRange(cardSongs);
            card.PreviewSongs.AddRange(cardSongs.Take(3));
            discover.TopCards.Add(card);
        }

        discover.ActiveTopCard = discover.TopCards[0];

        discover.Playlists.Clear();
        for (var p = 0; p < 60; p++)
        {
            discover.Playlists.Add(new DiscoverPlaylist
            {
                Id = $"pl_{p + 1}",
                GlobalId = $"gid_{p + 1}",
                Name = $"高分精选歌单 · 深夜氛围与城市场景 Vol.{p + 1:00}",
                CreatorName = ArtistNames[p % ArtistNames.Length],
                Cover = covers.GetRemoteCoverUrl(p + 5),
                PlayCount = 120_000 + p * 87_500L
            });
        }

        discover.RankCards.Clear();
        for (var r = 0; r < 8; r++)
        {
            var rc = new DiscoverRankCard
            {
                RankId = 6666 + r,
                Name = $"酷狗官方飙升榜 #{r + 1}",
                Cover = covers.GetRemoteCoverUrl(r + 10)
            };
            for (var t = 1; t <= 3; t++)
                rc.TopSongs.Add(new DiscoverRankSongPreview { Index = t, Name = $"{SongTitleParts[(r * 3 + t) % SongTitleParts.Length]} - {ArtistNames[(r + t) % ArtistNames.Length]}" });
            discover.RankCards.Add(rc);
        }

        // 3. Rank page (24 ranks in 3 sections + 200 songs ready for detail)
        rank.Ranks.Clear();
        rank.RankSections.Clear();
        string[] sectionNames = ["官方榜单", "流派与语种榜", "全球潮流榜"];
        for (var s = 0; s < sectionNames.Length; s++)
        {
            var sec = new RankSection { Title = sectionNames[s] };
            for (var i = 0; i < 8; i++)
            {
                var idx = s * 8 + i;
                var item = new RankItem
                {
                    RankId = 8888 + idx,
                    Classify = s + 1,
                    Name = $"{sectionNames[s]} · 第 {i + 1} 榜",
                    Cover = covers.GetRemoteCoverUrl(idx + 3)
                };
                rank.Ranks.Add(item);
                sec.Items.Add(item);
            }

            rank.RankSections.Add(sec);
        }

        // 4. User Cloud (300 songs)
        cloud.IsLoading = false;
        cloud.ClearLoadError();
        cloud.Title = "我的云盘";
        cloud.Subtitle = "已同步 300 首个人无损曲目";
        cloud.Cover = covers.GetRemoteCoverUrl(12);
        cloud.Songs.Clear();
        cloud.Songs.AddRange(BuildSongs(300, covers, "云盘", seedOffset: 100));

        // 5. MyPlaylists (sidebar accordions + 300 songs in selected playlist)
        playlists.IsLoadingPlaylists = false;
        playlists.Items.Clear();
        playlists.Playlists.Clear();
        for (var i = 0; i < 20; i++)
        {
            var item = new PlaylistItem
            {
                Id = $"created_{i + 1}",
                ListId = 1000 + i,
                Name = i == 0 ? "我喜欢的音乐" : $"自建歌单 · 夜晚驾驶与思考 #{i}",
                Subtitle = $"{120 + i * 7} 首歌曲",
                Count = 120 + i * 7,
                Cover = covers.GetRemoteCoverUrl(i),
                Type = PlaylistType.Online,
                UserPlaylistType = 0,
                IsLikePlaylist = i == 0
            };
            playlists.Items.Add(item);
            playlists.Playlists.Add(item);
        }

        for (var i = 0; i < 12; i++)
        {
            var item = new PlaylistItem
            {
                Id = $"collected_{i + 1}",
                ListId = 2000 + i,
                Name = $"收藏歌单 · 独立电子精选 #{i + 1}",
                Subtitle = $"{80 + i * 5} 首歌曲",
                Count = 80 + i * 5,
                Cover = covers.GetRemoteCoverUrl(i + 20),
                Type = PlaylistType.Online,
                UserPlaylistType = 1
            };
            playlists.Items.Add(item);
        }

        for (var i = 0; i < 10; i++)
        {
            var item = new PlaylistItem
            {
                Id = $"album_{i + 1}",
                ListId = 3000 + i,
                Name = AlbumPrefixes[i],
                Subtitle = ArtistNames[i],
                Count = 12,
                Cover = covers.GetRemoteCoverUrl(i + 30),
                Type = PlaylistType.Album,
                UserPlaylistType = 2
            };
            playlists.Items.Add(item);
        }

        playlists.SelectedPlaylist = playlists.Items[0];
        playlists.SelectedPlaylistSongs.Clear();
        playlists.SelectedPlaylistSongs.AddRange(BuildSongs(300, covers, "歌单", seedOffset: 200));
        playlists.IsShowingSongs = true;

        // 6. Search overlay results (200 songs, 40 playlists, 40 albums, 40 singers)
        search.SearchKeyword = "夜曲";
        search.LastSearchedKeyword = "夜曲";
        search.HasSearched = true;
        search.IsSearching = false;
        search.Songs.Clear();
        search.Songs.AddRange(BuildSongs(200, covers, "搜索", seedOffset: 300));

        search.Playlists.Clear();
        for (var i = 0; i < 40; i++)
        {
            search.Playlists.Add(new SearchPlaylistItem
            {
                ListId = 4000 + i,
                GlobalId = $"sgid_{i}",
                Name = $"搜索歌单 · 夜曲精选合集 #{i + 1}",
                CreatorName = ArtistNames[i % ArtistNames.Length],
                SongCount = 50 + i,
                PlayCount = 95_000 + i * 12_300L,
                Cover = covers.GetRemoteCoverUrl(i + 4)
            });
        }

        search.Albums.Clear();
        for (var i = 0; i < 40; i++)
        {
            search.Albums.Add(new SearchAlbumItem
            {
                AlbumId = 7000 + i,
                Name = AlbumPrefixes[i % AlbumPrefixes.Length],
                SingerName = ArtistNames[i % ArtistNames.Length],
                SongCount = 10 + (i % 6),
                PublishTime = $"20{(i % 25):00}-06-18",
                Cover = covers.GetRemoteCoverUrl(i + 8)
            });
        }

        search.Singers.Clear();
        for (var i = 0; i < 40; i++)
        {
            search.Singers.Add(new SearchAuthorItem
            {
                AuthorId = 1000 + i,
                Name = ArtistNames[i % ArtistNames.Length],
                AudioCount = 120 + i * 5,
                Heat = 500_000 - i * 4500,
                Cover = covers.GetRemoteCoverUrl(i)
            });
        }

        // 7. Player state + 200-song playback queue + 80-line KRC word-level lyrics
        var queueSongs = BuildSongs(200, covers, "队列", seedOffset: 400);
        player.DisplayPlaybackQueue.Clear();
        player.DisplayPlaybackQueue.AddRange(queueSongs);
        player.CurrentPlayingSong = queueSongs[0];
        player.DisplayedPlayingSong = queueSongs[0];
        player.TotalDurationSeconds = 260;
        player.CurrentPositionSeconds = 12.5;
        player.IsPlayingAudio = true;

        SeedLyrics(lyricsService, lineCount: 80);
    }

    public static void SeedOnlineCollectionDetail(OnlineCollectionDetailViewModel vm, SyntheticCoverStore covers)
    {
        vm.IsLoading = false;
        vm.ClearLoadError();
        vm.DetailTitle = "在线精选合集 · 深夜漫游 300 首";
        vm.DetailSubTitle = "KA Music 编辑部 · 300 首歌曲";
        vm.DetailCover = covers.GetRemoteCoverUrl(7);
        vm.Songs.Clear();
        vm.Songs.AddRange(BuildSongs(300, covers, "合集", seedOffset: 500));
    }

    public static void SeedSinger(SingerViewModel vm, SyntheticCoverStore covers)
    {
        vm.IsLoading = false;
        vm.IsLoadingAlbums = false;
        vm.SingerName = "周杰伦";
        vm.SingerAvatar = covers.GetRemoteCoverUrl(0);
        vm.Songs.Clear();
        vm.Songs.AddRange(BuildSongs(300, covers, "歌手热歌", seedOffset: 600));
        vm.Albums.Clear();
        for (var i = 0; i < 36; i++)
        {
            vm.Albums.Add(new SingerAlbumItem(
                AlbumId: 8000 + i,
                AlbumName: $"{AlbumPrefixes[i % AlbumPrefixes.Length]} ({2001 + (i % 24)})",
                AuthorName: "周杰伦",
                Cover: covers.GetRemoteCoverUrl(i + 15),
                Subtitle: $"20{(i % 24):00}-11-01 · 12 首",
                AuthorId: 1000));
        }

        vm.AlbumSongs.Clear();
        vm.AlbumSongs.AddRange(BuildSongs(16, covers, "专辑曲目", seedOffset: 900));
    }

    public static void SeedDiscoverTag(DiscoverTagViewModel vm, SyntheticCoverStore covers)
    {
        vm.IsLoading = false;
        vm.ClearLoadError();
        vm.Categories.Clear();
        string[] mains = ["语种", "风格", "场景", "情感", "主题"];
        for (var m = 0; m < mains.Length; m++)
        {
            var group = new DiscoverPlaylistTagGroup { Index = m, TagId = 100 + m, TagName = mains[m] };
            for (var s = 0; s < 8; s++)
                group.Son.Add(new DiscoverPlaylistTag { Index = s, TagId = 1000 + m * 10 + s, TagName = $"{mains[m]}标签{s + 1}" });
            vm.Categories.Add(group);
        }

        vm.CurrentSubCategories.Clear();
        vm.CurrentSubCategories.AddRange(vm.Categories[0].Son);
        vm.Playlists.Clear();
        for (var i = 0; i < 60; i++)
        {
            vm.Playlists.Add(new DiscoverPlaylist
            {
                Id = $"tag_pl_{i}",
                GlobalId = $"tag_gid_{i}",
                Name = $"分类歌单 · 风格精选 #{i + 1:00}",
                CreatorName = ArtistNames[i % ArtistNames.Length],
                Cover = covers.GetRemoteCoverUrl(i + 6),
                PlayCount = 65_000 + i * 9_100L
            });
        }
    }

    private static void SeedLyrics(LyricsService lyricsService, int lineCount)
    {
        lyricsService.LyricLines.Clear();
        lyricsService.RenderLyricLines.Clear();

        for (var i = 0; i < lineCount; i++)
        {
            var lineText = LyricSampleLines[i % LyricSampleLines.Length];
            var startMs = i * 3200.0;
            var lineDurationMs = 3000.0;

            var vmLine = new LyricLineViewModel
            {
                Content = lineText,
                Translation = $"Translated lyric line #{i + 1} for headless rendering benchmark",
                Romanization = $"yi qun shi xue de ma yi line {i + 1}",
                StartTime = startMs,
                Duration = lineDurationMs,
                IsKrcWordLevel = true
            };

            var renderWords = new List<LyricWord>(lineText.Length);
            var wordDurationMs = lineDurationMs / Math.Max(1, lineText.Length);
            for (var w = 0; w < lineText.Length; w++)
            {
                var wordText = lineText[w].ToString();
                var wStart = startMs + w * wordDurationMs;
                vmLine.Words.Add(new LyricWordViewModel
                {
                    Text = wordText,
                    StartTime = wStart,
                    Duration = wordDurationMs
                });
                renderWords.Add(new LyricWord
                {
                    Text = wordText,
                    Start = TimeSpan.FromMilliseconds(wStart),
                    Duration = TimeSpan.FromMilliseconds(wordDurationMs)
                });
            }

            lyricsService.LyricLines.Add(vmLine);
            lyricsService.RenderLyricLines.Add(new LyricLine
            {
                Text = lineText,
                Translation = vmLine.Translation,
                Romanization = vmLine.Romanization,
                Start = TimeSpan.FromMilliseconds(startMs),
                Duration = TimeSpan.FromMilliseconds(lineDurationMs),
                Words = renderWords
            });
        }
    }
}
