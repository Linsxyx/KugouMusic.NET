using KaMusic.Cli.Models;
using KaMusic.Cli.Tui;
using KaMusic.Cli.Views;
using KuGou.Net.Abstractions.Models;
using KugouPlayer.ListeningHistory;

namespace KaMusic.Cli.Tests;

public sealed class TerminalContentFeaturesTests
{
    [Fact]
    public async Task SearchAlbumsAsync_MapsAlbumsIntoOpenablePlaylistItems()
    {
        using var test = new TerminalTestContext(respond: req =>
        {
            if (req.Path.Contains("album", StringComparison.OrdinalIgnoreCase))
            {
                return TerminalTestContext.Json("""
                {
                  "status": 1,
                  "error_code": 0,
                  "data": {
                    "total": 1,
                    "lists": [
                      {
                        "albumid": 12345,
                        "albumname": "叶惠美",
                        "singer": "周杰伦",
                        "songcount": 11,
                        "publish_time": "2003-07-31",
                        "img": "https://example.com/album.jpg"
                      }
                    ]
                  }
                }
                """);
            }

            return TerminalTestContext.Json("{\"status\":0}");
        });

        var albums = await test.Data.SearchAlbumsAsync("叶惠美");
        var album = Assert.Single(albums);
        Assert.Equal("12345", album.Id);
        Assert.Equal("叶惠美", album.Name);
        Assert.Equal(TerminalPlaylistKind.Album, album.Kind);
        Assert.Equal(11, album.Count);
        Assert.Contains("周杰伦", album.Subtitle, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSongCommentsAsync_ParsesAndDeduplicatesHotAndNormalComments()
    {
        using var test = new TerminalTestContext(respond: req =>
        {
            if (req.Path.Contains("cmt", StringComparison.OrdinalIgnoreCase) ||
                req.Path.Contains("comment", StringComparison.OrdinalIgnoreCase) ||
                req.Path.Contains("topliked", StringComparison.OrdinalIgnoreCase))
            {
                return TerminalTestContext.Json("""
                {
                  "status": 1,
                  "err_code": 0,
                  "count": 42,
                  "maxPage": 3,
                  "weight_list": [
                    {
                      "id": 1001,
                      "user_name": "乐迷A",
                      "content": "前奏一响DNA动了",
                      "addtime": "2026-01-01",
                      "like": { "count": 998 },
                      "reply_num": 12
                    }
                  ],
                  "list": [
                    {
                      "id": 1001,
                      "user_name": "乐迷A",
                      "content": "前奏一响DNA动了",
                      "addtime": "2026-01-01",
                      "like": { "count": 998 },
                      "reply_num": 12
                    },
                    {
                      "id": 1002,
                      "user_name": "乐迷B",
                      "content": "深夜单曲循环",
                      "addtime": "2026-01-02",
                      "like": { "count": 56 },
                      "reply_num": 2
                    }
                  ]
                }
                """);
            }

            return TerminalTestContext.Json("{\"status\":0}");
        });

        var song = new TerminalSongItem { Name = "晴天", Hash = "H1", MixSongId = "88888" };
        var page = await test.Data.GetSongCommentsAsync(song, MusicCommentOrder.Hot, page: 1);

        Assert.True(page.Success);
        Assert.Equal(42, page.TotalCount);
        Assert.True(page.HasMore);
        Assert.Equal(2, page.Comments.Count);
        Assert.Equal("乐迷A", page.Comments[0].UserName);
        Assert.True(page.Comments[0].IsHot);
        Assert.Equal(998, page.Comments[0].LikeCount);
        Assert.Equal("乐迷B", page.Comments[1].UserName);
    }

    [Fact]
    public async Task OnlinePlaylistCrud_GuardsAuthDefaultLikeAndMissingFileId()
    {
        using var test = new TerminalTestContext();
        var createNoAuth = await test.Data.CreateOnlinePlaylistAsync("深夜歌单");
        Assert.False(createNoAuth.Success);

        // Simulate logged-in session to test guards and API invocation.
        test.Clients.SessionManager.Session.UserId = "10001";
        test.Clients.SessionManager.Session.Token = "tok";

        var likePlaylist = new TerminalPlaylistItem
        {
            Name = "我喜欢",
            ListId = "2",
            IsDefault = 2,
            Kind = TerminalPlaylistKind.Online
        };
        var deleteLike = await test.Data.DeleteOnlinePlaylistAsync(likePlaylist);
        Assert.False(deleteLike.Success);
        Assert.Contains("我喜欢", deleteLike.Message, StringComparison.Ordinal);

        var ownedPlaylist = new TerminalPlaylistItem
        {
            Name = "工作歌单",
            ListId = "55",
            IsDefault = 0,
            Kind = TerminalPlaylistKind.Online
        };
        var missingFileId = await test.Data.RemoveSongFromOnlinePlaylistAsync(
            ownedPlaylist,
            new TerminalSongItem { Name = "Test", FileId = 0 });
        Assert.False(missingFileId.Success);
        Assert.Contains("FileId", missingFileId.Message, StringComparison.Ordinal);

        var created = await test.Data.CreateOnlinePlaylistAsync("工作歌单");
        Assert.True(created.Success);
        var deleted = await test.Data.DeleteOnlinePlaylistAsync(ownedPlaylist);
        Assert.True(deleted.Success);
        var removed = await test.Data.RemoveSongFromOnlinePlaylistAsync(
            ownedPlaylist,
            new TerminalSongItem { Name = "Test", FileId = 777 });
        Assert.True(removed.Success);
    }

    [Fact]
    public async Task HistorySnapshot_ReadsEmptyDatabaseGracefully_AndViewsRenderWithoutCrash()
    {
        using var test = new TerminalTestContext();
        var snapshot = await test.Data.GetHistorySnapshotAsync(ListeningRangeKind.Last30Days);

        Assert.Equal(ListeningRangeKind.Last30Days, snapshot.RangeKind);
        Assert.Equal(0, snapshot.Summary.Plays);
        Assert.Empty(snapshot.Timeline);

        var canvas = new Canvas();
        canvas.Reset(100, 30);
        HistoryView.Render(canvas, canvas.Bounds, snapshot, TerminalHistoryTab.Timeline, 0, true, false, Theme.Dark);
        WorkspaceViews.RenderSearchPage(
            canvas,
            canvas.Bounds,
            "周杰伦",
            TerminalSearchTab.Albums,
            [],
            [],
            [],
            [],
            0,
            true,
            false,
            new Graphics.ImageCache(() => { }),
            Theme.Dark);
        WorkspaceViews.RenderCommentModal(
            canvas,
            "晴天",
            MusicCommentOrder.Hot,
            new TerminalCommentPage
            {
                Success = true,
                TotalCount = 1,
                Comments =
                [
                    new TerminalCommentItem
                    {
                        Id = "1",
                        UserName = "测试用户",
                        Content = "这是一条很长的评论内容用于验证中文与英文混排自动折行不会越界渲染。",
                        LikeCount = 123,
                        IsHot = true
                    }
                ]
            },
            0,
            false,
            Theme.Dark);
    }
}
