using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Tests;

public sealed class SingerViewModelTests
{
    private const string Default = "avares://KaMusic.AvaloniaCore/Assets/default_singer.webp";
    private const string Official = "https://img.kugou.com/artist.jpg";
    private const string Song = "https://img.kugou.com/400/first.jpg";
    private const string Other = "https://img.kugou.com/400/second.jpg";

    [Fact]
    public void OfficialAvatarWinsOverSongCovers()
    {
        using var singer = new SingerTestTransport(Official, Song, Other).CreateSinger();
        Assert.Equal(2, singer.Songs.Count);
        Assert.Equal(Official, singer.SingerAvatar);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(Default)]
    [InlineData("AVARES://Other/Assets/placeholder.png")]
    [InlineData("https://img.kugou.com/NoPic.jpg")]
    [InlineData("https://img.kugou.com/Default_Singer.jpg")]
    public void MissingAvatarUsesFirstUsableSongCover(string? avatar)
    {
        using var singer = new SingerTestTransport(avatar, null, " ", "avares://KaMusic.AvaloniaCore/Assets/default_song.webp",
            "AVARES://Other/cover.jpg", "https://img.kugou.com/NOPIC.png", "https://img.kugou.com/default_song.jpg",
            " https://img.kugou.com/{SiZe}/first.jpg ", Other).CreateSinger();
        Assert.Equal(Song, singer.SingerAvatar);
    }

    [Theory]
    [InlineData(Official)]
    [InlineData(null)]
    public void ResortKeepsTheResolvedAvatarWithoutTransientResets(string? avatar)
    {
        var api = new SingerTestTransport(avatar, Song);
        using var singer = api.CreateSinger();
        var changes = new List<string>();
        singer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SingerViewModel.SingerAvatar)) changes.Add(singer.SingerAvatar);
        };

        api.Avatar = null;
        api.Covers = [Other];
        singer.CurrentSortText = "最新";
        Assert.Equal(Other, Assert.Single(singer.Songs).Cover);
        api.Covers = [];
        singer.CurrentSortText = "热门";
        Assert.Empty(singer.Songs);
        Assert.Equal(avatar ?? Song, singer.SingerAvatar);
        Assert.Empty(changes);
    }

    [Fact]
    public async Task LaterPagesCanSupplyTheFirstCoverAndOfficialAvatarCanReplaceIt()
    {
        var api = new SingerTestTransport(null, new string?[100]);
        using var singer = api.CreateSinger();
        Assert.Equal(Default, singer.SingerAvatar);
        api.Covers = [null, Song];
        await singer.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(Song, singer.SingerAvatar);
        api.Avatar = Official;
        singer.CurrentSortText = "最新";
        Assert.Equal(Official, singer.SingerAvatar);
    }

    [Fact]
    public void NoUsableCoverKeepsTheSingerPlaceholder()
    {
        using var singer = new SingerTestTransport(null, null, " ", "https://img.kugou.com/nopic.png",
            "avares://KaMusic.AvaloniaCore/Assets/default_song.webp").CreateSinger();
        Assert.Equal(4, singer.Songs.Count);
        Assert.Equal(Default, singer.SingerAvatar);
    }
}
