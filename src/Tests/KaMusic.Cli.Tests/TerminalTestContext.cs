using System.Net;
using System.Text.Json;
using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KuGou.Net;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;

namespace KaMusic.Cli.Tests;

// Real clients, parsers and services; only the transport is replaced. Never load a user session,
// initialize an audio device, return a playable URL, or write the user's settings/database.
internal sealed class TerminalTestContext : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kamusic-tests-{Guid.NewGuid():N}");

    public TerminalTestContext(Func<KgRequest, JsonElement>? respond = null, bool shuffle = false)
    {
        Directory.CreateDirectory(_directory);
        Transport = new RecordingTransport(respond ?? (_ => Json("{\"status\":0}")));
        var session = new KgSessionManager(new CookieContainer());
        Clients = new TerminalKugouClients(new KuGouClient(Transport, session));
        Settings = new TerminalAppSettings { Shuffle = shuffle };
        Data = new TerminalDataService(Clients, new TerminalLocalMusicService(Path.Combine(_directory, "music.db")));
        PersonalFm = new TerminalPersonalFmService(Clients, Data.IsLiked);
        Playback = new TerminalPlaybackService(Clients.Song, new TerminalLyricsService(Clients.Lyric),
            new TerminalSettingsStore(Path.Combine(_directory, "settings.json")), Settings, personalFm: PersonalFm);
    }

    public RecordingTransport Transport { get; }
    public TerminalKugouClients Clients { get; }
    public TerminalAppSettings Settings { get; }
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
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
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
