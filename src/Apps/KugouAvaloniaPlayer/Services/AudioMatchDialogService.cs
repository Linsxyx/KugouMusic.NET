using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Controls;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using SimpleAudio.Capture;

namespace KugouAvaloniaPlayer.Services;

public sealed class AudioMatchDialogService(
    IKugouDialogManager dialogManager,
    IUiDispatcherService uiDispatcher,
    SystemAudioCapture audioCapture,
    SongClient songClient,
    IPlaybackCommands playbackCommands,
    SearchViewModel searchViewModel,
    ILogger<AudioMatchDialogService> logger) : IAudioMatchDialogService
{
    public void ShowAudioMatchDialog()
    {
        uiDispatcher.RunOrPost(() =>
        {
            AudioMatchDialogViewModel? viewModel = null;
            viewModel = new AudioMatchDialogViewModel(
                audioCapture,
                songClient,
                playbackCommands,
                searchViewModel,
                () =>
                {
                    viewModel?.Dispose();
                    dialogManager.DismissDialog();
                },
                logger);

            var dialog = new AudioMatchDialog { DataContext = viewModel };
            dialogManager.CreateDialog()
                .WithContent(dialog)
                .TryShow();

            // 打开弹窗后自动开始聆听识别
            _ = viewModel.StartRecognizeAsync();
        });
    }
}
