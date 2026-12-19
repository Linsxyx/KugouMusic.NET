using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KaMusic.Mobile.Views.Player;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MobileSingerSelectionTests
{
    [Fact]
    public void ResolveSingers_PreservesAllStructuredSingersInOrder()
    {
        var song = new SongItem
        {
            Name = "珊瑚海",
            Singer = "周杰伦、梁心颐",
            Singers =
            [
                new SingerLite { Id = 3520, Name = "周杰伦" },
                new SingerLite { Id = 1234, Name = "梁心颐" }
            ]
        };

        var resolved = MobileSongInteractionService.ResolveSingers(song);

        Assert.Collection(resolved,
            first =>
            {
                Assert.Equal(3520, first.Id);
                Assert.Equal("周杰伦", first.Name);
            },
            second =>
            {
                Assert.Equal(1234, second.Id);
                Assert.Equal("梁心颐", second.Name);
            });
    }

    [Fact]
    public void ResolveSingers_SupplementsMissingSingersFromDisplayTextWhilePreservingKnownIds()
    {
        var firstKnown = new SongItem
        {
            Name = "星降る海",
            Singer = "aqu3ra、早見沙織",
            Singers = [new SingerLite { Id = 1001, Name = "aqu3ra" }]
        };
        var secondKnown = new SongItem
        {
            Name = "星降る海",
            Singer = "aqu3ra、早見沙織",
            Singers = [new SingerLite { Id = 1002, Name = "早見沙織" }]
        };

        Assert.Collection(MobileSongInteractionService.ResolveSingers(firstKnown),
            first =>
            {
                Assert.Equal(1001, first.Id);
                Assert.Equal("aqu3ra", first.Name);
            },
            second =>
            {
                Assert.Equal(-1, second.Id);
                Assert.Equal("早見沙織", second.Name);
            });

        Assert.Collection(MobileSongInteractionService.ResolveSingers(secondKnown),
            first =>
            {
                Assert.Equal(-1, first.Id);
                Assert.Equal("aqu3ra", first.Name);
            },
            second =>
            {
                Assert.Equal(1002, second.Id);
                Assert.Equal("早見沙織", second.Name);
            });
    }

    [Fact]
    public void ResolveSingers_SplitsUnsplitTextWhenStructuredListIsEmptyOrUnlinked()
    {
        var emptyStructured = new SongItem
        {
            Name = "千里之外",
            Singer = "周杰伦、费玉清",
            Singers = []
        };
        var unlinkedCombined = new SongItem
        {
            Name = "千里之外",
            Singer = "周杰伦、费玉清",
            Singers = [new SingerLite { Id = 0, Name = "周杰伦、费玉清" }]
        };
        var featured = new SongItem
        {
            Name = "Collab",
            Singer = "Artist A (feat. Artist B & Artist C)",
            Singers = [new SingerLite { Id = 77, Name = "Artist A" }]
        };

        Assert.Equal(["周杰伦", "费玉清"],
            MobileSongInteractionService.ResolveSingers(emptyStructured).Select(s => s.Name));
        Assert.Equal(["周杰伦", "费玉清"],
            MobileSongInteractionService.ResolveSingers(unlinkedCombined).Select(s => s.Name));
        Assert.Collection(MobileSongInteractionService.ResolveSingers(featured),
            a =>
            {
                Assert.Equal(77, a.Id);
                Assert.Equal("Artist A", a.Name);
            },
            b =>
            {
                Assert.Equal(-1, b.Id);
                Assert.Equal("Artist B", b.Name);
            },
            c =>
            {
                Assert.Equal(-1, c.Id);
                Assert.Equal("Artist C", c.Name);
            });
    }

    [Fact]
    public void ResolveSingers_DoesNotSplitVerifiedStructuredSingerContainingSeparatorsOrAlias()
    {
        var ampersandDuo = new SongItem
        {
            Name = "The Sound of Silence",
            Singer = "Simon & Garfunkel",
            Singers = [new SingerLite { Id = 999, Name = "Simon & Garfunkel" }]
        };
        var duoWithGuest = new SongItem
        {
            Name = "Live",
            Singer = "Simon & Garfunkel、Art Garfunkel",
            Singers = [new SingerLite { Id = 999, Name = "Simon & Garfunkel" }]
        };
        var aliasText = new SongItem
        {
            Name = "七里香",
            Singer = "周杰伦 (Jay Chou)",
            Singers = [new SingerLite { Id = 3520, Name = "周杰伦" }]
        };
        var alternateName = new SongItem
        {
            Name = "七里香",
            Singer = "Jay Chou",
            Singers = [new SingerLite { Id = 3520, Name = "周杰伦" }]
        };
        var boundarySafety = new SongItem
        {
            Name = "Duet",
            Singer = "Lisa、Li",
            Singers = [new SingerLite { Id = 55, Name = "Li" }]
        };
        var placeholder = new SongItem
        {
            Name = "未知曲目",
            Singer = "未知歌手",
            Singers = []
        };

        var singleDuo = Assert.Single(MobileSongInteractionService.ResolveSingers(ampersandDuo));
        Assert.Equal(999, singleDuo.Id);
        Assert.Equal("Simon & Garfunkel", singleDuo.Name);

        Assert.Collection(MobileSongInteractionService.ResolveSingers(duoWithGuest),
            first =>
            {
                Assert.Equal(999, first.Id);
                Assert.Equal("Simon & Garfunkel", first.Name);
            },
            second =>
            {
                Assert.Equal(-1, second.Id);
                Assert.Equal("Art Garfunkel", second.Name);
            });

        Assert.Equal("周杰伦", Assert.Single(MobileSongInteractionService.ResolveSingers(aliasText)).Name);
        Assert.Equal("周杰伦", Assert.Single(MobileSongInteractionService.ResolveSingers(alternateName)).Name);
        Assert.Collection(MobileSongInteractionService.ResolveSingers(boundarySafety),
            first =>
            {
                Assert.Equal(-1, first.Id);
                Assert.Equal("Lisa", first.Name);
            },
            second =>
            {
                Assert.Equal(55, second.Id);
                Assert.Equal("Li", second.Name);
            });
        Assert.Empty(MobileSongInteractionService.ResolveSingers(placeholder));
    }

    [Fact]
    public void SingerLite_AllowsNullAvatarWithoutThrowing()
    {
        var singer = JsonSerializer.Deserialize<SingerLite>("""{"id":101,"name":"歌手甲","avatar":null}""");
        Assert.NotNull(singer);
        Assert.Equal(101, singer!.Id);
        Assert.Equal("歌手甲", singer.Name);
        Assert.Equal("", singer.SingerPic);
    }

    [AvaloniaFact]
    public void SongMoreActions_MultiSingerOpensPickerAndNavigatesToChosenSecondSinger()
    {
        using var host = new Host();
        var shell = host.Shell;
        var song = new SongItem
        {
            Name = "珊瑚海",
            Singer = "周杰伦、梁心颐",
            Hash = "duet-more",
            Singers =
            [
                new SingerLite { Id = 3520, Name = "周杰伦" },
                new SingerLite { Id = 1234, Name = "梁心颐" }
            ]
        };

        shell.ShowSongActionsCommand.Execute(song);
        host.Layout();

        var actionsSheet = host.Actions;
        Assert.Equal(5, actionsSheet.Items.Count);
        host.ClickAction("查看歌手");

        var pickerSheet = host.Actions;
        Assert.Equal(["周杰伦", "梁心颐"], pickerSheet.Items.Select(item => item.Title));
        Assert.IsNotType<SingerViewModel>(shell.Navigation.CurrentPage);

        host.ClickAction("梁心颐");

        Assert.Empty(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        var singerPage = Assert.IsType<SingerViewModel>(shell.Navigation.CurrentPage);
        Assert.Equal("梁心颐", singerPage.SingerName);
    }

    [AvaloniaFact]
    public void SongMoreActions_SingleSingerNavigatesDirectlyWithoutExtraPicker()
    {
        using var host = new Host();
        var shell = host.Shell;
        var song = new SongItem
        {
            Name = "晴天",
            Singer = "周杰伦",
            Hash = "solo-more",
            Singers = [new SingerLite { Id = 3520, Name = "周杰伦" }]
        };

        shell.ShowSongActionsCommand.Execute(song);
        host.Layout();

        host.ClickAction("查看歌手");

        Assert.Empty(host.View.GetVisualDescendants().OfType<VelaActionSheet>());
        var singerPage = Assert.IsType<SingerViewModel>(shell.Navigation.CurrentPage);
        Assert.Equal("周杰伦", singerPage.SingerName);
    }

    [AvaloniaFact]
    public void NowPlaying_ClickingSingerOrMoreWithMultipleSingersNavigatesToChosenSinger()
    {
        using var host = new Host();
        var shell = host.Shell;
        var song = new SongItem
        {
            Name = "珊瑚海",
            Singer = "周杰伦、梁心颐",
            Hash = "duet-player",
            Cover = null,
            Singers =
            [
                new SingerLite { Id = 3520, Name = "周杰伦" },
                new SingerLite { Id = 1234, Name = "梁心颐" }
            ]
        };

        shell.Player.CurrentPlayingSong = song;
        host.Layout();
        host.Sheet.Expand();
        host.Layout();

        var expanded = host.Expanded;
        host.Click(expanded.FindControl<Button>("Singer")!);

        Assert.Equal(["周杰伦", "梁心颐"], host.Actions.Items.Select(item => item.Title));
        host.ClickAction("梁心颐");

        Assert.False(shell.IsNowPlayingExpanded);
        var singerPage = Assert.IsType<SingerViewModel>(shell.Navigation.CurrentPage);
        Assert.Equal("梁心颐", singerPage.SingerName);

        // Re-expand player and verify the top-right More ("...") menu also opens the singer picker.
        shell.Navigation.PopPage();
        host.Layout();
        host.Sheet.Expand();
        host.Layout();

        var more = Assert.Single(expanded.GetVisualDescendants().OfType<Button>(),
            b => b.Command == shell.ShowSongActionsCommand);
        host.Click(more);
        host.ClickAction("查看歌手");
        Assert.Equal(["周杰伦", "梁心颐"], host.Actions.Items.Select(item => item.Title));
        host.ClickAction("梁心颐");

        Assert.False(shell.IsNowPlayingExpanded);
        var secondVisit = Assert.IsType<SingerViewModel>(shell.Navigation.CurrentPage);
        Assert.Equal("梁心颐", secondVisit.SingerName);
    }

    [AvaloniaFact]
    public void NowPlaying_ClickingSingerWithPartialStructuredSingersShowsAllSingersInPicker()
    {
        using var host = new Host();
        var shell = host.Shell;
        var partialSong = new SongItem
        {
            Name = "星降る海",
            Singer = "aqu3ra、早見沙織",
            Hash = "partial-duet",
            Cover = null,
            Singers = [new SingerLite { Id = 1001, Name = "aqu3ra" }]
        };

        shell.Player.CurrentPlayingSong = partialSong;
        host.Layout();
        host.Sheet.Expand();
        host.Layout();

        host.Click(host.Expanded.FindControl<Button>("Singer")!);

        Assert.Equal(["aqu3ra", "早見沙織"], host.Actions.Items.Select(item => item.Title));
        Assert.IsNotType<SingerViewModel>(shell.Navigation.CurrentPage);
        Assert.True(shell.IsNowPlayingExpanded);

        host.CloseActions();

        var unlinkedSong = new SongItem
        {
            Name = "千里之外",
            Singer = "周杰伦、费玉清",
            Hash = "empty-singers-duet",
            Cover = null,
            Singers = []
        };
        shell.Player.CurrentPlayingSong = unlinkedSong;
        host.Layout();

        host.Click(host.Expanded.FindControl<Button>("Singer")!);
        Assert.Equal(["周杰伦", "费玉清"], host.Actions.Items.Select(item => item.Title));
        Assert.IsNotType<SingerViewModel>(shell.Navigation.CurrentPage);
    }

    [AvaloniaFact]
    public void SingerPicker_ManySingersStaysWithinViewportAndRemainsSelectable()
    {
        using var host = new Host();
        var shell = host.Shell;
        var manySingers = Enumerable.Range(1, 20)
            .Select(i => new SingerLite { Id = 1000 + i, Name = $"歌手 {i}" })
            .ToList();
        var song = new SongItem
        {
            Name = "群星合唱",
            Singer = string.Join("、", manySingers.Select(s => s.Name)),
            Hash = "many-singers",
            Singers = manySingers
        };

        shell.ShowSongActionsCommand.Execute(song);
        host.Layout();
        host.ClickAction("查看歌手");

        var sheet = host.Actions;
        var scroller = sheet.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var lastLabel = Assert.Single(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "歌手 20");
        var lastButton = lastLabel.FindAncestorOfType<Button>()!;
        var lastBottom = lastButton.TranslatePoint(new Point(0, lastButton.Bounds.Height), host.Window)!.Value.Y;
        Assert.True(scroller is not null || lastBottom <= host.Window.Bounds.Height,
            $"ActionSheet with 20 singers clipped last singer without ScrollViewer: hasScroller={scroller is not null}, lastBottom={lastBottom}, windowHeight={host.Window.Bounds.Height}");
    }

    private sealed class Host : IDisposable
    {
        private readonly MobileTestApp _app = Assert.IsType<MobileTestApp>(Application.Current);
        public Window Window { get; } = new() { Width = 393, Height = 852 };
        public MobileMainView View { get; }
        public MobileShellViewModel Shell => View.Shell;
        public VelaExpandableSheet Sheet => Assert.IsType<VelaExpandableSheet>(View.FindControl<VelaExpandableSheet>("PlayerSheet"));
        public MobileNowPlayingView Expanded => Assert.IsType<MobileNowPlayingView>(Sheet.ExpandedContent);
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
