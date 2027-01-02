using KaMusic.Core.Ipc;

namespace KaMusic.Tests;

public sealed class LocalPlaybackIpcTests
{
    [Fact]
    public async Task ServerAndClient_RoundTripStatusLyricsAndControlCommands()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kamusic-ipc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var host = new FakeIpcHost(IpcRoles.Cli, isPlaying: true, title: "晴天");
            using var server = new LocalPlaybackIpcServer(IpcRoles.Cli, host, "1.0.0", baseDir: dir, instanceTag: "cli1");
            server.Start();
            server.PublishStatus(host.CaptureStatusSnapshot());

            var (connected, statusResp) = await LocalPlaybackIpcClient.SendAsync(
                new IpcRequest { Cmd = IpcCommands.Status },
                baseDir: dir);
            Assert.True(connected);
            Assert.NotNull(statusResp);
            Assert.True(statusResp!.Ok);
            Assert.Equal("晴天", statusResp.Status!.Title);
            Assert.Equal("playing", statusResp.Status.State);

            var (_, lyricsResp) = await LocalPlaybackIpcClient.SendAsync(
                new IpcRequest { Cmd = IpcCommands.Lyrics },
                baseDir: dir);
            Assert.NotNull(lyricsResp);
            Assert.Contains("[00:12.00]故事的小黄花", lyricsResp!.LyricsLrc, StringComparison.Ordinal);

            var (_, pauseResp) = await LocalPlaybackIpcClient.SendAsync(
                new IpcRequest { Cmd = IpcCommands.Pause },
                baseDir: dir);
            Assert.True(pauseResp!.Ok);
            Assert.Equal("paused", host.State);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DualInstances_RouteToPlayingInstance_SupportExplicitTarget_AndPeerHandoffPausesPeer()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kamusic-ipc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var desktopHost = new FakeIpcHost(IpcRoles.Desktop, isPlaying: true, title: "桌面曲目");
            var cliHost = new FakeIpcHost(IpcRoles.Cli, isPlaying: false, title: "终端曲目");

            using var desktopServer = new LocalPlaybackIpcServer(IpcRoles.Desktop, desktopHost, "1.0.0", baseDir: dir, instanceTag: "d1");
            using var cliServer = new LocalPlaybackIpcServer(IpcRoles.Cli, cliHost, "1.0.0", baseDir: dir, instanceTag: "c1");
            desktopServer.Start();
            cliServer.Start();
            desktopServer.PublishStatus(desktopHost.CaptureStatusSnapshot());
            cliServer.PublishStatus(cliHost.CaptureStatusSnapshot());

            // Default routing picks the currently playing instance (desktop).
            var (connected, defaultResp) = await LocalPlaybackIpcClient.SendAsync(
                new IpcRequest { Cmd = IpcCommands.Status },
                baseDir: dir);
            Assert.True(connected);
            Assert.Equal(IpcRoles.Desktop, defaultResp!.Status!.Role);
            Assert.Equal("桌面曲目", defaultResp.Status.Title);

            // Explicit --target cli reaches CLI instance cleanly.
            var (_, cliResp) = await LocalPlaybackIpcClient.SendAsync(
                new IpcRequest { Cmd = IpcCommands.Status },
                targetRole: IpcRoles.Cli,
                baseDir: dir);
            Assert.Equal(IpcRoles.Cli, cliResp!.Status!.Role);
            Assert.Equal("终端曲目", cliResp.Status.Title);

            // When CLI starts playing, peer handoff pauses desktop automatically!
            await LocalPlaybackIpcClient.NotifyPeersToPauseAsync(
                cliServer.Pid,
                selfEndpoint: cliServer.Endpoint,
                baseDir: dir);
            Assert.Equal("paused", desktopHost.State);
            Assert.Equal("peer_handoff", desktopHost.LastPauseReason);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SubscribeLyrics_ReceivesInitialLineAndLivePushedUpdates()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kamusic-ipc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var host = new FakeIpcHost(IpcRoles.Cli, isPlaying: true, title: "晴天") { CurrentLyric = "第一句" };
            using var server = new LocalPlaybackIpcServer(IpcRoles.Cli, host, "1.0.0", baseDir: dir, instanceTag: "sub1");
            server.Start();
            server.PublishStatus(host.CaptureStatusSnapshot());

            var received = new List<string>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var subTask = LocalPlaybackIpcClient.SubscribeAsync(
                IpcTopics.Lyrics,
                resp =>
                {
                    if (resp.LyricEvent != null)
                        received.Add(resp.LyricEvent.Line);
                    if (received.Count >= 2)
                        cts.Cancel();
                    return Task.CompletedTask;
                },
                baseDir: dir,
                ct: cts.Token);

            // Wait briefly for initial push, then emit a second lyric line.
            var waitStart = DateTime.UtcNow;
            while (received.Count == 0 && (DateTime.UtcNow - waitStart) < TimeSpan.FromSeconds(2))
                await Task.Delay(25);

            host.CurrentLyric = "第二句";
            server.PublishStatus(host.CaptureStatusSnapshot());

            await subTask;
            Assert.Contains("第一句", received);
            Assert.Contains("第二句", received);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task NoRunningInstances_ReturnsDisconnectedWithoutThrowing()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kamusic-ipc-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var (connected, resp) = await LocalPlaybackIpcClient.SendAsync(
                new IpcRequest { Cmd = IpcCommands.Status },
                baseDir: dir);
            Assert.False(connected);
            Assert.Null(resp);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class FakeIpcHost(string role, bool isPlaying, string title) : ILocalPlaybackIpcHost
    {
        public string State { get; private set; } = isPlaying ? "playing" : "paused";
        public string? LastPauseReason { get; private set; }
        public string CurrentLyric { get; set; } = "故事的小黄花";

        public IpcStatusSnapshot CaptureStatusSnapshot() => new()
        {
            Running = true,
            Role = role,
            Pid = Environment.ProcessId,
            State = State,
            TrackId = "hash:h1",
            Title = title,
            Artist = "周杰伦",
            CurrentLyricLine = CurrentLyric,
            PositionSeconds = 12,
            DurationSeconds = 269,
            Volume = 0.8f
        };

        public string? CaptureLyricsLrc() => "[00:12.00]故事的小黄花";

        public Task<IpcResponse> ExecuteCommandAsync(IpcRequest request, CancellationToken cancellationToken)
        {
            if (request.Cmd == IpcCommands.Pause)
            {
                State = "paused";
                LastPauseReason = request.Reason;
                return Task.FromResult(IpcResponse.Success("paused", CaptureStatusSnapshot()));
            }

            if (request.Cmd == IpcCommands.Play)
            {
                State = "playing";
                return Task.FromResult(IpcResponse.Success("playing", CaptureStatusSnapshot()));
            }

            return Task.FromResult(IpcResponse.Success(status: CaptureStatusSnapshot()));
        }
    }
}
