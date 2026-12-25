using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core.Playback;
using KaMusic.Core.Radio;
using KugouAvaloniaPlayer.Models;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    public event Action? PersonalFmStateChanged;

    public bool IsPersonalFmSessionActive => _engine.IsPersonalFmActive;
    public PersonalFmMode CurrentPersonalFmMode => _personalFmService.CurrentMode;
    public PersonalFmSongPoolId CurrentPersonalFmSongPoolId => _personalFmService.CurrentSongPoolId;

    public IReadOnlyList<SongItem> GetPersonalFmDisplaySongs(int limit = 5) =>
        _personalFmService.GetDisplaySongs(limit);

    public IReadOnlyList<SongItem> GetPersonalFmQueueSongs() =>
        _personalFmService.GetQueueSongs();

    public Task<List<SongItem>> FetchPersonalFmPreviewAsync(
        PersonalFmMode mode,
        PersonalFmSongPoolId songPoolId,
        CancellationToken cancellationToken = default) =>
        _personalFmService.FetchPreviewAsync(mode, songPoolId, cancellationToken);

    public void MarkNeteaseHeartbeatDisliked(SongItem? song) =>
        _personalFmService.MarkNeteaseHeartbeatDisliked(song);

    public Task StartPersonalFmAsync(
        IReadOnlyList<SongItem> songs,
        PersonalFmMode mode,
        PersonalFmSongPoolId songPoolId,
        SongItem? startSong = null)
    {
        return _engine.RunWithPersonalFmRequestAsync(async () =>
        {
            var request = await _personalFmService.StartAsync(songs, mode, songPoolId, startSong);
            if (request == null)
                return null;

            var contextList = request.ContextList as IList<SongItem> ?? request.ContextList.AsValueEnumerable().ToList();
            var entries = _queueManager.BuildEntriesForContext(contextList, request.Song, out var selectedEntry);
            return (selectedEntry, entries);
        });
    }

    public Task RefreshPersonalFmAsync(IReadOnlyList<SongItem> songs, PersonalFmMode mode,
        PersonalFmSongPoolId songPoolId) =>
        StartPersonalFmAsync(songs, mode, songPoolId);

    public Task<bool> DislikeCurrentPersonalFmAsync() => _engine.DislikeCurrentPersonalFmAsync();

    public Task PlayNextPersonalFmAsync(bool trackFinished = false) => _engine.PlayNextPersonalFmAsync(trackFinished);

    public Task PlayPreviousPersonalFmAsync() => _engine.PlayPreviousPersonalFmAsync();

    public void ClearPersonalFmSession() => _engine.ClearPersonalFmSession();

    public bool AddSongToPersonalFmNext(SongItem? song)
    {
        if (song is null || !IsPersonalFmSessionActive)
            return false;

        song.PlaybackSource = SongPlaybackSource.PersonalFm;
        var entry = _queueManager.GetOrCreateEntry(song);
        return _engine.AddEntryToNext(entry) != null;
    }

    private void OnPersonalFmServiceStateChanged() => RaisePersonalFmStateChanged();

    private void RaisePersonalFmStateChanged()
    {
        RunOnUiThread(() =>
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            OnPropertyChanged(nameof(IsPersonalFmSessionActive));
            OnPropertyChanged(nameof(CanReorderDisplayPlaybackQueue));
            OnPropertyChanged(nameof(CurrentPersonalFmMode));
            OnPropertyChanged(nameof(CurrentPersonalFmSongPoolId));
            PersonalFmStateChanged?.Invoke();
        });
    }
}
