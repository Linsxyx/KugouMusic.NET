using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Player;

public partial class MobilePlaybackQueueSheet : UserControl
{
    public MobilePlaybackQueueSheet()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (DataContext is PlayerViewModel { CurrentPlayingSong: { } song } player &&
                player.DisplayPlaybackQueue.Contains(song))
                Queue.ScrollIntoView(song);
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
                if (!player.IsPersonalFmSessionActive || !player.PlaybackQueue.Contains(song))
                    return;

                player.ClearPersonalFmSession();
                player.RemoveFromQueueCommand.Execute(song);
            }, true, "primary")
            .TryShow();
    }
}
