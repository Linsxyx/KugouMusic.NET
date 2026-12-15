using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.ViewModels;
using Xunit;

namespace KaMusic.Mobile.Tests;

// A local source passes resolution without a login. Observe the real queue at
// selection, before the headless audio backend can reject the test file.
internal sealed class PlaybackProbe : IDisposable
{
    private readonly FileStream _source = File.Create(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
        4096, FileOptions.DeleteOnClose);

    public SongItem Song { get; }

    public PlaybackProbe() => Song = new SongItem
    {
        Name = "海岸", Singer = "测试歌手", Hash = "selected", LocalFilePath = _source.Name
    };

    public async Task AssertSelectionAsync(PlayerViewModel player, IReadOnlyList<SongItem> expected,
        Button button, Action<Button> tap, bool preserveQueue = false)
    {
        SongItem? selected = null;
        SongItem[]? queue = null;
        var changed = false;
        void OnQueueChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (queue is null)
                changed = true;
        }
        void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(player.CurrentPlayingSong) || queue is not null)
                return;
            selected = player.CurrentPlayingSong;
            queue = player.PlaybackQueue.ToArray();
        }

        player.PlaybackQueue.CollectionChanged += OnQueueChanged;
        player.PropertyChanged += OnPlayerChanged;
        try
        {
            var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(button.Command);
            tap(button);
            Assert.NotNull(command.ExecutionTask);
            await command.ExecutionTask;
            Assert.Same(Song, selected);
            Assert.Equal(expected, queue);
            Assert.Equal(!preserveQueue, changed);
        }
        finally
        {
            player.PropertyChanged -= OnPlayerChanged;
            player.PlaybackQueue.CollectionChanged -= OnQueueChanged;
        }
    }

    public void Dispose() => _source.Dispose();
}
