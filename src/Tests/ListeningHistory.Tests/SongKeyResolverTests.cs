using KugouPlayer.ListeningHistory;

// SongKeyResolver 唯一键规则测试。

namespace ListeningHistory.Tests;

public sealed class SongKeyResolverTests
{
    [Fact]
    public void Online_PrefersMixSongId_IndependentOfHash()
    {
        var a = SongKeyResolver.ResolveSongKey(ListeningSource.Online, 123, "AAA", null, "歌", "人");
        var b = SongKeyResolver.ResolveSongKey(ListeningSource.Online, 123, "BBB", null, "歌", "人");

        Assert.Equal("kg:123", a);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Cloud_WithoutMixSongId_FallsBackToLowercaseHash()
    {
        var key = SongKeyResolver.ResolveSongKey(ListeningSource.Cloud, 0, " ABCdef ", null, "歌", "人");

        Assert.Equal("kg:hash:abcdef", key);
    }

    [Fact]
    public void Jellyfin_UsesPseudoPath()
    {
        var key = SongKeyResolver.ResolveSongKey(ListeningSource.Jellyfin, 0, "", "jellyfin://fp/item-1", "歌", "人");

        Assert.Equal("jf:jellyfin://fp/item-1", key);
    }

    [Fact]
    public void Local_UsesNormalizedPath()
    {
        var path = Path.Combine(Path.GetTempPath(), "Music", "Song.flac");
        var key = SongKeyResolver.ResolveSongKey(ListeningSource.Local, 0, "", path, "歌", "人");

        Assert.NotNull(key);
        Assert.StartsWith("local:", key);
    }

    [Fact]
    public void NothingUsable_FallsBackToNameAndSinger_OrNull()
    {
        Assert.Equal("song:hello world|singer",
            SongKeyResolver.ResolveSongKey(ListeningSource.Online, 0, "", null, "  Hello   World ", "Singer"));
        Assert.Null(SongKeyResolver.ResolveSongKey(ListeningSource.Online, 0, "", null, " ", "x"));
    }

    [Fact]
    public void BuildArtists_PrefersStructuredSingersAndDedupesById()
    {
        var artists = SongKeyResolver.BuildArtists(
            [(1, "周杰伦", null), (1, "周杰伦", null), (2, "方文山", "a.jpg")],
            "ignored");

        Assert.Equal(2, artists.Count);
        Assert.Equal("kg:singer:1", artists[0].Key);
        Assert.Equal("a.jpg", artists[1].Avatar);
    }

    [Fact]
    public void BuildArtists_SkipsPlaceholderNames()
    {
        Assert.Empty(SongKeyResolver.BuildArtists([], "未知艺术家"));
        Assert.Empty(SongKeyResolver.BuildArtists([(0, "未知", null)], "未知"));
        Assert.Single(SongKeyResolver.BuildArtists([], "未知歌手、周杰伦"));
    }

    [Theory]
    [InlineData("A、B", 2)]
    [InlineData("A / B / A", 2)]
    [InlineData("A feat. B", 2)]
    [InlineData("A & B，C", 3)]
    [InlineData("Simon & Garfunkel", 2)]
    [InlineData("", 0)]
    public void SplitArtistNames(string text, int expected)
    {
        Assert.Equal(expected, SongKeyResolver.SplitArtistNames(text).Count);
    }

    [Fact]
    public void AlbumKey_PrefersId_ThenNameWithFirstArtist()
    {
        var artists = new[] { new ListeningArtist("name:x", "X") };

        Assert.Equal("kg:album:9", SongKeyResolver.ResolveAlbumKey("9", "专辑", artists));
        Assert.Equal("name:专辑|x", SongKeyResolver.ResolveAlbumKey("0", "专辑", artists));
        Assert.Null(SongKeyResolver.ResolveAlbumKey("", " ", artists));
    }
}
