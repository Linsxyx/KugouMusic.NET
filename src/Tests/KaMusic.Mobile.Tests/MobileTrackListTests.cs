using System.Collections.ObjectModel;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Mobile.Controls.Core;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MobileTrackListTests(ITestOutputHelper output)
{
    [AvaloniaFact]
    public void RecyclesRankedRowsAndScrollsHeaderActionsAndFooterTogether()
    {
        var songs = Enumerable.Range(1, 200).Select(Song).ToArray();
        var header = new Border { Height = 150 };
        var tracks = new MobileTrackList
        {
            Header = header, Songs = songs, IsRanked = true,
            PageSize = 100, LoadMoreCommand = new RelayCommand(() => { })
        };
        var tabMargin = new Thickness(16, 0, 16, 158);
        tracks.Resources["TabContentMargin"] = tabMargin;
        VelaMobileChrome.SetTrackScroll(tracks, true);
        var containers = new HashSet<Control>();
        var rows = tracks.GetControl<ItemsControl>("Rows");
        rows.ContainerPrepared += (_, e) => containers.Add(e.Container);
        using var host = new Host(tracks);
        var scroll = tracks.GetControl<ScrollViewer>("Scroller");
        var actions = tracks.GetControl<Grid>("DefaultActions");
        var more = Assert.Single(tracks.GetVisualDescendants().OfType<Button>(), b => b.Command == tracks.LoadMoreCommand);
        Assert.IsType<VirtualizingStackPanel>(rows.ItemsPanelRoot);
        Assert.Equal(new Size(393, 852), scroll.Viewport);
        Assert.Equal(tabMargin, Assert.IsType<StackPanel>(scroll.Content).Margin);
        Assert.True(actions.IsEffectivelyVisible);
        Assert.True(more.TranslatePoint(default, scroll)!.Value.Y > scroll.Viewport.Height);
        var first = CheckRows();
        Assert.Same(songs[0], first[0].DataContext);
        Assert.InRange(containers.Count, 3, 34);

        // Stand in for a completed decode. When the row is reused the old image must disappear.
        foreach (var row in first)
        {
            var song = Assert.IsType<SongItem>(row.DataContext);
            song.IsPlaying = true;
            song.Cover = "avares://KaMusic.AvaloniaCore/Assets/default_song.webp";
            Assert.Single(row.GetVisualDescendants().OfType<Image>()).Source = new DrawingImage();
            Assert.True(Assert.Single(row.GetVisualDescendants().OfType<VelaBadge>()).IsVisible);
        }

        scroll.Offset = new Vector(0, 4500);
        host.Layout();
        Assert.Equal(scroll.Offset.Y, VelaMobileChrome.GetScrollOffset(tracks));
        Assert.True(VelaMobileChrome.GetIsMinimized(tracks));
        Assert.True(header.TranslatePoint(default, scroll)!.Value.Y < 0);
        Assert.True(actions.TranslatePoint(default, scroll)!.Value.Y < 0);
        var middle = CheckRows();
        Assert.NotEmpty(middle.Intersect(first));
        foreach (var row in middle)
        {
            var image = Assert.Single(row.GetVisualDescendants().OfType<Image>());
            Assert.Null(ImageLoader.GetSource(image));
            Assert.Null(image.Source);
            Assert.False(Assert.Single(row.GetVisualDescendants().OfType<VelaBadge>()).IsVisible);
        }

        scroll.ScrollToEnd();
        host.Layout();
        var last = CheckRows();
        Assert.Same(songs[^1], last[^1].DataContext);
        Assert.NotEmpty(last.Intersect(first));
        Assert.InRange(more.TranslatePoint(new Point(0, more.Bounds.Height), scroll)!.Value.Y, 1, 852 - tabMargin.Bottom);
        tracks.ScrollToTop();
        host.Layout();
        Assert.Equal(default, scroll.Offset);
        Assert.False(VelaMobileChrome.GetIsMinimized(tracks));
        Assert.Same(songs[0], CheckRows()[0].DataContext);
        Assert.InRange(containers.Count, 3, 34);
        output.WriteLine($"Rows: first {first.Length}, middle {middle.Length}, last {last.Length}, distinct containers {containers.Count}");

        MobileSongRow[] CheckRows()
        {
            var realized = host.Rows();
            Assert.InRange(realized.Length, 3, 34);
            Assert.All(realized, row => AssertRank(tracks, row, Array.IndexOf(songs, row.DataContext)));
            return realized;
        }
    }

    [AvaloniaFact]
    public void TracksCollectionEditsLoadingAndPaginationWithoutKeepingTheOldSource()
    {
        var songs = new ObservableCollection<SongItem>();
        var tracks = new MobileTrackList
        {
            Songs = songs, IsRanked = true, EmptyTitle = "没有匹配", PageSize = 3,
            LoadMoreCommand = new RelayCommand(() => { })
        };
        using var host = new Host(tracks);
        var empty = Assert.Single(tracks.GetVisualDescendants().OfType<VelaEmptyState>());
        var more = Assert.Single(tracks.GetVisualDescendants().OfType<Button>(), b => b.Command == tracks.LoadMoreCommand);
        var play = tracks.GetControl<Grid>("DefaultActions").GetVisualDescendants().OfType<Button>().First();
        Assert.True(empty.IsEffectivelyVisible);
        Assert.Equal(tracks.EmptyTitle, empty.Title);
        Assert.False(play.IsEffectivelyEnabled);
        tracks.IsLoading = true;
        host.Layout();
        Assert.False(empty.IsEffectivelyVisible);
        Assert.Equal(3, tracks.GetVisualDescendants().OfType<VelaSkeleton>().Count(s => s.IsEffectivelyVisible));

        songs.Add(Song(1));
        songs.Add(Song(2));
        songs.Insert(0, Song(3));
        CheckSongs(songs);
        Assert.True(play.IsEffectivelyEnabled);
        Assert.True(more.IsEffectivelyVisible);
        Assert.False(more.IsEffectivelyEnabled);
        Assert.DoesNotContain(tracks.GetVisualDescendants().OfType<VelaSkeleton>(), s => s.IsEffectivelyVisible);
        tracks.IsLoading = false;
        Assert.True(more.IsEffectivelyEnabled);
        songs.Insert(1, Song(4));
        CheckSongs(songs);
        Assert.False(more.IsEffectivelyVisible);
        songs.RemoveAt(0);
        songs[1] = Song(5);
        CheckSongs(songs);
        songs.Move(2, 0);
        CheckSongs(songs);
        songs.Clear();
        CheckSongs(songs);
        Assert.True(empty.IsEffectivelyVisible);
        Assert.False(more.IsEffectivelyVisible);

        var replacement = new ObservableCollection<SongItem> { Song(6) };
        tracks.Songs = replacement;
        songs.Add(Song(7));
        replacement.Add(Song(8));
        CheckSongs(replacement);
        tracks.IsRanked = false;
        Assert.All(host.Rows(), row => Assert.False(row.GetControl<TextBlock>("Rank").IsVisible));

        void CheckSongs(IReadOnlyList<SongItem> expected)
        {
            host.Layout();
            var realized = host.Rows();
            Assert.Equal(expected.Count, realized.Length);
            for (var i = 0; i < expected.Count; i++)
            {
                Assert.Same(expected[i], realized[i].DataContext);
                AssertRank(tracks, realized[i], i);
            }
        }
    }

    [AvaloniaFact]
    public void ImmersiveAndResultsKeepTheirInsetsAndHeaderOnlyHidesTheBody()
    {
        var header = new Border { Height = 230 };
        var tracks = new MobileTrackList
        {
            Classes = { "immersive" }, Header = header, Songs = Enumerable.Range(1, 30).Select(Song).ToArray()
        };
        using var host = new Host(tracks);
        var scroll = tracks.GetControl<ScrollViewer>("Scroller");
        var body = tracks.GetControl<StackPanel>("Body");
        var rows = tracks.GetControl<ItemsControl>("Rows");
        var actions = tracks.GetControl<Grid>("DefaultActions");
        Assert.NotNull(body.Background);
        Assert.False(actions.IsEffectivelyVisible);
        Assert.Equal(new Thickness(12, 0, 8, 12), rows.Margin);
        Assert.Equal(default, Assert.IsType<StackPanel>(scroll.Content).Margin);
        Assert.InRange(host.Rows().Length, 3, 18);
        tracks.Classes.Add("header-only");
        host.Layout();
        Assert.False(body.IsEffectivelyVisible);
        Assert.True(header.IsEffectivelyVisible);
        Assert.True(scroll.Extent.Height <= scroll.Viewport.Height);

        tracks.Classes.Remove("header-only");
        tracks.Classes.Remove("immersive");
        tracks.Classes.Add("results");
        tracks.Header = null;
        host.Layout();
        Assert.True(body.IsEffectivelyVisible);
        Assert.False(actions.IsEffectivelyVisible);
        Assert.Equal(default, rows.Margin);
        Assert.Equal(default, Assert.IsType<StackPanel>(scroll.Content).Margin);
        Assert.InRange(host.Rows().Length, 3, 18);
    }

    private static SongItem Song(int number) => new() { Name = $"Song {number}", Cover = null };

    private static void AssertRank(MobileTrackList tracks, MobileSongRow row, int index)
    {
        Assert.InRange(index, 0, tracks.Songs!.Count - 1);
        Assert.Equal(index, tracks.IndexOf(row));
        var rank = row.GetControl<TextBlock>("Rank");
        Assert.True(rank.IsVisible);
        Assert.Equal((index + 1).ToString(), rank.Text);
        Assert.Equal(index < 3, rank.Classes.Contains("playing"));
    }

    private sealed class Host : IDisposable
    {
        private readonly Window _window;
        private readonly MobileTrackList _tracks;

        public Host(MobileTrackList tracks)
        {
            _tracks = tracks;
            _window = new Window { Width = 393, Height = 852, Content = tracks };
            _window.Show();
            Layout();
        }

        public MobileSongRow[] Rows() =>
            _tracks.GetVisualDescendants().OfType<MobileSongRow>().OrderBy(_tracks.IndexOf).ToArray();

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();
        }

        public void Dispose() => _window.Close();
    }
}
