using System.Text.Json;
using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KaMusic.Core.Storage;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Transport;

namespace KaMusic.Cli.Tests;

// Real clients, parsers and services; only the transport is replaced. Never load a user session,
// initialize an audio device, return a playable URL, or write the user's settings/database.
internal sealed class TerminalTestContext : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kamusic-tests-{Guid.NewGuid():N}");
    private readonly CoreStorageContext _storage;

    public TerminalTestContext(
        Func<KgRequest, JsonElement>? respond = null,
        bool shuffle = false,
        bool useQueueCacheStore = false)
    {
        Directory.CreateDirectory(_directory);
        _storage = new CoreStorageContext(
            _directory,
            Path.Combine(_directory, "cache"),
            configureAudioCache: false,
            databaseFileName: "music.db");
        Transport = new RecordingTransport(respond ?? (_ => Json("{\"status\":0}")));
        Clients = TerminalKugouClientFactory.CreateForTest(Transport, _storage);
        Settings = new TerminalAppSettings { Shuffle = shuffle };
        Data = new TerminalDataService(Clients, new TerminalLocalMusicService(Clients.Runtime.LocalLibrary));
        PersonalFm = new TerminalPersonalFmService(Clients, Data.IsLiked);
        Lyrics = new TerminalLyricsService(Clients.Runtime.Lyrics);
        Playback = new TerminalPlaybackService(
            Clients.Song,
            Lyrics,
            new TerminalSettingsStore(Path.Combine(_directory, "settings.json")),
            Settings,
            personalFm: PersonalFm,
            queueCacheStore: useQueueCacheStore ? Clients.Runtime.QueueCacheStore : null,
            lyricOffsets: Clients.Runtime.LyricOffsets,
            enablePeerHandoff: false);
    }

    public TerminalPlaybackService CreatePlaybackWithSameCache(TerminalAppSettings? settings = null) =>
        new(
            Clients.Song,
            new TerminalLyricsService(Clients.Runtime.Lyrics),
            new TerminalSettingsStore(Path.Combine(_directory, "settings.json")),
            settings ?? new TerminalAppSettings(),
            personalFm: new TerminalPersonalFmService(Clients, Data.IsLiked),
            queueCacheStore: Clients.Runtime.QueueCacheStore,
            lyricOffsets: Clients.Runtime.LyricOffsets,
            enablePeerHandoff: false);

    public string DirectoryPath => _directory;
    public RecordingTransport Transport { get; }
    public TerminalKugouClients Clients { get; }
    public TerminalAppSettings Settings { get; }
    public TerminalLyricsService Lyrics { get; }
    public TerminalPlaybackService Playback { get; }
    public TerminalPersonalFmService PersonalFm { get; }
    public TerminalDataService Data { get; }

    public static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public void Dispose()
    {
        Playback.Dispose();
        PersonalFm.Dispose();
        Clients.Dispose();
        _storage.CloseAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

internal sealed class RecordingTransport(Func<KgRequest, JsonElement> respond) : IKgTransport
{
    public List<KgRequest> Requests { get; } = [];

    public Task<JsonElement> SendAsync(KgRequest request)
    {
        Requests.Add(request);
        return Task.FromResult(respond(request));
    }
}
