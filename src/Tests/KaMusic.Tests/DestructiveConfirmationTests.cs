using System.Net;
using System.Text.Json;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core;
using KaMusic.Core.Contracts;
using KaMusic.Core.Favorites;
using KaMusic.Core.Library;
using KaMusic.Core.Playback;
using KaMusic.Core.Radio;
using KaMusic.Core.Storage;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;

namespace KaMusic.Tests;

public sealed class DestructiveConfirmationTests
{
    [Fact]
    public async Task ConfirmDestructiveAsync_HandlesNullUnshownCancelDismissAndConfirm()
    {
        Assert.False(await ((IKugouDialogManager?)null).ConfirmDestructiveAsync("标题", "内容", "删除"));

        var unshown = new ScriptedDialogManager(DialogOutcome.NotShown);
        Assert.False(await unshown.ConfirmDestructiveAsync("标题", "内容", "删除"));
        Assert.Single(unshown.Dialogs);

        var cancel = new ScriptedDialogManager(DialogOutcome.Cancel);
        Assert.False(await cancel.ConfirmDestructiveAsync("删除歌单？", "确认删除", "删除歌单"));
        var dialog = Assert.Single(cancel.Dialogs);
        Assert.Equal(NotificationType.Error, dialog.Type);
        Assert.Equal("删除歌单？", dialog.Title);
        Assert.Equal("确认删除", dialog.Content);
        Assert.Equal(2, dialog.Buttons.Count);
        Assert.Equal("取消", dialog.Buttons[0].Content);
        Assert.Contains("ghost", dialog.Buttons[0].Classes);
        Assert.Contains("EscapeDialogCancelButton", dialog.Buttons[0].Classes);
        Assert.Equal("删除歌单", dialog.Buttons[1].Content);
        Assert.Contains("danger", dialog.Buttons[1].Classes);

        var dismissed = new ScriptedDialogManager(DialogOutcome.Dismiss);
        Assert.False(await dismissed.ConfirmDestructiveAsync("标题", "内容", "删除"));

        var confirmed = new ScriptedDialogManager(DialogOutcome.Confirm);
        Assert.True(await confirmed.ConfirmDestructiveAsync("标题", "内容", "删除"));
    }

    [Theory]
    [InlineData(DialogOutcome.Cancel)]
    [InlineData(DialogOutcome.Dismiss)]
    public async Task MyPlaylists_DeleteOnlinePlaylist_CancelOrDismissExecutesZeroMutations(DialogOutcome outcome)
    {
        var transport = new RecordingTransport();
        var dialogs = new ScriptedDialogManager(outcome);
        var toasts = new RecordingToastManager();
        using var vm = CreateMyPlaylistsViewModel(transport, dialogs, toasts);

        var playlist = new PlaylistItem
        {
            Name = "深夜循环",
            Id = "gcid-1",
            ListId = 101,
            Type = PlaylistType.Online
        };
        vm.Items.Add(playlist);

        await vm.DeleteOnlinePlaylistCommand.ExecuteAsync(playlist);

        var prompt = Assert.Single(dialogs.Dialogs);
        Assert.Equal("删除歌单？", prompt.Title);
        Assert.Contains("深夜循环", prompt.Content?.ToString());
        Assert.Equal("删除歌单", prompt.Buttons[1].Content);
        Assert.Contains("danger", prompt.Buttons[1].Classes);

        Assert.Empty(transport.Requests);
        Assert.Contains(playlist, vm.Items);
        Assert.Empty(toasts.Queued);
    }

    [Fact]
    public async Task MyPlaylists_DeleteOnlinePlaylist_ConfirmDeletesAndNotifies()
    {
        var transport = new RecordingTransport();
        var dialogs = new ScriptedDialogManager(DialogOutcome.Confirm);
        var toasts = new RecordingToastManager();
        using var vm = CreateMyPlaylistsViewModel(transport, dialogs, toasts);

        var playlist = new PlaylistItem
        {
            Name = "深夜循环",
            Id = "gcid-1",
            ListId = 101,
            Type = PlaylistType.Online
        };
        vm.Items.Add(playlist);

        await vm.DeleteOnlinePlaylistCommand.ExecuteAsync(playlist);

        Assert.Single(dialogs.Dialogs);
        var req = Assert.Single(transport.Requests);
        Assert.Equal("/v2/delete_list", req.Path);
        Assert.DoesNotContain(playlist, vm.Items);
        var toast = Assert.Single(toasts.Queued);
        Assert.Equal(NotificationType.Success, toast.Type);
        Assert.Equal("删除成功", toast.Title);
        Assert.Contains("深夜循环", toast.Description);
    }

    [Fact]
    public async Task MyPlaylists_UncollectAlbum_CancelBlocksAndConfirmExecutes()
    {
        var transport = new RecordingTransport();
        var dialogs = new ScriptedDialogManager(DialogOutcome.Cancel);
        var toasts = new RecordingToastManager();
        using var vm = CreateMyPlaylistsViewModel(transport, dialogs, toasts);

        var album = new PlaylistItem
        {
            Name = "范特西",
            Id = "album-42",
            ListId = 202,
            Type = PlaylistType.Album
        };
        vm.Items.Add(album);

        await vm.DeleteOnlinePlaylistCommand.ExecuteAsync(album);

        var prompt = Assert.Single(dialogs.Dialogs);
        Assert.Equal("取消收藏专辑？", prompt.Title);
        Assert.Contains("范特西", prompt.Content?.ToString());
        Assert.Equal("取消收藏", prompt.Buttons[1].Content);
        Assert.Empty(transport.Requests);
        Assert.Contains(album, vm.Items);
        Assert.Empty(toasts.Queued);

        dialogs.Outcome = DialogOutcome.Confirm;
        await vm.DeleteOnlinePlaylistCommand.ExecuteAsync(album);

        Assert.Equal(2, dialogs.Dialogs.Count);
        var req = Assert.Single(transport.Requests);
        Assert.Equal("/v2/delete_list", req.Path);
        Assert.DoesNotContain(album, vm.Items);
        var toast = Assert.Single(toasts.Queued);
        Assert.Equal(NotificationType.Success, toast.Type);
        Assert.Equal("取消收藏成功", toast.Title);
        Assert.Contains("范特西", toast.Description);
    }

    [Fact]
    public async Task MyPlaylists_RemoveSongFromPlaylist_CancelBlocksAndConfirmExecutes()
    {
        var transport = new RecordingTransport();
        var dialogs = new ScriptedDialogManager(DialogOutcome.Cancel);
        var toasts = new RecordingToastManager();
        using var vm = CreateMyPlaylistsViewModel(transport, dialogs, toasts);

        var playlist = new PlaylistItem
        {
            Name = "跑步歌单",
            Id = "gcid-9",
            ListId = 303,
            Count = 2,
            Type = PlaylistType.Online
        };
        var song = new SongItem
        {
            Name = "晴天",
            Singer = "周杰伦",
            FileId = 9001
        };
        vm.SelectedPlaylist = playlist;
        vm.SelectedPlaylistSongs.Add(song);

        await vm.RemoveSongFromPlaylistCommand.ExecuteAsync(song);

        var prompt = Assert.Single(dialogs.Dialogs);
        Assert.Equal("从歌单移除歌曲？", prompt.Title);
        Assert.Contains("跑步歌单", prompt.Content?.ToString());
        Assert.Contains("晴天", prompt.Content?.ToString());
        Assert.Equal("移除", prompt.Buttons[1].Content);
        Assert.Empty(transport.Requests);
        Assert.Contains(song, vm.SelectedPlaylistSongs);
        Assert.Equal(2, playlist.Count);
        Assert.Empty(toasts.Queued);

        dialogs.Outcome = DialogOutcome.Confirm;
        await vm.RemoveSongFromPlaylistCommand.ExecuteAsync(song);

        Assert.Equal(2, dialogs.Dialogs.Count);
        var req = Assert.Single(transport.Requests);
        Assert.Equal("/v4/delete_songs", req.Path);
        Assert.DoesNotContain(song, vm.SelectedPlaylistSongs);
        Assert.Equal(1, playlist.Count);
        var toast = Assert.Single(toasts.Queued);
        Assert.Equal(NotificationType.Success, toast.Type);
        Assert.Equal("移除成功", toast.Title);
    }

    [Theory]
    [InlineData(DialogOutcome.Cancel)]
    [InlineData(DialogOutcome.Dismiss)]
    public async Task LocalMusic_DeleteLocalPlaylist_CancelOrDismissExecutesZeroMutations(DialogOutcome outcome)
    {
        var library = new RecordingLocalMusicLibraryService();
        var dialogs = new ScriptedDialogManager(outcome);
        var toasts = new RecordingToastManager();
        var vm = CreateLocalMusicLibraryViewModel(library, dialogs, toasts);

        var playlist = new PlaylistItem
        {
            Name = "无损本地合集",
            Id = "17",
            Count = 5,
            Type = PlaylistType.Local
        };
        vm.LocalLibraryPlaylists.Add(playlist);
        vm.SelectedPlaylist = playlist;
        vm.IsShowingSongs = true;

        await vm.DeleteLocalPlaylistCommand.ExecuteAsync(playlist);

        var prompt = Assert.Single(dialogs.Dialogs);
        Assert.Equal("删除本地歌单？", prompt.Title);
        Assert.Contains("无损本地合集", prompt.Content?.ToString());
        Assert.Equal("删除歌单", prompt.Buttons[1].Content);
        Assert.Contains("danger", prompt.Buttons[1].Classes);

        Assert.Empty(library.DeletedPlaylistIds);
        Assert.Contains(playlist, vm.LocalLibraryPlaylists);
        Assert.Same(playlist, vm.SelectedPlaylist);
        Assert.True(vm.IsShowingSongs);
        Assert.Empty(toasts.Queued);
    }

    [Fact]
    public async Task LocalMusic_DeleteLocalPlaylist_ConfirmDeletesPlaylistAndClearsSelection()
    {
        var library = new RecordingLocalMusicLibraryService();
        var dialogs = new ScriptedDialogManager(DialogOutcome.Confirm);
        var toasts = new RecordingToastManager();
        var vm = CreateLocalMusicLibraryViewModel(library, dialogs, toasts);

        var playlist = new PlaylistItem
        {
            Name = "无损本地合集",
            Id = "17",
            Count = 5,
            Type = PlaylistType.Local
        };
        vm.LocalLibraryPlaylists.Add(playlist);
        vm.SelectedPlaylist = playlist;
        vm.IsShowingSongs = true;

        await vm.DeleteLocalPlaylistCommand.ExecuteAsync(playlist);

        Assert.Single(dialogs.Dialogs);
        Assert.Equal([17L], library.DeletedPlaylistIds);
        Assert.DoesNotContain(playlist, vm.LocalLibraryPlaylists);
        Assert.Null(vm.SelectedPlaylist);
        Assert.False(vm.IsShowingSongs);
        var toast = Assert.Single(toasts.Queued);
        Assert.Equal(NotificationType.Success, toast.Type);
        Assert.Equal("已删除", toast.Title);
        Assert.Contains("无损本地合集", toast.Description);
    }

    [Fact]
    public async Task LocalMusic_RemoveSongFromPlaylist_CancelBlocksAndConfirmExecutes()
    {
        var library = new RecordingLocalMusicLibraryService();
        var dialogs = new ScriptedDialogManager(DialogOutcome.Cancel);
        var toasts = new RecordingToastManager();
        var vm = CreateLocalMusicLibraryViewModel(library, dialogs, toasts);

        var playlist = new PlaylistItem
        {
            Name = "车载精选",
            Id = "29",
            Count = 3,
            Subtitle = "3 首歌曲",
            Type = PlaylistType.Local
        };
        var song = new SongItem
        {
            Name = "夜曲",
            Singer = "周杰伦",
            LocalTrackId = 505
        };
        vm.LocalLibraryPlaylists.Add(playlist);
        vm.SelectedPlaylist = playlist;
        vm.SelectedPlaylistSongs.Add(song);

        await vm.RemoveSongFromPlaylistCommand.ExecuteAsync(song);

        var prompt = Assert.Single(dialogs.Dialogs);
        Assert.Equal("从本地歌单移除歌曲？", prompt.Title);
        Assert.Contains("车载精选", prompt.Content?.ToString());
        Assert.Contains("夜曲", prompt.Content?.ToString());
        Assert.Equal("移除", prompt.Buttons[1].Content);
        Assert.Empty(library.RemovedTracks);
        Assert.Contains(song, vm.SelectedPlaylistSongs);
        Assert.Equal(3, playlist.Count);
        Assert.Empty(toasts.Queued);

        dialogs.Outcome = DialogOutcome.Confirm;
        await vm.RemoveSongFromPlaylistCommand.ExecuteAsync(song);

        Assert.Equal(2, dialogs.Dialogs.Count);
        Assert.Equal([(29L, 505L)], library.RemovedTracks);
        Assert.DoesNotContain(song, vm.SelectedPlaylistSongs);
        Assert.Equal(2, playlist.Count);
        Assert.Equal("2 首歌曲", playlist.Subtitle);
        var toast = Assert.Single(toasts.Queued);
        Assert.Equal(NotificationType.Success, toast.Type);
        Assert.Equal("移除成功", toast.Title);
    }

    [Fact]
    public async Task SongComment_DeleteCommentAndReply_CancelBlocksAndConfirmDeletes()
    {
        using var env = CreateSongCommentHarness();
        var rootComment = new CommentItemViewModel(
            new MusicCommentItem
            {
                Id = 7001,
                CommentIdText = "7001",
                UserId = 6688,
                UserName = "测试本人",
                Content = "主评论内容"
            },
            "sp-90088",
            currentUserId: 6688);

        var floorReply = new CommentItemViewModel(
            new MusicCommentItem
            {
                Id = 7002,
                CommentIdText = "7002",
                Tid = "7001",
                Pid = "7001",
                UserId = 6688,
                UserName = "测试本人",
                Content = "楼层回复内容",
                IsReply = true
            },
            "sp-90088",
            currentUserId: 6688,
            isFloorReply: true,
            rootParent: rootComment);

        rootComment.Replies.Add(floorReply);
        rootComment.ReplyCount = 1;
        env.Comments.Comments.Add(rootComment);
        env.Comments.HasComments = true;
        env.Comments.TotalCount = 10;

        // 1. Floor reply Cancel -> zero API call, reply remains, zero toast
        env.Dialogs.Outcome = DialogOutcome.Cancel;
        await env.Comments.DeleteCommentCommand.ExecuteAsync(floorReply);

        var replyPrompt = Assert.Single(env.Dialogs.Dialogs);
        Assert.Equal("删除回复？", replyPrompt.Title);
        Assert.Equal("删除回复", replyPrompt.Buttons[1].Content);
        Assert.Contains("danger", replyPrompt.Buttons[1].Classes);
        Assert.Empty(env.Transport.Requests);
        Assert.Contains(floorReply, rootComment.Replies);
        Assert.Equal(1, rootComment.ReplyCount);
        Assert.Empty(env.Toasts.Queued);

        // 2. Floor reply Confirm -> calls delcomment with tid, removes reply
        env.Dialogs.Outcome = DialogOutcome.Confirm;
        await env.Comments.DeleteCommentCommand.ExecuteAsync(floorReply);

        var replyReq = Assert.Single(env.Transport.Requests);
        Assert.Equal("commentsv2/delcomment", replyReq.Params["r"]);
        Assert.Equal("7002", replyReq.Params["cid"]);
        Assert.Equal("7001", replyReq.Params["tid"]);
        Assert.DoesNotContain(floorReply, rootComment.Replies);
        Assert.Equal(0, rootComment.ReplyCount);
        Assert.Single(env.Toasts.Queued);

        // 3. Top-level comment Dismiss -> zero additional API call, comment stays, count unchanged
        env.Dialogs.Outcome = DialogOutcome.Dismiss;
        await env.Comments.DeleteCommentCommand.ExecuteAsync(rootComment);

        var commentPrompt = env.Dialogs.Dialogs[^1];
        Assert.Equal("删除评论？", commentPrompt.Title);
        Assert.Equal("删除评论", commentPrompt.Buttons[1].Content);
        Assert.Single(env.Transport.Requests);
        Assert.Contains(rootComment, env.Comments.Comments);
        Assert.Equal(10, env.Comments.TotalCount);
        Assert.Single(env.Toasts.Queued);

        // 4. Top-level comment Confirm -> calls delcomment, removes comment, decrements TotalCount
        env.Dialogs.Outcome = DialogOutcome.Confirm;
        await env.Comments.DeleteCommentCommand.ExecuteAsync(rootComment);

        Assert.Equal(2, env.Transport.Requests.Count);
        var commentReq = env.Transport.Requests[^1];
        Assert.Equal("commentsv2/delcomment", commentReq.Params["r"]);
        Assert.Equal("7001", commentReq.Params["cid"]);
        Assert.False(commentReq.Params.ContainsKey("tid"));
        Assert.DoesNotContain(rootComment, env.Comments.Comments);
        Assert.False(env.Comments.HasComments);
        Assert.Equal(9, env.Comments.TotalCount);
        Assert.Equal(2, env.Toasts.Queued.Count);
    }

    private static MyPlaylistsViewModel CreateMyPlaylistsViewModel(
        RecordingTransport transport,
        ScriptedDialogManager dialogs,
        RecordingToastManager toasts)
    {
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "6688";
        session.Session.Token = "token-123";
        var userClient = new UserClient(transport, session);
        var playlistClient = new PlaylistClient(transport, session);
        var albumClient = new AlbumClient(transport);
        var cache = new UserCreatedPlaylistCacheService();
        var messenger = new WeakReferenceMessenger();

        return new MyPlaylistsViewModel(
            userClient,
            playlistClient,
            albumClient,
            null!,
            cache,
            toasts,
            dialogs,
            null!,
            null!,
            new StubNavigationService(),
            messenger,
            NullLogger<MyPlaylistsViewModel>.Instance,
            new PageLoadOptions { DeferInitialLoad = true });
    }

    private static LocalMusicLibraryViewModel CreateLocalMusicLibraryViewModel(
        ILocalMusicLibraryService library,
        ScriptedDialogManager dialogs,
        RecordingToastManager toasts)
    {
        return new LocalMusicLibraryViewModel(
            null!,
            null!,
            null!,
            library,
            null!,
            null!,
            null!,
            toasts,
            dialogs,
            NullLogger<LocalMusicLibraryViewModel>.Instance,
            new PageLoadOptions { DeferInitialLoad = true });
    }

    private static SongCommentHarness CreateSongCommentHarness()
    {
        SimpleAudioPlayer.Initialize(0);
        var root = Path.Combine(Path.GetTempPath(), $"kamusic-confirm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var storage = new CoreStorageContext(root, Path.Combine(root, "cache"));
        var transport = new RecordingTransport();
        var coordinator = new StubPlaybackCoordinator();
        var runtime = new KaMusicRuntime(new KaMusicRuntimeOptions
        {
            Storage = storage,
            Transport = transport,
            PlaybackCoordinator = coordinator,
            LoggerFactory = NullLoggerFactory.Instance,
            ClientName = "ConfirmTest"
        });
        var session = runtime.SessionManager;
        session.Session.UserId = "6688";
        session.Session.Token = "token-123";
        session.Session.Mid = "mid-test";

        var engine = new PlaybackEngine(
            coordinator,
            new StubTrackSourceRecovery(),
            runtime.QueueCacheStore,
            runtime.PlaybackHistory,
            runtime.PersonalFm,
            options: PlaybackEngineOptions.CreateGuiDefault() with { CaptureSynchronizationContext = false },
            logger: NullLogger<PlaybackEngine>.Instance);

        var toasts = new RecordingToastManager();
        var dialogs = new ScriptedDialogManager(DialogOutcome.Cancel);
        var queueManager = new PlaybackQueueManager(engine.Queue);
        var lyricsService = LyricsService.CreateWithRepository(runtime.Lyrics, NullLogger<LyricsService>.Instance);
        var favoriteService = new FavoritePlaylistService(
            runtime.Favorites,
            toasts,
            dialogs,
            new InlineUiDispatcher());
        var personalFmService = new PersonalFmService(runtime.PersonalFm);
        var visualizer = new PlaybackVisualizerService();
        var mediaSession = new StubMediaSession();

        var player = new PlayerViewModel(
            engine,
            toasts,
            NullLogger<PlayerViewModel>.Instance,
            queueManager,
            lyricsService,
            favoriteService,
            personalFmService,
            visualizer,
            mediaSession);
        player.CurrentPlayingSong = new SongItem
        {
            Name = "晴天",
            Singer = "周杰伦",
            Hash = "HASH90088",
            AlbumAudioId = 90088
        };

        var commentClient = new CommentClient(transport, session);
        var songClient = new SongClient(transport, session);
        var messenger = new WeakReferenceMessenger();
        var comments = new SongCommentViewModel(
            player,
            commentClient,
            songClient,
            session,
            toasts,
            dialogs,
            messenger,
            NullLogger<SongCommentViewModel>.Instance);

        return new SongCommentHarness(
            root,
            storage,
            runtime,
            coordinator,
            queueManager,
            personalFmService,
            player,
            comments,
            transport,
            dialogs,
            toasts);
    }

    public enum DialogOutcome
    {
        Cancel,
        Confirm,
        Dismiss,
        NotShown
    }

    private sealed class ScriptedDialogManager(DialogOutcome outcome) : IKugouDialogManager
    {
        public DialogOutcome Outcome { get; set; } = outcome;
        public List<KugouDialogBuilder> Dialogs { get; } = [];

        public event EventHandler<KugouDialogManagerEventArgs>? OnDialogShown { add { } remove { } }
        public event EventHandler<KugouDialogManagerEventArgs>? OnDialogDismissed { add { } remove { } }

        public KugouDialogBuilder CreateDialog() => new(this, builder =>
        {
            Dialogs.Add(builder);
            if (Outcome == DialogOutcome.NotShown)
                return false;

            switch (Outcome)
            {
                case DialogOutcome.Cancel:
                    builder.Buttons[0].OnClick(builder.Dialog);
                    builder.Dismissed?.Invoke(builder.Dialog);
                    break;
                case DialogOutcome.Confirm:
                    builder.Buttons[^1].OnClick(builder.Dialog);
                    builder.Dismissed?.Invoke(builder.Dialog);
                    break;
                case DialogOutcome.Dismiss:
                    builder.Dismissed?.Invoke(builder.Dialog);
                    break;
            }

            return true;
        });

        public void DismissDialog() { }
        public bool TryDismissDialog(IKugouDialog? dialog) => true;
    }

    private sealed class RecordingTransport : IKgTransport
    {
        public List<KgRequest> Requests { get; } = [];

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            Requests.Add(request);
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                status = 1,
                err_code = 0,
                errcode = 0,
                msg = "ok",
                data = new { }
            }));
        }
    }

    private sealed class RecordingToastManager : IKugouToastManager
    {
        public List<KugouToastBuilder> Queued { get; } = [];

        public KugouToastBuilder CreateToast() => new(builder =>
        {
            Queued.Add(builder);
            return new DummyToast();
        });

        public void Dismiss(IKugouToast? toast) { }

        private sealed class DummyToast : IKugouToast
        {
            public void Dismiss() { }
        }
    }

    private sealed class StubNavigationService : INavigationService
    {
        public PageViewModelBase? CurrentPage => null;
        public bool CanGoBack => false;
        public event Action<PageViewModelBase?>? CurrentPageChanged { add { } remove { } }
        public void NavigateRoot(PageViewModelBase page) { }
        public void Navigate(PageViewModelBase page) { }
        public void NavigateTransient(PageViewModelBase page) { }
        public bool GoBack() => false;
    }

    private sealed class RecordingLocalMusicLibraryService : ILocalMusicLibraryService
    {
        public List<long> DeletedPlaylistIds { get; } = [];
        public List<(long PlaylistId, long TrackId)> RemovedTracks { get; } = [];

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<LocalPlaylistSummary>> GetPlaylistsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalPlaylistSummary>>([]);
        public Task<IReadOnlyList<LocalTrackItem>> GetPlaylistTracksAsync(long playlistId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalTrackItem>>([]);
        public Task<IReadOnlyList<LocalTrackSearchResult>> SearchTracksAsync(string keyword, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalTrackSearchResult>>([]);
        public Task<IReadOnlyList<LocalTrackSearchResult>> SearchDistinctTracksAsync(string keyword, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalTrackSearchResult>>([]);
        public Task<IReadOnlyList<LocalPlaylistSummary>> GetTrackPlaylistsAsync(long trackId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalPlaylistSummary>>([]);
        public Task<LocalPlaylistSummary> CreatePlaylistAsync(string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<LocalPlaylistSummary> ImportFolderAsync(string folderPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<LocalPlaylistSummary>> ImportJellyfinLibraryAsync(
            JellyfinConnectionOptions options,
            JellyfinLibrary library,
            IProgress<JellyfinImportProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<LocalPlaylistSummary>> RefreshImportedLibrariesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task AddFilesToPlaylistAsync(long playlistId, IEnumerable<string> filePaths, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RemoveTrackFromPlaylistAsync(long playlistId, long trackId, CancellationToken cancellationToken = default)
        {
            RemovedTracks.Add((playlistId, trackId));
            return Task.CompletedTask;
        }

        public Task UpdatePlaylistAsync(long playlistId, string name, string? coverPath, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DeletePlaylistAsync(long playlistId, CancellationToken cancellationToken = default)
        {
            DeletedPlaylistIds.Add(playlistId);
            return Task.CompletedTask;
        }

        public Task SetTrackCoverAsync(long trackId, string coverPath, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<LocalPlaylistSummary>> GetManualPlaylistsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalPlaylistSummary>>([]);
        public Task AddTracksToManualPlaylistAsync(long playlistId, IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<IReadOnlyList<LocalLibrarySourceSummary>> GetSourcesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalLibrarySourceSummary>>([]);
        public Task<LocalScanResult> ImportFolderSourceAsync(string folderPath, IProgress<LocalScanProgress>? progress = null, bool forceFullRescan = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<LocalLibrarySourceSummary> ImportJellyfinSourceAsync(JellyfinConnectionOptions options, JellyfinLibrary library, IProgress<JellyfinImportProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<LocalScanResult?> RefreshSourceAsync(long sourceId, IProgress<LocalScanProgress>? localProgress = null, IProgress<JellyfinImportProgress>? jellyfinProgress = null, bool forceFullRescan = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<LocalScanResult?>(null);
        public Task<IReadOnlyList<LocalScanResult>> RefreshAllSourcesAsync(IProgress<LocalScanProgress>? localProgress = null, IProgress<JellyfinImportProgress>? jellyfinProgress = null, bool forceFullRescan = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalScanResult>>([]);
        public Task RemoveSourceAsync(long sourceId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task UpdateSourceExclusionsAsync(long sourceId, IReadOnlyList<string> excludedSubpaths, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<int> CleanMissingTracksAsync(bool includePlaylistReferences = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
        public Task<LocalLibraryStats> GetStatsAsync(LocalSourceFilter sourceFilter = LocalSourceFilter.All, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalLibraryStats(0, 0, 0, 0, 0, 0, 0, 0, 0));
        public Task<LocalLibraryOverview> GetOverviewAsync(LocalSourceFilter sourceFilter = LocalSourceFilter.All, int itemLimit = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalLibraryOverview(new LocalLibraryStats(0, 0, 0, 0, 0, 0, 0, 0, 0), [], [], [], [], [], false));
        public Task<IReadOnlyList<LocalAlbumSummary>> GetAlbumsAsync(LocalSourceFilter sourceFilter = LocalSourceFilter.All, string? keyword = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalAlbumSummary>>([]);
        public Task<IReadOnlyList<LocalTrackItem>> GetAlbumTracksAsync(string albumKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalTrackItem>>([]);
        public Task<IReadOnlyList<LocalArtistSummary>> GetArtistsAsync(LocalSourceFilter sourceFilter = LocalSourceFilter.All, bool includeAllTrackArtists = false, string? keyword = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalArtistSummary>>([]);
        public Task<LocalArtistDetail?> GetArtistDetailAsync(long artistId, LocalSourceFilter sourceFilter = LocalSourceFilter.All, CancellationToken cancellationToken = default) =>
            Task.FromResult<LocalArtistDetail?>(null);
        public Task<IReadOnlyList<LocalTrackItem>> GetTracksAsync(LocalTrackQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalTrackItem>>([]);
        public Task<LocalLibraryFacets> GetFacetsAsync(LocalSourceFilter sourceFilter = LocalSourceFilter.All, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalLibraryFacets([], [], [], []));
        public Task<IReadOnlyList<LocalFolderNode>> GetFoldersAsync(LocalFolderBrowseMode browseMode, string? parentPath = null, long? sourceId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalFolderNode>>([]);
        public Task<IReadOnlyList<LocalTrackItem>> GetFolderTracksAsync(string folderPath, bool includeSubfolders = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalTrackItem>>([]);
    }

    private sealed class StubTrackSourceRecovery : ITrackSourceRecoveryService
    {
        public Task<PlaybackSourceResult> ResolveWithRecoveryAsync(
            Track track,
            string quality,
            CancellationToken cancellationToken) =>
            Task.FromResult(PlaybackSourceResult.Failed(PlaybackSourceFailureReason.Unavailable, PlaybackSourceOrigin.KugouCatalog));
    }

    private sealed class StubPlaybackCoordinator : IPlaybackCoordinator
    {
        public DualTrackAudioPlayer Player { get; } = new();
        public Task<bool> LoadAsync(string source, string songName, float normalizationGain, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<bool> PrepareNextAsync(string source, string songName, float normalizationGain, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public void InvalidatePendingLoads() { }
        public void Dispose() => Player.Dispose();
    }

    private sealed class InlineUiDispatcher : IUiDispatcherService
    {
        public Dispatcher Dispatcher => Dispatcher.UIThread;
        public bool CheckAccess() => true;
        public void RunOrPost(Action action) => action();
        public void RunOrPost(Action action, DispatcherPriority priority) => action();
    }

    private sealed class StubMediaSession : ISystemMediaSessionService
    {
        public bool IsSupported => false;
        public void Initialize(object? platformHost, PlayerViewModel playerViewModel) { }
        public void SetPauseReason(PlaybackPauseReason reason) { }
        public Task UpdateSongAsync(SongItem? song) => Task.CompletedTask;
        public void UpdatePlaybackState(bool isPlaying) { }
        public void UpdateTimeline(double positionSeconds, double durationSeconds) { }
        public void Shutdown() { }
        public void Dispose() { }
    }

    private sealed class SongCommentHarness(
        string root,
        CoreStorageContext storage,
        KaMusicRuntime runtime,
        StubPlaybackCoordinator coordinator,
        PlaybackQueueManager queueManager,
        PersonalFmService personalFmService,
        PlayerViewModel player,
        SongCommentViewModel comments,
        RecordingTransport transport,
        ScriptedDialogManager dialogs,
        RecordingToastManager toasts) : IDisposable
    {
        public SongCommentViewModel Comments { get; } = comments;
        public RecordingTransport Transport { get; } = transport;
        public ScriptedDialogManager Dialogs { get; } = dialogs;
        public RecordingToastManager Toasts { get; } = toasts;

        public void Dispose()
        {
            Comments.Dispose();
            player.Dispose();
            queueManager.Dispose();
            personalFmService.Dispose();
            runtime.Dispose();
            coordinator.Dispose();
            storage.CloseAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
