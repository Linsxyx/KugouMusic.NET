using System;
using KugouAvaloniaPlayer.Services;
using ZLinq;
using System.Threading;
using System.Threading.Tasks;
using SimpleAudio;
using Microsoft.Extensions.Logging;
using KaMusic.Core.Contracts;
using KaMusic.Core.Playback;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    private bool _preparedNormalizationReady;

    private void ResetTransitionPipeline(bool cancelPreparedTrack)
    {
        CancelAndDisposeTransitionCancellation();
        _autoTransitionStarted = false;
        _isAnalyzingTransition = false;
        _preparingNextSong = null;
        _pendingTransitionProfile = null;
        _pendingTransitionSong = null;
        _preparedNormalizationReady = false;
        _preparedNextTrack = null;
        _preparedNextSong = null;
        _preparedNextSource = null;
        _preparedNextIsLocal = false;
        PreparedNextCover = null;
        _activeTransitionProfile = null;
        _analysisFailureSongKey = null;
        _prepareFailureSongKey = null;
        if (cancelPreparedTrack)
        {
            _player.AbortCrossfade();
            _player.CancelPrepared();
        }
    }

    private void InvalidateStalePreload()
    {
        // The standby deck belongs to the outgoing song during a crossfade.
        var target = _preparingNextSong ?? _preparedNextSong;
        if (target == null || IsPersonalFmSessionActive || _autoTransitionStarted || _player.IsCrossfading)
            return;

        if (!ReferenceEquals(target, GetUpcomingSong()))
            ResetTransitionPipeline(true);
    }

    private void ResetTailTelemetry()
    {
        _tailTelemetry.Clear();
    }

    private void CaptureTailTelemetry(AudioAnalysisSnapshot snapshot)
    {
        if (snapshot.DurationSeconds <= 0 || snapshot.PositionSeconds < 0)
            return;

        if (_tailTelemetry.Count > 0 && snapshot.PositionSeconds + 0.15 < _tailTelemetry[^1].PositionSeconds)
            _tailTelemetry.Clear();

        _tailTelemetry.Add(new PlaybackTelemetryPoint(snapshot.PositionSeconds, snapshot.DurationSeconds, snapshot.Rms,
            snapshot.Brightness));

        while (_tailTelemetry.Count > TailTelemetryCapacity)
            _tailTelemetry.RemoveAt(0);

        // Points are appended in playback order, so stale entries always form a prefix.
        var minPosition = Math.Max(0, snapshot.PositionSeconds - 15.0);
        while (_tailTelemetry.Count > 0 && _tailTelemetry[0].PositionSeconds < minPosition)
            _tailTelemetry.RemoveAt(0);
    }

    private TailPlaybackMetrics? BuildTailPlaybackMetrics()
    {
        if (_tailTelemetry.Count == 0)
            return null;

        var points = _tailTelemetry.AsValueEnumerable().Where(x => x.PositionSeconds >= _tailTelemetry[^1].PositionSeconds - 8.0).ToList();
        if (points.Count == 0)
            return null;

        var peakRms = points.AsValueEnumerable().Max(x => x.Rms);
        var silenceThreshold = Math.Max(peakRms * 0.18, 0.0025);
        var lastActive = points.AsValueEnumerable().LastOrDefault(x => x.Rms >= silenceThreshold);
        var lastPoint = points[^1];
        var tailSilenceSec = lastActive.PositionSeconds <= 0
            ? 0
            : Math.Max(0, lastPoint.PositionSeconds - lastActive.PositionSeconds);

        return new TailPlaybackMetrics
        {
            TailRms = points.AsValueEnumerable().Average(x => x.Rms),
            TailBrightness = points.AsValueEnumerable().Average(x => x.Brightness),
            TailSilenceSec = tailSilenceSec
        };
    }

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
        return nextSong == CurrentPlayingSong ? null : nextSong;
    }

    private async Task EnsurePreparedNextTrackAsync(int requestVersion, CancellationToken cancellationToken)
    {
        // Queue reordering and FM can request a preload outside the playback timer.
        if (!IsSeamlessTransitionEnabled || _autoTransitionStarted || _preparingNextSong != null || _player.IsCrossfading)
            return;

        var nextSong = GetUpcomingSong();
        if (nextSong == null)
            return;

        var nextSongKey = BuildSongTransitionKey(nextSong);
        if (_preparedNextSong == nextSong && _player.HasPreparedTrack &&
            !string.IsNullOrWhiteSpace(_preparedNextSource))
            return;

        if (string.Equals(_prepareFailureSongKey, nextSongKey, StringComparison.Ordinal))
            return;

        var transitionCts = EnsureTransitionCancellation();
        _preparingNextSong = nextSong;
        try
        {
            using var linkedCts =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, transitionCts.Token);
            var sourceInfo = await ResolvePlaybackSourceAsync(nextSong, linkedCts.Token);
            if (requestVersion != _playRequestVersion || linkedCts.IsCancellationRequested ||
                !sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
                return;

            if (!await _playbackCoordinator.PrepareNextAsync(
                    sourceInfo.Source,
                    nextSong.Name,
                    normalizationGain: 1.0f,
                    GetAudioLoadTimeout(sourceInfo.IsLocal),
                    linkedCts.Token))
            {
                if (!linkedCts.IsCancellationRequested && requestVersion == _playRequestVersion)
                    _prepareFailureSongKey = nextSongKey;
                return;
            }

            if (requestVersion != _playRequestVersion || linkedCts.IsCancellationRequested)
                return;

            var preparedSource = _player.PreparedSource ?? sourceInfo.Source;
            var preparedIsLocal = sourceInfo.IsLocal ||
                                  (!RemoteAudioCache.IsHttpUrl(preparedSource) && LocalMediaAccess.Exists(preparedSource));
            _prepareFailureSongKey = null;
            _preparedNextSong = nextSong;
            _preparedNextSource = preparedSource;
            _preparedNextIsLocal = sourceInfo.IsLocal;
            PreparedNextCover = nextSong.Cover;
            _preparedNextTrack = new PreparedTrack
            {
                Id = nextSongKey,
                Source = preparedSource,
                IsLocal = preparedIsLocal,
                DurationSeconds = nextSong.DurationSeconds
            };

            RefreshPreparedNormalization();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (transitionCts.IsCancellationRequested || requestVersion != _playRequestVersion)
                return;

            _logger.LogDebug(ex, "预加载下一首失败");
            _prepareFailureSongKey = nextSongKey;
        }
        finally
        {
            // A cancelled request may finish after its replacement has started.
            if (ReferenceEquals(transitionCts, _transitionWorkCancellation))
                _preparingNextSong = null;
        }
    }

    private void RefreshPreparedNormalization()
    {
        _preparedNormalizationReady = false;
        if (_preparedNextTrack is not { } track || !_player.HasPreparedTrack ||
            _player.IsPreparedLiveStream || _autoTransitionStarted)
            return;

        var hasCachedGain = _audioEffectsService.TryGetCachedNormalizationGain(track.Source, track.IsLocal, out var cachedGain);
        _player.SetPreparedNormalizationGain(cachedGain);
        _preparedNormalizationReady = hasCachedGain && _audioEffectsService.IsVolumeNormalizationEnabled;
        if (!hasCachedGain)
            _ = ApplyPreparedNormalizationInBackgroundAsync(
                _playRequestVersion, track, EnsureTransitionCancellation().Token);
    }

    private async Task ApplyPreparedNormalizationInBackgroundAsync(
        int requestVersion,
        PreparedTrack track,
        CancellationToken cancellationToken)
    {
        try
        {
            var gain = await _audioEffectsService.ResolveNormalizationGainAsync(
                track.Source, track.IsLocal, track.DurationSeconds, cancellationToken);
            if (requestVersion != _playRequestVersion || cancellationToken.IsCancellationRequested ||
                _autoTransitionStarted || !ReferenceEquals(_preparedNextTrack, track) ||
                !_audioEffectsService.IsVolumeNormalizationEnabled || !_player.HasPreparedTrack)
                return;

            _player.SetPreparedNormalizationGain(gain);
            _preparedNormalizationReady = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "后台应用预加载歌曲音量平衡失败");
        }
    }

    private async Task EnsureTransitionAnalysisAsync(int requestVersion, CancellationToken cancellationToken)
    {
        var preparedNextTrack = _preparedNextTrack;
        var preparedNextSong = _preparedNextSong;
        if (_autoTransitionStarted || _isAnalyzingTransition || _player.IsCrossfading ||
            _player.IsActiveLiveStream || _player.IsPreparedLiveStream ||
            preparedNextTrack == null || preparedNextSong == null)
            return;

        var nextSongKey = BuildSongTransitionKey(preparedNextSong);
        if (_pendingTransitionSong == preparedNextSong && _pendingTransitionProfile != null)
            return;

        if (string.Equals(_analysisFailureSongKey, nextSongKey, StringComparison.Ordinal))
            return;

        var currentSong = CurrentPlayingSong;
        var currentSource = _player.ActiveSource;
        if (currentSong == null || string.IsNullOrWhiteSpace(currentSource))
            return;

        var transitionCts = EnsureTransitionCancellation();
        _isAnalyzingTransition = true;
        try
        {
            using var linkedCts =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, transitionCts.Token);
            var currentIsLocal = (!string.IsNullOrWhiteSpace(currentSong.LocalFilePath) &&
                                  LocalMediaAccess.Exists(currentSong.LocalFilePath)) ||
                                 (!RemoteAudioCache.IsHttpUrl(currentSource) && LocalMediaAccess.Exists(currentSource));
            var currentTrack = new PreparedTrack
            {
                Id = BuildSongTransitionKey(currentSong),
                Source = currentSource,
                IsLocal = currentIsLocal,
                DurationSeconds = TotalDurationSeconds,
                TailMetrics = BuildTailPlaybackMetrics()
            };

            var profile =
                await _transitionAnalysisService.AnalyzeAsync(currentTrack, preparedNextTrack, linkedCts.Token);
            if (requestVersion != _playRequestVersion || linkedCts.IsCancellationRequested ||
                _autoTransitionStarted || preparedNextSong != _preparedNextSong || preparedNextTrack != _preparedNextTrack)
                return;

            _analysisFailureSongKey = null;
            _pendingTransitionSong = preparedNextSong;
            _pendingTransitionProfile = profile;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (transitionCts.IsCancellationRequested || _autoTransitionStarted ||
                preparedNextSong != _preparedNextSong || preparedNextTrack != _preparedNextTrack)
                return;

            _logger.LogDebug(ex, "过渡分析失败，回退默认参数");
            _analysisFailureSongKey = nextSongKey;
            _pendingTransitionSong = preparedNextSong;
            _pendingTransitionProfile = BuildFallbackTransitionProfile(FallbackMixEntrySec);
        }
        finally
        {
            if (ReferenceEquals(transitionCts, _transitionWorkCancellation))
                _isAnalyzingTransition = false;
        }
    }

    private void TryStartAutoCrossfade(double remainingSec, double positionSec)
    {
        if (_autoTransitionStarted || _preparedNextSong == null || !_player.HasPreparedTrack)
            return;

        TransitionProfile profile;
        if (PreserveOutro)
        {
            // A late analysis or a fallback profile never authorizes an early mix.
            if (_pendingTransitionSong != _preparedNextSong ||
                _pendingTransitionProfile?.ProtectedEntryPositionSec is not double entry ||
                positionSec < entry || _player.IsStopped || _player.IsPaused || _player.IsStalled)
                return;

            // Catalog durations may be rounded. Use the active decoder's clock.
            remainingSec = _player.GetDuration().TotalSeconds - positionSec;
            if (remainingSec < 0.35)
                return;

            // Do not base the intro trim on a temporary 1x gain while the
            // loudness measurement for the next song is still running.
            if (_audioEffectsService.IsVolumeNormalizationEnabled && !_preparedNormalizationReady)
                return;

            // A silent handoff changes only deck gain, preserving user effects.
            profile = _pendingTransitionProfile with
            {
                IsSilentHandoff = true,
                OverlapSec = 0.35, ReleaseSec = 0.55, MixDurationSec = 0.9
            };
        }
        else
        {
            if (_pendingTransitionProfile == null || _pendingTransitionSong != _preparedNextSong)
            {
                if (remainingSec > FallbackMixEntrySec)
                    return;

                _pendingTransitionSong = _preparedNextSong;
                _pendingTransitionProfile = BuildFallbackTransitionProfile(remainingSec);
            }

            profile = _pendingTransitionProfile;
            if (remainingSec > profile.MixEntrySec)
                return;
        }

        if (!ReferenceEquals(_preparedNextSong, GetUpcomingSong()) ||
            !IsPlayingAudio || !_playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance) ||
            !_player.StartCrossfade(profile, remainingSec))
            return;

        _playbackEnd = PlaybackEndState.None;
        ResetPlaybackWatchdog();
        SetActiveTrack(_preparedNextIsLocal, _preparedNextSource, MusicQuality);
        _playbackGuard.OnPlaybackStarted(PlaybackTriggerSource.AutoAdvance);
        _autoTransitionStarted = true;
        _activeTransitionProfile = profile;
        AdvancePersonalFmSessionForAutoTransition(_preparedNextSong);

        // 自动过渡视为上一首完整播完；重叠部分从这里开始归到新歌。
        _historyService.OnTrackCompleted();
        var oldSong = CurrentPlayingSong;
        if (oldSong != null)
            oldSong.IsPlaying = false;

        CurrentPlayingSong = _preparedNextSong;
        CurrentPlayingSong.IsPlaying = true;
        IsLiked = _favoriteService.IsLiked(CurrentPlayingSong.Hash);
        ClearLyricsForPendingSongSwitch();
        ClearPendingSeeks();
        IsDraggingProgress = false;
        SetCurrentPositionSilently(0);
        TotalDurationSeconds = CurrentPlayingSong.DurationSeconds > 0
            ? CurrentPlayingSong.DurationSeconds
            : _player.GetDuration().TotalSeconds;
        _historyService.OnTrackStarted(CurrentPlayingSong);
        BeginDelayedVisualSwitch(CurrentPlayingSong, _preparedNextIsLocal);
        ResetTailTelemetry();
        _pendingTransitionProfile = null;
        _pendingTransitionSong = null;
        _preparedNormalizationReady = false;
        _preparedNextTrack = null;
        _preparedNextSong = null;
        _preparedNextSource = null;
        _preparedNextIsLocal = false;
        PreparedNextCover = null;
    }

    private static TransitionProfile BuildFallbackTransitionProfile(double availableOverlapSec)
    {
        var overlapSec = Math.Clamp(Math.Min(availableOverlapSec, FallbackMixEntrySec), 2.4, FallbackMixEntrySec);
        var releaseSec = Math.Max(1.4, FallbackMixDurationSec - overlapSec);
        return TransitionProfile.Default with
        {
            MixEntrySec = FallbackMixEntrySec,
            MixDurationSec = overlapSec + releaseSec,
            OverlapSec = overlapSec,
            ReleaseSec = releaseSec,
            MixBreathSec = Math.Clamp(TransitionProfile.Default.MixBreathSec, 0.95, overlapSec * 0.68),
            IncomingSettleSec = overlapSec + releaseSec * 0.55,
            OutgoingDuckStrength = 0.5f,
            IncomingGainCap = 0.94f,
            OutgoingToneDepth = 0.42f,
            IncomingToneDepth = 0.18f,
            OutgoingReverbAmount = 0.08f,
            IncomingReverbAmount = 0.04f,
            StereoWidth = 0.07f,
            Confidence = 0.2f
        };
    }

    private CancellationTokenSource EnsureTransitionCancellation()
    {
        if (_transitionWorkCancellation == null || _transitionWorkCancellation.IsCancellationRequested)
        {
            CancelAndDisposeTransitionCancellation();
            _transitionWorkCancellation = new CancellationTokenSource();
        }

        return _transitionWorkCancellation;
    }

    private static string BuildSongTransitionKey(SongItem song)
    {
        if (!string.IsNullOrWhiteSpace(song.LocalFilePath))
            return $"local:{song.LocalFilePath}";

        return $"remote:{song.Hash}:{song.DurationSeconds:0.###}";
    }

    private readonly record struct PlaybackTelemetryPoint(
        double PositionSeconds,
        double DurationSeconds,
        double Rms,
        double Brightness);
}
