using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Contracts;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.ViewModels;

/// <summary>
///     安全清空队列的撤回快照：保留核心队列快照与 UI 槽位对象映射，支持零闪烁无损恢复。
/// </summary>
public sealed record PlaybackQueueUndoSnapshot(
    PlaybackEngineQueueSnapshot EngineSnapshot,
    IReadOnlyDictionary<Guid, SongItem> SongItemsByEntryId,
    int ItemCount)
{
    public bool IsEmpty => EngineSnapshot.IsEmpty;
}

public partial class PlayerViewModel
{
    public bool CanReorderDisplayPlaybackQueue => !IsPersonalFmSessionActive && DisplayPlaybackQueue.Count > 1;

    private void OnPlaybackQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsPersonalFmSessionActive)
            return;

        if (e.Action == NotifyCollectionChangedAction.Move &&
            e.OldStartingIndex >= 0 &&
            e.NewStartingIndex >= 0 &&
            e.OldItems?.Count == 1)
        {
            SyncDisplayPlaybackQueueMove(e.OldStartingIndex, e.NewStartingIndex);
            SchedulePlaybackQueueCacheSave();
            return;
        }

        SyncDisplayPlaybackQueue();
        SchedulePlaybackQueueCacheSave();
    }

    private void SyncDisplayPlaybackQueueMove(int oldIndex, int newIndex)
    {
        RunOnUiThread(() =>
        {
            if (IsPersonalFmSessionActive ||
                DisplayPlaybackQueue.Count != _queueManager.PlaybackQueue.Count ||
                oldIndex < 0 || oldIndex >= DisplayPlaybackQueue.Count ||
                newIndex < 0 || newIndex >= DisplayPlaybackQueue.Count)
            {
                SyncDisplayPlaybackQueue();
                return;
            }

            if (oldIndex != newIndex)
                DisplayPlaybackQueue.Move(oldIndex, newIndex);
        });
    }

    private void SyncDisplayPlaybackQueue()
    {
        RunOnUiThread(() =>
        {
            DisplayPlaybackQueue.Clear();
            if (IsPersonalFmSessionActive)
                DisplayPlaybackQueue.AddRange(GetPersonalFmQueueSongs());
            else
                DisplayPlaybackQueue.AddRange(_queueManager.PlaybackQueue);

            OnPropertyChanged(nameof(DisplayPlaybackQueueCount));
            OnPropertyChanged(nameof(HasDisplayPlaybackQueue));
            OnPropertyChanged(nameof(CanReorderDisplayPlaybackQueue));
        });
    }

    public bool MoveQueueItem(int oldIndex, int newIndex) => _engine.MoveQueueItem(oldIndex, newIndex);

    private void AddLoadedSongsToQueue(IReadOnlyList<SongItem> songs)
    {
        if (songs.Count == 0)
        {
            _toastManager.CreateToast()
                .OfType(NotificationType.Warning)
                .WithTitle("没有可添加的歌曲")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
            return;
        }

        var entries = _queueManager.BuildEntriesForAppend(songs);
        _engine.AddEntriesToEnd(entries);
        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("已添加到播放列表")
            .WithContent($"已添加 {songs.Count} 首歌曲")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Queue();
    }

    void IPlaybackCommands.AddToQueue(IReadOnlyList<SongItem> songs) => AddLoadedSongsToQueue(songs);

    Task IPlaybackCommands.PlayCollectionAsync(
        IReadOnlyList<SongItem> songs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return PlayCollectionAsync(songs);
    }

    public Task PlayCollectionAsync(IReadOnlyList<SongItem> songs)
    {
        if (songs.Count == 0 || Volatile.Read(ref _disposeState) != 0)
            return Task.CompletedTask;

        var contextList = songs as IList<SongItem> ?? songs.AsValueEnumerable().ToList();
        var startSong = ResolveCollectionStartSong(songs);
        return PlaySongAsync(startSong, contextList);
    }

    Task IPlaybackCommands.ReplaceQueueAsync(
        IReadOnlyList<SongItem> songs,
        SongItem? startSong,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ReplacePlaybackQueueAsync(songs, startSong);
    }

    public async Task ReplacePlaybackQueueAsync(IReadOnlyList<SongItem> songs, SongItem? startSong = null)
    {
        if (songs.Count == 0)
        {
            _toastManager.CreateToast()
                .OfType(NotificationType.Warning)
                .WithTitle("没有可播放的歌曲")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
            return;
        }

        var contextList = songs as IList<SongItem> ?? songs.AsValueEnumerable().ToList();
        var normalizedStartSong = startSong is not null &&
                                  (contextList.AsValueEnumerable().Any(s => ReferenceEquals(s, startSong)) ||
                                   contextList.Contains(startSong))
            ? startSong
            : ResolveCollectionStartSong(songs);

        if (IsPersonalFmSessionActive)
            ClearPersonalFmSession();

        var entries = _queueManager.BuildEntriesForContext(contextList, normalizedStartSong, out var selectedEntry);
        await _engine.ReplaceQueueAndPlayAsync(selectedEntry, entries);
    }

    [RelayCommand]
    private async Task PlaySong(SongItem? song) => await PlaySongAsync(song);

    private void HandleSystemAudioEvent(SystemAudioEvent audioEvent)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        RunOnUiThread(() =>
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            switch (audioEvent)
            {
                case SystemAudioEvent.RouteDisconnected:
                    _engine.Pause(PlaybackPauseReason.RouteDisconnect);
                    break;
                case SystemAudioEvent.AudioFocusLost:
                    _engine.Pause(PlaybackPauseReason.AudioFocusLoss);
                    break;
                case SystemAudioEvent.AudioFocusLostTransient:
                    _engine.Pause(PlaybackPauseReason.AudioFocusTransient);
                    break;
                case SystemAudioEvent.AudioFocusGained:
                    _engine.TryResumeOnAudioFocusGain();
                    break;
                case SystemAudioEvent.SystemMediaPlayRequested:
                    if (!_engine.Guard.CanStartPlayback(PlaybackTriggerSource.SystemMediaControl))
                        _logger.LogDebug("音频路由断开后忽略系统播放请求");
                    else if (!IsPlayingAudio)
                        _engine.Resume(PlaybackTriggerSource.SystemMediaControl);
                    break;
            }
        });
    }

    [RelayCommand]
    private void TogglePlayPause() => _engine.TogglePlayPause();

    public Task<bool> ResumeOrStartPlaybackAsync(PlaybackTriggerSource source = PlaybackTriggerSource.User) =>
        _engine.ResumeOrStartAsync(source);

    [RelayCommand]
    private Task PlayNext() => _engine.PlayNextAsync(PlaybackTriggerSource.User);

    [RelayCommand]
    private Task PlayPrevious() => _engine.PlayPreviousAsync();

    private async Task ChangeTrackPreservingPlaybackStateAsync(bool playNext)
    {
        var wasPlaying = IsPlayingAudio;
        var wasStopped = _engine.Player.IsStopped;

        if (playNext)
            await PlayNext();
        else
            await PlayPrevious();

        if (wasPlaying || !IsPlayingAudio)
            return;

        if (wasStopped)
        {
            _preserveLyricsOnNextStop = true;
            _engine.Stop();
        }
        else
        {
            TogglePlayPause();
        }
    }

    [RelayCommand]
    private void ToggleRepeatOneMode()
    {
        _engine.ToggleRepeatOne();
        OnPlaybackModeChanged(saveSettings: true);
    }

    [RelayCommand]
    private void ToggleShuffleMode()
    {
        _engine.ToggleShuffle();
        OnPlaybackModeChanged(saveSettings: true);
    }

    public PlayMode CurrentPlayMode =>
        IsRepeatOneMode ? PlayMode.RepeatOne :
        IsShuffleMode ? PlayMode.Shuffle :
        PlayMode.Normal;

    public string CurrentPlayModeDisplayText => CurrentPlayMode switch
    {
        PlayMode.RepeatOne => "单曲循环",
        PlayMode.Shuffle => "随机播放",
        _ => "列表循环"
    };

    [RelayCommand]
    private void CyclePlayMode()
    {
        var nextMode = CurrentPlayMode switch
        {
            PlayMode.Normal => PlayMode.Shuffle,
            PlayMode.Shuffle => PlayMode.RepeatOne,
            _ => PlayMode.Normal
        };

        ApplyPlayMode(nextMode, saveSettings: true);
    }

    [RelayCommand]
    private void SetPlayMode(PlayMode mode) => ApplyPlayMode(mode, saveSettings: true);

    public void ApplySavedPlaybackModePreference() =>
        ApplyPlayMode(SettingsManager.Settings.PlaybackMode, saveSettings: false);

    public void ApplyPlayMode(PlayMode mode, bool saveSettings)
    {
        if (mode == CurrentPlayMode)
            return;

        switch (mode)
        {
            case PlayMode.RepeatOne:
                _engine.SetRepeatOneMode(true);
                break;
            case PlayMode.Shuffle:
                _engine.SetShuffleMode(true);
                break;
            case PlayMode.Normal:
                _engine.SetRepeatOneMode(false);
                _engine.SetShuffleMode(false);
                break;
        }

        OnPlaybackModeChanged(saveSettings);
    }

    private void OnPlaybackModeChanged(bool saveSettings)
    {
        NotifyPlaybackModePropertiesChanged();

        if (!saveSettings)
            return;

        SettingsManager.Settings.PlaybackMode = CurrentPlayMode;
        SettingsManager.Save();
    }

    private void NotifyPlaybackModePropertiesChanged()
    {
        OnPropertyChanged(nameof(IsRepeatOneMode));
        OnPropertyChanged(nameof(IsShuffleMode));
        OnPropertyChanged(nameof(CurrentPlayMode));
        OnPropertyChanged(nameof(CurrentPlayModeDisplayText));
    }

    /// <summary>
    ///     捕获当前队列与播放上下文的不可变快照，供清空队列后的撤回恢复使用。
    /// </summary>
    public PlaybackQueueUndoSnapshot? CaptureClearQueueUndoSnapshot()
    {
        var engineSnapshot = _engine.CaptureQueueSnapshot();
        if (engineSnapshot.IsEmpty)
            return null;

        var songMap = _queueManager.CaptureSongMap();
        return new PlaybackQueueUndoSnapshot(engineSnapshot, songMap, engineSnapshot.QueueSnapshot.Entries.Count);
    }

    [RelayCommand]
    public void ClearQueue()
    {
        _engine.ClearQueue();
        SchedulePlaybackQueueCacheSave();
    }

    /// <summary>
    ///     从 <see cref="CaptureClearQueueUndoSnapshot" /> 捕获的快照恢复播放队列与槽位身份，可选自动续播。
    /// </summary>
    public async Task<bool> RestoreQueueSnapshotAsync(PlaybackQueueUndoSnapshot? snapshot, bool resumePlayback = false)
    {
        if (snapshot is null || snapshot.IsEmpty || Volatile.Read(ref _disposeState) != 0)
            return false;

        _isRestoringCachedQueue = true;
        try
        {
            _queueManager.RegisterSongMap(snapshot.SongItemsByEntryId);
            var restored = await _engine.RestoreQueueSnapshotAsync(
                snapshot.EngineSnapshot,
                resumePlaybackIfWasPlaying: resumePlayback);
            if (!restored)
                return false;

            NotifyPlaybackModePropertiesChanged();
            SyncDisplayPlaybackQueue();
        }
        finally
        {
            _isRestoringCachedQueue = false;
        }

        SchedulePlaybackQueueCacheSave();
        return true;
    }

    [RelayCommand]
    private async Task RemoveFromQueue(SongItem song)
    {
        if (song is null)
            return;

        var entry = _queueManager.TryFindExistingEntry(song);
        if (entry != null)
            await _engine.RemoveEntryAndAdvanceIfCurrentAsync(entry.Id);
        else
            _engine.RemoveFromQueue(song.ToTrack());

        SchedulePlaybackQueueCacheSave();
    }

    [RelayCommand]
    private async Task ToggleLike()
    {
        var song = CurrentPlayingSong;
        if (song == null)
            return;

        var result = await _favoriteService.ToggleLikeAsync(song, IsLiked);
        if (ReferenceEquals(CurrentPlayingSong, song))
            IsLiked = result;
    }

    private int _lastRestoredFromPlayRequestVersion = -1;
    private int _lastRestoredPlayRequestVersion = -1;

    public int PlayRequestVersion => _engine.PlayRequestVersion;

    public async Task RestoreCachedPlaybackQueueAsync()
    {
        var version = _engine.PlayRequestVersion;
        var snapshot = await _engine.LoadCachedQueueSnapshotAsync();
        if (snapshot is not { Tracks.Count: > 0 })
            return;

        void ApplySnapshot()
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            _isRestoringCachedQueue = true;
            try
            {
                if (_engine.TryApplyCachedQueueSnapshot(snapshot, version))
                {
                    _lastRestoredFromPlayRequestVersion = version;
                    _lastRestoredPlayRequestVersion = _engine.PlayRequestVersion;
                }
            }
            finally
            {
                _isRestoringCachedQueue = false;
            }
        }

        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            await Dispatcher.UIThread.InvokeAsync(ApplySnapshot);
        else
            ApplySnapshot();
    }

    /// <summary>
    ///     应用冷启自动播放：优先续播已恢复的缓存队列，若无缓存队列则回退播放每日推荐列表。
    ///     若启动期间用户已手动触发播放/切歌（<paramref name="expectedPlayVersion"/> 变化）或播放器已被占用，则放弃接管。
    /// </summary>
    public async Task<bool> TryAutoPlayOnStartupAsync(
        int expectedPlayVersion,
        Func<Task<IReadOnlyList<SongItem>>> loadDailySongsAsync,
        Func<bool>? shouldContinue = null,
        bool pickRandomTrackInShuffleMode = true)
    {
        bool IsStartupVersionStillOwned()
        {
            var currentVersion = _engine.PlayRequestVersion;
            return currentVersion == expectedPlayVersion ||
                   (_lastRestoredFromPlayRequestVersion == expectedPlayVersion &&
                    currentVersion == _lastRestoredPlayRequestVersion);
        }

        bool IsPreemptedOrCancelled() =>
            Volatile.Read(ref _disposeState) != 0 ||
            (shouldContinue is not null && !shouldContinue()) ||
            !IsStartupVersionStillOwned() ||
            IsPlayingAudio ||
            IsPersonalFmSessionActive;

        if (IsPreemptedOrCancelled())
            return false;

        // 1. 有缓存队列：优先续播上次曲目
        if (CurrentPlayingSong is not null || _engine.CurrentEntry is not null || DisplayPlaybackQueueCount > 0)
        {
            if (CurrentPlayingSong is null && _engine.CurrentEntry is null && DisplayPlaybackQueueCount > 0)
            {
                var restoredQueue = DisplayPlaybackQueue.ToList();
                if (restoredQueue.Count == 0)
                    return false;

                var start = ResolveStartupSong(restoredQueue, pickRandomTrackInShuffleMode);
                await PlaySongAsync(start, restoredQueue);
                return true;
            }

            await ResumeOrStartPlaybackAsync();
            return true;
        }

        // 2. 无缓存队列：等待每日推荐列表就绪后自动播放
        IReadOnlyList<SongItem> dailySongs;
        try
        {
            dailySongs = await loadDailySongsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "启动自动播放拉取每日推荐失败，静默跳过");
            return false;
        }

        if (IsPreemptedOrCancelled() ||
            CurrentPlayingSong is not null ||
            _engine.CurrentEntry is not null ||
            DisplayPlaybackQueueCount > 0 ||
            dailySongs is not { Count: > 0 })
        {
            return false;
        }

        var queueSnapshot = dailySongs as IList<SongItem> ?? dailySongs.ToList();
        var startSong = ResolveStartupSong(queueSnapshot, pickRandomTrackInShuffleMode);
        await PlaySongAsync(startSong, queueSnapshot);
        return true;
    }

    private SongItem ResolveStartupSong(IList<SongItem> songs, bool pickRandomTrackInShuffleMode) =>
        pickRandomTrackInShuffleMode
            ? ResolveCollectionStartSong(songs as IReadOnlyList<SongItem> ?? songs.AsValueEnumerable().ToList(), avoidCurrentTrack: false)
            : songs[0];

    internal SongItem ResolveCollectionStartSong(IReadOnlyList<SongItem> songs, bool avoidCurrentTrack = true)
    {
        if (songs.Count == 0)
            throw new ArgumentException("歌曲列表不能为空。", nameof(songs));

        var currentSong = avoidCurrentTrack ? CurrentPlayingSong : null;
        var currentTrack = avoidCurrentTrack
            ? currentSong?.ToTrack() ?? _engine.CurrentEntry?.Track ?? _engine.Queue.CurrentTrack
            : null;

        var index = _engine.Queue.ResolveCollectionStartIndex(
            songs,
            currentTrack is null ? null : song => MatchesTrackIdentity(song, currentSong, currentTrack));
        return songs[index >= 0 ? index : 0];
    }

    private static bool MatchesTrackIdentity(SongItem song, SongItem? currentSong, Track currentTrack)
    {
        if (currentSong is not null && ReferenceEquals(song, currentSong))
            return true;

        if (!string.IsNullOrWhiteSpace(song.LocalFilePath) &&
            string.Equals(song.LocalFilePath, currentTrack.LocalFilePath, StringComparison.Ordinal))
            return true;

        if (!string.IsNullOrWhiteSpace(song.Hash) &&
            string.Equals(song.Hash, currentTrack.Hash, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(song.RemoteUrl) &&
            string.Equals(song.RemoteUrl, currentTrack.RemoteUrl, StringComparison.Ordinal))
            return true;

        return false;
    }

    partial void OnCurrentPlayingSongChanged(SongItem? value)
    {
        if (!_isSyncingFromEngine)
            _engine.SyncExternalCurrentEntry(value is null ? null : _queueManager.TryFindExistingEntry(value) ?? _queueManager.GetOrCreateEntry(value));

        SchedulePlaybackQueueCacheSave();
    }

    private void SchedulePlaybackQueueCacheSave()
    {
        if (_isRestoringCachedQueue || IsPersonalFmSessionActive)
            return;

        var previous = Interlocked.Exchange(
            ref _queueCacheSaveCancellation,
            new CancellationTokenSource());
        previous?.Cancel();

        var cancellation = _queueCacheSaveCancellation;
        if (cancellation == null)
            return;

        _ = SavePlaybackQueueCacheAfterDelayAsync(cancellation);
    }

    private async Task SavePlaybackQueueCacheAfterDelayAsync(CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellation.Token);
            await Task.Run(_engine.SaveQueueCache, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_queueCacheSaveCancellation, cancellation))
                Interlocked.CompareExchange(ref _queueCacheSaveCancellation, null, cancellation);

            cancellation.Dispose();
        }
    }

    private void CancelAndDisposeQueueCacheSaveCancellation()
    {
        var cancellation = Interlocked.Exchange(ref _queueCacheSaveCancellation, null);
        if (cancellation == null)
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
