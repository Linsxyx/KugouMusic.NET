using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.Services;
using SimpleAudio;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    private void OnPreparedNextSongChanged(SongItem? nextSong)
    {
        var cover = nextSong?.Cover;
        if (Dispatcher.UIThread.CheckAccess())
            PreparedNextCover = cover;
        else
            Dispatcher.UIThread.Post(() => PreparedNextCover = cover);
    }

    private void ResetTransitionPipeline(bool cancelPreparedTrack) =>
        _transitionController.Reset(cancelPreparedTrack);

    private void InvalidateStalePreload() =>
        _transitionController.InvalidateIfUpcomingChanged(GetUpcomingSong(), IsPersonalFmSessionActive);

    private void ResetTailTelemetry() =>
        _transitionController.ResetTailTelemetry();

    private void CaptureTailTelemetry(AudioAnalysisSnapshot snapshot) =>
        _transitionController.CaptureTailTelemetry(snapshot);

    private SongItem? GetUpcomingSong()
    {
        if (IsPersonalFmSessionActive)
            return GetUpcomingPersonalFmSong();

        if (CurrentPlayingSong == null)
            return null;

        if (IsRepeatOneMode)
            return CurrentPlayingSong;

        if (_queueManager.PlaybackQueue.Count <= 1)
            return null;

        var nextSong = _queueManager.GetNext(CurrentPlayingSong);
        return ReferenceEquals(nextSong, CurrentPlayingSong) ? null : nextSong;
    }

    private Task EnsurePreparedNextTrackAsync(int requestVersion, CancellationToken cancellationToken) =>
        _transitionController.EnsurePreparedNextAsync(
            GetUpcomingSong(),
            requestVersion,
            () => Volatile.Read(ref _playRequestVersion),
            IsSeamlessTransitionEnabled,
            cancellationToken);

    private void RefreshPreparedNormalization() =>
        _transitionController.RefreshPreparedNormalization(() => Volatile.Read(ref _playRequestVersion));

    private Task EnsureTransitionAnalysisAsync(int requestVersion, CancellationToken cancellationToken) =>
        _transitionController.EnsureTransitionAnalysisAsync(
            CurrentPlayingSong,
            TotalDurationSeconds,
            requestVersion,
            () => Volatile.Read(ref _playRequestVersion),
            cancellationToken);

    private void TryStartAutoCrossfade(double remainingSec, double positionSec)
    {
        if (!_transitionController.TryStartAutoCrossfade(
                remainingSec,
                positionSec,
                PreserveOutro,
                GetUpcomingSong(),
                IsPlayingAudio,
                _playbackGuard,
                out var commit))
            return;

        _playbackEnd = PlaybackEndState.None;
        ResetPlaybackWatchdog();
        SetActiveTrack(commit.IsLocal, commit.Source, MusicQuality);
        _playbackGuard.OnPlaybackStarted(PlaybackTriggerSource.AutoAdvance);
        AdvancePersonalFmSessionForAutoTransition(commit.Track);

        // 自动过渡视为上一首完整播完；重叠部分从这里开始归到新歌。
        _historyService.OnTrackCompleted();
        var oldSong = CurrentPlayingSong;
        if (oldSong != null)
            oldSong.IsPlaying = false;

        CurrentPlayingSong = commit.Track;
        if (!IsPersonalFmSessionActive)
            _queueManager.SelectSong(CurrentPlayingSong);
        CurrentPlayingSong.IsPlaying = true;
        IsLiked = _favoriteService.IsLiked(CurrentPlayingSong.Hash);
        ClearLyricsForPendingSongSwitch();
        ClearPendingSeeks();
        IsDraggingProgress = false;
        SetCurrentPositionSilently(0);
        TotalDurationSeconds = CurrentPlayingSong.DurationSeconds > 0
            ? CurrentPlayingSong.DurationSeconds
            : _player.GetDuration().TotalSeconds;
        if (_audioEffectsService.IsVolumeNormalizationEnabled && !commit.NormalizationReady && !_player.IsActiveLiveStream)
        {
            var activeSource = _player.ActiveSource ?? commit.Source;
            if (!string.IsNullOrWhiteSpace(activeSource))
            {
                if (_audioEffectsService.TryGetCachedNormalizationGain(activeSource, commit.IsLocal, out var cachedGain))
                {
                    _player.SetActiveNormalizationGain(cachedGain);
                }
                else
                {
                    var loadCts = Volatile.Read(ref _loadCancellation);
                    var loadToken = loadCts != null ? loadCts.Token : CancellationToken.None;
                    _ = ApplyActiveNormalizationInBackgroundAsync(
                        Volatile.Read(ref _playRequestVersion),
                        activeSource,
                        commit.IsLocal,
                        CurrentPlayingSong.DurationSeconds,
                        loadToken);
                }
            }
        }
        _historyService.OnTrackStarted(CurrentPlayingSong);
        BeginDelayedVisualSwitch(CurrentPlayingSong, commit.IsLocal);
    }
}
