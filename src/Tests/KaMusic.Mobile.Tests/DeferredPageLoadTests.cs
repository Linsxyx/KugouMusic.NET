using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using KaMusic.Core.Favorites;
using KaMusic.Core.Radio;

namespace KaMusic.Mobile.Tests;

public sealed class DeferredPageLoadTests : IDisposable
{
    private readonly MobileTestApp _app = Assert.IsType<MobileTestApp>(Application.Current);

    [AvaloniaFact]
    public void HomeWaitsForTheAttachedViewAndOnlyLoadsOncePerApplication()
    {
        var view = _app.CreateMainView();
        var discover = view.Shell.Discover;
        Dispatcher.UIThread.RunJobs();
        Assert.True(discover.IsLoading);
        Assert.True(discover.IsTopCardsLoading && discover.IsPlaylistsLoading && discover.IsRanksLoading);
        var window = new Window { Width = 393, Height = 852, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.False(discover.IsLoading);
            Assert.False(discover.IsTopCardsLoading || discover.IsPlaylistsLoading || discover.IsRanksLoading);
            var changes = new List<string?>();
            discover.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
            window.Content = _app.CreateMainView();
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(nameof(discover.IsLoading), changes);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AStaleStartupCallbackDoesNotLoadTheOldOrReplacementApplication()
    {
        var original = _app.EnsureRootInitialized().ShellViewModel;
        _app.OnMainViewAttached(original);
        _app.Shutdown();
        var next = _app.EnsureRootInitialized().ShellViewModel;
        Dispatcher.UIThread.RunJobs();
        Assert.True(original.Discover.IsLoading);
        Assert.True(next.Discover.IsLoading);
        _app.OnMainViewAttached(next);
        Dispatcher.UIThread.RunJobs();
        Assert.False(next.Discover.IsLoading);
    }

    [AvaloniaFact]
    public async Task RestoringTheQueueDoesNotReplaceANewSelection()
    {
        var player = _app.EnsureRootInitialized().ShellViewModel.Player;
        var cache = new PlaybackQueueCacheService(NullLogger<PlaybackQueueCacheService>.Instance);
        var previous = new SongItem { Name = "上次播放", Hash = "previous" };
        var selected = new SongItem { Name = "新选择", Hash = "selected" };
        cache.Save([previous], previous);
        try
        {
            player.PlaybackQueue.Add(selected);
            await player.RestoreCachedPlaybackQueueAsync();
            Assert.Same(selected, Assert.Single(player.PlaybackQueue));
            Assert.Null(player.CurrentPlayingSong);
        }
        finally
        {
            cache.Save([], null);
        }
    }

    [AvaloniaFact]
    public async Task RestoringTheQueueLoadsLyricsForTheRestoredSong()
    {
        var player = _app.EnsureRootInitialized().ShellViewModel.Player;
        var cache = new PlaybackQueueCacheService(NullLogger<PlaybackQueueCacheService>.Instance);
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var audioFile = Path.Combine(tempDir.FullName, "restored.mp3");
            var lyricFile = Path.Combine(tempDir.FullName, "restored.lrc");
            File.WriteAllText(audioFile, "stub");
            File.WriteAllText(lyricFile, "[00:00.00]启动恢复的首句歌词\n[00:05.00]第二句歌词");

            var restoredSong = new SongItem
            {
                Name = "恢复曲目",
                Singer = "测试歌手",
                LocalFilePath = audioFile
            };
            cache.Save([restoredSong], restoredSong);

            await player.RestoreCachedPlaybackQueueAsync();

            var deadline = Environment.TickCount64 + 3000;
            while (player.LyricLines.Count == 0 && Environment.TickCount64 < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }

            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, player.LyricLines.Count);
            Assert.Equal("启动恢复的首句歌词", player.LyricLines[0].Content);
            Assert.Equal("启动恢复的首句歌词", player.RenderLyricLines[0].Text);
            Assert.Equal("启动恢复的首句歌词", player.CurrentLyricLine?.Content);
        }
        finally
        {
            cache.Save([], null);
            try { tempDir.Delete(true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task DirectRankCardsDoNotActivateTheFullChartList()
    {
        var shell = _app.EnsureRootInitialized().ShellViewModel;
        var load = shell.Rank.LoadAllRanksCommand;
        await shell.Discover.OpenRankCardCommand.ExecuteAsync(new DiscoverRankCard { RankId = 1, Name = "热歌" });
        Assert.True(shell.Rank.IsShowingSongs);
        Assert.True(shell.Navigation.PopPage());
        Assert.Same(shell.Discover, shell.Navigation.CurrentPage);
        Assert.Null(load.ExecutionTask);

        shell.Discover.OpenRanksPageCommand.Execute(null);
        Assert.NotNull(load.ExecutionTask);
        await load.ExecutionTask;
        Assert.Null(shell.Library.LoadAllPlaylistsCommand.ExecutionTask);
        Assert.True(shell.Profile.LocalMusic.IsInitialLoading);
    }

    [AvaloniaTheory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task LibraryAndProfileShareTheFirstLocalReadButOnlyLibraryLoadsOnlinePlaylists(int tab)
    {
        var shell = _app.EnsureRootInitialized().ShellViewModel;
        var local = shell.Profile.LocalMusic;
        var online = shell.Library.LoadAllPlaylistsCommand;
        Assert.True(local.IsInitialLoading);
        Assert.Null(local.LoadLocalLibraryCommand.ExecutionTask);
        Assert.Null(online.ExecutionTask);

        shell.SelectedTabIndex = tab;
        var read = local.LoadLocalLibraryCommand.ExecutionTask;
        Assert.NotNull(read);
        await read;
        Assert.False(local.IsInitialLoading);
        Assert.Equal(tab == 2, online.ExecutionTask != null);

        shell.Profile.OpenLocalMusicCommand.Execute(null);
        Assert.Same(read, local.LoadLocalLibraryCommand.ExecutionTask);
        shell.Navigation.PopPage();
        shell.SelectedTabIndex = tab == 2 ? 3 : 2;
        Assert.Same(read, local.LoadLocalLibraryCommand.ExecutionTask);
        Assert.NotNull(online.ExecutionTask);
        await online.ExecutionTask;
    }

    [AvaloniaFact]
    public async Task DeferredLibraryInvalidatesAddToPlaylistCacheBeforeFirstVisitAndHandlesLogoutAfterwards()
    {
        var transport = new PageTransport();
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "42";
        session.Session.Token = "token";
        var user = new UserClient(transport, session);
        var messenger = new WeakReferenceMessenger();
        var cache = new UserCreatedPlaylistCacheService();
        using var library = new MyPlaylistsViewModel(user, null!, null!, null!, cache, null!, null!, null!, null!,
            null!, messenger, NullLogger<MyPlaylistsViewModel>.Instance, new PageLoadOptions { DeferInitialLoad = true });

        cache.Update([new() { Name = "旧账户" }]);
        messenger.Send(new AuthStateChangedEvent(true));
        Assert.Empty(cache.GetSnapshot());
        cache.Update([new() { Name = "已删除" }]);
        messenger.Send(new PlaylistCollectionChangedEvent(PlaylistChangeKind.Deleted));
        Assert.Empty(cache.GetSnapshot());
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(transport.Requests);

        await library.LoadAllPlaylistsCommand.ExecuteAsync(null);
        Assert.Equal("/v7/get_all_list", Assert.Single(transport.Requests));
        Assert.Equal("收藏", Assert.Single(library.Items).Name);
        Assert.Equal("收藏", Assert.Single(cache.GetSnapshot()).Name);
        session.Session.Token = "";
        messenger.Send(new AuthStateChangedEvent(false));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(library.Items);
        Assert.Empty(cache.GetSnapshot());
    }

    [AvaloniaFact]
    public async Task RankConstructorStillLoadsByDefaultAndDefersOnlyWhenRequested()
    {
        var transport = new PageTransport();
        var client = new RankClient(transport);
        var desktop = new RankViewModel(client, null!, null!, NullLogger<RankViewModel>.Instance);
        Assert.Single(desktop.RankSections);
        var mobile = new RankViewModel(client, null!, null!, NullLogger<RankViewModel>.Instance,
            new PageLoadOptions { DeferInitialLoad = true });
        Assert.Empty(mobile.RankSections);
        Assert.Equal("/ocean/v6/rank/list", Assert.Single(transport.Requests));
        await mobile.LoadAllRanksCommand.ExecuteAsync(null);
        Assert.Single(mobile.RankSections);
        Assert.Equal(2, transport.Requests.Count);
    }

    [AvaloniaFact]
    public async Task DesktopDiscoveryWaitsForNavigationAndStillLoadsRanks()
    {
        var options = new PageLoadOptions { DeferDiscoveryLoad = true };
        var transport = new PageTransport();
        var client = new RankClient(transport);
        var rank = new RankViewModel(client, null!, null!, NullLogger<RankViewModel>.Instance, options);
        var discover = new DiscoverViewModel(null!, null!, client, rank, null!, null!, null!, null!,
            new WeakReferenceMessenger(), NullLogger<DiscoverViewModel>.Instance, options);
        Assert.Empty(transport.Requests);
        Assert.True(discover.IsLoading);
        Assert.Null(discover.RefreshDiscoveryCommand.ExecutionTask);
        Assert.False(options.DeferInitialLoad);
        await rank.LoadAllRanksCommand.ExecuteAsync(null);
        Assert.Single(rank.RankSections);
        Assert.Equal("/ocean/v6/rank/list", Assert.Single(transport.Requests));
    }

    public void Dispose() => _app.Shutdown();

    private sealed class PageTransport : IKgTransport
    {
        public List<string> Requests { get; } = [];

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            Requests.Add(request.Path);
            return Task.FromResult(request.Path switch
            {
                "/v7/get_all_list" => JsonSerializer.SerializeToElement(new
                {
                    status = 1, data = new { info = new[] { new { listid = 1, name = "收藏", list_create_gid = "id" } } }
                }),
                "/ocean/v6/rank/list" => JsonSerializer.SerializeToElement(new
                {
                    status = 1, data = new { info = new[] { new { rankid = 1, rankname = "热歌", classify = 1 } } }
                }),
                _ => throw new InvalidOperationException(request.Path)
            });
        }
    }
}
