using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using KugouAvaloniaPlayer.Converters;
using KugouAvaloniaPlayer.Services;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class ArtworkTests
{
    [AvaloniaFact]
    public void DefaultCoversDecodeAtFullResolution()
    {
        foreach (var name in new[] { "default_song", "default_singer", "default_listcard" })
        {
            using var asset = AssetLoader.Open(new Uri($"avares://KaMusic.AppCore/Assets/{name}.webp"));
            using var bitmap = new Bitmap(asset);
            Assert.Equal(new PixelSize(512, 512), bitmap.PixelSize);
        }
    }

    [Theory]
    [InlineData("  http://img.kugou.com/{SiZe}/cover.jpg  ", "http://img.kugou.com/400/cover.jpg")]
    [InlineData("HTTPS://IMG.KUGOU.COM/{size}/image?width={SIZE}", "https://img.kugou.com/400/image?width=400")]
    [InlineData("https://img.kugou.com/500/a.jpg?sig=b%2Fc", "https://img.kugou.com/500/a.jpg?sig=b%2Fc")]
    [InlineData("avares://KaMusic.AppCore/Assets/default_song.webp", null)]
    [InlineData("kg-embedded-cover://track?path=test", null)]
    [InlineData("file:///music/local.jpg", null)]
    [InlineData("http://", null)]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void OnlyRemoteCoversProduceMediaUris(string? source, string? expected) =>
        Assert.Equal(expected, BoundedDiskCachedWebImageLoader.TryNormalizeRemoteUrl(source));

    [Fact]
    public void PlaybackCoverHasItsOwnCacheKeyOnlyForEmbeddedArtwork()
    {
        var track = Path.GetTempFileName();
        try
        {
            var thumbnail = LocalImageSourceHelper.BuildEmbeddedCoverSource(track);
            var player = LocalImageSourceHelper.ForPlayback(thumbnail);
            Assert.NotEqual(thumbnail, player);
            Assert.Equal(player, LocalImageSourceHelper.ForPlayback(player));
            Assert.True(LocalImageSourceHelper.TryGetEmbeddedCoverFilePath(player, out var path));
            Assert.Equal(track, path);
            Assert.Equal(track, LocalImageSourceHelper.ForPlayback(track));
            const string web = "https://img.kugou.com/480/cover.jpg";
            Assert.Equal(web, LocalImageSourceHelper.ForPlayback(web));
            Assert.Null(LocalImageSourceHelper.ForPlayback(null));
        }
        finally
        {
            File.Delete(track);
        }
    }

    [AvaloniaFact]
    public async Task NativeDecoderSharesInFlightAndDiskCachedUiCovers()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AppCore/Assets/LikeList.jpg"));
            using var buffer = new MemoryStream();
            await asset.CopyToAsync(buffer, token);
            var bytes = buffer.ToArray();
            var handler = new CoverHandler(bytes);
            using var client = new HttpClient(handler);
            const string url = "http://img.kugou.com/400/cover.jpg";
            using (var loader = new BoundedDiskCachedWebImageLoader(directory.FullName, TimeSpan.FromDays(7), client))
            {
                var ui = loader.ProvideImageAsync(" http://img.kugou.com/{Size}/cover.jpg ");
                var native = loader.GetExternalImageBytesAsync(url, client);
                handler.Release.SetResult();
                using var image = await ui.WaitAsync(token);
                Assert.NotNull(image);
                Assert.Equal(bytes, await native.WaitAsync(token));
            }
            // A fresh loader can only reuse the on-disk entry.
            using var next = new BoundedDiskCachedWebImageLoader(directory.FullName, TimeSpan.FromDays(7), client);
            Assert.Equal(bytes, await next.GetExternalImageBytesAsync(url, client).WaitAsync(token));
            Assert.Equal(1, handler.Requests);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal sealed class CoverHandler(byte[] bytes) : HttpMessageHandler
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("http://img.kugou.com/400/cover.jpg", request.RequestUri?.AbsoluteUri);
            Requests++;
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage { Content = new ByteArrayContent(bytes) };
        }
    }
}
