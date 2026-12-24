using System;
using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core.Contracts;
using KaMusic.Core.Playback;
using Microsoft.Extensions.Logging;
using SimpleAudio;

namespace KugouAvaloniaPlayer.ViewModels;

public readonly record struct AudioOutputBackendSwitchResult(bool Changed, string? Error)
{
    public static AudioOutputBackendSwitchResult Unchanged => new(false, null);
    public static AudioOutputBackendSwitchResult Succeeded => new(true, null);
    public static AudioOutputBackendSwitchResult Failed(string error) => new(false, error);
}

public partial class PlayerViewModel
{
    private bool _resumeLoadedOutputTrack;

    /// <summary>
    ///     在播放锁内切换底层音频输出后端，并在存在活动音轨时重载并恢复当前进度与播放状态；失败时回滚到原后端。
    /// </summary>
    public async Task<string?> SwitchAudioOutputBackendAsync(
        Func<AudioOutputBackendSwitchResult> applyBackend,
        Func<string?> rollbackBackend)
    {
        ArgumentNullException.ThrowIfNull(applyBackend);
        ArgumentNullException.ThrowIfNull(rollbackBackend);

        if (Volatile.Read(ref _disposeState) != 0)
            return "播放器已关闭。";

        using var change = new TrackChange(this);
        await _playSongLock.WaitAsync();
        try
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return "播放器已关闭。";

            var playVersion = Volatile.Read(ref _playRequestVersion);
            var currentSong = CurrentPlayingSong;
            bool IsCurrent() =>
                IsCurrentPlayRequest(playVersion) && ReferenceEquals(currentSong, CurrentPlayingSong);

            var applyResult = await Task.Run(applyBackend);
            if (!string.IsNullOrWhiteSpace(applyResult.Error))
                return applyResult.Error;
            if (!applyResult.Changed)
                return null;

            if (!IsCurrent())
                return null;

            var source = _player.ActiveSource;
            if (source == null)
                return null;

            var wasPlaying = IsPlayingAudio;
            var normalizationGain = _player.ActiveNormalizationGain;
            var wasLive = _player.IsActiveLiveStream;
            var isLocal = !RemoteAudioCache.IsHttpUrl(source);
            var songName = currentSong?.Name ?? source;
            var timeout = GetAudioLoadTimeout(isLocal);
            var token = BeginLoad(playVersion);

            _playbackTimer.Stop();
            ResetTransitionPipeline(true);
            ClearPendingSeeks();
            _player.Pause();
            var position = _player.GetPosition();
            _historyService.ResetListeningPosition();

            var switched = false;
            string? switchError;
            try
            {
                switched = await _playbackCoordinator.LoadAsync(source, songName, normalizationGain, timeout, token);
                if (!IsCurrent() || token.IsCancellationRequested)
                {
                    if (switched)
                        _player.Stop();
                    return null;
                }

                if (switched && await RestoreOutputPlaybackAsync(position, wasLive, wasPlaying, playVersion, currentSong, token))
                    return null;

                switchError = _player.LastErrorDetail ?? "切换输出时无法重新载入当前音轨。";
            }
            catch (OperationCanceledException) when (!IsCurrent() || token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "切换音频输出后端失败");
                switchError = "切换输出时无法重新载入当前音轨。";
            }

            var restoreError = await Task.Run(rollbackBackend);
            if (!string.IsNullOrWhiteSpace(restoreError))
                switchError = $"{switchError} {restoreError}";

            if (!IsCurrent())
                return switchError;

            if (switched)
            {
                try
                {
                    var rollbackToken = BeginLoad(playVersion);
                    var reloaded = await _playbackCoordinator.LoadAsync(
                        source, songName, normalizationGain, timeout, rollbackToken);
                    if (!IsCurrent() || rollbackToken.IsCancellationRequested)
                    {
                        if (reloaded)
                            _player.Stop();
                        return switchError;
                    }

                    if (!reloaded || !await RestoreOutputPlaybackAsync(
                            position, wasLive, wasPlaying, playVersion, currentSong, rollbackToken))
                    {
                        PausePlayback(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "恢复音频输出后端失败");
                    if (IsCurrent())
                        PausePlayback(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
                }
            }
            else if (wasPlaying && _player.ActiveSource != null)
            {
                if (!TryStartPreparedPlayback(PlaybackTriggerSource.AutoAdvance))
                    PausePlayback(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
            }
            else if (_player.ActiveSource == null)
            {
                PausePlayback(PlaybackPauseReason.SystemStop, cancelPendingChange: false);
            }

            return switchError;
        }
        finally
        {
            _playSongLock.Release();
        }
    }

    private async Task<bool> RestoreOutputPlaybackAsync(
        TimeSpan position,
        bool wasLive,
        bool wasPlaying,
        int playVersion,
        SongItem? currentSong,
        CancellationToken cancellationToken)
    {
        if (!wasLive)
        {
            _player.SetPosition(position);
            SetCurrentPositionSilently(_player.GetPosition().TotalSeconds);
            ResetTailTelemetry();

            if (_audioEffectsService.IsVolumeNormalizationEnabled && currentSong != null)
            {
                var activeSource = _player.ActiveSource;
                if (!string.IsNullOrWhiteSpace(activeSource))
                {
                    var isLocal = !string.IsNullOrWhiteSpace(currentSong.LocalFilePath) &&
                                  LocalMediaAccess.Exists(currentSong.LocalFilePath);
                    if (_audioEffectsService.TryGetCachedNormalizationGain(activeSource, isLocal, out var cachedGain))
                    {
                        _player.SetActiveNormalizationGain(cachedGain);
                    }
                    else
                    {
                        _ = ApplyActiveNormalizationInBackgroundAsync(
                            playVersion,
                            activeSource,
                            isLocal,
                            currentSong.DurationSeconds,
                            cancellationToken);
                    }
                }
            }
        }

        _resumeLoadedOutputTrack = !wasPlaying;
        if (_resumeLoadedOutputTrack)
            return true;

        if (!_playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance))
        {
            PausePlayback(PlaybackPauseReason.RouteDisconnect, cancelPendingChange: false);
            return true;
        }

        var prepared = await _systemMediaSessionService.PrepareForPlaybackAsync(cancellationToken);
        if (!IsCurrentPlayRequest(playVersion) || !ReferenceEquals(currentSong, CurrentPlayingSong) ||
            cancellationToken.IsCancellationRequested)
            return false;

        if (!prepared)
        {
            PausePlayback(PlaybackPauseReason.AudioFocusLoss, cancelPendingChange: false);
            return true;
        }

        return TryStartPreparedPlayback(PlaybackTriggerSource.AutoAdvance);
    }
}
