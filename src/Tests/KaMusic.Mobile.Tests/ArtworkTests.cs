using System.Net;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using KugouAvaloniaPlayer.Behaviors;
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
            using var asset = AssetLoader.Open(new Uri($"avares://KaMusic.AvaloniaCore/Assets/{name}.webp"));
            using var bitmap = new Bitmap(asset);
            Assert.Equal(new PixelSize(512, 512), bitmap.PixelSize);
        }
    }

    [Theory]
    [InlineData("  http://img.kugou.com/{SiZe}/cover.jpg  ", "http://img.kugou.com/400/cover.jpg")]
    [InlineData("HTTPS://IMG.KUGOU.COM/{size}/image?width={SIZE}", "https://img.kugou.com/400/image?width=400")]
    [InlineData("https://img.kugou.com/500/a.jpg?sig=b%2Fc", "https://img.kugou.com/500/a.jpg?sig=b%2Fc")]
    [InlineData("avares://KaMusic.AvaloniaCore/Assets/default_song.webp", null)]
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
            Assert.Equal(player, BoundedDiskCachedWebImageLoader.ForPlaybackCover(thumbnail));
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

    [Theory]
    [InlineData("imge", "400")]
    [InlineData("imgessl", "240")]
    [InlineData("img", "{size}")]
    [InlineData("img", "100")]
    [InlineData("img", "150")]
    [InlineData("img", "480")]
    public void OnlyPlaybackUpgradesKugouMusicCovers(string host, string size)
    {
        var prefix = $"https://{host}.kugou.com/2026/stdmusic/";
        const string suffix = "/a%20b.jpg?sig=b%2Fc&path=/stdmusic/400/a.jpg";
        var source = prefix + size + suffix;
        Assert.Equal(prefix + "1080" + suffix, BoundedDiskCachedWebImageLoader.ForPlaybackCover(source));
        Assert.Equal(source, LocalImageSourceHelper.ForPlayback(source));
        Assert.Equal(source.Replace("{size}", "400"), BoundedDiskCachedWebImageLoader.TryNormalizeRemoteUrl(source));
    }

    [Theory]
    [InlineData("https://other.example/stdmusic/400/song.jpg")]
    [InlineData("https://img.kugou.com.example/stdmusic/400/song.jpg")]
    [InlineData("https://img.kugou.com/artist/400/song.jpg?cover=/stdmusic/400/song.jpg")]
    [InlineData("https://img.kugou.com/stdmusic/1080/song.jpg")]
    [InlineData("https://img.kugou.com/stdmusic/1920/song.jpg")]
    [InlineData("avares://KaMusic.AvaloniaCore/Assets/default_song.webp")]
    [InlineData("/music/stdmusic/400/song.jpg")]
    [InlineData(null)]
    public void PlaybackLeavesOtherArtworkUnchanged(string? source) =>
        Assert.Equal(source, BoundedDiskCachedWebImageLoader.ForPlaybackCover(source));

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.OK, true)]
    public async Task FailedPlaybackCoverFallsBackOnceAndCachesUnderTheRequestedUrl(HttpStatusCode status, bool useDownloadClient)
    {
        const string url = "https://img.kugou.com/stdmusic/1080/song.jpg?sig=b%2Fc";
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var handler = new PlaybackHandler(status);
            using var client = new HttpClient(handler);
            using (var loader = new BoundedDiskCachedWebImageLoader(directory.FullName, TimeSpan.FromDays(7), client))
            {
                var bytes = await loader.GetExternalImageBytesAsync(url, useDownloadClient ? client : null);
                Assert.Equal(handler.Cover, bytes);
                Assert.Same(bytes, await loader.GetExternalImageBytesAsync(url));
            }
            using var next = new BoundedDiskCachedWebImageLoader(directory.FullName, TimeSpan.FromDays(7), client);
            Assert.Equal(handler.Cover, await next.GetExternalImageBytesAsync(url));
            Assert.Equal([url, "https://img.kugou.com/stdmusic/400/song.jpg?sig=b%2Fc"], handler.Requests);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class PlaybackHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public byte[] Cover { get; } = [1, 2, 3];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Requests.Count == 1
                ? new HttpResponseMessage(status) { Content = new ByteArrayContent([]) }
                : new HttpResponseMessage { Content = new ByteArrayContent(Cover) });
        }
    }

    [AvaloniaFact]
    public async Task NativeDecoderSharesInFlightAndDiskCachedUiCovers()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg"));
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

    [AvaloniaFact]
    public async Task ThumbnailHintCapsDecodedWidthAndSharesRemoteCacheOffUiThread()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg"));
            using var buffer = new MemoryStream();
            await asset.CopyToAsync(buffer, token);
            var bytes = buffer.ToArray();
            var handler = new CoverHandler(bytes);
            handler.Release.SetResult();
            using var client = new HttpClient(handler);
            const string rawUrl = "http://img.kugou.com/{size}/cover.jpg";

            Assert.Null(BoundedDiskCachedWebImageLoader.ForThumbnailCover(null));
            Assert.Equal("avares://KaMusic.AvaloniaCore/Assets/default_song.webp",
                BoundedDiskCachedWebImageLoader.ForThumbnailCover("avares://KaMusic.AvaloniaCore/Assets/default_song.webp"));
            var thumbUrl = BoundedDiskCachedWebImageLoader.ForThumbnailCover(rawUrl, 120);
            Assert.NotNull(thumbUrl);
            Assert.NotEqual(rawUrl, thumbUrl);
            Assert.Equal(thumbUrl, BoundedDiskCachedWebImageLoader.ForThumbnailCover(thumbUrl, 120));

            using var loader = new BoundedDiskCachedWebImageLoader(directory.FullName, TimeSpan.FromDays(7), client);
            var full = await loader.ProvideImageAsync(rawUrl).WaitAsync(token);
            Assert.NotNull(full);
            Assert.True(full.PixelSize.Width > 120);

            // Second request hits the shared byte memory cache without issuing a second HTTP call,
            // and decodes down to the requested thumbnail width.
            var thumb = await loader.ProvideImageAsync(thumbUrl!).WaitAsync(token);
            Assert.NotNull(thumb);
            Assert.Equal(120, thumb.PixelSize.Width);
            Assert.Equal(1, handler.Requests);

            // Repeated requests for the same URL and decode width reuse the cached decoded Bitmap.
            var thumbRepeat = await loader.ProvideImageAsync(thumbUrl!).WaitAsync(token);
            Assert.Same(thumb, thumbRepeat);
            Assert.True(thumbRepeat!.Size.Width > 0);
            Assert.Equal(1, handler.Requests);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task NowPlayingRemoteImageBehaviorReleaseDoesNotDisposeSharedCachedCoverBitmap()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        var previousLoader = ImageLoader.AsyncImageLoader;
        Window? window = null;
        try
        {
            using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg"));
            using var buffer = new MemoryStream();
            await asset.CopyToAsync(buffer, token);
            var handler = new CoverHandler(buffer.ToArray());
            handler.Release.SetResult();
            using var client = new HttpClient(handler);
            using var loader = new BoundedDiskCachedWebImageLoader(directory.FullName, TimeSpan.FromDays(7), client);
            ImageLoader.AsyncImageLoader = loader;

            const string url = "http://img.kugou.com/400/cover.jpg";
            var nowPlayingImage = new Image();
            NowPlayingRemoteImageBehavior.SetIsEnabled(nowPlayingImage, true);
            NowPlayingRemoteImageBehavior.SetSource(nowPlayingImage, url);

            var sharedCardImage = new Image();
            ImageLoader.SetSource(sharedCardImage, url);

            var panel = new StackPanel { Children = { nowPlayingImage, sharedCardImage } };
            window = new Window { Width = 320, Height = 320, Content = panel };
            window.Show();

            for (var i = 0; i < 100 && (nowPlayingImage.Source is null || sharedCardImage.Source is null); i++)
            {
                await Task.Delay(10, token);
                Dispatcher.UIThread.RunJobs();
            }

            var sharedBitmap = Assert.IsType<Bitmap>(sharedCardImage.Source);
            Assert.Same(sharedBitmap, nowPlayingImage.Source);

            // Closing NowPlaying or detaching its Image must not dispose the shared cover bitmap.
            NowPlayingRemoteImageBehavior.SetIsEnabled(nowPlayingImage, false);
            panel.Children.Remove(nowPlayingImage);
            Assert.Null(nowPlayingImage.Source);

            sharedCardImage.InvalidateMeasure();
            window.UpdateLayout();
            Assert.True(sharedBitmap.Size.Width > 0);

            // Navigating to another page reusing the same cached URL must measure cleanly.
            var nextPageImage = new Image();
            ImageLoader.SetSource(nextPageImage, url);
            panel.Children.Add(nextPageImage);
            for (var i = 0; i < 100 && nextPageImage.Source is null; i++)
            {
                await Task.Delay(10, token);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Same(sharedBitmap, nextPageImage.Source);
            nextPageImage.InvalidateMeasure();
            window.UpdateLayout();
            Assert.True(((Bitmap)nextPageImage.Source!).Size.Width > 0);
        }
        finally
        {
            window?.Close();
            ImageLoader.AsyncImageLoader = previousLoader;
            directory.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task NowPlayingRemoteImageBehaviorStaleLoadDoesNotDisposeSharedCachedCoverBitmap()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        var previousLoader = ImageLoader.AsyncImageLoader;
        Window? window = null;
        try
        {
            using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg"));
            using var buffer = new MemoryStream();
            await asset.CopyToAsync(buffer, token);
            var handler = new CoverHandler(buffer.ToArray());
            using var client = new HttpClient(handler);
            using var loader = new BoundedDiskCachedWebImageLoader(directory.FullName, TimeSpan.FromDays(7), client);
            ImageLoader.AsyncImageLoader = loader;

            const string url = "http://img.kugou.com/400/cover.jpg";
            var nowPlayingImage = new Image();
            var panel = new StackPanel { Children = { nowPlayingImage } };
            window = new Window { Width = 320, Height = 320, Content = panel };
            window.Show();

            // Simulate Source applying before IsEnabled flips to false on startup.
            NowPlayingRemoteImageBehavior.SetSource(nowPlayingImage, url);
            NowPlayingRemoteImageBehavior.SetIsEnabled(nowPlayingImage, false);
            handler.Release.SetResult();

            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(10, token);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Null(nowPlayingImage.Source);

            var nextPageImage = new Image();
            ImageLoader.SetSource(nextPageImage, url);
            panel.Children.Add(nextPageImage);
            for (var i = 0; i < 100 && nextPageImage.Source is null; i++)
            {
                await Task.Delay(10, token);
                Dispatcher.UIThread.RunJobs();
            }

            var bitmap = Assert.IsType<Bitmap>(nextPageImage.Source);
            nextPageImage.InvalidateMeasure();
            window.UpdateLayout();
            Assert.True(bitmap.Size.Width > 0);
        }
        finally
        {
            window?.Close();
            ImageLoader.AsyncImageLoader = previousLoader;
            directory.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task NowPlayingRemoteImageBehaviorPortraitPipelineReleasesRefCountSafely()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        var previousLoader = ImageLoader.AsyncImageLoader;
        Window? window = null;
        try
        {
            using var asset = AssetLoader.Open(new Uri("avares://KaMusic.AvaloniaCore/Assets/LikeList.jpg"));
            using var buffer = new MemoryStream();
            await asset.CopyToAsync(buffer, token);
            var handler = new CoverHandler(buffer.ToArray());
            handler.Release.SetResult();
            using var client = new HttpClient(handler);
            using var loader = new BoundedDiskCachedWebImageLoader(directory.FullName, TimeSpan.FromDays(7), client);
            ImageLoader.AsyncImageLoader = loader;

            const string url = "http://img.kugou.com/400/cover.jpg";
            var portraitA = new Image();
            NowPlayingRemoteImageBehavior.SetIsEnabled(portraitA, true);
            NowPlayingRemoteImageBehavior.SetUsePortraitPipeline(portraitA, true);
            NowPlayingRemoteImageBehavior.SetDecodePixelWidth(portraitA, 0);
            NowPlayingRemoteImageBehavior.SetSource(portraitA, url);

            var portraitB = new Image();
            NowPlayingRemoteImageBehavior.SetIsEnabled(portraitB, true);
            NowPlayingRemoteImageBehavior.SetUsePortraitPipeline(portraitB, true);
            NowPlayingRemoteImageBehavior.SetDecodePixelWidth(portraitB, 0);
            NowPlayingRemoteImageBehavior.SetSource(portraitB, url);

            var panel = new StackPanel { Children = { portraitA, portraitB } };
            window = new Window { Width = 640, Height = 640, Content = panel };
            window.Show();

            for (var i = 0; i < 100 && (portraitA.Source is null || portraitB.Source is null); i++)
            {
                await Task.Delay(10, token);
                Dispatcher.UIThread.RunJobs();
            }

            var sharedPortrait = Assert.IsType<Bitmap>(portraitA.Source);
            Assert.Same(sharedPortrait, portraitB.Source);

            NowPlayingRemoteImageBehavior.SetIsEnabled(portraitA, false);
            Assert.Null(portraitA.Source);

            portraitB.InvalidateMeasure();
            window.UpdateLayout();
            Assert.True(sharedPortrait.Size.Width > 0);

            NowPlayingRemoteImageBehavior.SetIsEnabled(portraitB, false);
            Assert.Null(portraitB.Source);
        }
        finally
        {
            window?.Close();
            ImageLoader.AsyncImageLoader = previousLoader;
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
