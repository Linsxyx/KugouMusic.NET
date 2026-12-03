using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KuGou.Net.Abstractions.Models;
using KugouPlayer.ListeningHistory;

namespace KaMusic.Cli.Tests;

// 验证终端版歌曲到共享听歌记录模型的映射：来源判定、mixsongid 解析、Jellyfin 伪路径与入库后的歌曲键。
public sealed class TerminalListeningTrackMapperTests
{
    [Fact]
    public void Jellyfin_UsesPseudoPathAsSongKey_AndDropsSyntheticLocalHash()
    {
        var song = new TerminalSongItem
        {
            Name = "Song",
            Singer = "Artist",
            Hash = "local-42",
            LocalTrackId = 42,
            LocalSourceType = TerminalLocalMusicService.SourceTypeJellyfin,
            LocalLibraryPath = "jellyfin://fp/item-1",
            RemoteUrl = "https://jf.example/Audio/item-1/universal"
        };

        var track = TerminalListeningTrackMapper.ToTrack(song);

        Assert.NotNull(track);
        Assert.Equal(ListeningSource.Jellyfin, track.Source);
        Assert.Equal("jf:jellyfin://fp/item-1", track.SongKey);
        Assert.Equal("jellyfin://fp/item-1", track.LocalPath);
        Assert.Equal("", track.Hash);
        Assert.Equal(42, track.LocalTrackId);
        Assert.Equal("https://jf.example/Audio/item-1/universal", track.RemoteUrl);
    }

    [Fact]
    public void Jellyfin_TakesPrecedenceOverLocalFilePath()
    {
        var song = new TerminalSongItem
        {
            Name = "Song",
            LocalSourceType = TerminalLocalMusicService.SourceTypeJellyfin,
            LocalFilePath = "/music/a.flac",
            LocalLibraryPath = "jellyfin://fp/item-2"
        };

        Assert.Equal(ListeningSource.Jellyfin, TerminalListeningTrackMapper.ResolveSource(song));
        Assert.Equal("jf:jellyfin://fp/item-2", TerminalListeningTrackMapper.ToTrack(song)!.SongKey);
    }

    [Fact]
    public void LocalFile_UsesLocalFilePathEvenWhenFileIsMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kamusic-missing-{Guid.NewGuid():N}.mp3");
        var song = new TerminalSongItem
        {
            Name = "Local",
            Singer = "未知艺术家",
            Hash = "local-7",
            LocalTrackId = 7,
            LocalSourceType = TerminalLocalMusicService.SourceTypeLocalFile,
            LocalFilePath = path,
            LocalLibraryPath = path
        };

        var track = TerminalListeningTrackMapper.ToTrack(song);

        Assert.NotNull(track);
        Assert.Equal(ListeningSource.Local, track.Source);
        Assert.Equal(SongKeyResolver.ResolveSongKey(ListeningSource.Local, 0, null, path, null, null), track.SongKey);
        Assert.StartsWith("local:", track.SongKey);
        Assert.Equal(path, track.LocalPath);
        Assert.Equal("", track.Hash);
    }

    [Fact]
    public void Online_WithoutLocalInfo_IsOnline_AndNeverCloud()
    {
        var song = new TerminalSongItem { Name = "Online", Hash = "ABC", Source = "歌单" };

        Assert.Equal(ListeningSource.Online, TerminalListeningTrackMapper.ResolveSource(song));
        var input = TerminalListeningTrackMapper.ToInput(song);
        Assert.Null(input.LocalPath);
        Assert.Equal("ABC", input.Hash);
    }

    [Theory]
    [InlineData("123456", 123456L)]
    [InlineData(" 987 ", 987L)]
    [InlineData("", 0L)]
    [InlineData("0", 0L)]
    [InlineData("-5", 0L)]
    [InlineData("abc", 0L)]
    [InlineData(null, 0L)]
    public void ParseMixSongId_AcceptsOnlyPositiveIntegers(string? raw, long expected)
    {
        Assert.Equal(expected, TerminalListeningTrackMapper.ParseMixSongId(raw));
    }

    [Fact]
    public void Online_WithMixSongId_UsesKgKey()
    {
        var song = new TerminalSongItem { Name = "Song", Hash = "HASH", MixSongId = "123456" };

        var track = TerminalListeningTrackMapper.ToTrack(song);

        Assert.Equal("kg:123456", track!.SongKey);
        Assert.Equal(123456, track.MixSongId);
        Assert.Equal(ListeningSource.Online, track.Source);
    }

    [Fact]
    public void Online_WithInvalidMixSongId_FallsBackToHashKey()
    {
        var song = new TerminalSongItem { Name = "Song", Hash = "HASH", MixSongId = "not-a-number" };

        var track = TerminalListeningTrackMapper.ToTrack(song);

        Assert.Equal("kg:hash:hash", track!.SongKey);
        Assert.Equal(0, track.MixSongId);
    }

    [Fact]
    public void Singers_MapToStructuredArtists_AndCoverPlaceholdersAreDropped()
    {
        var song = new TerminalSongItem
        {
            Name = "Song",
            Singer = "A、B",
            Hash = "h",
            Singers =
            [
                new SingerLite { Id = 11, Name = "A", SingerPic = "https://img/a.jpg" },
                new SingerLite { Id = 0, Name = "B" }
            ],
            Cover = "https://img/{size}/cover.jpg"
        };

        var track = TerminalListeningTrackMapper.ToTrack(song)!;

        Assert.Equal(2, track.Artists.Count);
        Assert.Equal(new ListeningArtist("kg:singer:11", "A", 11, "https://img/a.jpg"), track.Artists[0]);
        Assert.Equal(new ListeningArtist("name:b", "B"), track.Artists[1]);
        Assert.Equal("https://img/400/cover.jpg", track.Cover);

        Assert.Null(TerminalListeningTrackMapper.ToInput(new TerminalSongItem { Cover = "  " }).Cover);
        Assert.Null(TerminalListeningTrackMapper.ToInput(new TerminalSongItem { Cover = "avares://x/y.webp" }).Cover);
    }

    [Fact]
    public async Task Recorder_WritesCliEventToSharedDatabase()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"kamusic-listening-{Guid.NewGuid():N}", "kugou-player.db");
        try
        {
            var recorder = new ListeningRecorder(
                new ListeningHistoryStore(() => TerminalLocalMusicService.OpenSharedConnection(dbPath)),
                ListeningClients.Cli,
                () => "");
            var track = TerminalListeningTrackMapper.ToTrack(new TerminalSongItem
            {
                Name = "Song",
                Hash = "HASH",
                MixSongId = "42"
            })!;

            recorder.TrackStarted(track);
            recorder.TrackCompleted();
            await recorder.DisposeAsync();

            await using var connection = TerminalLocalMusicService.OpenSharedConnection(dbPath);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT user_id, song_key, client, completed FROM play_events;";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("0", reader.GetString(0));
            Assert.Equal("kg:42", reader.GetString(1));
            Assert.Equal(ListeningClients.Cli, reader.GetString(2));
            Assert.Equal(1, reader.GetInt64(3));
            Assert.False(await reader.ReadAsync());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Path.GetDirectoryName(dbPath)!, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
