using System.Net;
using Xunit;

namespace SimpleAudio.Tests;

[Collection("BASS")]
public sealed class RemoteAudioFailureTests : IDisposable
{
    private const string Url = "https://example.invalid/test.mp3";
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly string _previousRoot = RemoteAudioCache.CacheRoot;
    private readonly TimeSpan _previousBackoff = ProgressiveDownloadSession.ResumeBaseBackoff;

    public RemoteAudioFailureTests()
    {
        ProgressiveDownloadSession.ResumeBaseBackoff = TimeSpan.Zero;
        RemoteAudioCache.ConfigureCacheRoot(_root);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task TerminalReconnectStopsImmediately(HttpStatusCode code)
    {
        var handler = new Handler(_ => new HttpResponseMessage(code));
        using var client = new HttpClient(handler);
        var session = CreateSession(client);
        using var stream = new ProgressiveRemoteAudioStream(session);
        session.Start();
        Assert.Null(await session.WaitForCompletionAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(stream.IsSourceFailed);
        Assert.Equal(RemoteAudioFailureKind.UrlExpiredOrForbidden, stream.FailureKind);
        Assert.Equal(code, stream.FailureStatusCode);
        stream.Position = 1;
        Assert.Equal(-1, stream.ReadByte());
        Assert.Equal(["bytes=1-"], handler.Ranges);
    }

    [Theory]
    [InlineData(400000)]
    [InlineData(999999)]
    public async Task SeekAndTailProbeShareTerminalFailureWithDownloader(int offset)
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Gone));
        using var client = new HttpClient(handler);
        var session = CreateSession(client, 1000000);
        using var stream = new ProgressiveRemoteAudioStream(session);
        stream.Position = offset;
        Assert.Equal(-1, stream.ReadByte());
        session.Start();
        Assert.Null(await session.WaitForCompletionAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(RemoteAudioFailureKind.UrlExpiredOrForbidden, stream.FailureKind);
        Assert.Equal(HttpStatusCode.Gone, stream.FailureStatusCode);
        Assert.Single(handler.Ranges);
    }

    [Fact]
    public async Task TransientFailuresRetryFromLastWrittenByte()
    {
        var handler = new Handler(attempt => attempt switch
        {
            1 => throw new HttpRequestException(),
            2 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([2]) }
        });
        using var client = new HttpClient(handler);
        var session = CreateSession(client);
        using var stream = new ProgressiveRemoteAudioStream(session);
        session.Start();
        Assert.NotNull(await session.WaitForCompletionAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["bytes=1-", "bytes=1-", "bytes=1-"], handler.Ranges);
        Assert.Equal(RemoteAudioFailureKind.None, stream.FailureKind);
        Assert.False(stream.IsSourceFailed);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(session.FilePath));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, RemoteAudioFailureKind.RangeUnsupported, 1)]
    [InlineData(HttpStatusCode.BadGateway, RemoteAudioFailureKind.NetworkOrIo, 4)]
    public async Task UnrecoverableReconnectIsClassified(HttpStatusCode code, RemoteAudioFailureKind expected, int attempts)
    {
        var handler = new Handler(_ => new HttpResponseMessage(code));
        using var client = new HttpClient(handler);
        var session = CreateSession(client);
        using var stream = new ProgressiveRemoteAudioStream(session);
        session.Start();
        Assert.Null(await session.WaitForCompletionAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(expected, stream.FailureKind);
        Assert.Equal(attempts, handler.Ranges.Count);
    }

    [Fact]
    public async Task EvictRemovesCompletedFileEvenWithRenewedSignature()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) });
        using var client = new HttpClient(handler);
        var path = await RemoteAudioCache.ResolveCompletedFileAsync(Url + "?signature=old", client);
        Assert.True(File.Exists(path));
        Assert.True(RemoteAudioCache.TryGetCachedFilePath(Url, out _));
        RemoteAudioCache.Evict(Url + "?signature=new");
        Assert.False(RemoteAudioCache.TryGetCachedFilePath(Url, out _));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task EvictedInflightDownloadCannotReplaceRenewedFile()
    {
        using var body = new GatedStream();
        var handler = new Handler(attempt => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = attempt == 1 ? new StreamContent(body) : new ByteArrayContent([7, 8])
        });
        using var client = new HttpClient(handler);
        using var old = await RemoteAudioCache.OpenPlaybackSourceAsync(Url, client).WaitAsync(TimeSpan.FromSeconds(5));
        var pending = RemoteAudioCache.ResolveCompletedFileAsync(Url, client);
        RemoteAudioCache.Evict(Url);
        var replacement = await RemoteAudioCache.ResolveCompletedFileAsync(Url + "?signature=new", client)
            .WaitAsync(TimeSpan.FromSeconds(5));
        body.Resume.SetResult();
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(RemoteAudioCache.TryGetCachedFilePath(Url, out var path));
        Assert.Equal(replacement, path);
        Assert.Equal(new byte[] { 7, 8 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task FailedSessionIsNotReusedForRenewedUrl()
    {
        using var body = new GatedStream();
        var handler = new Handler(attempt => attempt switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body) { Headers = { ContentLength = body.Length + 1 } }
            },
            2 => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([7, 8]) }
        });
        using var client = new HttpClient(handler);
        using var old = await RemoteAudioCache.OpenPlaybackSourceAsync(Url, client).WaitAsync(TimeSpan.FromSeconds(5));
        var pending = RemoteAudioCache.ResolveCompletedFileAsync(Url, client);
        body.Resume.SetResult();
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        var status = Assert.IsAssignableFrom<IRemoteAudioStreamStatus>(old.Stream);
        Assert.Equal(RemoteAudioFailureKind.UrlExpiredOrForbidden, status.FailureKind);
        Assert.False(RemoteAudioCache.TryGetCachedFilePath(Url, out _));

        var replacement = await RemoteAudioCache.ResolveCompletedFileAsync(Url + "?signature=new", client)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(replacement);
        Assert.Equal(new byte[] { 7, 8 }, File.ReadAllBytes(replacement));
        Assert.Equal([null, "bytes=131072-", null], handler.Ranges);
    }

    private sealed class GatedStream() : MemoryStream(new byte[128 * 1024])
    {
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 0)
                await Resume.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private ProgressiveDownloadSession CreateSession(HttpClient client, int length = 2) =>
        new("test", Url, Path.Combine(_root, "test.mp3"), length, true, client,
            new HttpResponseMessage(HttpStatusCode.OK), new MemoryStream([1]), (_, _) => { });

    public void Dispose()
    {
        RemoteAudioCache.Evict(Url);
        RemoteAudioCache.ConfigureCacheRoot(_previousRoot);
        ProgressiveDownloadSession.ResumeBaseBackoff = _previousBackoff;
        Directory.Delete(_root, true);
    }

    private sealed class Handler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string?> Ranges { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Ranges.Add(request.Headers.Range?.ToString());
            return Task.FromResult(respond(Ranges.Count));
        }
    }
}
