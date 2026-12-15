using System.Net;
using System.Text.Json;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Tests;

// Use the real artist API parsers in both the view-model and headless view tests.
internal sealed class SingerTestTransport(string? avatar, params string?[] covers) : IKgTransport
{
    public string? Avatar { get; set; } = avatar;
    public string?[] Covers { get; set; } = covers;

    public SingerViewModel CreateSinger()
    {
        var session = new KgSessionManager(new CookieContainer());
        var artist = new ArtistClient(new RawArtistApi(this, session), new RawSearchApi(this), session);
        return new SingerViewModel(artist, null!, null!, null!, null!, NullLogger<SingerViewModel>.Instance,
            "42", "测试歌手");
    }

    public Task<JsonElement> SendAsync(KgRequest request) => Task.FromResult(request.Path switch
    {
        "/kmr/v3/author" => JsonSerializer.SerializeToElement(new { status = 1, data = new { sizable_avatar = Avatar } }),
        "/kmr/v1/audio_group/author" => JsonSerializer.SerializeToElement(new
        {
            status = 1,
            data = Covers.Select((cover, index) => new
            {
                audio_name = $"第 {index + 1} 首歌", author_name = "测试歌手", hash = $"hash{index}",
                trans_param = new { union_cover = cover }
            })
        }),
        _ => throw new InvalidOperationException(request.Path)
    });
}
