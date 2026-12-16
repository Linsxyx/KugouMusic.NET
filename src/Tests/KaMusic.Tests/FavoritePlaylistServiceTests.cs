using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Raw;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Tests;

[Collection("App storage")]
public sealed class FavoritePlaylistServiceTests : IDisposable
{
    private const string Scope = "favorite_like_cache";
    private readonly string _data = AppStoragePaths.DataDirectory;
    private readonly string _cache = AppStoragePaths.CacheDirectory;
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly KgSessionManager _session = new(new CookieContainer());
    private readonly PlaylistTransport _transport = new();
    private readonly FavoritePlaylistService _service;
    private readonly SongItem _song = new() { Hash = "ABC", Name = "Test", FileId = 999 };

    public FavoritePlaylistServiceTests()
    {
        AppStoragePaths.Configure(_root, Path.Combine(_root, "cache"));
        _session.Session.UserId = "1";
        _session.Session.Token = "token";
        var user = new UserClient(new RawUserApi(_transport), _session);
        var playlist = new PlaylistClient(new RawPlaylistApi(_transport, NullLogger<RawPlaylistApi>.Instance), _session);
        _service = new FavoritePlaylistService(user, playlist, _session, null!, null!, null!, null!,
            NullLogger<FavoritePlaylistService>.Instance);
        RetryDelay(_service) = TimeSpan.Zero;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "UnlikeRetryDelay")]
    private static extern ref TimeSpan RetryDelay(FavoritePlaylistService service);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImmediateUnlikeUsesRefreshedPlaylistAndFileId(bool delayFileId)
    {
        _transport.DelayFileId = delayFileId;
        Assert.True(await _service.ToggleLikeAsync(_song, false));
        Assert.True(_service.IsLiked("abc"));
        Assert.False(await _service.ToggleLikeAsync(_song, true));
        Assert.False(_service.IsLiked("ABC"));
        Assert.Equal(delayFileId ? 2 : 1, _transport.SongRequests);
        Assert.Equal(("27", 42L), Assert.Single(_transport.Removed));
        Assert.False(_service.TryGetLikePlaylistCache(out _));
        var cache = JsonSerializer.Deserialize<LikeCacheFileModel>(AppSqliteStore.LoadValue(Scope, "1")!);
        Assert.Empty(cache!.Items);
    }

    [Fact]
    public async Task AlreadyAbsentSongReconcilesWithoutRemoving()
    {
        _transport.Absent = true;
        Assert.False(await _service.ToggleLikeAsync(_song, true));
        Assert.Equal(1, _transport.SongRequests);
        Assert.Empty(_transport.Removed);
    }

    [Fact]
    public async Task SameHashUnlikeWaitsForPendingAdd()
    {
        _transport.BlockAdd = true;
        var first = _service.ToggleLikeAsync(_song, false);
        await _transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = _service.ToggleLikeAsync(new SongItem { Hash = " abc " }, true);
        Assert.False(second.IsCompleted);
        Assert.Equal(["add"], _transport.Calls);
        _transport.Resume.SetResult();
        Assert.True(await first);
        Assert.False(await second);
        Assert.Equal(["add", "list", "songs", "remove"], _transport.Calls);
        Assert.False(_service.IsLiked("abc"));
    }

    [Fact]
    public async Task QueuedDuplicateAddDoesNotUndoOrRepeatFirstRequest()
    {
        _transport.BlockAdd = true;
        var first = _service.ToggleLikeAsync(_song, false);
        await _transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = _service.ToggleLikeAsync(_song, false);
        Assert.False(second.IsCompleted);
        _transport.Resume.SetResult();
        Assert.True(await first);
        Assert.True(await second);
        Assert.Equal(["add"], _transport.Calls);
        Assert.True(_service.IsLiked("ABC"));
    }

    [Fact]
    public async Task QueuedDuplicateUnlikeDoesNotRemoveTwice()
    {
        _transport.BlockSongs = true;
        var first = _service.ToggleLikeAsync(_song, true);
        await _transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = _service.ToggleLikeAsync(_song, true);
        Assert.False(second.IsCompleted);
        _transport.Resume.SetResult();
        Assert.False(await first);
        Assert.False(await second);
        Assert.Equal(["list", "songs", "remove"], _transport.Calls);
        Assert.False(_service.IsLiked("ABC"));
    }

    [Fact]
    public async Task UnrelatedHashCanBeAddedWhileFirstAddWaits()
    {
        _transport.BlockAdd = true;
        var add = _service.ToggleLikeAsync(_song, false);
        await _transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _transport.BlockAdd = false;
        var other = _service.ToggleLikeAsync(new SongItem { Hash = "other" }, false);
        Assert.True(await other.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(add.IsCompleted);
        _transport.Resume.SetResult();
        Assert.True(await add);
        Assert.True(_service.IsLiked("other"));
        Assert.True(_service.IsLiked("abc"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldRefreshCannotWriteAfterAccountChange(bool switchBack)
    {
        _transport.BlockSongs = true;
        var first = _service.LoadLikeListAsync();
        await _transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _session.Session.UserId = "2";
        Assert.False(_service.IsLiked("abc"));
        if (switchBack)
            _session.Session.UserId = "1";
        _transport.Resume.SetResult();
        await first;
        Assert.False(_service.IsLiked("abc"));
        Assert.False(_service.TryGetLikePlaylistCache(out _));
        Assert.Null(AppSqliteStore.LoadValue(Scope, "1"));
        Assert.Null(AppSqliteStore.LoadValue(Scope, "2"));
    }

    [Fact]
    public async Task SwitchingAccountsDuringAddRejectsAddAndQueuedUnlike()
    {
        _transport.BlockAdd = true;
        var add = _service.ToggleLikeAsync(_song, false);
        await _transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var unlike = _service.ToggleLikeAsync(_song, true);
        _session.Session.UserId = "2";
        _transport.Resume.SetResult();
        Assert.False(await add);
        Assert.False(await unlike);
        Assert.Equal(["add"], _transport.Calls);
        Assert.False(_service.IsLiked("abc"));
        Assert.Null(AppSqliteStore.LoadValue(Scope, "1"));
        Assert.Null(AppSqliteStore.LoadValue(Scope, "2"));
    }

    public void Dispose()
    {
        _session.Session.UserId = "0";
        _transport.Resume.TrySetResult();
        AppDatabase.CloseAllPools();
        AppStoragePaths.Configure(_data, _cache);
        Directory.Delete(_root, true);
    }

    private sealed class PlaylistTransport : IKgTransport
    {
        public bool BlockAdd, BlockSongs, DelayFileId, Absent;
        public int SongRequests;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(string, long)> Removed { get; } = [];
        public List<string> Calls { get; } = [];

        public async Task<JsonElement> SendAsync(KgRequest request)
        {
            switch (request.Path)
            {
                case "/cloudlist.service/v6/add_song":
                    Calls.Add("add");
                    if (BlockAdd) await PauseAsync();
                    break;
                case "/v7/get_all_list":
                    Calls.Add("list");
                    return JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new { info = new[] { new { listid = 27, name = "我喜欢", list_create_gid = "gid" } } }
                    });
                case "/pubsongs/v2/get_other_list_file_nofilt":
                    Calls.Add("songs");
                    SongRequests++;
                    if (BlockSongs) await PauseAsync();
                    var fileId = DelayFileId && SongRequests == 1 ? 0 : 42;
                    var songs = new[] { new { name = "Test", hash = "abc", fileid = fileId } };
                    if (Absent) songs = [];
                    return JsonSerializer.SerializeToElement(new { status = 1, data = new { count = songs.Length, songs } });
                case "/v4/delete_songs":
                    Calls.Add("remove");
                    var body = (JsonObject)request.Body!;
                    Removed.Add((body["listid"]!.GetValue<string>(), body["data"]![0]!["fileid"]!.GetValue<long>()));
                    break;
                default:
                    throw new InvalidOperationException(request.Path);
            }

            return JsonSerializer.SerializeToElement(new { status = 1 });
        }

        private async Task PauseAsync()
        {
            Started.SetResult();
            await Resume.Task;
        }
    }
}
