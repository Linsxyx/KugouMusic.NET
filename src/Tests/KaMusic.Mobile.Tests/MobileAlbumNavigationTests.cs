using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core.Library;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Core;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Vela.Avalonia.Controls;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MobileAlbumNavigationTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_currentAlbumId")]
    private static extern ref long SingerCurrentAlbumId(SingerViewModel singer);

    [AvaloniaFact]
    public void SongMoreActions_OnlineSongWithAlbumIdShowsAlbumItemAfterSingerAndNavigates()
    {
        using var host = new Host();
        var shell = host.Shell;
        var song = new SongItem
        {
            Name = "七里香",
            Singer = "周杰伦",
            Hash = "online-album-song",
            AlbumId = "961234",
            AlbumName = "七里香",
            Singers = [new SingerLite { Id = 3520, Name = "周杰伦" }]
        };

        shell.ShowSongActionsCommand.Execute(song);
        host.Layout();

        var titles = host.Actions.Items.Select(item => item.Title).ToList();
        var singerIndex = titles.IndexOf("查看歌手");
        var albumIndex = titles.IndexOf("查看专辑");
        Assert.True(singerIndex >= 0);
        Assert.Equal(singerIndex + 1, albumIndex);
        Assert.Equal("七里香", host.Actions.Items[albumIndex].Subtitle);

        host.ClickAction("查看专辑");

        Assert.Empty(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        var albumPage = Assert.IsType<OnlineCollectionDetailViewModel>(shell.Navigation.CurrentPage);
        Assert.Equal(961234L, albumPage.ActiveAlbumId);
        Assert.Equal("七里香", albumPage.DetailTitle);
        Assert.NotNull(host.View.GetVisualDescendants().OfType<MobileCollectionDetailView>().FirstOrDefault());
    }

    [AvaloniaFact]
    public void SongMoreActions_HidesAlbumItemForLocalJellyfinAndMissingAlbumId()
    {
        using var host = new Host();
        var shell = host.Shell;

        var cases = new[]
        {
            new SongItem { Name = "无专辑", Singer = "歌手", Hash = "h1", AlbumId = "" },
            new SongItem { Name = "零专辑", Singer = "歌手", Hash = "h2", AlbumId = "0" },
            new SongItem { Name = "本地歌", Singer = "歌手", AlbumId = "999", AlbumName = "本地专辑", LocalFilePath = "/music/a.flac" },
            new SongItem
            {
                Name = "Jellyfin歌",
                Singer = "歌手",
                AlbumId = "999",
                AlbumName = "JF专辑",
                LocalTrackId = 10,
                LocalSourceType = LocalMusicLibraryService.SourceTypeJellyfin
            }
        };

        foreach (var song in cases)
        {
            shell.ShowSongActionsCommand.Execute(song);
            host.Layout();

            Assert.DoesNotContain(host.Actions.Items, item => item.Title == "查看专辑");
            host.CloseActions();
        }
    }

    [AvaloniaFact]
    public void SongMoreActions_HidesAlbumItemWhenAlreadyInsideSameAlbum()
    {
        using var host = new Host();
        var shell = host.Shell;

        var sameAlbumSong = new SongItem
        {
            Name = "借口",
            Singer = "周杰伦",
            Hash = "h-same",
            AlbumId = "961234",
            AlbumName = "七里香"
        };
        var otherAlbumSong = new SongItem
        {
            Name = "夜曲",
            Singer = "周杰伦",
            Hash = "h-other",
            AlbumId = "961999",
            AlbumName = "十一月的萧邦"
        };

        // 1. 直接处于 OnlineCollectionDetailViewModel 同专辑页
        shell.SongInteractions.NavigateToAlbum(sameAlbumSong);
        host.Layout();
        Assert.IsType<OnlineCollectionDetailViewModel>(shell.Navigation.CurrentPage);

        shell.ShowSongActionsCommand.Execute(sameAlbumSong);
        host.Layout();
        Assert.DoesNotContain(host.Actions.Items, item => item.Title == "查看专辑");
        host.CloseActions();

        shell.ShowSongActionsCommand.Execute(otherAlbumSong);
        host.Layout();
        Assert.Contains(host.Actions.Items, item => item.Title == "查看专辑");
        host.CloseActions();

        // 2. 处于 PlaylistPage 包装的 SingerViewModel 专辑详情页
        Assert.True(shell.Navigation.PopPage());
        host.Layout();

        shell.SongInteractions.NavigateToSinger(new SingerLite { Id = 3520, Name = "周杰伦" });
        host.Layout();
        var singerPage = Assert.IsType<SingerViewModel>(shell.Navigation.CurrentPage);
        SingerCurrentAlbumId(singerPage) = 961234L;
        singerPage.AlbumDetailTitle = "七里香";
        singerPage.IsAlbumDetailVisible = true;
        host.Layout();

        var activeAlbumPage = Assert.IsAssignableFrom<IActiveAlbumPage>(shell.Navigation.CurrentPage);
        Assert.Equal(961234L, activeAlbumPage.ActiveAlbumId);

        shell.ShowSongActionsCommand.Execute(sameAlbumSong);
        host.Layout();
        Assert.DoesNotContain(host.Actions.Items, item => item.Title == "查看专辑");
        host.CloseActions();

        shell.ShowSongActionsCommand.Execute(otherAlbumSong);
        host.Layout();
        Assert.Contains(host.Actions.Items, item => item.Title == "查看专辑");
        host.CloseActions();
    }

    [AvaloniaFact]
    public async Task MobileCollectionDetailView_RefreshesHeaderWhenAlbumMetadataHydrates()
    {
        using var host = new Host();
        var shell = host.Shell;
        var detailGate = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new StubTransport(request =>
        {
            if (request.Path == "/kmr/v2/albums")
                return detailGate.Task;

            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                status = 1,
                error_code = 0,
                data = new { total = 0, songs = Array.Empty<object>() }
            }));
        });

        using var albumVm = OnlineCollectionDetailViewModel.CreateForAlbum(
            new SearchAlbumItem
            {
                AlbumId = 777001,
                Name = "占位专辑名",
                SingerName = "初始歌手",
                Cover = null
            },
            new PlaylistClient(transport, new KgSessionManager(new CookieContainer())),
            new AlbumClient(transport),
            shell.Navigation,
            new WeakReferenceMessenger(),
            shell.ToastManager,
            NullLogger<OnlineCollectionDetailViewModel>.Instance);

        shell.Navigation.NavigateTransient(albumVm);
        host.Layout();

        var detailView = Assert.Single(host.View.GetVisualDescendants().OfType<MobileCollectionDetailView>());
        var detailModel = Assert.IsType<MobilePlaylistDetail>(detailView.FindControl<Grid>("Detail")!.DataContext);
        Assert.Equal("占位专辑名", detailModel.Title);
        Assert.Equal("初始歌手", detailModel.Subtitle);

        detailGate.SetResult(JsonSerializer.SerializeToElement(new
        {
            status = 1,
            error_code = 0,
            data = new[]
            {
                new
                {
                    album_id = 777001L,
                    album_name = "范特西",
                    author_name = "周杰伦",
                    publish_date = "2001-09-14 00:00:00",
                    sizable_cover = "https://imge.kugou.com/{size}/fantasy.jpg",
                    authors = new[] { new { author_id = 3520L, author_name = "周杰伦" } }
                }
            }
        }));

        await albumVm.AlbumMetadataHydrationTask!;
        host.Layout();

        Assert.Equal("范特西", detailModel.Title);
        Assert.Equal("周杰伦 · 2001-09-14", detailModel.Subtitle);
        Assert.Equal("https://imge.kugou.com/400/fantasy.jpg", detailModel.Artwork);
    }

    private sealed class StubTransport(Func<KgRequest, Task<JsonElement>> handler) : IKgTransport
    {
        public Task<JsonElement> SendAsync(KgRequest request) => handler(request);
    }

    private sealed class Host : IDisposable
    {
        private readonly MobileTestApp _app = Assert.IsType<MobileTestApp>(Application.Current);
        public Window Window { get; } = new() { Width = 393, Height = 852 };
        public MobileMainView View { get; }
        public MobileShellViewModel Shell => View.Shell;
        public VelaActionSheet Actions => Assert.Single(View.GetVisualDescendants().OfType<VelaActionSheet>());

        public Host()
        {
            View = _app.CreateMainView();
            VelaSafeArea.SetSimulatedInsets(View, new Thickness(0, 59, 0, 34));
            Window.Content = View;
            Window.Show();
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        public void Click(Control control)
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Layout();
        }

        public void ClickAction(string title)
        {
            var sheet = Actions;
            var label = Assert.Single(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == title);
            Click(label.FindAncestorOfType<Button>()!);
        }

        public void CloseActions()
        {
            Shell.ActionSheets.Close();
            Layout();
        }

        public void Dispose()
        {
            Window.Close();
            _app.Shutdown();
        }
    }
}
