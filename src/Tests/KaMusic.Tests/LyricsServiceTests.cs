using System.Text;
using System.Text.Json;
using KaMusic.Core.Lyrics;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Tests;

[Collection("App storage")]
public sealed class LyricsServiceTests : IDisposable
{
    private readonly string _data = AppStoragePaths.DataDirectory;
    private readonly string _cache = AppStoragePaths.CacheDirectory;
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly LyricTransport _transport = new();
    private readonly LyricsService _service;

    public LyricsServiceTests()
    {
        AppStoragePaths.Configure(_root, Path.Combine(_root, "cache"));
        _service = new LyricsService(new LyricClient(_transport), NullLogger<LyricsService>.Instance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewSongWinsWhenFirstDownloadFinishesLast(bool local)
    {
        var first = _service.LoadOnlineLyricsAsync("A", "first");
        await _transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (local)
        {
            File.WriteAllText(Path.Combine(_root, "song.lrc"), "[00:01.00]B");
            await _service.LoadLocalLyricsAsync(Path.Combine(_root, "song.mp3"));
        }
        else
        {
            await _service.LoadOnlineLyricsAsync("B", "second");
        }

        _transport.Resume.SetResult();
        await first;
        Assert.Equal("B", Assert.Single(_service.LyricLines).Content);
        Assert.Equal("B", Assert.Single(_service.RenderLyricLines).Text);
    }

    [Fact]
    public async Task ClearInvalidatesPendingDownload()
    {
        var first = _service.LoadOnlineLyricsAsync("A", "first");
        await _transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _service.Clear();
        _transport.Resume.SetResult();
        await first;
        Assert.Empty(_service.LyricLines);
        Assert.Empty(_service.RenderLyricLines);
    }

    [Fact]
    public async Task CancellationStopsWaitingForDownload()
    {
        using var cancellation = new CancellationTokenSource();
        var load = _service.LoadOnlineLyricsAsync("A", "first", cancellation.Token);
        await _transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await load.WaitAsync(TimeSpan.FromSeconds(5));
        _transport.Resume.SetResult();
        Assert.Empty(_service.LyricLines);
        Assert.Empty(_service.RenderLyricLines);
    }

    [Fact]
    public async Task LoadOnlineCandidateReturnsFalseWhenDocumentIsEmptyAndTrueWhenLoaded()
    {
        var emptyLoaded = await _service.LoadOnlineCandidateAsync(new OnlineLyricCandidate
        {
            Id = "EMPTY",
            AccessKey = "test",
            RequestFormat = "lrc"
        });
        Assert.False(emptyLoaded);
        Assert.Empty(_service.LyricLines);

        var okLoaded = await _service.LoadOnlineCandidateAsync(new OnlineLyricCandidate
        {
            Id = "B",
            AccessKey = "test",
            RequestFormat = "lrc"
        });
        Assert.True(okLoaded);
        Assert.Equal("B", Assert.Single(_service.LyricLines).Content);
    }

    public void Dispose()
    {
        _transport.Resume.TrySetResult();
        AppStoragePaths.Configure(_data, _cache);
        Directory.Delete(_root, true);
    }

    private sealed class LyricTransport : IKgTransport
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<JsonElement> SendAsync(KgRequest request)
        {
            if (request.Path == "/v1/search")
                return JsonSerializer.SerializeToElement(new
                {
                    candidates = new[] { new { id = request.Params["hash"], accesskey = "test", fmt = "lrc" } }
                });

            var id = request.Params["id"];
            if (id == "EMPTY")
                return JsonSerializer.SerializeToElement(new { content = "" });

            if (id == "A")
            {
                Started.SetResult();
                await Resume.Task;
            }

            var content = Convert.ToBase64String(Encoding.UTF8.GetBytes($"[00:01.00]{id}"));
            return JsonSerializer.SerializeToElement(new { content });
        }
    }
}
