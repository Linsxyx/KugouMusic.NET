using System.Text.Json;
using KuGou.Net.util;
using Xunit;

namespace SimpleAudio.Tests;

public sealed class AudioMatchResponseTests
{
    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void EmptyAuthors_PreservesMatchedSong(string authors)
    {
        var response = JsonSerializer.Deserialize(
            "{\"data\":[{\"authors\":" + authors + ",\"songname\":\"测试歌曲\",\"hash_128\":\"abc\"}]}",
            AppJsonContext.Default.AudioMatchResponse);

        var song = Assert.Single(response!.Data);
        Assert.NotNull(song.Authors);
        Assert.Empty(song.Authors);
        Assert.Equal("测试歌曲", song.SongName);
        Assert.Equal("abc", song.Hash128);
    }

    [Theory]
    [InlineData("{\"author_id\":\"123\",\"author_name\":\"歌手\",\"extra\":true}")]
    [InlineData("[{\"author_id\":123,\"author_name\":\"歌手\",\"extra\":true}]")]
    public void AuthorObjectOrArray_PreservesAuthorAndRoundTrips(string authors)
    {
        var response = JsonSerializer.Deserialize(
            "{\"data\":[{\"authors\":" + authors + "}]}",
            AppJsonContext.Default.AudioMatchResponse)!;

        var author = Assert.Single(Assert.Single(response.Data).Authors);
        Assert.Equal(123, author.AuthorId);
        Assert.Equal("歌手", author.AuthorName);
        Assert.True(author.Extras!["extra"].GetBoolean());

        var json = JsonSerializer.Serialize(response, AppJsonContext.Default.AudioMatchResponse);
        var restored = JsonSerializer.Deserialize(json, AppJsonContext.Default.AudioMatchResponse)!;
        var restoredAuthor = Assert.Single(Assert.Single(restored.Data).Authors);
        Assert.Equal(author.AuthorId, restoredAuthor.AuthorId);
        Assert.Equal(author.AuthorName, restoredAuthor.AuthorName);
        Assert.True(restoredAuthor.Extras!["extra"].GetBoolean());
    }

    [Theory]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("\"unexpected\"")]
    public void InvalidAuthors_ThrowsInsteadOfSilentlyDiscardingData(string authors)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(
            "{\"data\":[{\"authors\":" + authors + "}]}",
            AppJsonContext.Default.AudioMatchResponse));
    }
}
