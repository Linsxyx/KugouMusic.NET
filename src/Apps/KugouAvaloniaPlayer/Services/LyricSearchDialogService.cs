using System.Threading.Tasks;
using KaMusic.Core.Lyrics;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Services;

public sealed class LyricSearchDialogService(
    IKugouDialogManager dialogManager,
    IUiDispatcherService uiDispatcher,
    LyricsService lyricsService) : ILyricSearchDialogService
{
    public Task<LyricSearchSelectionResult?> SearchAndSelectAsync(
        SongItem song,
        OnlineLyricCandidate? currentSelection)
    {
        var tcs = new TaskCompletionSource<LyricSearchSelectionResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void ShowDialog()
        {
            var viewModel = new LyricSearchDialogViewModel(
                song,
                lyricsService,
                currentSelection,
                result =>
                {
                    tcs.TrySetResult(result);
                    dialogManager.DismissDialog();
                },
                () =>
                {
                    tcs.TrySetResult(null);
                    dialogManager.DismissDialog();
                });

            var shown = dialogManager.CreateDialog()
                .WithContent(new LyricSearchDialog { DataContext = viewModel })
                .OnDismissed(_ =>
                {
                    viewModel.Dispose();
                    tcs.TrySetResult(null);
                })
                .TryShow();

            if (shown)
            {
                viewModel.StartInitialLoad();
            }
            else
            {
                viewModel.Dispose();
                tcs.TrySetResult(null);
            }
        }

        uiDispatcher.RunOrPost(ShowDialog);
        return tcs.Task;
    }
}
