using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core.History;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     Avalonia 层向纯核心听歌历史与云同步服务的薄桥接扩展方法。
/// </summary>
public static class CoreHistoryExtensions
{
    public static void OnTrackStarted(this PlaybackHistoryService service, SongItem song) =>
        service.OnTrackStarted(song.ToTrack());

    public static void OnTrackStarted(this CloudListeningSyncService service, SongItem song) =>
        service.OnTrackStarted(song.ToTrack());

    public static CloudListeningSyncService AttachAuthStateMessenger(
        this CloudListeningSyncService service,
        IMessenger messenger)
    {
        messenger.Register<CloudListeningSyncService, AuthStateChangedEvent>(
            service,
            static (recipient, message) => recipient.NotifyAuthStateChanged(message.IsLoggedIn));
        return service;
    }
}
