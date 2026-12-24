using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using ZLinq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using Microsoft.Extensions.Logging;
using KaMusic.Core.Playback;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    public bool CanReorderDisplayPlaybackQueue => !IsPersonalFmSessionActive && DisplayPlaybackQueue.Count > 1;

    private void OnPlaybackQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsPersonalFmSessionActive)
            return;

        if (Dispatcher.UIThread.CheckAccess())
            InvalidateStalePreload();
        else
            Dispatcher.UIThread.Post(InvalidateStalePreload);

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
        void Update()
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
        }

        if (Dispatcher.UIThread.CheckAccess())
            Update();
        else
            Dispatcher.UIThread.Post(Update);
    }

    private void SyncDisplayPlaybackQueue()
    {
        void Update()
        {
            DisplayPlaybackQueue.Clear();
            if (IsPersonalFmSessionActive)
                DisplayPlaybackQueue.AddRange(GetPersonalFmQueueSongs());
            else
                DisplayPlaybackQueue.AddRange(_queueManager.PlaybackQueue);

            OnPropertyChanged(nameof(DisplayPlaybackQueueCount));
            OnPropertyChanged(nameof(HasDisplayPlaybackQueue));
            OnPropertyChanged(nameof(CanReorderDisplayPlaybackQueue));
        }

        if (Dispatcher.UIThread.CheckAccess())
            Update();
        else
            Dispatcher.UIThread.Post(Update);
    }

    public bool MoveQueueItem(int oldIndex, int newIndex)
    {
        if (IsPersonalFmSessionActive)
            return false;

        var previousUpcoming = GetUpcomingSong();
        if (!_queueManager.Move(oldIndex, newIndex))
            return false;

        var currentUpcoming = GetUpcomingSong();
        if (!ReferenceEquals(previousUpcoming, currentUpcoming) &&
            _loadCancellation is { IsCancellationRequested: false } cts)
            _ = EnsurePreparedNextTrackAsync(_playRequestVersion, cts.Token);

        return true;
    }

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

        if (IsPersonalFmSessionActive)
            ClearPersonalFmSession();

        _queueManager.AddToEnd(songs);
        _toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("已添加到播放列表")
            .WithContent($"已添加 {songs.Count} 首歌曲")
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Queue();
    }

    void IPlaybackCommands.AddToQueue(IReadOnlyList<SongItem> songs)
    {
        AddLoadedSongsToQueue(songs);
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
            : contextList[0];
        var queueSnapshot = contextList as IReadOnlyList<SongItem> ?? contextList.AsValueEnumerable().ToList();

        if (IsPersonalFmSessionActive)
            ClearPersonalFmSession();

        _queueManager.RestoreQueue(queueSnapshot);
        await PlaySongAsync(normalizedStartSong, contextList);
    }

    [RelayCommand]
    private async Task PlaySong(SongItem? song)
    {
        await PlaySongAsync(song);
    }

    private CancellationTokenSource? _resumeCancellation;

    private void HandleSystemAudioEvent(SystemAudioEvent audioEvent)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => HandleSystemAudioEvent(audioEvent));
            return;
        }

        switch (audioEvent)
        {
            case SystemAudioEvent.RouteDisconnected:
                PausePlayback(PlaybackPauseReason.RouteDisconnect);
                break;
            case SystemAudioEvent.AudioFocusLost:
                PausePlayback(PlaybackPauseReason.AudioFocusLoss);
                break;
            case SystemAudioEvent.AudioFocusLostTransient:
                PausePlayback(PlaybackPauseReason.AudioFocusTransient);
                break;
            case SystemAudioEvent.AudioFocusGained:
                if (_playbackGuard.ConsumeResumeOnAudioFocusGain() && !IsPlayingAudio && CurrentPlayingSong != null)
                    ResumePlayback(PlaybackTriggerSource.AudioFocusResume);
                break;
            case SystemAudioEvent.SystemMediaPlayRequested:
                if (!_playbackGuard.CanStartPlayback(PlaybackTriggerSource.SystemMediaControl))
                    _logger.LogDebug("音频路由断开后忽略系统播放请求");
                else if (!IsPlayingAudio)
                    ResumePlayback(PlaybackTriggerSource.SystemMediaControl);
                break;
        }
    }

    [RelayCommand]
    private void TogglePlayPause()
    {
        if (IsPlayingAudio || _player.IsPlaying || _resumeCancellation != null)
            PausePlayback(PlaybackPauseReason.User);
        else
            ResumePlayback(PlaybackTriggerSource.User);
    }

    private void PausePlayback(PlaybackPauseReason reason, bool cancelPendingChange = true)
    {
        switch (reason)
        {
            case PlaybackPauseReason.User:
                _playbackGuard.OnUserPaused();
                break;
            case PlaybackPauseReason.RouteDisconnect:
                _playbackGuard.OnRouteDisconnected();
                break;
            case PlaybackPauseReason.AudioFocusLoss:
            case PlaybackPauseReason.AudioFocusTransient:
                _playbackGuard.OnAudioFocusLost(reason == PlaybackPauseReason.AudioFocusTransient,
                    IsPlayingAudio || _player.IsPlaying);
                break;
            case PlaybackPauseReason.SystemStop:
                _playbackGuard.OnStopped();
                break;
        }

        _systemMediaSessionService.SetPauseReason(reason);
        CancelPendingResume();
        if (cancelPendingChange)
            CancelPendingTrackChange();
        _playbackEnd = PlaybackEndState.None;
        _player.Pause();
        IsPlayingAudio = false;
        IsBuffering = false;
        _playbackTimer.Stop();
        _historyService.FlushListening();
        ResetPlaybackWatchdog();
        ResetVisualizerBars();
    }

    private void ResumePlayback(PlaybackTriggerSource source)
    {
        if (Volatile.Read(ref _disposeState) != 0 || !_playbackGuard.CanStartPlayback(source) ||
            CurrentPlayingSong == null || _resumeCancellation != null)
            return;

        if (_player.IsStopped && !_resumeLoadedOutputTrack)
        {
            _ = PlaySongAsync(CurrentPlayingSong, preservePersonalFmSession: IsPersonalFmSessionActive, triggerSource: source);
            return;
        }

        if (!_systemMediaSessionService.TryPrepareForPlaybackSync())
        {
            _ = ResumePlaybackAsync(source);
            return;
        }

        if (!TryStartPreparedPlayback(source))
            _ = PlaySongAsync(CurrentPlayingSong, preservePersonalFmSession: IsPersonalFmSessionActive, triggerSource: source);
    }

    public async Task<bool> ResumeOrStartPlaybackAsync(PlaybackTriggerSource source = PlaybackTriggerSource.User)
    {
        if (Volatile.Read(ref _disposeState) != 0 || !_playbackGuard.CanStartPlayback(source) ||
            CurrentPlayingSong == null)
            return false;

        if (IsPlayingAudio)
            return true;

        if (!_player.IsStopped || _resumeLoadedOutputTrack)
        {
            if (_systemMediaSessionService.TryPrepareForPlaybackSync() && TryStartPreparedPlayback(source))
                return true;

            if (await _systemMediaSessionService.PrepareForPlaybackAsync() && TryStartPreparedPlayback(source))
                return true;
        }

        await PlaySongAsync(CurrentPlayingSong, preservePersonalFmSession: IsPersonalFmSessionActive, triggerSource: source);
        return IsPlayingAudio;
    }

    private void CancelPendingResume()
    {
        var cts = Interlocked.Exchange(ref _resumeCancellation, null);
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ResumePlaybackAsync(PlaybackTriggerSource source)
    {
        var version = Volatile.Read(ref _playRequestVersion);
        using var cts = new CancellationTokenSource();
        _resumeCancellation = cts;
        try
        {
            var prepared = await _systemMediaSessionService.PrepareForPlaybackAsync(cts.Token);
            if (cts.IsCancellationRequested || !IsCurrentPlayRequest(version) || IsPlayingAudio ||
                CurrentPlayingSong == null || !_playbackGuard.CanStartPlayback(source))
                return;

            if (!prepared)
                PausePlayback(PlaybackPauseReason.AudioFocusLoss);
            else if (!TryStartPreparedPlayback(source))
                _ = PlaySongAsync(CurrentPlayingSong, preservePersonalFmSession: IsPersonalFmSessionActive, triggerSource: source);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "恢复播放失败");
            if (!cts.IsCancellationRequested && IsCurrentPlayRequest(version))
                PausePlayback(PlaybackPauseReason.SystemStop);
        }
        finally
        {
            Interlocked.CompareExchange(ref _resumeCancellation, null, cts);
        }
    }

    [RelayCommand]
    private Task PlayNext() => PlayNextAsync(PlaybackTriggerSource.User);

    private Task PlayNextAsync(PlaybackTriggerSource source)
    {
        return IsPersonalFmSessionActive
            ? PlayNextPersonalFmAsync(source == PlaybackTriggerSource.AutoAdvance)
            : PlaySongAsync(_queueManager.GetNext(CurrentPlayingSong), triggerSource: source);
    }

    [RelayCommand]
    private async Task PlayPrevious()
    {
        if (IsPersonalFmSessionActive)
        {
            await PlayPreviousPersonalFmAsync();
            return;
        }

        await PlaySongAsync(_queueManager.GetPrevious(CurrentPlayingSong));
    }

    private async Task ChangeTrackPreservingPlaybackStateAsync(bool playNext)
    {
        var wasPlaying = IsPlayingAudio;
        var wasStopped = _player.IsStopped;

        if (playNext)
            await PlayNext();
        else
            await PlayPrevious();

        if (wasPlaying || !IsPlayingAudio)
            return;

        if (wasStopped)
            StopAndReset(preserveLyrics: true);
        else
            TogglePlayPause();
    }

    [RelayCommand]
    private void ToggleRepeatOneMode()
    {
        _queueManager.ToggleRepeatOne(CurrentPlayingSong);
        OnPlaybackModeChanged(saveSettings: true);
    }

    [RelayCommand]
    private void ToggleShuffleMode()
    {
        _queueManager.ToggleShuffle(CurrentPlayingSong);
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
    private void SetPlayMode(PlayMode mode)
    {
        ApplyPlayMode(mode, saveSettings: true);
    }

    public void ApplySavedPlaybackModePreference()
    {
        ApplyPlayMode(SettingsManager.Settings.PlaybackMode, saveSettings: false);
    }

    public void ApplyPlayMode(PlayMode mode, bool saveSettings)
    {
        if (mode == CurrentPlayMode)
            return;

        switch (mode)
        {
            case PlayMode.RepeatOne:
                _queueManager.ToggleRepeatOne(CurrentPlayingSong);
                break;
            case PlayMode.Shuffle:
                _queueManager.ToggleShuffle(CurrentPlayingSong);
                break;
            case PlayMode.Normal:
                if (IsRepeatOneMode)
                    _queueManager.ToggleRepeatOne(CurrentPlayingSong);
                if (IsShuffleMode)
                    _queueManager.ToggleShuffle(CurrentPlayingSong);
                break;
        }

        OnPlaybackModeChanged(saveSettings);
    }

    private void OnPlaybackModeChanged(bool saveSettings)
    {
        ResetTransitionPipeline(true);
        OnPropertyChanged(nameof(IsRepeatOneMode));
        OnPropertyChanged(nameof(IsShuffleMode));
        OnPropertyChanged(nameof(CurrentPlayMode));
        OnPropertyChanged(nameof(CurrentPlayModeDisplayText));

        if (!saveSettings)
            return;

        SettingsManager.Settings.PlaybackMode = CurrentPlayMode;
        SettingsManager.Save();
    }

    [RelayCommand]
    private void ClearQueue()
    {
        ClearPersonalFmSession();
        _queueManager.Clear();
        StopAndReset();
        SchedulePlaybackQueueCacheSave();
    }

    [RelayCommand]
    private async Task RemoveFromQueue(SongItem song)
    {
        var isCurrent = ReferenceEquals(song, CurrentPlayingSong);
        SongItem? nextSong = null;
        if (isCurrent && _queueManager.PlaybackQueue.Count > 1)
            nextSong = _queueManager.GetNext(CurrentPlayingSong);

        _queueManager.Remove(song);

        if (isCurrent)
        {
            if (_queueManager.PlaybackQueue.Count == 0)
                StopAndReset();
            else if (nextSong != null)
                await PlaySongAsync(nextSong);
        }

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

    private void CancelPendingTrackChange()
    {
        if (Volatile.Read(ref _pendingTrackChanges) == 0 && !IsSwitchingQuality)
            return;

        Interlocked.Increment(ref _playRequestVersion);
        CancelAndDisposeLoadCancellation();
    }

    private void StopAndReset(bool switchingTrack = false, bool preserveLyrics = false)
    {
        _resumeLoadedOutputTrack = false;
        if (!switchingTrack)
        {
            _playbackGuard.OnStopped();
            _systemMediaSessionService.SetPauseReason(PlaybackPauseReason.SystemStop);
            Interlocked.Increment(ref _playRequestVersion);
            CancelAndDisposeLoadCancellation();
            SetActiveTrack(false, null, MusicQuality);
        }

        IsBuffering = false;
        if (!preserveLyrics)
            CancelAndDisposeLyricsLoadCancellation();
        var hadDelayedVisualSwitch = _isDelayingVisualSwitch;
        CancelAndDisposeDelayedVisualSwitchCancellation();
        ResetTransitionPipeline(true);
        ClearPendingSeeks();
        ResetPlaybackWatchdog();
        IsDraggingProgress = false;
        _playbackTimer.Stop();
        _playbackCoordinator.InvalidatePendingLoads();
        _player.Stop();
        _playbackEnd = PlaybackEndState.None;
        _historyService.OnPlaybackStopped();
        IsPlayingAudio = false;
        SetCurrentPositionSilently(0);
        if (preserveLyrics)
        {
            SyncCurrentLyricFromPosition(0);
            if (hadDelayedVisualSwitch)
                CompleteNowPlayingLyricsTransition();
        }
        else
        {
            CurrentLyricLine = null;
            CurrentLyricIndex = -1;
            NextLyricLine = null;
            _lyricsService.Clear();
            Interlocked.Increment(ref _lyricsLoadVersion);
            CompleteNowPlayingLyricsTransition();
        }
        ResetTailTelemetry();
        ResetVisualizerBars();
    }

    public async Task RestoreCachedPlaybackQueueAsync()
    {
        var version = Volatile.Read(ref _playRequestVersion);
        var snapshot = await Task.Run(_queueCacheService.Load);
        if (snapshot is not { Songs.Count: > 0 })
            return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // The UI can already accept playback commands while the snapshot is read.
            if (!IsCurrentPlayRequest(version) || CurrentPlayingSong != null ||
                PlaybackQueue.Count != 0 || IsPersonalFmSessionActive)
                return;

            _isRestoringCachedQueue = true;
            try
            {
                var currentIndex = ResolveCachedCurrentSongIndex(snapshot);
                _queueManager.RestoreQueue(snapshot.Songs, currentIndex);
                StopAndReset();

                var currentSong = currentIndex >= 0 && currentIndex < _queueManager.PlaybackQueue.Count
                    ? _queueManager.PlaybackQueue[currentIndex]
                    : null;
                if (currentSong == null)
                    return;

                if (CurrentPlayingSong != null)
                    CurrentPlayingSong.IsPlaying = false;

                currentSong.IsPlaying = true;
                CurrentPlayingSong = currentSong;
                DisplayedPlayingSong = currentSong;
                IsLiked = _favoriteService.IsLiked(currentSong.Hash);
                TotalDurationSeconds = currentSong.DurationSeconds;
                SetCurrentPositionSilently(0);
                IsPlayingAudio = false;
                SyncDisplayPlaybackQueue();
                // 恢复上次退出时的当前曲目后立即加载歌词，避免首次打开播放页显示“暂无歌词”。
                StartLyricsLoad(currentSong, IsLocalLyricTrack(currentSong));
            }
            finally
            {
                _isRestoringCachedQueue = false;
            }
        });
    }

    partial void OnCurrentPlayingSongChanged(SongItem? value)
    {
        SchedulePlaybackQueueCacheSave();
    }

    private static int ResolveCachedCurrentSongIndex(PlaybackQueueCacheSnapshot snapshot)
    {
        if (snapshot.Songs.Count == 0)
            return -1;

        if (snapshot.CurrentIndex >= 0 && snapshot.CurrentIndex < snapshot.Songs.Count &&
            (string.IsNullOrWhiteSpace(snapshot.CurrentSongKey) ||
             string.Equals(
                 PlaybackQueueCacheService.BuildSongKey(snapshot.Songs[snapshot.CurrentIndex]),
                 snapshot.CurrentSongKey,
                 StringComparison.Ordinal)))
        {
            return snapshot.CurrentIndex;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.CurrentSongKey))
        {
            for (var i = 0; i < snapshot.Songs.Count; i++)
            {
                if (string.Equals(
                        PlaybackQueueCacheService.BuildSongKey(snapshot.Songs[i]),
                        snapshot.CurrentSongKey,
                        StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        return 0;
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
            var songs = _queueManager.PlaybackQueue.AsValueEnumerable().ToList();
            var currentSong = CurrentPlayingSong;
            var currentIndex = _queueManager.CurrentIndex;
            if (currentIndex < 0 || currentIndex >= songs.Count || !ReferenceEquals(songs[currentIndex], currentSong))
                currentIndex = PlaybackQueueManager.FindReferenceIndex(songs, currentSong);
            await Task.Run(() => _queueCacheService.Save(songs, currentSong, currentIndex), cancellation.Token);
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

    private void OnPlaybackEnded()
    {
        if (_remoteRecovery.IsRecovering)
            return;

        // BASS 回调先阻止后台恢复。保留播放状态，直到新曲元数据通知媒体会话后再 StopAndReset。
        _playbackEnd = PlaybackEndState.Posted;
        Dispatcher.UIThread.Post(async () =>
        {
            if (_playbackEnd != PlaybackEndState.Posted || Volatile.Read(ref _disposeState) != 0)
                return;

            if (!IsPlayingAudio)
            {
                _playbackEnd = PlaybackEndState.None;
                return;
            }

            // 失效的渐进流也会产生 EOF，不能记为播完或跳过当前歌曲。
            if (!_remoteRecovery.IsActiveLocal && CurrentPlayingSong != null && _player.IsActiveRemoteSourceFailed &&
                Volatile.Read(ref _pendingTrackChanges) == 0)
            {
                if (IsSwitchingQuality)
                    CancelPendingTrackChange();
                _playbackEnd = PlaybackEndState.None;
                await TryRecoverRemoteSourceAsync(CurrentPlayingSong, Volatile.Read(ref _playRequestVersion),
                    CurrentPositionSeconds);
                return;
            }

            _playbackEnd = PlaybackEndState.Advancing;
            _playbackTimer.Stop();
            _historyService.OnTrackCompleted();
            if (Volatile.Read(ref _pendingTrackChanges) != 0)
                return;

            using var change = new TrackChange(this);
            if (!IsPersonalFmSessionActive && IsRepeatOneMode)
                await PlaySongAsync(CurrentPlayingSong, triggerSource: PlaybackTriggerSource.AutoAdvance);
            else
                await PlayNextAsync(PlaybackTriggerSource.AutoAdvance);
        });
    }
}
