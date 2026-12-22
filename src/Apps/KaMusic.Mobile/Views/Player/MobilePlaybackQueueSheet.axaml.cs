using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Player;

public partial class MobilePlaybackQueueSheet : UserControl
{
    public static readonly IMultiValueConverter IsSameSongInstance =
        new FuncMultiValueConverter<object?, bool>(values =>
        {
            using var e = values.GetEnumerator();
            if (!e.MoveNext() || e.Current is not SongItem item)
                return false;
            return e.MoveNext() && ReferenceEquals(item, e.Current);
        });

    public MobilePlaybackQueueSheet()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (DataContext is PlayerViewModel { CurrentPlayingSong: { } song } player)
            {
                var index = FindSongIndex(player.DisplayPlaybackQueue, song);
                if (index >= 0)
                    Queue.ScrollIntoView(index);
            }
        };
    }

    private void OnRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel { IsPersonalFmSessionActive: true } player ||
            sender is not Button { CommandParameter: SongItem song })
            return;

        // FM projects its own upcoming list. Removing only from PlaybackQueue leaves that list intact.
        e.Handled = true;
        this.FindAncestorOfType<MobileMainView>()?.Shell.DialogManager.CreateDialog()
            .WithTitle("从队列移除歌曲？")
            .WithContent($"移除《{song.DisplayTitle}》会结束私人 FM，并切换到普通播放队列。")
            .WithActionButton("取消", _ => { }, true, "ghost")
            .WithActionButton("移除", _ =>
            {
                if (!player.IsPersonalFmSessionActive || FindSongIndex(player.PlaybackQueue, song) < 0)
                    return;

                player.ClearPersonalFmSession();
                player.RemoveFromQueueCommand.Execute(song);
            }, true, "primary")
            .TryShow();
    }

    private static int FindSongIndex(IReadOnlyList<SongItem> songs, SongItem target)
    {
        for (var i = 0; i < songs.Count; i++)
        {
            if (ReferenceEquals(songs[i], target))
                return i;
        }

        for (var i = 0; i < songs.Count; i++)
        {
            if (songs[i] == target)
                return i;
        }

        return -1;
    }
}
