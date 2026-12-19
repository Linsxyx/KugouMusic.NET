using KaMusic.Cli.Models;
using KaMusic.Cli.Services;

namespace KaMusic.Cli.Tests;

public sealed class TerminalRepeatOneTests
{
    [Fact]
    public void SettingsStore_PersistsRepeatOneAndNormalizesShuffleConflict()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"kamusic-cli-repeat-{Guid.NewGuid():N}.json");
        try
        {
            var store = new TerminalSettingsStore(tempFile);
            store.Save(new TerminalAppSettings { RepeatOne = true, Shuffle = false });

            var loaded = store.Load();
            Assert.True(loaded.RepeatOne);
            Assert.False(loaded.Shuffle);

            File.WriteAllText(tempFile, """{"RepeatOne": true, "Shuffle": true}""");
            var normalized = store.Load();
            Assert.True(normalized.RepeatOne);
            Assert.False(normalized.Shuffle);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task RepeatOne_AutoAdvanceReplaysCurrentSongWhileManualNavigationStillSkips()
    {
        using var test = new TerminalTestContext();
        var playback = test.Playback;
        TerminalSongItem[] songs = [Song("a", "A"), Song("b", "B"), Song("c", "C")];

        await playback.PlayAsync(songs[1], songs);
        Assert.Equal("B", playback.CurrentSong!.Name);

        playback.ToggleRepeatOne();
        Assert.True(playback.IsRepeatOne);
        Assert.True(playback.GetSnapshot().IsRepeatOne);
        Assert.Equal("单曲循环已开启", playback.StatusMessage);

        // 曲目自然播完应停留在当前曲目并重播。
        await playback.PlayNextInternalAsync(trackFinished: true);
        Assert.Equal("B", playback.CurrentSong!.Name);

        // 手动切下一首 / 上一首仍可正常切歌。
        await playback.PlayNextAsync();
        Assert.Equal("C", playback.CurrentSong!.Name);

        await playback.PlayNextInternalAsync(trackFinished: true);
        Assert.Equal("C", playback.CurrentSong!.Name);

        await playback.PlayPreviousAsync();
        Assert.Equal("B", playback.CurrentSong!.Name);

        // 关闭单曲循环后，播完自动切到下一首。
        playback.ToggleRepeatOne();
        Assert.False(playback.IsRepeatOne);
        Assert.False(playback.GetSnapshot().IsRepeatOne);
        Assert.Equal("单曲循环已关闭", playback.StatusMessage);

        await playback.PlayNextInternalAsync(trackFinished: true);
        Assert.Equal("C", playback.CurrentSong!.Name);
    }

    [Fact]
    public async Task RepeatOne_IsMutuallyExclusiveWithShuffleAndRestoresQueueOrder()
    {
        using var test = new TerminalTestContext();
        var playback = test.Playback;
        TerminalSongItem[] songs = [Song("a", "A"), Song("b", "B"), Song("c", "C"), Song("d", "D")];

        await playback.PlayAsync(songs[1], songs);
        playback.ToggleShuffle();
        Assert.True(playback.GetSnapshot().IsShuffle);
        Assert.False(playback.IsRepeatOne);
        Assert.Equal("B", playback.Queue[0].Name);

        // 开启单曲循环会自动关闭随机播放并恢复原序。
        playback.ToggleRepeatOne();
        Assert.True(playback.IsRepeatOne);
        Assert.False(playback.GetSnapshot().IsShuffle);
        Assert.Equal(["A", "B", "C", "D"], playback.Queue.Select(static s => s.Name).ToArray());
        Assert.Equal("B", playback.CurrentSong!.Name);

        // 再开启随机播放会自动关闭单曲循环。
        playback.ToggleShuffle();
        Assert.True(playback.GetSnapshot().IsShuffle);
        Assert.False(playback.IsRepeatOne);
    }

    private static TerminalSongItem Song(string hash, string name) => new()
    {
        Hash = hash,
        Name = name,
        Singer = "Artist"
    };
}
