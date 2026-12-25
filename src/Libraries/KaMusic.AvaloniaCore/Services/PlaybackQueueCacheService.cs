using System.Collections.Generic;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     Avalonia 播放队列缓存适配壳：委托至 <see cref="PlaybackQueueCacheStore" />。
/// </summary>
public sealed class PlaybackQueueCacheService(PlaybackQueueCacheStore store)
{
    internal PlaybackQueueCacheService(ILogger<PlaybackQueueCacheService> logger)
        : this(new PlaybackQueueCacheStore(logger: new LoggerForwarder<PlaybackQueueCacheStore>(logger)))
    {
    }
    public PlaybackQueueCacheSnapshot? Load()
    {
        var coreSnapshot = store.Load();
        if (coreSnapshot is null)
            return null;

        return new PlaybackQueueCacheSnapshot
        {
            CurrentSongKey = coreSnapshot.CurrentTrackKey,
            CurrentIndex = coreSnapshot.CurrentIndex,
            Songs = coreSnapshot.Tracks.AsValueEnumerable().Select(SongItem.FromTrack).ToList()
        };
    }

    public void Save(IReadOnlyList<SongItem> songs, SongItem? currentSong, int currentIndex = -1)
    {
        var tracks = songs.AsValueEnumerable().Select(static song => song.ToTrack()).ToArray();
        store.Save(tracks, currentSong?.ToTrack(), currentIndex);
    }

    public static string BuildSongKey(SongItem? song) =>
        PlaybackQueueCacheStore.BuildTrackKey(song?.ToTrack());
}

public sealed class PlaybackQueueCacheSnapshot
{
    public string CurrentSongKey { get; set; } = "";
    public int CurrentIndex { get; set; } = -1;
    public List<SongItem> Songs { get; set; } = new();
}
