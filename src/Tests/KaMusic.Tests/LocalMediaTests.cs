using ATL;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Microsoft.Extensions.Logging.Abstractions;
using KaMusic.Core.Contracts;
using KaMusic.Core.Lyrics;
using Track = ATL.Track;
using KaMusic.Core.Library;
using KaMusic.Core.Playback;

namespace KaMusic.Tests;

[Collection("App storage")]
public sealed class LocalMediaTests : IDisposable
{
    private const string Tree = "content://documents/tree/primary%3AMusic";
    private const string Song = Tree + "/document/primary%3AMusic%2FTest%23A%20%26%20B";
    private static readonly byte[] Cover = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
    private readonly string _data = AppStoragePaths.DataDirectory;
    private readonly string _cache = AppStoragePaths.CacheDirectory;
    private readonly string _root = Directory.CreateTempSubdirectory("local-media-").FullName;
    private readonly Documents _documents = new();
    private readonly LocalMusicLibraryService _library;

    public LocalMediaTests()
    {
        AppStoragePaths.Configure(_root, Path.Combine(_root, "cache"));
        LocalMediaAccess.Configure(_documents);
        _library = new LocalMusicLibraryService(null!, _documents, NullLogger<LocalMusicLibraryService>.Instance);
    }

    [Fact]
    public async Task ScanReadsTagsDurationCoverAndLyricsWithoutImportingCopies()
    {
        // 100 MPEG-1 Layer III frames, 128 kbps, 44.1 kHz. Let ATL write real ID3 tags.
        var bytes = new byte[417 * 100];
        for (var offset = 0; offset < bytes.Length; offset += 417)
            new byte[] { 0xff, 0xfb, 0x90, 0x00 }.CopyTo(bytes, offset);
        var file = Path.Combine(_root, "fixture.mp3");
        File.WriteAllBytes(file, bytes);
        var tag = new Track(file) { Title = "Stream title", Artist = "Stream artist", Album = "Stream album" };
        tag.EmbeddedPictures.Add(PictureInfo.fromBinaryData(Cover, PictureInfo.PIC_TYPE.Front));
        Assert.True(tag.Save());
        await LyricsService.EmbedLyricsAsync(file, new("[00:01.00]Embedded line", ".lrc"));
        _documents.Bytes = File.ReadAllBytes(file);
        File.Delete(file);

        var playlist = await _library.ImportFolderAsync(Tree);
        var track = Assert.Single(await _library.GetPlaylistTracksAsync(playlist.Id));
        Assert.Equal(Song, track.LocalPath);
        Assert.Equal("Stream title", track.Title);
        Assert.Equal("Stream artist", track.Artist);
        Assert.Equal("Stream album", track.Album);
        Assert.InRange(track.DurationSeconds, 2.4, 2.8);
        Assert.True(LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(
            LocalImageSourceHelper.ForPlayback(track.CoverPath), out var path));
        Assert.Equal(Song, path);
        Assert.Equal(Cover, LocalMediaAccess.ReadEmbeddedCover(path!));
        using var connection = AppDatabase.CreateConnection();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT file_size, last_write_time_utc FROM tracks;";
        using (var reader = query.ExecuteReader())
        {
            Assert.True(reader.Read());
            Assert.Equal(_documents.Bytes.Length, reader.GetInt64(0));
            Assert.Equal(Documents.Modified, AppDatabase.ReadDateTime(reader, "last_write_time_utc"));
        }

        var lyrics = new LyricsService(null!, NullLogger<LyricsService>.Instance);
        await lyrics.LoadLocalLyricsAsync(Song);
        Assert.Equal("Embedded line", Assert.Single(lyrics.LyricLines).Content);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => LyricsService.EmbedLyricsAsync(Song, new("x", ".lrc")));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _library.SetTrackCoverAsync(track.Id, "image"));
        Assert.Contains("只读", error.Message);
        Assert.All(_documents.Streams, stream => Assert.False(stream.CanRead));
        Assert.False(Directory.Exists(Path.Combine(_root, "imports")));
        Assert.False(Directory.Exists(ContentStreamCache.DirectoryPath));
    }

    [Theory]
    [InlineData("Music track.mp3", null, "Music track")]
    [InlineData("No extension", "audio/flac", "No extension")]
    public async Task ManualImportUsesDisplayNameOrMime(string name, string? mime, string title)
    {
        _documents.Name = name;
        _documents.Mime = mime;
        var manual = await _library.CreatePlaylistAsync("manual");
        await _library.AddFilesToPlaylistAsync(manual.Id, [Song, Song]);
        var track = Assert.Single(await _library.GetPlaylistTracksAsync(manual.Id));
        Assert.Equal(title, track.Title);
        Assert.Equal(Song, track.LocalPath);
        _documents.Name = "not music.txt";
        _documents.Mime = "text/plain";
        Assert.Equal(0, (await _library.ImportFolderAsync(Tree)).TrackCount);
    }

    [Fact]
    public async Task UriRoundTripsInCoverPlaybackAndQueueWithoutChangingEscapesOrCase()
    {
        var source = LocalImageSourceHelper.BuildEmbeddedCoverSource(Song);
        Assert.True(LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(source, out var path));
        Assert.Equal(Song, path);
        var resolver = new PlaybackSourceResolver(null!, null!, null!, null!, NullLogger<PlaybackSourceResolver>.Instance);
        var song = new SongItem { LocalFilePath = Song };
        Assert.Equal(PlaybackSourceResult.Local(Song), await resolver.ResolveAsync(song, "", default));
        Assert.Equal("local:" + Song, SongKeyResolver.ResolveSongKey(ListeningSource.Local, 0, null, Song, null, null));
        var jellyfin = new SongItem { LocalFilePath = "jellyfin://Server/Item%2FId" };
        Assert.Equal("local:" + jellyfin.LocalFilePath, PlaybackQueueCacheService.BuildSongKey(jellyfin));
        await _library.InitializeAsync();
        var queue = new PlaybackQueueCacheService(NullLogger<PlaybackQueueCacheService>.Instance);
        queue.Save([song, jellyfin], song);
        var snapshot = Assert.IsType<PlaybackQueueCacheSnapshot>(queue.Load());
        Assert.Equal("local:" + Song, snapshot.CurrentSongKey);
        Assert.Equal([Song, jellyfin.LocalFilePath], snapshot.Songs.Select(s => s.LocalFilePath));
        _documents.Readable = false;
        Assert.False(LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(source, out _));
    }

    [Fact]
    public async Task RefreshAndDeletePruneOnlyTracksWithNoRemainingPlaylist()
    {
        var folder = await _library.ImportFolderAsync(Tree);
        var manual = await _library.CreatePlaylistAsync("manual");
        await _library.AddFilesToPlaylistAsync(manual.Id, [Song]);
        _documents.Files = [];
        await _library.RefreshImportedLibrariesAsync();
        Assert.Empty(await _library.GetPlaylistTracksAsync(folder.Id));
        Assert.Equal(Song, Assert.Single(await _library.GetPlaylistTracksAsync(manual.Id)).LocalPath);
        await _library.DeletePlaylistAsync(manual.Id);
        Assert.Empty(await _library.SearchDistinctTracksAsync("document"));
    }

    [Fact]
    public void PipeCacheEnforcesBudgetBeforeCopyAndEvictsTheLeastRecentlyUsedFile()
    {
        var directory = Directory.CreateDirectory(ContentStreamCache.DirectoryPath);
        var previous = Path.Combine(directory.FullName, "old");
        using (var file = File.Create(previous))
            file.SetLength(ContentStreamCache.MaxBytes - 1);
        var info = new LocalMediaInfo("pipe.mp3", 2, Documents.Modified);
        using (var result = ContentStreamCache.Open(Song, info, () => new MemoryStream([42, 43])))
        {
            Assert.True(result.CanSeek);
            Assert.Equal(42, result.ReadByte());
            Assert.False(File.Exists(previous));
        }
        using (var cached = ContentStreamCache.Open(Song, info, () => throw new InvalidOperationException()))
            Assert.Equal(2, cached.Length);
        Assert.Throws<IOException>(() => ContentStreamCache.Open(Song,
            info with { Size = ContentStreamCache.MaxBytes + 1 }, () => throw new InvalidOperationException()));
        Assert.Throws<IOException>(() => ContentStreamCache.Open("another", info, () => new MemoryStream([1])));
        Assert.Single(directory.GetFiles());
        ContentStreamCache.Clear();
        Assert.False(Directory.Exists(directory.FullName));
    }

    public void Dispose()
    {
        LocalMediaAccess.Configure(null);
        AppDatabase.CloseAllPools();
        AppStoragePaths.Configure(_data, _cache);
        Directory.Delete(_root, recursive: true);
    }

    private sealed class Documents : ILocalMusicScanner, ILocalMediaProvider
    {
        public static readonly DateTime Modified = DateTime.UnixEpoch.AddDays(1234);
        public bool Readable = true;
        public string[] Files = [Song];
        public string Name = "document.mp3";
        public string? Mime = "audio/mpeg";
        public byte[] Bytes = new byte[512];
        public List<Stream> Streams { get; } = [];
        public bool FolderExists(string path) => path == Tree && Readable;
        public string NormalizeFolderPath(string path) => path;
        public IEnumerable<string> EnumerateFiles(string path, CancellationToken token) => Files;
        public bool Exists(string uri) => Readable && uri == Song;
        public LocalMediaInfo GetInfo(string uri) => new(Name, Bytes.Length, Modified, Mime);
        public Stream OpenRead(string uri)
        {
            var stream = new MemoryStream(Bytes, writable: false);
            Streams.Add(stream);
            return stream;
        }
    }
}
