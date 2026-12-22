using System.Collections.Generic;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     Avalonia 播放队列缓存适配壳：委托至零 UI 实例化 <see cref="PlaybackQueueCacheStore" />。
/// </summary>
public sealed class PlaybackQueueCacheService(PlaybackQueueCacheStore store)
{
    internal PlaybackQueueCacheService(ILogger<PlaybackQueueCacheService> logger)
        : this(new PlaybackQueueCacheStore())
    {
        _ = logger;
    }
    public PlaybackQueueCacheSnapshot? Load()
    {
        var coreSnapshot = store.Load();
        if (coreSnapshot is null)
            return null;

        return new PlaybackQueueCacheSnapshot
        {
            CurrentSongKey = coreSnapshot.CurrentTrackKey,
            Songs = coreSnapshot.Tracks.AsValueEnumerable().Select(SongItem.FromTrack).ToList()
        };
    }

    public void Save(IReadOnlyList<SongItem> songs, SongItem? currentSong)
    {
        var tracks = songs.AsValueEnumerable().Select(static song => song.ToTrack()).ToArray();
        store.Save(tracks, currentSong?.ToTrack());
    }

    public static string BuildSongKey(SongItem? song) =>
        PlaybackQueueCacheStore.BuildTrackKey(song?.ToTrack());
}

public sealed class PlaybackQueueCacheSnapshot
{
    public string CurrentSongKey { get; set; } = "";
    public List<SongItem> Songs { get; set; } = new();
}
