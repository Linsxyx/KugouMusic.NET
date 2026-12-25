using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Views.Player;

public partial class MobilePlaybackQueueSheet : UserControl
{
    private static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(5);

    private readonly DispatcherTimer _undoBannerTimer = new() { Interval = UndoWindow };
    private UndoClearState? _activeUndo;
    private bool _confirmingClear;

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
        _undoBannerTimer.Tick += (_, _) => HideUndoBanner();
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

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _undoBannerTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private async void OnClearQueueClick(object? sender, RoutedEventArgs e)
    {
        if (_confirmingClear || DataContext is not PlayerViewModel { HasDisplayPlaybackQueue: true } player)
            return;

        var mainView = this.FindAncestorOfType<MobileMainView>();
        var shell = mainView?.Shell;
        var count = player.DisplayPlaybackQueueCount;
        var description = $"确定清空当前 {count} 首歌曲吗？清空后可在 5 秒内撤回。";

        _confirmingClear = true;
        try
        {
            bool confirmed;
            if (this.FindAncestorOfType<VelaDialogHost>() is { } dialogHost)
            {
                confirmed = await dialogHost.ShowConfirmAsync(new VelaConfirmDialogOptions
                {
                    Title = "清空播放队列？",
                    Description = description,
                    ConfirmText = "清空",
                    CancelText = "取消",
                    IsDestructive = true,
                    MaxWidth = 380
                });
            }
            else if (shell is not null)
            {
                confirmed = await ShowFallbackConfirmAsync(shell, description);
            }
            else
            {
                return;
            }

            if (confirmed && player.HasDisplayPlaybackQueue)
                ExecuteClearWithUndo(player, shell);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "清空播放队列失败");
        }
        finally
        {
            _confirmingClear = false;
        }
    }

    private static Task<bool> ShowFallbackConfirmAsync(MobileShellViewModel shell, string description)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = shell.DialogManager.CreateDialog()
            .WithTitle("清空播放队列？")
            .WithContent(description)
            .WithActionButton("取消", _ => tcs.TrySetResult(false), true, "ghost")
            .WithActionButton("清空", _ => tcs.TrySetResult(true), true, "primary")
            .OnDismissed(_ => tcs.TrySetResult(false))
            .TryShow();
        if (!shown)
            tcs.TrySetResult(false);
        return tcs.Task;
    }

    private void ExecuteClearWithUndo(PlayerViewModel player, MobileShellViewModel? shell)
    {
        var snapshot = player.CaptureClearQueueUndoSnapshot();
        player.ClearQueue();
        if (snapshot is null || snapshot.IsEmpty)
            return;

        _activeUndo?.DismissToast();
        var undoState = new UndoClearState(player, snapshot);
        _activeUndo = undoState;

        UndoClearText.Text = $"已清空 {snapshot.ItemCount} 首歌曲";
        UndoClearBanner.IsVisible = true;
        _undoBannerTimer.Stop();
        _undoBannerTimer.Start();

        if (shell is not null)
        {
            undoState.Toast = shell.ToastManager.CreateToast()
                .OfType(NotificationType.Information)
                .WithTitle($"已清空 {snapshot.ItemCount} 首歌曲")
                .WithActionButton("撤回", toast => { _ = PerformUndoAsync(undoState); }, dismissOnClick: true)
                .Dismiss().After(UndoWindow)
                .Queue();
        }
    }

    private async void OnUndoClearClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_activeUndo is { } undoState)
                await PerformUndoAsync(undoState);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "撤回清空播放队列失败");
            HideUndoBanner();
        }
    }

    private async Task PerformUndoAsync(UndoClearState undoState)
    {
        var snapshot = undoState.TryClaimSnapshot();
        if (snapshot is null)
            return;

        try
        {
            HideUndoBanner();
            undoState.DismissToast();
            await undoState.Player.RestoreQueueSnapshotAsync(snapshot, resumePlayback: snapshot.EngineSnapshot.WasPlaying);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "恢复已清空的播放队列失败");
        }
        finally
        {
            if (ReferenceEquals(_activeUndo, undoState))
                _activeUndo = null;
        }
    }

    private void HideUndoBanner()
    {
        _undoBannerTimer.Stop();
        UndoClearBanner.IsVisible = false;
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

    private sealed class UndoClearState(PlayerViewModel player, PlaybackQueueUndoSnapshot snapshot)
    {
        private PlaybackQueueUndoSnapshot? _snapshot = snapshot;

        public PlayerViewModel Player { get; } = player;
        public IKugouToast? Toast { get; set; }

        public PlaybackQueueUndoSnapshot? TryClaimSnapshot() => Interlocked.Exchange(ref _snapshot, null);

        public void DismissToast()
        {
            var toast = Toast;
            Toast = null;
            toast?.Dismiss();
        }
    }
}
