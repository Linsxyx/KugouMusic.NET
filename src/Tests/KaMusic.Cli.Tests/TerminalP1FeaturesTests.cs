using System.Text.Json;
using KaMusic.Cli.Graphics;
using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KaMusic.Cli.Tui;
using KaMusic.Core.Ipc;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Playback;

namespace KaMusic.Cli.Tests;

public sealed class TerminalP1FeaturesTests
{
    [Fact]
    public async Task CliCommandRunner_WhenNoInstanceRunning_StatusReturnsZeroAndControlReturnsTwo()
    {
        var ipcDir = Path.Combine(Path.GetTempPath(), $"kamusic-cli-ipc-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(ipcDir);
        try
        {
            using var statusOut = new StringWriter();
            using var statusErr = new StringWriter();
            var statusExit = await CliCommandRunner.RunAsync(
                ["status", "--json"],
                statusOut,
                statusErr,
                ipcDir);

            Assert.Equal(CliCommandRunner.ExitOk, statusExit);
            Assert.Equal("{\"running\":false,\"state\":\"stopped\"}", statusOut.ToString().Trim());

            string[][] controlCommands =
            [
                ["play"],
                ["pause"],
                ["toggle"],
                ["next"],
                ["prev"],
                ["vol", "80"],
                ["sleep", "15m"],
                ["lyric-offset", "+200"],
                ["lyrics"]
            ];

            foreach (var cmd in controlCommands)
            {
                using var outWriter = new StringWriter();
                using var errWriter = new StringWriter();
                var exit = await CliCommandRunner.RunAsync(cmd, outWriter, errWriter, ipcDir);
                Assert.Equal(CliCommandRunner.ExitNotRunning, exit);
                Assert.False(string.IsNullOrWhiteSpace(errWriter.ToString()));
            }
        }
        finally
        {
            Directory.Delete(ipcDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("zsh", "#compdef kamusic")]
    [InlineData("bash", "_kamusic_completions")]
    [InlineData("fish", "complete -c kamusic")]
    [InlineData("pwsh", "Register-ArgumentCompleter")]
    public async Task CliCommandRunner_Completions_GeneratesScripts(string shell, string expectedToken)
    {
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        var exit = await CliCommandRunner.RunAsync(["completions", shell], outWriter, errWriter);
        Assert.Equal(CliCommandRunner.ExitOk, exit);
        Assert.Contains(expectedToken, outWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliCommandRunner_LiveIpcRoundTrip_ControlsSleepVolumeLyricOffsetAndStreamsLyrics()
    {
        using var test = new TerminalTestContext();
        var ipcDir = Path.Combine(test.DirectoryPath, "ipc");
        Directory.CreateDirectory(ipcDir);

        var song = new TerminalSongItem { Name = "七里香", Singer = "周杰伦", AlbumName = "七里香", Hash = "QLX_IPC_1", DurationSeconds = 299 };
        test.Playback.EnqueueNext(song);
        await test.Playback.PlayNextAsync();
        test.Lyrics.SetDocumentForTest(new ParsedLyricDocument(
        [
            new ParsedLyricLine { StartTime = 0, Content = "窗外的麻雀", Translation = "Sparrow outside" },
            new ParsedLyricLine { StartTime = 15000, Content = "在电线杆上多嘴" }
        ]));

        using var host = new TerminalPlaybackIpcHost(
            test.Playback,
            test.Lyrics,
            test.Data,
            dispatcher: null,
            version: "test-1.0",
            baseDir: ipcDir,
            instanceTag: "cli-test");
        host.SetEnabled(true);
        host.SyncSnapshot(test.Playback.GetSnapshot());

        // 1. status --json
        using (var outW = new StringWriter())
        using (var errW = new StringWriter())
        {
            var exit = await CliCommandRunner.RunAsync(["status", "--json"], outW, errW, ipcDir);
            Assert.Equal(CliCommandRunner.ExitOk, exit);
            var status = JsonSerializer.Deserialize(outW.ToString().Trim(), IpcJsonContext.Default.IpcStatusSnapshot);
            Assert.NotNull(status);
            Assert.True(status.Running);
            Assert.Equal(IpcRoles.Cli, status.Role);
            Assert.Equal("七里香", status.Title);
            Assert.Equal("窗外的麻雀", status.CurrentLyricLine);
        }

        // 2. vol 65
        using (var outW = new StringWriter())
        using (var errW = new StringWriter())
        {
            var exit = await CliCommandRunner.RunAsync(["vol", "65"], outW, errW, ipcDir);
            Assert.Equal(CliCommandRunner.ExitOk, exit);
            Assert.Equal(0.65f, test.Settings.Volume, 2);
        }

        // 3. sleep 30m -> track -> off
        using (var outW = new StringWriter())
        using (var errW = new StringWriter())
        {
            Assert.Equal(CliCommandRunner.ExitOk, await CliCommandRunner.RunAsync(["sleep", "30m"], outW, errW, ipcDir));
            Assert.Equal(SleepTimerMode.Countdown, test.Playback.SleepTimerSnapshot.Mode);

            Assert.Equal(CliCommandRunner.ExitOk, await CliCommandRunner.RunAsync(["sleep", "track"], outW, errW, ipcDir));
            Assert.Equal(SleepTimerMode.AfterCurrentTrack, test.Playback.SleepTimerSnapshot.Mode);

            Assert.Equal(CliCommandRunner.ExitOk, await CliCommandRunner.RunAsync(["sleep", "off"], outW, errW, ipcDir));
            Assert.Equal(SleepTimerMode.Off, test.Playback.SleepTimerSnapshot.Mode);
        }

        // 4. lyric-offset +400 -> reset
        using (var outW = new StringWriter())
        using (var errW = new StringWriter())
        {
            Assert.Equal(CliCommandRunner.ExitOk, await CliCommandRunner.RunAsync(["lyric-offset", "+400"], outW, errW, ipcDir));
            Assert.Equal(400, test.Playback.CurrentTrackLyricOffsetMs);

            Assert.Equal(CliCommandRunner.ExitOk, await CliCommandRunner.RunAsync(["lyric-offset", "reset"], outW, errW, ipcDir));
            Assert.Equal(0, test.Playback.CurrentTrackLyricOffsetMs);
        }

        // 5. lyrics (LRC)
        using (var outW = new StringWriter())
        using (var errW = new StringWriter())
        {
            Assert.Equal(CliCommandRunner.ExitOk, await CliCommandRunner.RunAsync(["lyrics"], outW, errW, ipcDir));
            Assert.Contains("[00:00.00]窗外的麻雀", outW.ToString(), StringComparison.Ordinal);
        }

        // 6. lyrics --follow --json receives initial live lyric event cleanly
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var receivedEvent = new TaskCompletionSource<IpcLyricEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscribeTask = LocalPlaybackIpcClient.SubscribeAsync(
            IpcTopics.Lyrics,
            msg =>
            {
                if (msg.LyricEvent != null)
                {
                    receivedEvent.TrySetResult(msg.LyricEvent);
                    cts.Cancel();
                }

                return Task.CompletedTask;
            },
            baseDir: ipcDir,
            ct: cts.Token);

        var lyricEvt = await receivedEvent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await subscribeTask;
        Assert.Equal("窗外的麻雀", lyricEvt.Line);
        Assert.Equal("Sparrow outside", lyricEvt.Translation);
    }

    [Fact]
    public async Task PlaybackLyricOffset_AppliesToLyricWindow_AndReverseAdjustsSeekToLyricLine()
    {
        using var test = new TerminalTestContext();
        var song = new TerminalSongItem { Name = "晴天", Singer = "周杰伦", Hash = "QT_OFFSET_1", DurationSeconds = 269 };
        test.Playback.EnqueueNext(song);
        await test.Playback.PlayNextAsync();

        test.Lyrics.SetDocumentForTest(new ParsedLyricDocument(
        [
            new ParsedLyricLine { StartTime = 10_000, Content = "Line 1" },
            new ParsedLyricLine { StartTime = 20_000, Content = "Line 2" }
        ]));

        test.Playback.SetGlobalLyricOffsetMs(500);
        test.Playback.AdjustCurrentTrackLyricOffsetMs(1000);
        Assert.Equal(1500, test.Playback.EffectiveLyricOffsetMs);

        // At playback 19.0s, effective lyric time is 20.5s -> active line should be index 1 ("Line 2")
        Assert.Equal(1, test.Lyrics.FindActiveLineIndex(TimeSpan.FromSeconds(19.0), test.Playback.EffectiveLyricOffsetMs));

        // Centered browse window marks selected index and exposes start time
        var browseWindow = test.Lyrics.GetRichWindowCenteredAt(
            centerIndex: 0,
            position: TimeSpan.FromSeconds(19.0),
            mode: TerminalLyricMode.Original,
            radius: 2,
            offsetMs: test.Playback.EffectiveLyricOffsetMs);
        var selectedLine = browseWindow.Single(x => x.IsSelected);
        Assert.Equal(0, selectedLine.LineIndex);
        Assert.Equal(10_000, selectedLine.StartTimeMs);

        // Seeking to lyric line at 20_000ms with +1500ms offset targets 18_500ms playback time
        TimeSpan? sought = null;
        test.Playback.SeekOverrideForTest = ts => sought = ts;
        test.Playback.SeekToLyricLine(20_000);
        Assert.Equal(TimeSpan.FromMilliseconds(18_500), sought);
    }

    [Fact]
    public void ThemePresets_AndSettingsStore_RoundTripCorrectly()
    {
        var transparentDark = Theme.For(TerminalThemeKind.Dark, TerminalThemePreset.Transparent);
        Assert.True(transparentDark.IsTransparent);
        Assert.Null(transparentDark.CanvasBg);
        Assert.Null(transparentDark.PanelBg);

        var nord = Theme.For(TerminalThemeKind.Dark, TerminalThemePreset.Nord);
        Assert.NotNull(nord.CanvasBg);
        Assert.NotNull(nord.PanelBg);
        Assert.Same(Theme.Dracula, Theme.For(TerminalThemeKind.Light, TerminalThemePreset.Dracula));
        Assert.Same(Theme.Gruvbox, Theme.For(TerminalThemeKind.Dark, TerminalThemePreset.Gruvbox));

        var tempFile = Path.Combine(Path.GetTempPath(), $"kamusic-settings-{Guid.NewGuid():N}.json");
        try
        {
            var store = new TerminalSettingsStore(tempFile);
            store.Save(new TerminalAppSettings
            {
                ThemePreset = TerminalThemePreset.Nord,
                PauseOnOutputDeviceDisconnect = false,
                EnableLocalIpcControl = false
            });

            var loaded = store.Load();
            Assert.Equal(TerminalThemePreset.Nord, loaded.ThemePreset);
            Assert.False(loaded.PauseOnOutputDeviceDisconnect);
            Assert.False(loaded.EnableLocalIpcControl);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }
}
